<#
.SYNOPSIS
Installs a versioned OMP HostAgent Windows service manually.

.DESCRIPTION
Use this as a recovery tool when HostAgent self-upgrade cannot complete
reliably. The script installs a HostAgent payload from a published folder, a
plain payload zip, an OMP artifact-package zip, or a universal-package zip.

The script copies production settings and the DPAPI credential-store file from
an existing HostAgent installation unless explicit source paths are supplied.
The folder of the version being installed is used first, then the folder of the
running HostAgent service. If neither exists and several version folders remain,
-SettingsSourcePath is required.

It configures the installed HostAgent in Normal runtime mode and disables
HostAgent self-upgrade by default, so the service can be stabilized before
automatic upgrades are re-enabled.

A package whose artifact name states another version than -Version is rejected.
If the installation or the requested start fails, the previous folder is restored
and the HostAgent services that were running are started again.

Run from an elevated PowerShell session on the target host.

.PARAMETER NoDelayedAutoStartForCustomAccounts
Use immediate Automatic startup for custom service accounts. By default, custom
accounts use delayed automatic startup to allow more time for domain logon at boot.
#>
[CmdletBinding(SupportsShouldProcess)]
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSAvoidUsingPlainTextForPassword', 'CredentialStoreSourcePath', Justification = 'File-system path to a credential-store file, not a secret value.')]
param(
    [Parameter(Mandatory = $true)]
    [string]$SourcePath,

    [Parameter(Mandatory = $true)]
    [string]$Version,

    [Parameter(Mandatory = $true)]
    [string]$InstallRoot,

    [string]$ServiceNamePrefix = 'OMP.HostAgent',

    [string]$SettingsSourcePath = '',

    [string]$CredentialStoreSourcePath = '',

    [string]$ServiceAccountName = '',

    [securestring]$ServiceAccountPassword,

    [string]$ReferenceServiceName = '',

    [switch]$EnableSelfUpgrade,

    [switch]$DisableOtherHostAgentServices,

    [switch]$StartService,

    [switch]$NoDelayedAutoStartForCustomAccounts
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

Add-Type -AssemblyName System.IO.Compression.FileSystem

function Test-IsAdministrator {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = [Security.Principal.WindowsPrincipal]::new($identity)
    return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Resolve-FullPath {
    param([Parameter(Mandatory = $true)][string]$Path)

    return [IO.Path]::GetFullPath($Path)
}

function Ensure-Property {
    param(
        [Parameter(Mandatory = $true)] [pscustomobject]$Object,
        [Parameter(Mandatory = $true)] [string]$Name,
        [object]$Value
    )

    if ($null -eq $Object.PSObject.Properties[$Name]) {
        $Object | Add-Member -NotePropertyName $Name -NotePropertyValue $Value
    }
}

function Set-PropertyValue {
    param(
        [Parameter(Mandatory = $true)] [pscustomobject]$Object,
        [Parameter(Mandatory = $true)] [string]$Name,
        [object]$Value
    )

    # Assigning a property that the settings file lacks throws, so add or replace it.
    $Object | Add-Member -NotePropertyName $Name -NotePropertyValue $Value -Force
}

function ConvertFrom-SecureStringToPlainText {
    param([Parameter(Mandatory = $true)][securestring]$Value)

    $ptr = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($Value)
    try {
        return [Runtime.InteropServices.Marshal]::PtrToStringBSTR($ptr)
    }
    finally {
        if ($ptr -ne [IntPtr]::Zero) {
            [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($ptr)
        }
    }
}

function Get-ScPath {
    return Join-Path $env:windir 'System32\sc.exe'
}

function Invoke-Sc {
    param([Parameter(Mandatory = $true)][string[]]$Arguments)

    $output = & (Get-ScPath) @Arguments 2>&1
    return [pscustomobject]@{
        ExitCode = $LASTEXITCODE
        Output = ($output | Out-String).Trim()
    }
}

function Get-RedactedScArguments {
    param([Parameter(Mandatory = $true)][string[]]$Arguments)

    # R5S-G4 (and R5S-G1 "not logged elsewhere"): sc.exe receives the service
    # account password as the plaintext token following 'password='. Never let
    # that value reach an exception message, transcript, or host output - replace
    # the value that follows a bare 'password=' token, and any inline form.
    $redacted = @()
    $redactNext = $false
    foreach ($arg in $Arguments) {
        $text = [string]$arg
        if ($redactNext) {
            $redacted += '***'
            $redactNext = $false
            continue
        }

        if ($text -match '^(?i)password=$') {
            $redacted += $text
            $redactNext = $true
            continue
        }

        if ($text -match '^(?i)(password=)(.+)$') {
            $redacted += ($Matches[1] + '***')
            continue
        }

        $redacted += $text
    }

    return $redacted
}

function Invoke-ScChecked {
    param([Parameter(Mandatory = $true)][string[]]$Arguments)

    $result = Invoke-Sc -Arguments $Arguments
    if ($result.ExitCode -ne 0) {
        $safeArguments = Get-RedactedScArguments -Arguments $Arguments
        throw "sc.exe $($safeArguments -join ' ') failed with exit code $($result.ExitCode): $($result.Output)"
    }

    return $result
}

function Test-ServiceExists {
    param([Parameter(Mandatory = $true)][string]$Name)

    $result = Invoke-Sc -Arguments @('query', $Name)
    return $result.ExitCode -eq 0
}

function Stop-ServiceIfRunning {
    param(
        [Parameter(Mandatory = $true)][string]$Name,
        [int]$TimeoutSeconds = 45
    )

    $service = Get-Service -Name $Name -ErrorAction SilentlyContinue
    if ($null -eq $service -or $service.Status -eq 'Stopped') {
        return
    }

    Stop-Service -Name $Name -Force -ErrorAction SilentlyContinue
    $deadline = [DateTimeOffset]::UtcNow.AddSeconds($TimeoutSeconds)
    do {
        Start-Sleep -Milliseconds 300
        $service = Get-Service -Name $Name -ErrorAction SilentlyContinue
        if ($null -eq $service -or $service.Status -eq 'Stopped') {
            return
        }
    } while ([DateTimeOffset]::UtcNow -lt $deadline)

    throw "Windows service '$Name' did not stop within $TimeoutSeconds second(s)."
}

function Get-ExistingHostAgentServices {
    param([Parameter(Mandatory = $true)][string]$Prefix)

    $trimmedPrefix = $Prefix.Trim().TrimEnd('.')
    Get-CimInstance Win32_Service |
        Where-Object {
            $_.Name -ne 'OMP.HostAgent.Sentinel' -and (
                $_.Name -eq $trimmedPrefix -or
                $_.Name.StartsWith($trimmedPrefix + '.', [StringComparison]::OrdinalIgnoreCase))
        } |
        Sort-Object @{ Expression = { if ($_.State -eq 'Running') { 0 } else { 1 } } }, Name
}

function Resolve-ReferenceServiceName {
    param(
        [string]$ExplicitName,
        [Parameter(Mandatory = $true)][string]$Prefix,
        [Parameter(Mandatory = $true)][string]$TargetName
    )

    if (-not [string]::IsNullOrWhiteSpace($ExplicitName)) {
        $referenceName = $ExplicitName.Trim()
        if ($referenceName -eq 'OMP.HostAgent.Sentinel') {
            throw 'OMP.HostAgent.Sentinel cannot be used as the HostAgent account reference service.'
        }

        return $referenceName
    }

    $service = Get-ExistingHostAgentServices -Prefix $Prefix |
        Where-Object { $_.Name -ne $TargetName } |
        Select-Object -First 1
    if ($null -eq $service) {
        return ''
    }

    return [string]$service.Name
}

function Resolve-ServiceAccountName {
    param(
        [string]$ExplicitName,
        [string]$ReferenceName
    )

    if (-not [string]::IsNullOrWhiteSpace($ExplicitName)) {
        return $ExplicitName.Trim()
    }

    if ([string]::IsNullOrWhiteSpace($ReferenceName)) {
        return ''
    }

    $escaped = $ReferenceName.Replace("'", "''")
    $service = Get-CimInstance Win32_Service -Filter "Name='$escaped'" -ErrorAction SilentlyContinue
    if ($null -eq $service) {
        return ''
    }

    return [string]$service.StartName
}

function Get-HostAgentServiceInstallPath {
    param(
        [string]$Name,
        [switch]$RunningOnly
    )

    if ([string]::IsNullOrWhiteSpace($Name)) {
        return ''
    }

    $escaped = $Name.Replace("'", "''")
    $service = Get-CimInstance Win32_Service -Filter "Name='$escaped'" -ErrorAction SilentlyContinue
    if ($null -eq $service -or ($RunningOnly -and $service.State -ne 'Running')) {
        return ''
    }

    # The account reference may be another OMP service, whose settings do not fit HostAgent.
    if ([string]$service.PathName -match '^\s*"?(?<path>[^"]+\\OpenModulePlatform\.HostAgent\.WindowsService\.exe)(?:["\s]|$)') {
        return Split-Path -Parent $Matches['path']
    }

    return ''
}

function Test-BuiltInServiceAccount {
    param([string]$AccountName)

    if ([string]::IsNullOrWhiteSpace($AccountName)) {
        return $true
    }

    $normalized = $AccountName.Trim()
    $builtInAccounts = @(
        'LocalSystem',
        '.\LocalSystem',
        'NT AUTHORITY\SYSTEM',
        'LocalService',
        'LOCAL SERVICE',
        'NT AUTHORITY\LocalService',
        'NT AUTHORITY\LOCAL SERVICE',
        '.\LocalService',
        'NetworkService',
        'NETWORK SERVICE',
        'NT AUTHORITY\NetworkService',
        'NT AUTHORITY\NETWORK SERVICE',
        '.\NetworkService'
    )
    return ($builtInAccounts -contains $normalized) -or ($normalized -match '^NT SERVICE\\[^\\]+$')
}

function Copy-DirectoryContents {
    param(
        [Parameter(Mandatory = $true)][string]$SourceDirectory,
        [Parameter(Mandatory = $true)][string]$DestinationDirectory
    )

    New-Item -ItemType Directory -Path $DestinationDirectory -Force | Out-Null
    Get-ChildItem -LiteralPath $SourceDirectory -Force | ForEach-Object {
        Copy-Item -LiteralPath $_.FullName -Destination $DestinationDirectory -Recurse -Force
    }
}

function Expand-ZipToDirectory {
    param(
        [Parameter(Mandatory = $true)][string]$ZipPath,
        [Parameter(Mandatory = $true)][string]$DestinationDirectory
    )

    if (Test-Path -LiteralPath $DestinationDirectory) {
        Remove-Item -LiteralPath $DestinationDirectory -Recurse -Force
    }

    New-Item -ItemType Directory -Path $DestinationDirectory -Force | Out-Null
    [IO.Compression.ZipFile]::ExtractToDirectory($ZipPath, $DestinationDirectory)
}

function Find-HostAgentPayloadDirectory {
    param(
        [Parameter(Mandatory = $true)][string]$Root,
        [Parameter(Mandatory = $true)][string]$VersionText
    )

    $direct = Join-Path $Root 'OpenModulePlatform.HostAgent.WindowsService.exe'
    if (Test-Path -LiteralPath $direct -PathType Leaf) {
        $candidates = @($Root)
    }
    else {
        $candidates = @(Get-ChildItem -LiteralPath $Root -Recurse -Filter 'OpenModulePlatform.HostAgent.WindowsService.exe' -File -ErrorAction SilentlyContinue |
            ForEach-Object { $_.DirectoryName } |
            Sort-Object)
    }

    if ($candidates.Count -eq 0) {
        return ''
    }

    # A folder named after a version states what it holds. Only the part from the
    # selected folder down counts; a parent folder can carry any number. A folder
    # with the requested version goes before folders that state no version.
    $parent = Split-Path -Parent $Root
    $exact = @()
    $unversioned = @()
    foreach ($candidate in $candidates) {
        $names = $candidate.Substring(([string]$parent).Length).Split([char[]]'\/')
        $versions = @($names |
                Where-Object { $_ -match '^v?\d{1,3}(\.\d+){2,3}([-+][0-9a-z-]+(\.[0-9a-z-]+)*)?$' } |
                ForEach-Object { $_.TrimStart([char[]]'vV') })
        if ($versions -contains $VersionText) { $exact += $candidate }
        elseif ($versions.Count -eq 0) { $unversioned += $candidate }
    }

    $selected = if ($exact.Count -gt 0) { $exact } else { $unversioned }
    $selected = @($selected)
    if ($selected.Count -eq 0) {
        throw "HostAgent $VersionText was not found below '$Root'. Folders found: $($candidates -join '; ')."
    }

    if ($selected.Count -gt 1) {
        throw "Several HostAgent folders were found below '$Root'. Select one of them as the source: $($selected -join '; ')."
    }

    return $selected[0]
}

function Get-HostAgentArtifactVersion {
    param([Parameter(Mandatory = $true)][string]$FileName)

    # Artifact packages are named module__app__packageType__target__version.zip. The
    # name is the only version statement: every HostAgent build has the same file version.
    if ($FileName -match '(?:^|__)omp[_-]hostagent__(?:.*__)?(?<version>\d[0-9A-Za-z.+-]*)\.zip$') {
        return $Matches['version']
    }

    return ''
}

function Expand-HostAgentSource {
    param(
        [Parameter(Mandatory = $true)][string]$InputPath,
        [Parameter(Mandatory = $true)][string]$DestinationDirectory,
        [Parameter(Mandatory = $true)][string]$VersionText,
        [Parameter(Mandatory = $true)][string]$WorkRoot,
        [int]$Depth = 0
    )

    if ($Depth -gt 5) {
        throw "Could not resolve HostAgent payload below '$InputPath'. Nested package depth exceeded."
    }

    $fullInputPath = Resolve-FullPath -Path $InputPath
    if (Test-Path -LiteralPath $fullInputPath -PathType Container) {
        $payloadDirectory = Find-HostAgentPayloadDirectory -Root $fullInputPath -VersionText $VersionText
        if (-not [string]::IsNullOrWhiteSpace($payloadDirectory)) {
            Copy-DirectoryContents -SourceDirectory $payloadDirectory -DestinationDirectory $DestinationDirectory
            return
        }

        $nested = @(Get-ChildItem -LiteralPath $fullInputPath -Recurse -File -Filter '*HostAgent*.zip' -ErrorAction SilentlyContinue |
            Where-Object { $_.Name -notlike '*Sentinel*' } |
            Sort-Object FullName)
        $versions = @($nested |
            ForEach-Object { Get-HostAgentArtifactVersion -FileName $_.Name } |
            Where-Object { $_ -ne '' } |
            Select-Object -Unique)
        if ($versions.Count -gt 0) {
            $candidate = $nested |
                Where-Object { (Get-HostAgentArtifactVersion -FileName $_.Name) -eq $VersionText } |
                Select-Object -First 1
            if ($null -eq $candidate) {
                throw "HostAgent $VersionText was not found below '$fullInputPath'. Versions found: $($versions -join ', ')."
            }
        }
        else {
            $candidate = $nested |
                Sort-Object @{ Expression = { if ($_.Name -eq 'OpenModulePlatform.HostAgent.WindowsService.zip') { 0 } else { 1 } } }, FullName |
                Select-Object -First 1
            if ($null -ne $candidate) {
                Write-Warning "The name '$($candidate.Name)' does not state a version. Verify that the package holds HostAgent $VersionText."
            }
        }

        if ($null -ne $candidate) {
            Expand-HostAgentSource `
                -InputPath $candidate.FullName `
                -DestinationDirectory $DestinationDirectory `
                -VersionText $VersionText `
                -WorkRoot $WorkRoot `
                -Depth ($Depth + 1)
            return
        }

        throw "HostAgent executable or nested HostAgent package was not found below '$fullInputPath'."
    }

    if (-not (Test-Path -LiteralPath $fullInputPath -PathType Leaf)) {
        throw "Source path was not found: $fullInputPath"
    }

    if ([IO.Path]::GetExtension($fullInputPath) -ne '.zip') {
        throw "Source path must be a folder or zip file: $fullInputPath"
    }

    $artifactVersion = Get-HostAgentArtifactVersion -FileName ([IO.Path]::GetFileName($fullInputPath))
    if ($artifactVersion -ne '' -and $artifactVersion -ne $VersionText) {
        throw "Artifact package '$fullInputPath' contains HostAgent $artifactVersion, not the requested version $VersionText."
    }

    $unpack = Join-Path $WorkRoot ('unpack-' + [Guid]::NewGuid().ToString('N'))
    Expand-ZipToDirectory -ZipPath $fullInputPath -DestinationDirectory $unpack
    Expand-HostAgentSource `
        -InputPath $unpack `
        -DestinationDirectory $DestinationDirectory `
        -VersionText $VersionText `
        -WorkRoot $WorkRoot `
        -Depth ($Depth + 1)
}

function Resolve-SettingsSourceFile {
    param(
        [string]$ExplicitPath,
        [string]$Root,
        [string]$TargetInstallPath,
        [string]$ReferenceInstallPath
    )

    if (-not [string]::IsNullOrWhiteSpace($ExplicitPath)) {
        $full = Resolve-FullPath -Path $ExplicitPath
        if (Test-Path -LiteralPath $full -PathType Container) {
            $full = Join-Path $full 'appsettings.Production.json'
        }

        if (-not (Test-Path -LiteralPath $full -PathType Leaf)) {
            throw "Settings source file was not found: $full"
        }

        return $full
    }

    foreach ($installPath in @($TargetInstallPath, $ReferenceInstallPath)) {
        if (-not [string]::IsNullOrWhiteSpace($installPath)) {
            $candidate = Join-Path $installPath 'appsettings.Production.json'
            if (Test-Path -LiteralPath $candidate -PathType Leaf) {
                return $candidate
            }
        }
    }

    if (Test-Path -LiteralPath $Root -PathType Container) {
        $candidates = @(Get-ChildItem -LiteralPath $Root -Directory -Filter 'HostAgent-*' -ErrorAction SilentlyContinue |
            Where-Object { $_.Name -notmatch '\.(?:backup-\d{14}|staging-[0-9a-f]{32})$' } |
            Sort-Object FullName |
            ForEach-Object { Join-Path $_.FullName 'appsettings.Production.json' } |
            Where-Object { Test-Path -LiteralPath $_ -PathType Leaf })
        if ($candidates.Count -gt 1) {
            throw "Several HostAgent settings files were found and no running service shows which one is current. Pass -SettingsSourcePath explicitly. Found: $($candidates -join ', ')"
        }

        if ($candidates.Count -eq 1) {
            return $candidates[0]
        }

        $candidate = Join-Path (Join-Path $Root 'HostAgent') 'appsettings.Production.json'
        if (Test-Path -LiteralPath $candidate -PathType Leaf) {
            return $candidate
        }
    }

    throw 'No HostAgent appsettings.Production.json source was found. Pass -SettingsSourcePath explicitly.'
}

function Resolve-ConfiguredCredentialStorePath {
    param(
        [pscustomobject]$Config,
        [string]$SettingsDirectory
    )

    if ($null -eq $Config.PSObject.Properties['HostAgent']) {
        return ''
    }

    $hostAgent = $Config.HostAgent
    if ($null -eq $hostAgent.PSObject.Properties['CredentialStore']) {
        return ''
    }

    $credentialStore = $hostAgent.CredentialStore
    if ($null -eq $credentialStore.PSObject.Properties['FilePath']) {
        return ''
    }

    $path = [string]$credentialStore.FilePath
    if ([string]::IsNullOrWhiteSpace($path)) {
        return ''
    }

    if ([IO.Path]::IsPathRooted($path)) {
        return [IO.Path]::GetFullPath($path)
    }

    return [IO.Path]::GetFullPath((Join-Path $SettingsDirectory $path))
}

function Resolve-AccountSid {
    param([Parameter(Mandatory = $true)][string]$AccountName)

    $name = $AccountName.Trim()

    # sc.exe spellings of the built-in accounts do not all translate as NTAccount.
    switch (($name -replace '^(?:\.|NT AUTHORITY)\\', '') -replace ' ', '') {
        'LocalSystem' { return [Security.Principal.SecurityIdentifier]::new('S-1-5-18') }
        'SYSTEM' { return [Security.Principal.SecurityIdentifier]::new('S-1-5-18') }
        'LocalService' { return [Security.Principal.SecurityIdentifier]::new('S-1-5-19') }
        'NetworkService' { return [Security.Principal.SecurityIdentifier]::new('S-1-5-20') }
    }

    # Windows cannot look up a virtual account before its service exists. Its SID
    # is defined as the SHA-1 hash of the upper-case service name.
    if ($name -match '^NT SERVICE\\(?<service>[^\\]+)$') {
        $serviceNameBytes = [Text.Encoding]::Unicode.GetBytes($Matches['service'].ToUpperInvariant())
        $sha1 = [Security.Cryptography.SHA1]::Create()
        try {
            $hash = $sha1.ComputeHash($serviceNameBytes)
        }
        finally {
            $sha1.Dispose()
        }

        $subAuthorities = @(0, 4, 8, 12, 16 | ForEach-Object { [BitConverter]::ToUInt32($hash, $_) })
        return [Security.Principal.SecurityIdentifier]::new('S-1-5-80-' + ($subAuthorities -join '-'))
    }

    if ($name.StartsWith('.\', [StringComparison]::Ordinal)) {
        $name = $env:COMPUTERNAME + $name.Substring(1)
    }

    try {
        return [Security.Principal.NTAccount]::new($name).Translate([Security.Principal.SecurityIdentifier])
    }
    catch {
        throw "Service account '$name' could not be resolved to a Windows account, so the credential store cannot be protected."
    }
}

function Set-RestrictedCredentialStoreAcl {
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [string]$ServiceAccountName
    )

    # The store uses machine-scope DPAPI, so the file ACL is the only thing that
    # keeps other local accounts from decrypting it. A copy inherits the ACL of
    # its folder. Unlike set-hostagent-credential-store.ps1, failure is fatal here.
    $sids = @(
        [Security.Principal.SecurityIdentifier]::new('S-1-5-32-544')
        [Security.Principal.SecurityIdentifier]::new('S-1-5-18')
    )
    if (-not [string]::IsNullOrWhiteSpace($ServiceAccountName)) {
        $sids += Resolve-AccountSid -AccountName $ServiceAccountName
    }

    $acl = Get-Acl -LiteralPath $Path
    $acl.SetAccessRuleProtection($true, $false)
    foreach ($rule in @($acl.GetAccessRules($true, $false, [Security.Principal.SecurityIdentifier]))) {
        $acl.RemoveAccessRuleAll($rule)
    }

    foreach ($sid in $sids) {
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
            $sid,
            [Security.AccessControl.FileSystemRights]::FullControl,
            [Security.AccessControl.AccessControlType]::Allow))
    }

    Set-Acl -LiteralPath $Path -AclObject $acl
}

function Update-HostAgentSettings {
    [Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSAvoidUsingPlainTextForPassword', 'ExplicitCredentialStorePath', Justification = 'File-system path to a credential-store file, not a secret value.')]
    param(
        [Parameter(Mandatory = $true)][string]$SourceSettingsPath,
        [Parameter(Mandatory = $true)][string]$TargetSettingsPath,
        [Parameter(Mandatory = $true)][string]$TargetInstallPath,
        [Parameter(Mandatory = $true)][string]$TargetServiceName,
        [Parameter(Mandatory = $true)][string]$TargetVersion,
        [Parameter(Mandatory = $true)][string]$Prefix,
        [Parameter(Mandatory = $true)][string]$Root,
        [Parameter(Mandatory = $true)][bool]$SelfUpgradeEnabled,
        [string]$AccountName,
        [string]$ExplicitCredentialStorePath
    )

    $settingsDirectory = Split-Path -Parent $SourceSettingsPath
    $config = Get-Content -LiteralPath $SourceSettingsPath -Raw -Encoding UTF8 | ConvertFrom-Json
    Ensure-Property -Object $config -Name 'HostAgent' -Value ([pscustomobject]@{})
    $hostAgent = $config.HostAgent
    Ensure-Property -Object $hostAgent -Name 'SelfUpgrade' -Value ([pscustomobject]@{})
    Ensure-Property -Object $hostAgent -Name 'CredentialStore' -Value ([pscustomobject]@{})

    $sourceCredentialStorePath = if (-not [string]::IsNullOrWhiteSpace($ExplicitCredentialStorePath)) {
        Resolve-FullPath -Path $ExplicitCredentialStorePath
    }
    else {
        Resolve-ConfiguredCredentialStorePath -Config $config -SettingsDirectory $settingsDirectory
    }

    if ([string]::IsNullOrWhiteSpace($sourceCredentialStorePath)) {
        $fallbackStorePath = Join-Path $settingsDirectory 'hostagent.credentials.json'
        if (Test-Path -LiteralPath $fallbackStorePath -PathType Leaf) {
            $sourceCredentialStorePath = $fallbackStorePath
        }
    }

    $stagedCredentialStorePath = Join-Path (Split-Path -Parent $TargetSettingsPath) 'hostagent.credentials.json'
    $finalCredentialStorePath = Join-Path $TargetInstallPath 'hostagent.credentials.json'
    if (-not [string]::IsNullOrWhiteSpace($sourceCredentialStorePath)) {
        if (-not (Test-Path -LiteralPath $sourceCredentialStorePath -PathType Leaf)) {
            throw "Credential store source file was not found: $sourceCredentialStorePath"
        }

        Copy-Item -LiteralPath $sourceCredentialStorePath -Destination $stagedCredentialStorePath -Force
        Set-RestrictedCredentialStoreAcl -Path $stagedCredentialStorePath -ServiceAccountName $AccountName
        Set-PropertyValue -Object $hostAgent.CredentialStore -Name 'FilePath' -Value $finalCredentialStorePath
    }

    Set-PropertyValue -Object $hostAgent -Name 'ServiceName' -Value $TargetServiceName
    Set-PropertyValue -Object $hostAgent -Name 'Version' -Value $TargetVersion
    Set-PropertyValue -Object $hostAgent -Name 'RuntimeMode' -Value 'Normal'
    Set-PropertyValue -Object $hostAgent -Name 'TakeoverFromServiceName' -Value ''
    Set-PropertyValue -Object $hostAgent.SelfUpgrade -Name 'IsEnabled' -Value $SelfUpgradeEnabled
    Set-PropertyValue -Object $hostAgent.SelfUpgrade -Name 'ServiceNamePrefix' -Value $Prefix
    Set-PropertyValue -Object $hostAgent.SelfUpgrade -Name 'InstallRoot' -Value $Root

    if (-not [string]::IsNullOrWhiteSpace($AccountName)) {
        Set-PropertyValue -Object $hostAgent.SelfUpgrade -Name 'ServiceAccountName' -Value $AccountName.Trim()
    }

    $config | ConvertTo-Json -Depth 100 | Set-Content -LiteralPath $TargetSettingsPath -Encoding UTF8
}

function Quote-BinaryPathArgument {
    param([Parameter(Mandatory = $true)][string]$Value)

    if ($Value.Contains('"')) {
        throw "Service binary path argument contains a double quote and cannot be safely quoted: $Value"
    }

    return '"' + $Value + '"'
}

function New-ServiceBinaryPath {
    param(
        [Parameter(Mandatory = $true)][string]$ExecutablePath,
        [Parameter(Mandatory = $true)][string]$Name
    )

    return (Quote-BinaryPathArgument -Value $ExecutablePath) + ' --service-name=' + $Name
}

function Resolve-ServiceDisplayName {
    param(
        [Parameter(Mandatory = $true)][string]$Name,
        [Parameter(Mandatory = $true)][string]$VersionText
    )

    $prefix = $Name
    if ($prefix.EndsWith('.' + $VersionText, [StringComparison]::OrdinalIgnoreCase)) {
        $prefix = $prefix.Substring(0, $prefix.Length - $VersionText.Length - 1)
    }

    $baseDisplayName = $prefix.Replace('.', ' ')
    if (-not $baseDisplayName.StartsWith('OMP', [StringComparison]::OrdinalIgnoreCase)) {
        $baseDisplayName = 'OMP ' + $baseDisplayName
    }

    return "$baseDisplayName $VersionText"
}

function Install-OrUpdateService {
    param(
        [Parameter(Mandatory = $true)][string]$Name,
        [Parameter(Mandatory = $true)][string]$ExecutablePath,
        [Parameter(Mandatory = $true)][string]$DisplayName,
        [string]$AccountName,
        [securestring]$AccountPassword,
        [switch]$NoDelayedAutoStartForCustomAccounts
    )

    $builtInAccount = Test-BuiltInServiceAccount -AccountName $AccountName
    $startMode = 'auto'
    if (-not $builtInAccount -and -not $NoDelayedAutoStartForCustomAccounts) {
        $startMode = 'delayed-auto'
    }

    $binaryPath = New-ServiceBinaryPath -ExecutablePath $ExecutablePath -Name $Name
    $arguments = @(
        if (Test-ServiceExists -Name $Name) { 'config' } else { 'create' }
        $Name
        'binPath='
        $binaryPath
        'start='
        $startMode
        'DisplayName='
        $DisplayName
    )

    $plainPassword = $null
    try {
        if (-not $builtInAccount) {
            if ($null -eq $AccountPassword) {
                $AccountPassword = Read-Host -Prompt "Password for $AccountName" -AsSecureString
            }

            $plainPassword = ConvertFrom-SecureStringToPlainText -Value $AccountPassword
            if ([string]::IsNullOrWhiteSpace($plainPassword)) {
                throw 'Service account password cannot be empty.'
            }

            # R5S-G1 documented residual: sc.exe requires the account password as
            # a command-line argument (visible to Event 4688/Sysmon/EDR process
            # auditing). A full switch to a no-command-line path (Win32
            # ChangeServiceConfig / Win32_Service.Change) is deferred as too
            # invasive for this recovery tool; Get-RedactedScArguments guarantees
            # the value is never additionally logged (exception/transcript/host).
            $arguments += @('obj=', $AccountName.Trim(), 'password=', $plainPassword)
        }
        elseif (-not [string]::IsNullOrWhiteSpace($AccountName)) {
            $arguments += @('obj=', $AccountName.Trim())
        }

        Invoke-ScChecked -Arguments $arguments | Out-Null
        Invoke-ScChecked -Arguments @('description', $Name, 'OpenModulePlatform HostAgent runtime service.') | Out-Null
        Invoke-ScChecked -Arguments @('failure', $Name, 'reset=', '86400', 'actions=', 'restart/5000/restart/30000/none/0') | Out-Null
    }
    finally {
        $plainPassword = $null
    }
}

function Disable-OtherServices {
    param(
        [Parameter(Mandatory = $true)][string]$Prefix,
        [Parameter(Mandatory = $true)][string]$TargetName
    )

    foreach ($service in Get-ExistingHostAgentServices -Prefix $Prefix) {
        if ($service.Name -eq $TargetName) {
            continue
        }

        Stop-ServiceIfRunning -Name $service.Name
        Invoke-ScChecked -Arguments @('config', $service.Name, 'start=', 'disabled') | Out-Null
        Write-Host "Disabled $($service.Name)"
    }
}

function Wait-ServiceRunning {
    param(
        [Parameter(Mandatory = $true)][string]$Name,
        [int]$TimeoutSeconds = 30
    )

    $deadline = [DateTimeOffset]::UtcNow.AddSeconds($TimeoutSeconds)
    do {
        $service = Get-Service -Name $Name -ErrorAction SilentlyContinue
        if ($null -ne $service -and $service.Status -eq 'Running') {
            return
        }

        Start-Sleep -Milliseconds 500
    } while ([DateTimeOffset]::UtcNow -lt $deadline)

    throw "Windows service '$Name' did not reach Running state within $TimeoutSeconds second(s)."
}

function Restore-PreviousHostAgent {
    param(
        [Parameter(Mandatory = $true)][string]$TargetName,
        [Parameter(Mandatory = $true)][string]$TargetInstallPath,
        [Parameter(Mandatory = $true)][string]$BackupPath,
        [string[]]$RunningServiceNames = @()
    )

    # Every step reports its own failure as a warning, so the installation error
    # still reaches the caller and the remaining steps still run.
    try {
        if (Test-ServiceExists -Name $TargetName) {
            # The failed service must not compete at boot with the one restored below.
            if ($RunningServiceNames.Count -gt 0 -and $RunningServiceNames -notcontains $TargetName) {
                Invoke-ScChecked -Arguments @('config', $TargetName, 'start=', 'disabled') | Out-Null
                Write-Warning "Disabled '$TargetName' because its installation did not complete."
            }

            Stop-ServiceIfRunning -Name $TargetName
        }

        if (Test-Path -LiteralPath $BackupPath -PathType Container) {
            if (Test-Path -LiteralPath $TargetInstallPath) {
                Remove-Item -LiteralPath $TargetInstallPath -Recurse -Force
            }

            Move-Item -LiteralPath $BackupPath -Destination $TargetInstallPath -Force
            Write-Warning "Restored the previous installation in '$TargetInstallPath'."
        }
    }
    catch {
        Write-Warning "Could not restore the previous HostAgent installation. A backup may remain in '$BackupPath'. $($_.Exception.Message)"
    }

    foreach ($serviceName in $RunningServiceNames) {
        try {
            Start-Service -Name $serviceName
            Wait-ServiceRunning -Name $serviceName
        }
        catch {
            Write-Warning "Could not restart Windows service '$serviceName'. Start it manually. $($_.Exception.Message)"
        }
    }
}

if (-not (Test-IsAdministrator)) {
    throw 'This script must be run from an elevated PowerShell session.'
}

if ($Version -notmatch '^\d+\.\d+\.\d+(?:[-+][0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?$') {
    throw "Version must use simplified SemVer-compatible text such as 0.3.86."
}

$installRootFull = Resolve-FullPath -Path $InstallRoot
$servicePrefix = $ServiceNamePrefix.Trim().TrimEnd('.')
if ([string]::IsNullOrWhiteSpace($servicePrefix)) {
    throw 'ServiceNamePrefix cannot be empty.'
}

$targetServiceName = "$servicePrefix.$Version"
$targetInstallPath = Join-Path $installRootFull ('HostAgent-' + $Version)
$referenceService = Resolve-ReferenceServiceName `
    -ExplicitName $ReferenceServiceName `
    -Prefix $servicePrefix `
    -TargetName $targetServiceName
$resolvedServiceAccountName = Resolve-ServiceAccountName `
    -ExplicitName $ServiceAccountName `
    -ReferenceName $referenceService

if ([string]::IsNullOrWhiteSpace($resolvedServiceAccountName)) {
    throw 'Service account could not be resolved. Pass -ServiceAccountName explicitly.'
}

$settingsSourceFile = Resolve-SettingsSourceFile `
    -ExplicitPath $SettingsSourcePath `
    -Root $installRootFull `
    -TargetInstallPath $targetInstallPath `
    -ReferenceInstallPath (Get-HostAgentServiceInstallPath `
        -Name $referenceService `
        -RunningOnly:([string]::IsNullOrWhiteSpace($ReferenceServiceName)))
Write-Host "Settings source: $settingsSourceFile"

# Asked before anything is staged: -WhatIf is inherited by the file cmdlets, so
# staging would be empty and its cleanup skipped.
if (-not $PSCmdlet.ShouldProcess($targetInstallPath, "Install HostAgent $Version")) {
    return
}

$workRoot = Join-Path ([IO.Path]::GetTempPath()) ('omp-hostagent-manual-' + [Guid]::NewGuid().ToString('N'))
$stagingPath = $targetInstallPath + '.staging-' + [Guid]::NewGuid().ToString('N')
$backupPath = $targetInstallPath + '.backup-' + [DateTimeOffset]::UtcNow.ToString('yyyyMMddHHmmss')

try {
    New-Item -ItemType Directory -Path $workRoot -Force | Out-Null
    New-Item -ItemType Directory -Path $stagingPath -Force | Out-Null

    Expand-HostAgentSource `
        -InputPath $SourcePath `
        -DestinationDirectory $stagingPath `
        -VersionText $Version `
        -WorkRoot $workRoot

    $targetSettingsPath = Join-Path $stagingPath 'appsettings.Production.json'

    Update-HostAgentSettings `
        -SourceSettingsPath $settingsSourceFile `
        -TargetSettingsPath $targetSettingsPath `
        -TargetInstallPath $targetInstallPath `
        -TargetServiceName $targetServiceName `
        -TargetVersion $Version `
        -Prefix $servicePrefix `
        -Root $installRootFull `
        -SelfUpgradeEnabled ([bool]$EnableSelfUpgrade) `
        -AccountName $resolvedServiceAccountName `
        -ExplicitCredentialStorePath $CredentialStoreSourcePath

    $executablePath = Join-Path $stagingPath 'OpenModulePlatform.HostAgent.WindowsService.exe'
    if (-not (Test-Path -LiteralPath $executablePath -PathType Leaf)) {
        throw "HostAgent executable was not found after extraction: $executablePath"
    }

    $runningServiceNames = @(Get-ExistingHostAgentServices -Prefix $servicePrefix |
        Where-Object { $_.State -eq 'Running' } |
        ForEach-Object { [string]$_.Name })
    $switchCompleted = $false

    try {
        if (Test-ServiceExists -Name $targetServiceName) {
            Stop-ServiceIfRunning -Name $targetServiceName
        }

        if (Test-Path -LiteralPath $targetInstallPath -PathType Container) {
            Move-Item -LiteralPath $targetInstallPath -Destination $backupPath -Force
        }

        Move-Item -LiteralPath $stagingPath -Destination $targetInstallPath -Force
        $stagingPath = ''

        $installedExecutablePath = Join-Path $targetInstallPath 'OpenModulePlatform.HostAgent.WindowsService.exe'
        $displayName = Resolve-ServiceDisplayName -Name $targetServiceName -VersionText $Version
        Install-OrUpdateService `
            -Name $targetServiceName `
            -ExecutablePath $installedExecutablePath `
            -DisplayName $displayName `
            -AccountName $resolvedServiceAccountName `
            -AccountPassword $ServiceAccountPassword `
            -NoDelayedAutoStartForCustomAccounts:$NoDelayedAutoStartForCustomAccounts

        if ($StartService) {
            if ($DisableOtherHostAgentServices) {
                foreach ($runningServiceName in $runningServiceNames) {
                    if ($runningServiceName -ne $targetServiceName) {
                        Stop-ServiceIfRunning -Name $runningServiceName
                    }
                }
            }

            Start-Service -Name $targetServiceName
            Wait-ServiceRunning -Name $targetServiceName
        }

        $switchCompleted = $true
    }
    finally {
        # Not a catch block: Ctrl+C during the password prompt or the start wait
        # must also bring the previous service back.
        if (-not $switchCompleted) {
            Restore-PreviousHostAgent `
                -TargetName $targetServiceName `
                -TargetInstallPath $targetInstallPath `
                -BackupPath $backupPath `
                -RunningServiceNames $runningServiceNames
        }
    }

    # Disabled last, so a failed start never leaves the host without a HostAgent
    # that starts at boot.
    if ($DisableOtherHostAgentServices) {
        Disable-OtherServices -Prefix $servicePrefix -TargetName $targetServiceName
    }

    Write-Host "Installed HostAgent $Version as $targetServiceName"
    Write-Host "Install path: $targetInstallPath"
    Write-Host "Self-upgrade enabled: $([bool]$EnableSelfUpgrade)"
}
finally {
    if (-not [string]::IsNullOrWhiteSpace($stagingPath) -and (Test-Path -LiteralPath $stagingPath)) {
        Remove-Item -LiteralPath $stagingPath -Recurse -Force -ErrorAction SilentlyContinue
    }

    if (Test-Path -LiteralPath $workRoot) {
        Remove-Item -LiteralPath $workRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}

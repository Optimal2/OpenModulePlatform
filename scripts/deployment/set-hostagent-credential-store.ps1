<#
.SYNOPSIS
Writes a DPAPI-protected HostAgent credential-store entry and updates HostAgent self-upgrade settings.

.DESCRIPTION
Use this on the target Windows host when an existing HostAgent installation must be
migrated to credential-store based service-account credentials. The script keeps
the password out of command history by prompting for a secure string by default.

Run from an elevated PowerShell session on each HostAgent host, then restart the
active HostAgent service so the new settings are loaded.
#>
[CmdletBinding(SupportsShouldProcess)]
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSAvoidUsingPlainTextForPassword', 'CredentialStorePath', Justification = 'File-system path to a credential-store file, not a secret value.')]
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSAvoidUsingPlainTextForPassword', 'CredentialKey', Justification = 'Lookup key inside the credential store, not a secret value.')]
param(
    [Parameter(Mandatory = $true)]
    [string]$HostAgentInstallPath,

    [string]$AppSettingsPath = '',

    [string]$CredentialStorePath = '',

    [string]$CredentialKey = 'hostagent:self-upgrade',

    [Parameter(Mandatory = $true)]
    [string]$UserName,

    [securestring]$Password,

    [ValidateSet('LocalMachine', 'CurrentUser')]
    [string]$ProtectionScope = 'LocalMachine',

    [ValidateSet('PortalAdminApproved', 'Full')]
    [string]$AutomationMode = 'Full',

    [string]$EntropyPurpose = 'OpenModulePlatform.HostAgent.CredentialStore.v1',

    [switch]$AlsoSetDefaultServiceAppCredential,

    [switch]$AlsoSetDefaultIisAppPoolCredential
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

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

function Protect-Password {
    param(
        [Parameter(Mandatory = $true)] [string]$PlainText,
        [Parameter(Mandatory = $true)] [string]$Scope,
        [Parameter(Mandatory = $true)] [string]$Purpose
    )

    Add-Type -AssemblyName System.Security
    $scopeValue = if ($Scope -eq 'CurrentUser') {
        [Security.Cryptography.DataProtectionScope]::CurrentUser
    }
    else {
        [Security.Cryptography.DataProtectionScope]::LocalMachine
    }

    $entropyBytes = [Text.Encoding]::UTF8.GetBytes($Purpose)
    $passwordBytes = [Text.Encoding]::UTF8.GetBytes($PlainText)
    try {
        $encryptedBytes = [Security.Cryptography.ProtectedData]::Protect($passwordBytes, $entropyBytes, $scopeValue)
        return [Convert]::ToBase64String($encryptedBytes)
    }
    finally {
        if ($null -ne $passwordBytes) {
            [Array]::Clear($passwordBytes, 0, $passwordBytes.Length)
        }
    }
}

function Resolve-ServiceAccountSid {
    param([Parameter(Mandatory = $true)] [string]$AccountName)

    $trimmed = $AccountName.Trim()
    $wellKnownType = switch ($trimmed) {
        'LocalSystem' { [Security.Principal.WellKnownSidType]::LocalSystemSid }
        'LocalService' { [Security.Principal.WellKnownSidType]::LocalServiceSid }
        'NetworkService' { [Security.Principal.WellKnownSidType]::NetworkServiceSid }
    }
    if ($null -ne $wellKnownType) {
        return [Security.Principal.SecurityIdentifier]::new($wellKnownType, $null)
    }

    # Windows services accept .\name for a local account; name lookup does not.
    if ($trimmed.StartsWith('.\', [StringComparison]::Ordinal)) {
        $trimmed = [Environment]::MachineName + '\' + $trimmed.Substring(2)
    }

    try {
        return [Security.Principal.NTAccount]::new($trimmed).Translate([Security.Principal.SecurityIdentifier])
    }
    catch {
        throw "Service account '$trimmed' could not be resolved to a Windows account. Nothing was changed. $($_.Exception.Message)"
    }
}

function Set-RestrictedCredentialStoreAcl {
    param(
        [Parameter(Mandatory = $true)] [string]$Path,
        [Parameter(Mandatory = $true)] [Security.Principal.SecurityIdentifier]$ServiceAccountSid
    )

    try {
        # Read and write the access section only: writing the owner back fails
        # when another account owns the path. .NET Framework has instance methods,
        # .NET has them in an extension class.
        $sections = [Security.AccessControl.AccessControlSections]::Access
        $aclExtensions = 'System.IO.FileSystemAclExtensions' -as [type]
        $item = Get-Item -LiteralPath $Path -Force -ErrorAction Stop
        $acl = if ($null -eq $aclExtensions) {
            $item.GetAccessControl($sections)
        }
        else {
            $aclExtensions::GetAccessControl($item, $sections)
        }
        $acl.SetAccessRuleProtection($true, $false)

        $inheritanceFlags = if ($item.PSIsContainer) {
            [Security.AccessControl.InheritanceFlags]'ContainerInherit, ObjectInherit'
        }
        else {
            # The directory can be the HostAgent install folder with grants of its
            # own; the store file must hold exactly the accounts below.
            foreach ($existingRule in @($acl.GetAccessRules($true, $false, [Security.Principal.SecurityIdentifier]))) {
                $acl.RemoveAccessRuleAll($existingRule)
            }
            [Security.AccessControl.InheritanceFlags]::None
        }

        $identities = @(
            [Security.Principal.SecurityIdentifier]::new([Security.Principal.WellKnownSidType]::BuiltinAdministratorsSid, $null),
            [Security.Principal.SecurityIdentifier]::new([Security.Principal.WellKnownSidType]::LocalSystemSid, $null),
            $ServiceAccountSid
        )
        foreach ($identity in $identities) {
            $rule = [Security.AccessControl.FileSystemAccessRule]::new(
                $identity,
                [Security.AccessControl.FileSystemRights]::FullControl,
                $inheritanceFlags,
                [Security.AccessControl.PropagationFlags]::None,
                [Security.AccessControl.AccessControlType]::Allow)
            $acl.SetAccessRule($rule)
        }

        if ($null -eq $aclExtensions) {
            $item.SetAccessControl($acl)
        }
        else {
            $aclExtensions::SetAccessControl($item, $acl)
        }
    }
    catch {
        throw "Could not restrict access to credential-store path '$Path'. The credential was not written. $($_.Exception.Message)"
    }
}

function Get-UtcTimestampText {
    return [DateTimeOffset]::UtcNow.ToString('O', [Globalization.CultureInfo]::InvariantCulture)
}

function Resolve-PathText {
    param(
        [string]$Value,
        [Parameter(Mandatory = $true)] [AllowEmptyString()] [string]$Fallback
    )

    if ([string]::IsNullOrWhiteSpace($Value)) {
        return [IO.Path]::GetFullPath($Fallback)
    }

    return [IO.Path]::GetFullPath($Value)
}

$installPath = [IO.Path]::GetFullPath($HostAgentInstallPath)
$settingsPath = Resolve-PathText -Value $AppSettingsPath -Fallback (Join-Path $installPath 'appsettings.Production.json')
if (-not (Test-Path -LiteralPath $settingsPath -PathType Leaf)) {
    throw "HostAgent appsettings file was not found: $settingsPath"
}

$serviceAccountSid = Resolve-ServiceAccountSid -AccountName $UserName

if ($null -eq $Password) {
    $Password = Read-Host -Prompt 'HostAgent service account password' -AsSecureString
}

$plainPassword = ConvertFrom-SecureStringToPlainText -Value $Password
try {
    if ([string]::IsNullOrWhiteSpace($plainPassword)) {
        throw 'Password cannot be empty.'
    }

    $json = Get-Content -LiteralPath $settingsPath -Raw -Encoding UTF8
    $config = $json | ConvertFrom-Json
    Ensure-Property -Object $config -Name 'HostAgent' -Value ([pscustomobject]@{})
    $hostAgent = $config.HostAgent
    Ensure-Property -Object $hostAgent -Name 'SelfUpgrade' -Value ([pscustomobject]@{})
    Ensure-Property -Object $hostAgent -Name 'CredentialStore' -Value ([pscustomobject]@{})
    Ensure-Property -Object $hostAgent.CredentialStore -Name 'FilePath' -Value ''
    Ensure-Property -Object $hostAgent.CredentialStore -Name 'AutomationMode' -Value $AutomationMode
    Ensure-Property -Object $hostAgent.CredentialStore -Name 'ProtectionScope' -Value $ProtectionScope
    Ensure-Property -Object $hostAgent.CredentialStore -Name 'EntropyPurpose' -Value $EntropyPurpose
    Ensure-Property -Object $hostAgent.SelfUpgrade -Name 'ServiceAccountName' -Value ''
    Ensure-Property -Object $hostAgent.SelfUpgrade -Name 'ServiceAccountPasswordCredentialKey' -Value ''
    Ensure-Property -Object $hostAgent -Name 'ServiceAppUserName' -Value ''
    Ensure-Property -Object $hostAgent -Name 'ServiceAppPasswordCredentialKey' -Value ''
    Ensure-Property -Object $hostAgent -Name 'IisAppPoolUserName' -Value ''
    Ensure-Property -Object $hostAgent -Name 'IisAppPoolPasswordCredentialKey' -Value ''

    $storePath = if ([string]::IsNullOrWhiteSpace($CredentialStorePath)) {
        $configuredStorePath = [string]$hostAgent.CredentialStore.FilePath
        Resolve-PathText -Value $configuredStorePath -Fallback (Join-Path $installPath 'hostagent.credentials.json')
    }
    else {
        Resolve-PathText -Value $CredentialStorePath -Fallback ''
    }

    $entry = [ordered]@{
        userName = $UserName.Trim()
        encryptedPassword = Protect-Password -PlainText $plainPassword -Scope $ProtectionScope -Purpose $EntropyPurpose
        protectionProvider = 'WindowsDpapi'
        protectionScope = $ProtectionScope
        description = 'Written by set-hostagent-credential-store.ps1.'
        updatedUtc = Get-UtcTimestampText
    }

    $document = if (Test-Path -LiteralPath $storePath -PathType Leaf) {
        Get-Content -LiteralPath $storePath -Raw -Encoding UTF8 | ConvertFrom-Json
    }
    else {
        [pscustomobject]@{
            formatVersion = 1
            updatedUtc = Get-UtcTimestampText
            credentials = [pscustomobject]@{}
        }
    }

    Ensure-Property -Object $document -Name 'formatVersion' -Value 1
    Ensure-Property -Object $document -Name 'credentials' -Value ([pscustomobject]@{})
    if ($null -eq $document.credentials.PSObject.Properties[$CredentialKey]) {
        $document.credentials | Add-Member -NotePropertyName $CredentialKey -NotePropertyValue ([pscustomobject]$entry)
    }
    else {
        $document.credentials.PSObject.Properties[$CredentialKey].Value = [pscustomobject]$entry
    }
    $document.updatedUtc = Get-UtcTimestampText

    $hostAgent.SelfUpgrade.ServiceAccountName = $UserName.Trim()
    $hostAgent.SelfUpgrade.ServiceAccountPasswordCredentialKey = $CredentialKey
    $hostAgent.CredentialStore.AutomationMode = $AutomationMode
    $hostAgent.CredentialStore.FilePath = $storePath
    $hostAgent.CredentialStore.ProtectionScope = $ProtectionScope
    $hostAgent.CredentialStore.EntropyPurpose = $EntropyPurpose

    if ($AlsoSetDefaultServiceAppCredential) {
        $hostAgent.ServiceAppUserName = $UserName.Trim()
        $hostAgent.ServiceAppPasswordCredentialKey = $CredentialKey
    }

    if ($AlsoSetDefaultIisAppPoolCredential) {
        $hostAgent.IisAppPoolUserName = $UserName.Trim()
        $hostAgent.IisAppPoolPasswordCredentialKey = $CredentialKey
    }

    [void]$hostAgent.SelfUpgrade.PSObject.Properties.Remove('ServiceAccountPassword')
    $remainingPasswordSettings = @()
    foreach ($passwordSetting in @(
            @{ Name = 'ServiceAppPassword'; Migrated = $AlsoSetDefaultServiceAppCredential },
            @{ Name = 'IisAppPoolPassword'; Migrated = $AlsoSetDefaultIisAppPoolCredential })) {
        if ($passwordSetting.Migrated) {
            [void]$hostAgent.PSObject.Properties.Remove($passwordSetting.Name)
        }
        elseif ($null -ne $hostAgent.PSObject.Properties[$passwordSetting.Name]) {
            $remainingPasswordSettings += 'HostAgent:' + $passwordSetting.Name
        }
    }

    if ($PSCmdlet.ShouldProcess($storePath, "Write HostAgent credential '$CredentialKey'")) {
        $storeDirectory = Split-Path -Parent $storePath
        if (-not [string]::IsNullOrWhiteSpace($storeDirectory)) {
            $storeDirectoryExists = Test-Path -LiteralPath $storeDirectory -PathType Container
            New-Item -ItemType Directory -Path $storeDirectory -Force | Out-Null
            if (-not $storeDirectoryExists) {
                Set-RestrictedCredentialStoreAcl -Path $storeDirectory -ServiceAccountSid $serviceAccountSid
            }
        }

        # Any local account that can read a LocalMachine store can decrypt it, so
        # the file is restricted before the credential is written to it.
        $createdStore = -not (Test-Path -LiteralPath $storePath -PathType Leaf)
        if ($createdStore) {
            New-Item -ItemType File -Path $storePath | Out-Null
        }
        try {
            Set-RestrictedCredentialStoreAcl -Path $storePath -ServiceAccountSid $serviceAccountSid
            $document | ConvertTo-Json -Depth 50 | Set-Content -LiteralPath $storePath -Encoding UTF8
        }
        catch {
            # An empty store is not valid JSON and would block the next run.
            if ($createdStore) {
                Remove-Item -LiteralPath $storePath -Force -ErrorAction SilentlyContinue
            }
            throw
        }
    }

    if ($PSCmdlet.ShouldProcess($settingsPath, 'Update HostAgent credential-store settings')) {
        $config | ConvertTo-Json -Depth 100 | Set-Content -LiteralPath $settingsPath -Encoding UTF8
    }

    foreach ($settingName in $remainingPasswordSettings) {
        Write-Warning "Plaintext password setting '$settingName' remains in $settingsPath. Remove it when it is no longer required."
    }

    if ($WhatIfPreference) {
        Write-Host "Credential '$CredentialKey' would be written to $storePath"
        Write-Host "HostAgent self-upgrade settings would be updated in $settingsPath"
    }
    else {
        Write-Host "Credential '$CredentialKey' was written to $storePath"
        Write-Host "Updated HostAgent self-upgrade settings in $settingsPath"
        Write-Host 'Restart the active HostAgent service so it reloads these settings.'
    }
}
finally {
    $plainPassword = $null
}

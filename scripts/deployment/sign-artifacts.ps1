# File: scripts/deployment/sign-artifacts.ps1
#requires -Version 5.1
<#
.SYNOPSIS
    Signs first-party binaries with Azure Trusted Signing.

.DESCRIPTION
    Signs .exe/.dll files under the given paths using signtool and the Azure
    Trusted Signing dlib. The Trusted Signing client is downloaded from
    NuGet on first use and cached under LOCALAPPDATA.

    Configuration is a JSON file with the signtool metadata shape:

        {
          "Endpoint": "https://<account-region>.codesigning.azure.net",
          "CodeSigningAccountName": "<your Trusted Signing account name>",
          "CertificateProfileName": "<your certificate profile name>",
          "ExpectedSignerSubject": "<optional exact signer certificate Subject>"
        }

    When ExpectedSignerSubject is absent, release runs learn the signer once
    per run by signing one synthetic probe binary (ProbeSignerSubject mode).

    The config path resolves in order: -ConfigPath, the OMP_TRUSTED_SIGNING_CONFIG
    environment variable, then scripts/deployment/trusted-signing.json next to
    this script. Authentication uses DefaultAzureCredential: run 'az login'
    interactively, or set AZURE_TENANT_ID/AZURE_CLIENT_ID/AZURE_CLIENT_SECRET
    for a service principal with the 'Trusted Signing Certificate Profile
    Signer' role.

.PARAMETER Path
    Files or directories to sign. Directories are searched recursively.

.PARAMETER ConfigPath
    Trusted Signing metadata JSON. See DESCRIPTION for resolution order.

.PARAMETER IncludePattern
    File name patterns considered first-party and eligible for signing. The
    default covers this repository's own binaries only.

.PARAMETER AdditionalIncludePattern
    Extra file name patterns appended to IncludePattern, for example the
    binaries of modules built in other repositories ('ExampleModule.*.dll').

.PARAMETER ExternalOverlayPath
    Optional JSON overlay whose codeSigning.includePatterns array is appended to
    IncludePattern as well. Defaults to omp-components.external.json in the
    repository root; a missing file is not an error. See
    docs/OMP_COMPONENT_MANIFEST.md, "Local external-consumer overlay". An
    overlay that exists but has no codeSigning.includePatterns entries (missing
    section, misspelled key, empty list) produces a warning.

.PARAMETER IgnoreExternalOverlay
    Do not merge codeSigning.includePatterns from the external overlay into
    IncludePattern. Used by the installer-runner-only signing call, which must
    sign exactly the runner executable(s) and nothing from overlays.

.PARAMETER Strict
    Turn the missing codeSigning.includePatterns warning into an error.

.PARAMETER ExpectedSignerSubject
    Exact signer certificate Subject that every accepted signature must carry
    in Sign and VerifyArchive mode. Release runs resolve it once per run
    (ProbeSignerSubject mode) and pass it to every sign and verify call: a
    Valid signature from any other signer is then a failure, never silently
    skipped or accepted. When empty, any Valid signature is skipped or
    accepted, which is the legacy behavior for non-release use.

.PARAMETER Mode
    Sign signs a publish directory or binary. ValidateConfiguration checks
    signing metadata without using Azure. VerifyArchive checks the actual
    payload inside an artifact zip and exits 2 for an invalid signature.
    ProbeSignerSubject prints the expected signer Subject on a single
    EXPECTED_SIGNER_SUBJECT=<subject> marker line (the
    configuration value, or the signer of one freshly signed probe binary)
    and exits 0.

.PARAMETER SkipIfUnconfigured
    Exit successfully without signing when no configuration is found. Used by
    the packaging pipeline so unsigned developer builds keep working.
#>
[CmdletBinding()]
param(
    [string[]]$Path = @(),
    [string]$ConfigPath = '',
    [string[]]$IncludePattern = @(
        'OpenModulePlatform.*.dll',
        'OpenModulePlatform.*.exe',
        'ODVGateway.*.dll',
        'ODVGateway.*.exe'
    ),
    [string[]]$AdditionalIncludePattern = @(),
    [string]$ExternalOverlayPath = '',
    [switch]$IgnoreExternalOverlay,
    [ValidateSet('Sign', 'ValidateConfiguration', 'VerifyArchive', 'ProbeSignerSubject')]
    [string]$Mode = 'Sign',
    [switch]$Strict,
    [switch]$SkipIfUnconfigured,
    [string]$ExpectedSignerSubject = ''
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$TrustedSigningClientVersion = '1.0.60'
$SdkBuildToolsVersion = '10.0.26100.4948'
$TimestampUrl = 'http://timestamp.acs.microsoft.com'

function Get-SigningScratchRoot {
    if ($env:AO_JOB_SCRATCH) {
        return $env:AO_JOB_SCRATCH
    }

    return [IO.Path]::GetTempPath()
}

function Get-NuGetPackageCached {
    # Downloads and expands a NuGet package into the local cache once, so the
    # signing pipeline has no machine prerequisites beyond PowerShell. The
    # probe pattern may contain wildcards because some packages nest content
    # under an inner version folder that differs from the package version.
    param(
        [Parameter(Mandatory = $true)][string]$PackageId,
        [Parameter(Mandatory = $true)][string]$Version,
        [Parameter(Mandatory = $true)][string]$ProbePattern
    )

    $cacheRoot = Join-Path $env:LOCALAPPDATA "OMP\nuget-tools\$PackageId\$Version"
    $existing = Get-ChildItem -Path (Join-Path $cacheRoot $ProbePattern) -File -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($existing) {
        return $existing.FullName
    }

    if ($env:AO_JOB_SCRATCH) {
        $cacheRoot = Join-Path (Get-SigningScratchRoot) "nuget-tools\$PackageId\$Version"
        $existing = Get-ChildItem -Path (Join-Path $cacheRoot $ProbePattern) -File -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($existing) {
            return $existing.FullName
        }
    }

    Write-Host "Downloading $PackageId $Version from nuget.org..."
    $packageUrl = "https://www.nuget.org/api/v2/package/$PackageId/$Version"
    $tempFile = Join-Path (Get-SigningScratchRoot) ($PackageId + '-' + [Guid]::NewGuid().ToString('N') + '.zip')
    try {
        Invoke-WebRequest -Uri $packageUrl -OutFile $tempFile -UseBasicParsing
        New-Item -ItemType Directory -Path $cacheRoot -Force | Out-Null
        Expand-Archive -LiteralPath $tempFile -DestinationPath $cacheRoot -Force
    }
    finally {
        Remove-Item -LiteralPath $tempFile -Force -ErrorAction SilentlyContinue
    }

    $downloaded = Get-ChildItem -Path (Join-Path $cacheRoot $ProbePattern) -File -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $downloaded) {
        throw "NuGet package $PackageId $Version did not contain a file matching: $ProbePattern"
    }

    return $downloaded.FullName
}

function Resolve-SigningConfigPath {
    param([string]$Explicit)

    if (-not [string]::IsNullOrWhiteSpace($Explicit)) {
        if (-not (Test-Path -LiteralPath $Explicit -PathType Leaf)) {
            throw "Trusted Signing config was not found: $Explicit"
        }
        return (Resolve-Path -LiteralPath $Explicit).Path
    }

    $fromEnvironment = $env:OMP_TRUSTED_SIGNING_CONFIG
    if (-not [string]::IsNullOrWhiteSpace($fromEnvironment) -and (Test-Path -LiteralPath $fromEnvironment -PathType Leaf)) {
        return (Resolve-Path -LiteralPath $fromEnvironment).Path
    }

    $default = Join-Path $PSScriptRoot 'trusted-signing.json'
    if (Test-Path -LiteralPath $default -PathType Leaf) {
        return (Resolve-Path -LiteralPath $default).Path
    }

    return $null
}

function Get-SignToolPath {
    $kitsRoot = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin'
    if (Test-Path -LiteralPath $kitsRoot) {
        $candidate = Get-ChildItem -LiteralPath $kitsRoot -Directory |
            Where-Object { $_.Name -match '^10\.' } |
            Sort-Object Name -Descending |
            ForEach-Object { Join-Path $_.FullName 'x64\signtool.exe' } |
            Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } |
            Select-Object -First 1
        if ($candidate) {
            return $candidate
        }
    }

    $onPath = Get-Command signtool.exe -CommandType Application -ErrorAction SilentlyContinue
    if ($onPath) {
        return $onPath.Source
    }

    # No Windows SDK installed: fall back to the SDK build-tools NuGet package,
    # which ships signtool and keeps the pipeline prerequisite-free.
    return Get-NuGetPackageCached `
        -PackageId 'Microsoft.Windows.SDK.BuildTools' `
        -Version $SdkBuildToolsVersion `
        -ProbePattern 'bin\*\x64\signtool.exe'
}

function Get-TrustedSigningDlibPath {
    return Get-NuGetPackageCached `
        -PackageId 'Microsoft.Trusted.Signing.Client' `
        -Version $TrustedSigningClientVersion `
        -ProbePattern 'bin\x64\Azure.CodeSigning.Dlib.dll'
}

function Test-FirstPartyBinary {
    param([string]$Name, [string[]]$Patterns)

    if ([IO.Path]::GetExtension($Name) -notin @('.dll', '.exe')) {
        return $false
    }
    foreach ($pattern in $Patterns) {
        if ($Name -like $pattern) {
            return $true
        }
    }
    return $false
}

function Test-FirstPartyNameStem {
    # A first-party PE renamed to another extension (OpenModulePlatform.X.dat)
    # is still first-party content. Matches the base name without extension
    # against each pattern with its trailing extension stripped, so
    # 'OpenModulePlatform.*.dll' also covers 'OpenModulePlatform.Foo.dat'.
    param([string]$Name, [string[]]$Patterns)

    $stem = [IO.Path]::GetFileNameWithoutExtension($Name)
    foreach ($pattern in $Patterns) {
        $patternStem = $pattern
        $lastDot = $pattern.LastIndexOf('.')
        if ($lastDot -gt 0) {
            $patternStem = $pattern.Substring(0, $lastDot)
        }
        if ($stem -like $patternStem) {
            return $true
        }
    }
    return $false
}

function Test-ArchiveEntryIsPortableExecutable {
    # Reads only the first two bytes through the entry stream: 'MZ'.
    param([System.IO.Compression.ZipArchiveEntry]$Entry)

    try {
        $stream = $Entry.Open()
        try {
            $prefix = New-Object byte[] 2
            if ($stream.Read($prefix, 0, 2) -ne 2) {
                return $false
            }
            return ($prefix[0] -eq 0x4D -and $prefix[1] -eq 0x5A)
        }
        finally {
            $stream.Dispose()
        }
    }
    catch {
        return $false
    }
}

function Get-EligibleFiles {
    param(
        [string[]]$Roots,
        [string[]]$Patterns,
        [string]$ExpectedSignerSubject = ''
    )

    $files = New-Object System.Collections.Generic.List[string]
    $seen = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)

    foreach ($root in $Roots) {
        if (Test-Path -LiteralPath $root -PathType Leaf) {
            $candidates = @(Get-Item -LiteralPath $root)
        }
        elseif (Test-Path -LiteralPath $root -PathType Container) {
            $candidates = @(Get-ChildItem -LiteralPath $root -Recurse -Force -File)
        }
        else {
            throw "Sign path was not found: $root"
        }

        foreach ($candidate in $candidates) {
            if (-not (Test-FirstPartyBinary -Name $candidate.Name -Patterns $Patterns)) {
                continue
            }

            $signature = Get-AuthenticodeSignature -LiteralPath $candidate.FullName
            if ($signature.Status -eq 'Valid') {
                if ([string]::IsNullOrWhiteSpace($ExpectedSignerSubject)) {
                    continue
                }

                $actualSubject = if ($null -ne $signature.SignerCertificate) { $signature.SignerCertificate.Subject.Trim() } else { '' }
                if ($actualSubject -ceq $ExpectedSignerSubject.Trim()) {
                    continue
                }

                throw "Refusing release signing: '$($candidate.FullName)' carries a Valid signature from another signer (expected '$($ExpectedSignerSubject.Trim())', actual '$actualSubject'). A foreign-signed first-party binary is a red flag: investigate before releasing."
            }

            if ($seen.Add($candidate.FullName)) {
                $files.Add($candidate.FullName) | Out-Null
            }
        }
    }

    # PowerShell unrolls a returned collection into the pipeline, so this never reaches the
    # caller as the List[string] it is declared to be -- it arrives as an object[], or as a
    # bare string when a single file matched. The caller then called .GetRange() on it,
    # which arrays do not have, so every run that actually found something to sign threw.
    # Only the "nothing to sign" path worked, which is why it went unnoticed (R7-G7).
    #
    # The unrolling is left alone and handled where it lands: the caller wraps this in @()
    # and slices. Returning `,$files` instead would suppress the unrolling, but combined
    # with the caller's @() it produces a single-element array containing the whole list --
    # verified by experiment, not assumed.
    return $files
}

function Get-OverlayIncludePatterns {
    # Module binaries built in other repositories are named in a local, gitignored
    # overlay rather than here, so this public script names no private module.
    param([string]$Explicit)

    $overlayPath = $Explicit
    if ([string]::IsNullOrWhiteSpace($overlayPath)) {
        $overlayPath = Join-Path (Split-Path -Parent (Split-Path -Parent $PSScriptRoot)) 'omp-components.external.json'
    }
    elseif (-not (Test-Path -LiteralPath $overlayPath -PathType Leaf)) {
        throw "External overlay was not found: $overlayPath"
    }

    if (-not (Test-Path -LiteralPath $overlayPath -PathType Leaf)) {
        return @()
    }

    # Named like the validator's message: a bare ConvertFrom-Json error says what
    # is wrong but not in which file, and this local file is rarely the first suspect.
    try {
        $overlay = Get-Content -LiteralPath $overlayPath -Raw | ConvertFrom-Json
    }
    catch {
        throw "Could not read the external-consumer overlay '$overlayPath': $($_.Exception.Message)"
    }

    # An overlay that exists but carries no usable patterns (section missing,
    # key misspelled, empty list) used to return nothing silently, so module
    # binaries named only there shipped unsigned without a word.
    $result = @()
    $codeSigning = $overlay.PSObject.Properties['codeSigning']
    if ($null -ne $codeSigning -and $null -ne $codeSigning.Value) {
        $patterns = $codeSigning.Value.PSObject.Properties['includePatterns']
        if ($null -ne $patterns -and $null -ne $patterns.Value) {
            $result = @($patterns.Value | Where-Object { -not [string]::IsNullOrWhiteSpace([string]$_) } | ForEach-Object { [string]$_ })
        }
    }

    if ($result.Count -eq 0) {
        $message = "External overlay '$overlayPath' has no codeSigning.includePatterns entries, so no module binaries from other repositories will be signed. Expected: { `"codeSigning`": { `"includePatterns`": [ `"ExampleModule.*.dll`", `"ExampleModule.*.exe`" ] } } (see docs/OMP_COMPONENT_MANIFEST.md)."
        if ($Strict) {
            throw $message
        }
        Write-Warning $message
    }

    return $result
}

function ConvertTo-SigningArchivePath {
    param([string]$EntryName)

    return ($EntryName.Replace('\', '/').Trim().Split(@('/'), [StringSplitOptions]::RemoveEmptyEntries) -join '/')
}

function Get-InvalidArchiveSignatures {
    param([string]$ArchivePath, [string[]]$Patterns, [string]$ExpectedSignerSubject = '')

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $root = Join-Path (Get-SigningScratchRoot) ('omp-signature-check-' + [Guid]::NewGuid().ToString('N'))
    $archive = [IO.Compression.ZipFile]::OpenRead($ArchivePath)
    $nested = $null
    try {
        $null = New-Item -ItemType Directory -Path $root
        $entries = $archive.Entries
        $manifestEntry = $entries | Where-Object { (ConvertTo-SigningArchivePath $_.FullName) -eq 'omp-artifact-package.json' } | Select-Object -First 1
        if ($manifestEntry) {
            $reader = [IO.StreamReader]::new($manifestEntry.Open())
            try {
                $manifest = $reader.ReadToEnd() | ConvertFrom-Json
            }
            finally {
                $reader.Dispose()
            }
            $payloadPath = ConvertTo-SigningArchivePath $manifest.payload.path
            if ($manifest.formatVersion -ne 1 -or -not $payloadPath) {
                throw 'The artifact archive has an invalid payload manifest.'
            }
            $typeProperty = $manifest.payload.PSObject.Properties['type']
            $payloadType = if ($typeProperty) { ([string]$typeProperty.Value).Trim() } else { '' }
            if ($payloadType -notin @('', 'zip', 'directory')) {
                throw 'The artifact archive payload type must be directory or zip.'
            }
            if ($payloadType -eq 'zip' -or (-not $payloadType -and $payloadPath.EndsWith('.zip', [StringComparison]::OrdinalIgnoreCase))) {
                $payloadEntry = $entries | Where-Object { (ConvertTo-SigningArchivePath $_.FullName) -eq $payloadPath } | Select-Object -First 1
                if (-not $payloadEntry) {
                    throw 'The artifact archive is missing its declared payload zip.'
                }
                $payloadZip = Join-Path $root 'payload.zip'
                [IO.Compression.ZipFileExtensions]::ExtractToFile($payloadEntry, $payloadZip)
                $nested = [IO.Compression.ZipFile]::OpenRead($payloadZip)
                $entries = $nested.Entries
            }
            else {
                $prefix = $payloadPath.TrimEnd('/') + '/'
                $entries = @($entries | Where-Object {
                    $entryPath = ConvertTo-SigningArchivePath $_.FullName
                    $entryPath.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)
                })
            }
        }

        $fileCount = 0
        foreach ($entry in $entries) {
            if (-not $entry.Name) {
                continue
            }
            $name = (ConvertTo-SigningArchivePath $entry.FullName).Split('/')[-1].TrimEnd(' ', '.')
            $fileCount++
            $isFirstParty = Test-FirstPartyBinary -Name $name -Patterns $Patterns
            if (-not $isFirstParty -and -not [string]::IsNullOrWhiteSpace($ExpectedSignerSubject) -and (Test-FirstPartyNameStem -Name $name -Patterns $Patterns) -and (Test-ArchiveEntryIsPortableExecutable -Entry $entry)) {
                # A first-party PE under another name or extension is still
                # first-party content. This renamed-binary check only runs when
                # the release pins an expected signer, which every release
                # verification does.
                $isFirstParty = $true
            }
            if ($isFirstParty) {
                # Never use an archive-controlled path to write files.
                $binary = Join-Path $root ($fileCount.ToString() + [IO.Path]::GetExtension($name))
                [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $binary)
                try {
                    $signature = Get-AuthenticodeSignature -LiteralPath $binary
                    if ($signature.Status -ne 'Valid') {
                        "$($entry.FullName) ($($signature.Status))"
                    }
                    elseif (-not [string]::IsNullOrWhiteSpace($ExpectedSignerSubject)) {
                        $actualSubject = if ($null -ne $signature.SignerCertificate) { $signature.SignerCertificate.Subject.Trim() } else { '' }
                        if ($actualSubject -cne $ExpectedSignerSubject.Trim()) {
                            "$($entry.FullName) (Valid signature from unexpected signer '$actualSubject'; expected '$($ExpectedSignerSubject.Trim())')"
                        }
                    }
                }
                finally {
                    Remove-Item -LiteralPath $binary -Force
                }
            }
        }
        if ($fileCount -eq 0) {
            throw 'The artifact archive payload is empty.'
        }
    }
    finally {
        if ($nested) {
            $nested.Dispose()
        }
        $archive.Dispose()
        Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue
    }
}

function Get-ValidatedSigningConfigPath {
    $resolved = Resolve-SigningConfigPath -Explicit $ConfigPath
    if ($null -eq $resolved) {
        if ($SkipIfUnconfigured -and $Mode -eq 'Sign') { return $null }

        throw 'No Trusted Signing configuration was found. Pass -ConfigPath, set OMP_TRUSTED_SIGNING_CONFIG, or create scripts/deployment/trusted-signing.json (see trusted-signing.sample.json).'
    }

    try {
        $configJson = Get-Content -LiteralPath $resolved -Raw | ConvertFrom-Json
    }
    catch {
        throw 'Trusted Signing configuration could not be read as JSON.'
    }
    foreach ($required in @('Endpoint', 'CodeSigningAccountName', 'CertificateProfileName')) {
        $value = if ($null -ne $configJson) { $configJson.PSObject.Properties[$required] }
        if ($null -eq $value -or $value.Value -isnot [string] -or [string]::IsNullOrWhiteSpace($value.Value)) {
            throw "Trusted Signing configuration must provide a non-empty '$required' string."
        }
    }
    $endpoint = $null
    if (-not [Uri]::TryCreate($configJson.Endpoint, [UriKind]::Absolute, [ref]$endpoint) -or $endpoint.Scheme -ne 'https') {
        throw 'Trusted Signing configuration must provide an absolute HTTPS endpoint.'
    }

    $signerProperty = $configJson.PSObject.Properties['ExpectedSignerSubject']
    if ($null -ne $signerProperty -and $null -ne $signerProperty.Value -and $signerProperty.Value -isnot [string]) {
        throw "Trusted Signing configuration 'ExpectedSignerSubject' must be a string when present."
    }

    return $resolved
}

function Resolve-ExpectedSignerSubject {
    # The release pins its expected signer once per run. A configured
    # ExpectedSignerSubject string wins; otherwise one synthetic first-party
    # probe binary is built and signed in a scratch folder (one signature) and
    # its signer certificate Subject is used. Besides learning the signer,
    # the probe fails fast on a missing Azure login before anything is built.
    $resolved = Get-ValidatedSigningConfigPath
    $configJson = Get-Content -LiteralPath $resolved -Raw | ConvertFrom-Json
    $property = $configJson.PSObject.Properties['ExpectedSignerSubject']
    if ($null -ne $property -and $property.Value -is [string] -and -not [string]::IsNullOrWhiteSpace($property.Value)) {
        return $property.Value.Trim()
    }

    if (-not (Get-Command dotnet -CommandType Application -ErrorAction SilentlyContinue)) {
        throw 'The dotnet SDK is required to learn the expected signer: no ExpectedSignerSubject is configured and the probe binary cannot be built without dotnet.'
    }

    $probeRoot = Join-Path (Get-SigningScratchRoot) ('omp-signer-probe-' + [Guid]::NewGuid().ToString('N'))
    $null = New-Item -ItemType Directory -Path $probeRoot -Force
    try {
        $probeProjectXml = ([string[]]@(
            '<Project Sdk="Microsoft.NET.Sdk">',
            '  <PropertyGroup>',
            '    <OutputType>Exe</OutputType>',
            '    <TargetFramework>net10.0</TargetFramework>',
            '    <AssemblyName>OpenModulePlatform.ReleaseProbe</AssemblyName>',
            '    <Deterministic>true</Deterministic>',
            '  </PropertyGroup>',
            '</Project>') -join [Environment]::NewLine) + [Environment]::NewLine
        Set-Content -LiteralPath (Join-Path $probeRoot 'OpenModulePlatform.ReleaseProbe.csproj') -Encoding ascii -Value $probeProjectXml
        Set-Content -LiteralPath (Join-Path $probeRoot 'Program.cs') -Encoding ascii -Value 'System.Console.WriteLine("OMP release signer probe");'
        $publishRoot = Join-Path $probeRoot 'publish'
        $buildOutput = & dotnet publish (Join-Path $probeRoot 'OpenModulePlatform.ReleaseProbe.csproj') -c Release -o $publishRoot --disable-build-servers -p:NuGetAudit=false 2>&1
        if ($LASTEXITCODE -ne 0) {
            throw "Could not build the signer probe binary: $($buildOutput -join [Environment]::NewLine)"
        }
        $probeBinary = Join-Path $publishRoot 'OpenModulePlatform.ReleaseProbe.dll'
        if (-not (Test-Path -LiteralPath $probeBinary -PathType Leaf)) {
            throw 'The signer probe build produced no OpenModulePlatform.ReleaseProbe.dll.'
        }
        $signTool = Get-SignToolPath
        $dlib = Get-TrustedSigningDlibPath
        $probeArguments = @('sign', '/fd', 'SHA256', '/tr', $TimestampUrl, '/td', 'SHA256', '/dlib', $dlib, '/dmdf', $resolved, $probeBinary)
        $signLog = Join-Path $probeRoot 'signtool.log'
        # Direct read, like Sign mode: presetting $LASTEXITCODE in a wrapper
        # block would report failure even when signing succeeds.
        & $signTool @probeArguments *> $signLog
        $signExitCode = $LASTEXITCODE
        if ($signExitCode -ne 0) {
            # Native diagnostics can contain the endpoint and signing profile,
            # so they stay out of the error text and in a scratch log instead.
            $keptLog = Join-Path (Get-SigningScratchRoot) ('omp-signer-probe-failure-' + [Guid]::NewGuid().ToString('N') + '.log')
            Copy-Item -LiteralPath $signLog -Destination $keptLog -Force -ErrorAction SilentlyContinue
            throw "Could not sign the signer probe binary (exit $signExitCode). Check Azure authentication, the certificate profile signer role, and that the endpoint matches the account region. The full signtool output was kept at: $keptLog"
        }
        $probeSignature = Get-AuthenticodeSignature -LiteralPath $probeBinary
        if ($probeSignature.Status -ne 'Valid' -or $null -eq $probeSignature.SignerCertificate -or [string]::IsNullOrWhiteSpace($probeSignature.SignerCertificate.Subject)) {
            throw 'The signer probe signature could not be read back.'
        }
        return $probeSignature.SignerCertificate.Subject.Trim()
    }
    finally {
        Remove-Item -LiteralPath $probeRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}

if ($Mode -in @('Sign', 'ValidateConfiguration')) {
    try {
        $resolvedConfig = Get-ValidatedSigningConfigPath
    }
    catch {
        Write-Error -Message $_.Exception.Message -ErrorAction Continue
        exit 1
    }
    if ($null -eq $resolvedConfig) {
        Write-Host 'Trusted Signing is not configured; skipping code signing for this run.'
        exit 0
    }

    if ($Mode -eq 'ValidateConfiguration') {
        exit 0
    }
}

if ($Mode -eq 'ProbeSignerSubject') {
    Write-Output ('EXPECTED_SIGNER_SUBJECT=' + (Resolve-ExpectedSignerSubject))
    exit 0
}

if ($Path.Count -eq 0) {
    throw "Provide at least one path for signing mode '$Mode'."
}

$overlayPatterns = if ($IgnoreExternalOverlay) { @() } else { @(Get-OverlayIncludePatterns -Explicit $ExternalOverlayPath) }
$effectivePatterns = @($IncludePattern) + @($AdditionalIncludePattern | Where-Object { -not [string]::IsNullOrWhiteSpace($_) }) + $overlayPatterns
if ($Mode -eq 'VerifyArchive') {
    foreach ($archivePath in $Path) {
        $invalid = @(Get-InvalidArchiveSignatures -ArchivePath $archivePath -Patterns $effectivePatterns -ExpectedSignerSubject $ExpectedSignerSubject)
        if ($invalid.Count -gt 0) {
            Write-Host "Release signature verification failed for '$archivePath': $($invalid -join ', ')."
            exit 2
        }
    }
    exit 0
}

$targets = @(Get-EligibleFiles -Roots $Path -Patterns $effectivePatterns -ExpectedSignerSubject $ExpectedSignerSubject)
if ($targets.Count -eq 0) {
    Write-Host 'No unsigned first-party binaries were found under the given paths; nothing to sign.'
    exit 0
}

$signTool = Get-SignToolPath
$dlib = Get-TrustedSigningDlibPath

Write-Host "Signing $($targets.Count) file(s) with Trusted Signing..."

$batchSize = 25
for ($offset = 0; $offset -lt $targets.Count; $offset += $batchSize) {
    $count = [Math]::Min($batchSize, $targets.Count - $offset)
    $batch = @($targets[$offset..($offset + $count - 1)])
    $arguments = @('sign', '/fd', 'SHA256', '/tr', $TimestampUrl, '/td', 'SHA256', '/dlib', $dlib, '/dmdf', $resolvedConfig) + @($batch)
    # Native diagnostics can contain the endpoint and signing profile.
    # $LASTEXITCODE is read directly after the call: presetting it inside a
    # wrapper block freezes the read (the preset value is returned even when
    # the tool succeeds), which would fail every signing run.
    & $signTool @arguments *> $null
    $signExitCode = $LASTEXITCODE
    if ($signExitCode -ne 0) {
        Write-Error -Message "signtool failed with exit code $signExitCode. Check Azure authentication, the certificate profile signer role, and that the endpoint matches the account region." -ErrorAction Continue
        exit 1
    }
}

Write-Host "Signed $($targets.Count) file(s)."
exit 0

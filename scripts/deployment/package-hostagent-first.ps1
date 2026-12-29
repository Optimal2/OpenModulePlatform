# File: scripts/deployment/package-hostagent-first.ps1
[CmdletBinding()]
param(
    [string]$ConfigPath = '',
    [string]$RepositoryRoot = '',
    [string]$OpenDocViewerRoot = '',
    # Semicolon-separated repositories to package in addition to the roots in
    # DeveloperSource.SourceRoot of the package configuration.
    [string]$AdditionalSourceRoots = '',
    [string]$OutputRoot = '',
    [string]$Version = '',
    [string]$Configuration = '',
    [string]$CodeSigningConfigPath = '',
    [switch]$ReleaseSigning,
    [switch]$SkipRestore,
    [switch]$SkipOpenDocViewerBuild,
    [switch]$SkipOpenDocViewerNpmInstall,
    [switch]$SkipZip,
    [switch]$KeepStaging
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
Add-Type -AssemblyName System.IO.Compression.FileSystem

# Shared runtime-configuration rule (appsettings*.json, odv.site.config.js),
# the canonical build-time mirror used by every packaging script (R3-G7).
. (Join-Path $PSScriptRoot '..\omp\runtime-configuration-files.ps1')
. (Join-Path $PSScriptRoot '..\omp\deterministic-artifact.ps1')
# Guard in front of every "delete a root and create it again" below.
. (Join-Path $PSScriptRoot '..\omp\Assert-SafeToClean.ps1')
. (Join-Path $PSScriptRoot 'component-release-signing.ps1')
. (Join-Path $PSScriptRoot '..\bootstrap-secret-fields.ps1')

# This fresh-install route has no target database and cannot check registered
# artifact versions. Use it on nodes that have never imported these versions.
# On a node that already imported an unsigned version, bump that component
# before signing: HostAgent refuses changed content under an unchanged version.
Invoke-OmpComponentSigning -ReleaseSigning:$ReleaseSigning -Mode ValidateConfiguration -ConfigPath $CodeSigningConfigPath

# The release pins its expected signer once per run and passes it to every
# later sign/verify call. Without the switch nothing is resolved and no probe
# signature is spent.
$script:ReleaseExpectedSignerSubject = ''
if ($ReleaseSigning) {
    $probeLines = @( & (Join-Path $PSScriptRoot 'sign-artifacts.ps1') -Mode ProbeSignerSubject -ConfigPath $CodeSigningConfigPath )
    $script:ReleaseExpectedSignerSubject = Resolve-ProbeSignerSubject -ProbeOutput $probeLines
    Write-Host "Release signer: $script:ReleaseExpectedSignerSubject"
}

if ([string]::IsNullOrWhiteSpace($ConfigPath)) {
    $ConfigPath = Join-Path $PSScriptRoot 'hostagent-first.local.psd1'
}

function Write-Step {
    param([string]$Message)
    Write-Host "`n== $Message ==" -ForegroundColor Cyan
}

$script:SignedPublishRoots = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)

function Invoke-ReleaseCodeSigning {
    # Signs the installer runner before it is zipped into a package.
    # Without -ReleaseSigning only the runner executable itself is signed, so
    # the multi-file Bootstrapper publish closure (OpenModulePlatform.
    # Bootstrapper.exe/.dll, .Artifacts, .Installation, .HostAgent.Runtime,
    # .Worker.Abstractions) is never signed as a side effect when signing was
    # not requested. With -ReleaseSigning the whole folder is signed and the
    # result is verified like a component archive.
    param(
        [Parameter(Mandatory = $true)][string]$PublishFolder,
        [string]$ZipPath = ''
    )

    $resolved = [IO.Path]::GetFullPath($PublishFolder)
    if (-not $script:SignedPublishRoots.Add($resolved)) {
        return
    }

    if ($ReleaseSigning) {
        Invoke-OmpComponentSigning -ReleaseSigning -Mode Sign -Path $resolved -ConfigPath $CodeSigningConfigPath -ExpectedSignerSubject $script:ReleaseExpectedSignerSubject
    }
    else {
        $signScript = Join-Path $PSScriptRoot 'sign-artifacts.ps1'
        & $signScript -Path $resolved -IncludePattern @('OpenModulePlatform.Bootstrapper.exe') -ConfigPath $CodeSigningConfigPath -SkipIfUnconfigured -IgnoreExternalOverlay
        if ($LASTEXITCODE -ne 0) {
            throw "Code signing failed for '$resolved' with exit code $LASTEXITCODE."
        }
    }

    if (-not [string]::IsNullOrWhiteSpace($ZipPath)) {
        Compress-FolderToZip -Source $resolved -Destination $ZipPath
        if ($ReleaseSigning) {
            Invoke-OmpComponentSigning -ReleaseSigning -Mode VerifyArchive -Path $ZipPath -ExpectedSignerSubject $script:ReleaseExpectedSignerSubject
        }
    }

    if ($ReleaseSigning -and [string]::IsNullOrWhiteSpace($ZipPath)) {
        # Loose runner files are not an archive, so VerifyArchive cannot check
        # them: verify the runner executable itself instead.
        $runnerExe = Join-Path $resolved 'OpenModulePlatform.Bootstrapper.exe'
        $runnerSignature = Get-AuthenticodeSignature -LiteralPath $runnerExe
        if ($runnerSignature.Status -ne 'Valid') {
            throw "Release runner verification failed for '$runnerExe': $($runnerSignature.Status)."
        }
        if (-not [string]::IsNullOrWhiteSpace($script:ReleaseExpectedSignerSubject)) {
            $runnerSubject = if ($null -ne $runnerSignature.SignerCertificate) { $runnerSignature.SignerCertificate.Subject.Trim() } else { '' }
            if ($runnerSubject -cne $script:ReleaseExpectedSignerSubject.Trim()) {
                throw "Release runner verification failed for '$runnerExe': unexpected signer '$runnerSubject'; expected '$($script:ReleaseExpectedSignerSubject.Trim())'."
            }
        }
    }
}

function Import-DeploymentConfig {
    param([string]$Path)

    if ([string]::IsNullOrWhiteSpace($Path) -or -not (Test-Path -LiteralPath $Path -PathType Leaf)) {
        return @{}
    }

    $config = if (Get-Command Import-PowerShellDataFile -ErrorAction SilentlyContinue) {
        Import-PowerShellDataFile -LiteralPath $Path
    }
    else {
        # Windows PowerShell hosts used by older installer packages may lack
        # Import-PowerShellDataFile. The package config is a repository-owned
        # .psd1 data file, so evaluating it as a scriptblock is an acceptable
        # compatibility fallback for this packaging-only path.
        & ([scriptblock]::Create((Get-Content -LiteralPath $Path -Raw)))
    }
    if ($null -eq $config) {
        return @{}
    }

    return $config
}

function Get-ConfigValue {
    param(
        [hashtable]$Config,
        [string]$Name,
        $DefaultValue = $null
    )

    if ($Config.ContainsKey($Name) -and $null -ne $Config[$Name]) {
        return $Config[$Name]
    }

    return $DefaultValue
}

function Get-NestedConfigValue {
    param(
        [hashtable]$Config,
        [string]$Section,
        [string]$Name,
        $DefaultValue = $null
    )

    if ($Config.ContainsKey($Section) -and $Config[$Section] -is [hashtable]) {
        $sectionTable = [hashtable]$Config[$Section]
        if ($sectionTable.ContainsKey($Name) -and $null -ne $sectionTable[$Name]) {
            return $sectionTable[$Name]
        }
    }

    return $DefaultValue
}

function Resolve-DeploymentPath {
    param(
        [string]$Path,
        [string]$BasePath
    )

    if ([string]::IsNullOrWhiteSpace($Path)) {
        return ''
    }

    if ([System.IO.Path]::IsPathRooted($Path)) {
        return [System.IO.Path]::GetFullPath($Path)
    }

    return [System.IO.Path]::GetFullPath((Join-Path $BasePath $Path))
}

function Join-DeploymentPath {
    param(
        [Parameter(Mandatory = $true)][string]$Root,
        [Parameter(Mandatory = $true)][string]$Child
    )

    return [System.IO.Path]::GetFullPath([System.IO.Path]::Combine($Root, $Child))
}

function Resolve-ContentWebAppRuntimePath {
    param(
        [Parameter(Mandatory = $true)][string]$ConfiguredPath,
        [Parameter(Mandatory = $true)][string]$DefaultRelativePath,
        [Parameter(Mandatory = $true)][string]$WebAppsRoot,
        [Parameter(Mandatory = $true)][string]$ContentWebAppPath
    )

    $path = $ConfiguredPath
    if ([string]::IsNullOrWhiteSpace($path)) {
        $path = $DefaultRelativePath
    }

    if ([System.IO.Path]::IsPathRooted($path)) {
        return [System.IO.Path]::GetFullPath($path)
    }

    $contentRoot = Join-DeploymentPath -Root $WebAppsRoot -Child $ContentWebAppPath
    return [System.IO.Path]::GetFullPath([System.IO.Path]::Combine($contentRoot, $path))
}

function Get-ContentWebAppFileMirrors {
    param(
        [string]$SharedServerReportsPath,
        [string]$SharedHtmlFilesPath,
        [Parameter(Mandatory = $true)][string]$ServerReportsPath,
        [Parameter(Mandatory = $true)][string]$HtmlFilesPath,
        [Parameter(Mandatory = $true)][string]$WebAppsRoot,
        [Parameter(Mandatory = $true)][string]$ContentWebAppPath
    )

    $mirrors = @()

    if (-not [string]::IsNullOrWhiteSpace($SharedServerReportsPath)) {
        $mirrors += [ordered]@{
            SourcePath = [System.IO.Path]::GetFullPath($SharedServerReportsPath)
            TargetPath = Resolve-ContentWebAppRuntimePath `
                -ConfiguredPath $ServerReportsPath `
                -DefaultRelativePath 'App_Data/ContentReports' `
                -WebAppsRoot $WebAppsRoot `
                -ContentWebAppPath $ContentWebAppPath
            DeleteStaleTargetEntries = $true
            ExcludedEntries = @()
        }
    }

    if (-not [string]::IsNullOrWhiteSpace($SharedHtmlFilesPath)) {
        $mirrors += [ordered]@{
            SourcePath = [System.IO.Path]::GetFullPath($SharedHtmlFilesPath)
            TargetPath = Resolve-ContentWebAppRuntimePath `
                -ConfiguredPath $HtmlFilesPath `
                -DefaultRelativePath 'App_Data/ContentPages' `
                -WebAppsRoot $WebAppsRoot `
                -ContentWebAppPath $ContentWebAppPath
            DeleteStaleTargetEntries = $true
            ExcludedEntries = @()
        }
    }

    return $mirrors
}

function ConvertTo-RedistributableBootstrapJson {
    param([Parameter(Mandatory = $true)][object]$Config)

    # Work on the parsed JSON: the shared field list walks object properties, and
    # the configured hashtables stay unchanged.
    $document = $Config | ConvertTo-Json -Depth 18 | ConvertFrom-Json
    foreach ($field in @(Get-BootstrapPortableSecretFields -Config $document)) {
        $field.Property.Value = ''
    }
    $document.sql.password = ''
    $document.security.portableEncryptionKey = ''

    return ($document | ConvertTo-Json -Depth 18)
}

function Invoke-NativeChecked {
    param(
        [Parameter(Mandatory = $true)][string]$FilePath,
        [Parameter(ValueFromRemainingArguments = $true)][string[]]$Arguments
    )

    Write-Host "> $FilePath $($Arguments -join ' ')"
    & $FilePath @Arguments
    $exitCode = $LASTEXITCODE
    if ($exitCode -ne 0) {
        throw "Command failed with exit code ${exitCode}: $FilePath $($Arguments -join ' ')"
    }
}

function Copy-RequiredFile {
    param(
        [Parameter(Mandatory = $true)][string]$Source,
        [Parameter(Mandatory = $true)][string]$Destination
    )

    if (-not (Test-Path -LiteralPath $Source -PathType Leaf)) {
        throw "Required file not found: $Source"
    }

    $parent = Split-Path -Parent $Destination
    New-Item -ItemType Directory -Path $parent -Force | Out-Null
    Copy-Item -LiteralPath $Source -Destination $Destination -Force
}

function Test-ModuleDefinitionSources {
    param([Parameter(Mandatory = $true)][string[]]$RepositoryRoots)

    $definitionPaths = [System.Collections.Generic.List[string]]::new()
    foreach ($sourceRoot in $RepositoryRoots) {
        $manifestPath = Join-Path $sourceRoot 'omp-components.json'
        if (-not (Test-Path -LiteralPath $manifestPath -PathType Leaf)) { continue }

        $global:LASTEXITCODE = 0
        & (Join-Path $PSScriptRoot '..\omp\validate-module-definitions.ps1') -RepositoryRoot $sourceRoot
        if ($LASTEXITCODE -ne 0) { throw "Module definition validation failed for '$sourceRoot' ($LASTEXITCODE)." }

        # Each owner may implement its own version contract; retain that check.
        $versionValidator = Join-Path $sourceRoot 'scripts\omp\validate-component-versions.ps1'
        if (-not (Test-Path -LiteralPath $versionValidator -PathType Leaf)) { throw 'The owning repository version validator is required for packaging.' }
        $global:LASTEXITCODE = 0
        & $versionValidator
        if ($LASTEXITCODE -ne 0) { throw "Component version validation failed for '$sourceRoot' before packaging ($LASTEXITCODE)." }

        $manifest = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
        $sourceDefinitionCount = $definitionPaths.Count
        foreach ($definition in @($manifest.moduleDefinitions)) {
            if ($null -eq $definition) { continue }
            if ([string]::IsNullOrWhiteSpace([string]$definition.path)) {
                throw "Module definition entry in '$manifestPath' is missing path."
            }
            $definitionPaths.Add((Resolve-DeploymentPath -Path ([string]$definition.path) -BasePath $sourceRoot))
        }
        if ($definitionPaths.Count -eq $sourceDefinitionCount) {
            throw "No module SQL inputs selected for '$sourceRoot'."
        }
    }

    # Build and run the production SQL guard once for all sources, before copying.
    if ($definitionPaths.Count -gt 0) {
        $global:LASTEXITCODE = 0
        & (Join-Path $PSScriptRoot '..\omp\Test-ModuleSqlGuards.ps1') -Path $definitionPaths.ToArray()
        if ($LASTEXITCODE -ne 0) { throw "Module SQL guard validation failed before packaging ($LASTEXITCODE)." }
    }
}

function Copy-ModuleDefinitionFile {
    param(
        [Parameter(Mandatory = $true)][string]$Source,
        [Parameter(Mandatory = $true)][string]$Destination
    )

    # All source repositories share one destination library, so a name that two
    # of them use must not silently replace the file copied first.
    if ((Test-Path -LiteralPath $Source -PathType Leaf) -and (Test-Path -LiteralPath $Destination -PathType Leaf)) {
        $sourceText = [System.IO.File]::ReadAllText($Source)
        $packagedText = [System.IO.File]::ReadAllText($Destination)
        if (-not [string]::Equals($sourceText, $packagedText, [StringComparison]::Ordinal)) {
            throw "Two source repositories supply different content for '$Destination'. The second file is '$Source'. Keep one of the source roots, or rename the file."
        }
    }

    Copy-RequiredFile -Source $Source -Destination $Destination
}

function Copy-ModuleDefinitionsFromManifest {
    param(
        [Parameter(Mandatory = $true)][string]$ManifestPath,
        [Parameter(Mandatory = $true)][string]$RepositoryRoot,
        [Parameter(Mandatory = $true)][string]$Destination
    )

    if (-not (Test-Path -LiteralPath $ManifestPath -PathType Leaf)) {
        return
    }

    $manifest = Get-Content -LiteralPath $ManifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
    foreach ($definition in @($manifest.moduleDefinitions)) {
        if ($null -eq $definition) {
            continue
        }

        $relativePath = [string]$definition.path
        if ([string]::IsNullOrWhiteSpace($relativePath)) {
            throw "Module definition entry in '$ManifestPath' is missing path."
        }

        $sourcePath = Resolve-DeploymentPath -Path $relativePath -BasePath $RepositoryRoot
        $destinationName = [System.IO.Path]::GetFileName($sourcePath)
        Copy-ModuleDefinitionFile -Source $sourcePath -Destination (Join-Path $Destination $destinationName)

        $definitionJson = Get-Content -LiteralPath $sourcePath -Raw -Encoding UTF8 | ConvertFrom-Json
        foreach ($script in @($definitionJson.sqlScripts)) {
            if ($null -eq $script) {
                continue
            }

            $scriptPath = [string]$script.path
            if ([string]::IsNullOrWhiteSpace($scriptPath)) {
                continue
            }

            $normalizedScriptPath = $scriptPath.Replace('\', '/').Trim('/')
            if ([System.IO.Path]::IsPathRooted($normalizedScriptPath) `
                    -or $normalizedScriptPath.Contains('../') `
                    -or $normalizedScriptPath.IndexOf('..\', [StringComparison]::Ordinal) -ge 0) {
                throw "Module definition SQL path must be relative and stay inside the package: $scriptPath"
            }

            $resolvedSqlPath = Resolve-DeploymentPath -Path $normalizedScriptPath -BasePath $RepositoryRoot
            if (Test-Path -LiteralPath $resolvedSqlPath -PathType Leaf) {
                Copy-ModuleDefinitionFile -Source $resolvedSqlPath -Destination (Join-Path $Destination $normalizedScriptPath)
                continue
            }

            $hasEmbeddedSql = -not [string]::IsNullOrWhiteSpace([string]$script.inlineSql) `
                -or -not [string]::IsNullOrWhiteSpace([string]$script.content)
            if (-not $hasEmbeddedSql) {
                throw "Module definition '$relativePath' references SQL '$scriptPath', but the file was not found and no SQL content is embedded."
            }
        }
    }
}

function Add-UniqueResolvedPath {
    param(
        [System.Collections.Generic.List[string]]$Paths,
        [string]$Path,
        [string]$BasePath
    )

    if ([string]::IsNullOrWhiteSpace($Path)) {
        return
    }

    $resolved = Resolve-DeploymentPath -Path $Path -BasePath $BasePath
    if (-not (Test-Path -LiteralPath (Join-Path $resolved 'omp-components.json') -PathType Leaf)) {
        return
    }

    if (-not ($Paths | Where-Object { [string]::Equals($_, $resolved, [StringComparison]::OrdinalIgnoreCase) } | Select-Object -First 1)) {
        $Paths.Add($resolved) | Out-Null
    }
}

function Get-DeveloperSourceRoots {
    param(
        [string]$ConfiguredRootsText,
        [string]$ConfigDirectory,
        [string]$RepositoryRoot,
        [string]$OpenDocViewerRoot
    )

    $roots = [System.Collections.Generic.List[string]]::new()
    Add-UniqueResolvedPath -Paths $roots -Path $RepositoryRoot -BasePath $ConfigDirectory
    Add-UniqueResolvedPath -Paths $roots -Path $OpenDocViewerRoot -BasePath $ConfigDirectory

    foreach ($entry in $ConfiguredRootsText.Split(';', [System.StringSplitOptions]::RemoveEmptyEntries)) {
        Add-UniqueResolvedPath -Paths $roots -Path $entry.Trim() -BasePath $ConfigDirectory
    }

    # Two checkouts of one repository would overwrite each other's module
    # definitions and SQL. The first root wins, so RepositoryRoot and
    # OpenDocViewerRoot take precedence over the configured list.
    $rootsByRepositoryKey = @{}
    $selectedRoots = [System.Collections.Generic.List[string]]::new()
    foreach ($root in $roots) {
        $manifest = Get-Content -LiteralPath (Join-Path $root 'omp-components.json') -Raw -Encoding UTF8 | ConvertFrom-Json
        $repositoryKey = Get-ManifestPropertyValue -Object $manifest -Name 'repositoryKey'
        if (-not [string]::IsNullOrWhiteSpace($repositoryKey)) {
            if ($rootsByRepositoryKey.ContainsKey($repositoryKey)) {
                Write-Warning "Skipping source root '$root': repository '$repositoryKey' is already packaged from '$($rootsByRepositoryKey[$repositoryKey])'."
                continue
            }
            $rootsByRepositoryKey[$repositoryKey] = $root
        }
        $selectedRoots.Add($root)
    }

    # Do not silently include neighboring checkouts. Name the ones that were not
    # selected so an older package configuration cannot omit them unnoticed.
    $workspaceRoot = Split-Path -Parent $RepositoryRoot
    $unselectedSiblings = [System.Collections.Generic.List[string]]::new()
    if (-not [string]::IsNullOrWhiteSpace($workspaceRoot) -and (Test-Path -LiteralPath $workspaceRoot -PathType Container)) {
        foreach ($candidate in Get-ChildItem -LiteralPath $workspaceRoot -Directory) {
            if (-not (Test-Path -LiteralPath (Join-Path $candidate.FullName 'omp-components.json') -PathType Leaf)) {
                continue
            }

            $candidatePath = [System.IO.Path]::GetFullPath($candidate.FullName).TrimEnd('\', '/')
            $isSelected = $false
            foreach ($selectedRoot in $selectedRoots) {
                $selectedPath = [System.IO.Path]::GetFullPath($selectedRoot).TrimEnd('\', '/')
                if ([string]::Equals($candidatePath, $selectedPath, [StringComparison]::OrdinalIgnoreCase)) {
                    $isSelected = $true
                    break
                }
            }
            if ($isSelected) {
                continue
            }

            # Another checkout of a selected repository is not a missing repository.
            $candidateKey = ''
            try {
                $candidateManifest = Get-Content -LiteralPath (Join-Path $candidate.FullName 'omp-components.json') -Raw -Encoding UTF8 -ErrorAction Stop |
                    ConvertFrom-Json -ErrorAction Stop
                $candidateKey = [string](Get-ManifestPropertyValue -Object $candidateManifest -Name 'repositoryKey')
            }
            catch {
                Write-Verbose "The manifest in '$($candidate.FullName)' could not be read: $($_.Exception.Message)"
            }
            if ([string]::IsNullOrWhiteSpace($candidateKey) -or -not $rootsByRepositoryKey.ContainsKey($candidateKey)) {
                $unselectedSiblings.Add($candidate.FullName)
            }
        }
    }
    if ($unselectedSiblings.Count -gt 0) {
        Write-Warning ("Sibling source repositories were not selected and were not packaged: {0}. Add intended repositories to DeveloperSource.SourceRoot or pass them with -AdditionalSourceRoots." -f ($unselectedSiblings -join '; '))
    }

    return @($selectedRoots)
}

function Get-ArtifactArchiveRoots {
    param(
        [object[]]$ConfiguredRoots,
        [string]$ConfigDirectory,
        [string]$RuntimeRoot,
        [string[]]$SourceRoots
    )

    $roots = [System.Collections.Generic.List[string]]::new()
    foreach ($entry in @($ConfiguredRoots)) {
        if ($null -eq $entry) {
            continue
        }

        $resolved = Resolve-DeploymentPath -Path ([string]$entry) -BasePath $ConfigDirectory
        if (Test-Path -LiteralPath $resolved -PathType Container) {
            if (-not ($roots | Where-Object { [string]::Equals($_, $resolved, [StringComparison]::OrdinalIgnoreCase) } | Select-Object -First 1)) {
                $roots.Add($resolved) | Out-Null
            }
        }
    }

    $defaultArchiveRoot = Join-DeploymentPath -Root $RuntimeRoot -Child 'ArtifactArchive'
    if (Test-Path -LiteralPath $defaultArchiveRoot -PathType Container) {
        if (-not ($roots | Where-Object { [string]::Equals($_, $defaultArchiveRoot, [StringComparison]::OrdinalIgnoreCase) } | Select-Object -First 1)) {
            $roots.Add($defaultArchiveRoot) | Out-Null
        }
    }

    foreach ($sourceRoot in @($SourceRoots)) {
        $sourceArtifactRoot = Join-Path $sourceRoot 'artifacts'
        if (Test-Path -LiteralPath $sourceArtifactRoot -PathType Container) {
            if (-not ($roots | Where-Object { [string]::Equals($_, $sourceArtifactRoot, [StringComparison]::OrdinalIgnoreCase) } | Select-Object -First 1)) {
                $roots.Add($sourceArtifactRoot) | Out-Null
            }
        }
    }

    return @($roots)
}

function Copy-AvailableArtifactPackage {
    param(
        [Parameter(Mandatory = $true)][string]$Source,
        [Parameter(Mandatory = $true)][string]$DestinationRoot,
        [Parameter(Mandatory = $true)][hashtable]$CopiedFiles
    )

    if (-not (Test-Path -LiteralPath $Source -PathType Leaf)) {
        return
    }

    $fileName = [System.IO.Path]::GetFileName($Source)
    if ($CopiedFiles.ContainsKey($fileName)) {
        return
    }

    $destination = Join-Path $DestinationRoot $fileName
    $sourceFullPath = [System.IO.Path]::GetFullPath($Source)
    $destinationFullPath = [System.IO.Path]::GetFullPath($destination)
    if (-not [string]::Equals($sourceFullPath, $destinationFullPath, [StringComparison]::OrdinalIgnoreCase)) {
        Invoke-OmpComponentSigning -ReleaseSigning:$ReleaseSigning -Mode VerifyArchive -Path $Source -ExpectedSignerSubject $script:ReleaseExpectedSignerSubject
        Copy-RequiredFile -Source $Source -Destination $destination
    }

    $CopiedFiles[$fileName] = $true
}

function Copy-AvailableArtifactPackagesFromManifest {
    param(
        [Parameter(Mandatory = $true)][string]$ManifestPath,
        [Parameter(Mandatory = $true)][string[]]$ArchiveRoots,
        [Parameter(Mandatory = $true)][string]$DestinationRoot,
        [Parameter(Mandatory = $true)][hashtable]$CopiedFiles
    )

    if (-not (Test-Path -LiteralPath $ManifestPath -PathType Leaf)) {
        return
    }

    $manifest = Get-Content -LiteralPath $ManifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
    foreach ($component in @($manifest.components)) {
        if ($null -eq $component -or -not (Test-ComponentHasArtifactIdentity -Component $component)) {
            continue
        }

        $packageName = Get-ArtifactPackageFileName `
            -ModuleKey ([string]$component.moduleKey) `
            -AppKey ([string]$component.appKey) `
            -PackageType ([string]$component.packageType) `
            -TargetName ([string]$component.targetName) `
            -Version ([string]$component.version)
        foreach ($archiveRoot in $ArchiveRoots) {
            $candidate = Join-Path $archiveRoot $packageName
            if (Test-Path -LiteralPath $candidate -PathType Leaf) {
                Copy-AvailableArtifactPackage -Source $candidate -DestinationRoot $DestinationRoot -CopiedFiles $CopiedFiles
                break
            }
        }
    }
}

function Compress-FolderToZip {
    param(
        [Parameter(Mandatory = $true)][string]$Source,
        [Parameter(Mandatory = $true)][string]$Destination
    )

    if (-not (Test-Path -LiteralPath $Source -PathType Container)) {
        throw "Cannot package missing folder: $Source"
    }

    $parent = Split-Path -Parent $Destination
    New-Item -ItemType Directory -Path $parent -Force | Out-Null
    if (Test-Path -LiteralPath $Destination -PathType Leaf) {
        Remove-Item -LiteralPath $Destination -Force
    }

    Compress-OmpDeterministicDirectory -Source $Source -Destination $Destination
}

function Compress-ArtifactPayloadFolderToZip {
    param(
        [Parameter(Mandatory = $true)][string]$Source,
        [Parameter(Mandatory = $true)][string]$Destination,
        [Parameter(Mandatory = $true)][string]$BuildRoot
    )

    $stagingRoot = Join-Path $BuildRoot ('artifact-payload-' + [Guid]::NewGuid().ToString('N'))
    try {
        New-Item -ItemType Directory -Path $stagingRoot -Force | Out-Null
        Get-ChildItem -LiteralPath $Source -Force | Copy-Item -Destination $stagingRoot -Recurse -Force
        Remove-OmpRuntimeConfigurationFilesFromFolder -Path $stagingRoot
        Compress-FolderToZip -Source $stagingRoot -Destination $Destination
    }
    finally {
        Remove-Item -LiteralPath $stagingRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}

function Get-ManifestPropertyValue {
    param(
        [object]$Object,
        [Parameter(Mandatory = $true)][string]$Name
    )

    $value = Get-ManifestProperty -Object $Object -Name $Name
    if ($null -eq $value) {
        return ''
    }

    return [string]$value
}

function Get-ManifestProperty {
    param(
        [object]$Object,
        [Parameter(Mandatory = $true)][string]$Name
    )

    if ($null -eq $Object) {
        return $null
    }

    $property = $Object.PSObject.Properties[$Name]
    if ($null -eq $property -or $null -eq $property.Value) {
        return $null
    }

    return $property.Value
}

function Get-SafeArtifactConfigurationPackageSourcePath {
    param(
        [Parameter(Mandatory = $true)][string]$RelativePath,
        [Parameter(Mandatory = $true)][int]$Index
    )

    $name = ($RelativePath.Replace('\', '/').Split('/') | Select-Object -Last 1)
    if ([string]::IsNullOrWhiteSpace($name)) {
        $name = "config-$Index.txt"
    }

    $safeChars = foreach ($ch in $name.ToCharArray()) {
        if ([char]::IsLetterOrDigit($ch) -or $ch -eq '.' -or $ch -eq '_' -or $ch -eq '+' -or $ch -eq '-') {
            $ch
        }
        else {
            '-'
        }
    }

    $safe = -join $safeChars
    if ([string]::IsNullOrWhiteSpace($safe)) {
        $safe = "config-$Index.txt"
    }

    return [string]::Format([Globalization.CultureInfo]::InvariantCulture, 'configuration/{0:000}-{1}', $Index, $safe)
}

function Get-ComponentArtifactConfigurationFiles {
    param(
        [Parameter(Mandatory = $true)][object]$Component,
        [Parameter(Mandatory = $true)][string]$RepositoryRoot
    )

    $result = [System.Collections.Generic.List[object]]::new()
    $index = 1
    foreach ($entry in @((Get-ManifestProperty -Object $Component -Name 'artifactConfigurationFiles'))) {
        if ($null -eq $entry) {
            continue
        }

        $relativePath = [string](Get-ManifestPropertyValue -Object $entry -Name 'relativePath')
        $sourcePath = [string](Get-ManifestPropertyValue -Object $entry -Name 'sourcePath')
        if ([string]::IsNullOrWhiteSpace($sourcePath)) {
            $sourcePath = [string](Get-ManifestPropertyValue -Object $entry -Name 'path')
        }

        if ([string]::IsNullOrWhiteSpace($relativePath) -or [string]::IsNullOrWhiteSpace($sourcePath)) {
            throw "Component '$([string]$Component.componentKey)' artifactConfigurationFiles entries require relativePath and sourcePath."
        }

        $resolvedSource = Resolve-DeploymentPath -Path $sourcePath -BasePath $RepositoryRoot
        if (-not (Test-Path -LiteralPath $resolvedSource -PathType Leaf)) {
            throw "Component '$([string]$Component.componentKey)' artifact configuration source file was not found: $resolvedSource"
        }

        $packageSourcePath = [string](Get-ManifestPropertyValue -Object $entry -Name 'packageSourcePath')
        if ([string]::IsNullOrWhiteSpace($packageSourcePath)) {
            $packageSourcePath = Get-SafeArtifactConfigurationPackageSourcePath -RelativePath $relativePath -Index $index
        }

        $result.Add([ordered]@{
            RelativePath = $relativePath
            SourcePath = $resolvedSource
            PackageSourcePath = $packageSourcePath
        })
        $index++
    }

    return $result
}

function Get-ArtifactPackageFileName {
    param(
        [Parameter(Mandatory = $true)][string]$ModuleKey,
        [Parameter(Mandatory = $true)][string]$AppKey,
        [Parameter(Mandatory = $true)][string]$PackageType,
        [Parameter(Mandatory = $true)][string]$TargetName,
        [Parameter(Mandatory = $true)][string]$Version
    )

    return "$ModuleKey`__$AppKey`__$PackageType`__$TargetName`__$Version.zip"
}

function Test-ComponentHasArtifactIdentity {
    param([object]$Component)

    return -not [string]::IsNullOrWhiteSpace((Get-ManifestPropertyValue -Object $Component -Name 'moduleKey')) `
        -and -not [string]::IsNullOrWhiteSpace((Get-ManifestPropertyValue -Object $Component -Name 'appKey')) `
        -and -not [string]::IsNullOrWhiteSpace((Get-ManifestPropertyValue -Object $Component -Name 'packageType')) `
        -and -not [string]::IsNullOrWhiteSpace((Get-ManifestPropertyValue -Object $Component -Name 'targetName')) `
        -and -not [string]::IsNullOrWhiteSpace((Get-ManifestPropertyValue -Object $Component -Name 'version'))
}

function New-ArtifactPackage {
    param(
        [Parameter(Mandatory = $true)][string]$PayloadZip,
        [Parameter(Mandatory = $true)][string]$Destination,
        [Parameter(Mandatory = $true)][string]$BuildRoot,
        [object[]]$ConfigurationFiles = @(),
        [string]$MinModuleDefinitionVersion = '',
        [string]$MinWorkerHostVersion = ''
    )
    # Keep the installer API; all payload/metadata/zip production belongs to the canonical packer.
    $mappings = @($ConfigurationFiles | ForEach-Object { "$($_.RelativePath)=$($_.SourcePath)" })
    $sources = @($ConfigurationFiles | ForEach-Object { [string]$_.PackageSourcePath })
    & (Join-Path $PSScriptRoot 'new-omp-artifact-package.ps1') -ModuleKey installer -AppKey artifact `
        -PackageType artifact -TargetName artifact -Version 1.0.0 -PayloadPath $PayloadZip -OutputPath $Destination `
        -ConfigurationFile $mappings -ConfigurationPackageSource $sources `
        -MinModuleDefinitionVersion $MinModuleDefinitionVersion -MinWorkerHostVersion $MinWorkerHostVersion
}

function Compress-PackageRootToZip {
    param(
        [Parameter(Mandatory = $true)][string]$PackageRoot,
        [Parameter(Mandatory = $true)][string]$Destination
    )

    $items = @(Get-ChildItem -LiteralPath $PackageRoot -Force | Where-Object {
            -not [string]::Equals($_.Name, '.build', [StringComparison]::OrdinalIgnoreCase)
        })
    if ($items.Count -eq 0) {
        throw "Package root has no distributable content: $PackageRoot"
    }

    $parent = Split-Path -Parent $Destination
    New-Item -ItemType Directory -Path $parent -Force | Out-Null
    if (Test-Path -LiteralPath $Destination -PathType Leaf) {
        Remove-Item -LiteralPath $Destination -Force
    }

    [OpenModulePlatform.Artifacts.DeterministicArtifactEncoding]::WriteDirectoryExcept($PackageRoot, $Destination, '.build')
}

function Test-ZipContainsEntry {
    param(
        [Parameter(Mandatory = $true)][string]$ZipPath,
        [Parameter(Mandatory = $true)][string]$EntryName
    )

    if (-not (Test-Path -LiteralPath $ZipPath -PathType Leaf)) {
        return $false
    }

    $archive = [System.IO.Compression.ZipFile]::OpenRead($ZipPath)
    try {
        $normalizedEntryName = $EntryName.Replace('\', '/')
        foreach ($entry in $archive.Entries) {
            if ([string]::Equals($entry.FullName.Replace('\', '/'), $normalizedEntryName, [StringComparison]::OrdinalIgnoreCase)) {
                return $true
            }
        }

        return $false
    }
    finally {
        $archive.Dispose()
    }
}

function Assert-OpenDocViewerPackageVersion {
    param(
        [Parameter(Mandatory = $true)][string]$ZipPath,
        [Parameter(Mandatory = $true)][string]$ExpectedVersion
    )

    if (-not (Test-Path -LiteralPath $ZipPath -PathType Leaf)) {
        throw "Prebuilt OpenDocViewer package was not found: $ZipPath"
    }

    $manifestFound = $false
    $manifestVersion = ''
    $archive = [System.IO.Compression.ZipFile]::OpenRead($ZipPath)
    try {
        $manifestEntry = $archive.Entries | Where-Object {
            [string]::Equals($_.FullName.Replace('\', '/'), 'omp-artifact-package.json', [StringComparison]::OrdinalIgnoreCase)
        } | Select-Object -First 1
        if ($null -ne $manifestEntry) {
            $manifestFound = $true
            $entryStream = $manifestEntry.Open()
            try {
                $reader = New-Object System.IO.StreamReader -ArgumentList $entryStream
                try {
                    $manifestText = $reader.ReadToEnd()
                }
                finally {
                    $reader.Dispose()
                }
            }
            finally {
                $entryStream.Dispose()
            }
            $manifest = $manifestText | ConvertFrom-Json
            $manifestVersion = (Get-ManifestPropertyValue -Object $manifest -Name 'version').Trim()
        }
    }
    finally {
        $archive.Dispose()
    }

    $fileNameVersion = ''
    $fileName = [System.IO.Path]::GetFileNameWithoutExtension($ZipPath)
    $parts = $fileName.Split([string[]]@('__'), [StringSplitOptions]::None)
    if ($parts.Length -ge 5) {
        $fileNameVersion = $parts[$parts.Length - 1].Trim()
    }

    $declaredVersions = @()
    if (-not [string]::IsNullOrWhiteSpace($manifestVersion)) {
        $declaredVersions += @{ Value = $manifestVersion; Source = 'omp-artifact-package.json' }
    }
    if (-not [string]::IsNullOrWhiteSpace($fileNameVersion)) {
        $declaredVersions += @{ Value = $fileNameVersion; Source = 'canonical file name' }
    }

    if ($declaredVersions.Count -eq 0) {
        if ($manifestFound) {
            throw "The version of prebuilt OpenDocViewer artifact package '$ZipPath' could not be determined. Add version to omp-artifact-package.json or use the canonical module__app__type__target__version.zip file name."
        }

        # A legacy dist payload has no package identity. It is wrapped under the
        # resolved version later, so there is no pre-existing version to compare.
        return
    }

    foreach ($declared in $declaredVersions) {
        if (-not [string]::Equals([string]$declared.Value, $ExpectedVersion.Trim(), [StringComparison]::OrdinalIgnoreCase)) {
            throw "Prebuilt OpenDocViewer package version '$($declared.Value)' ($($declared.Source)) differs from the resolved version '$($ExpectedVersion.Trim())'. Use a package built for the resolved version."
        }
    }
}

function New-NeutralOpenDocViewerSiteConfig {
    return @'
// Generated by the OpenModulePlatform HostAgent-first package builder.
// Keep site-specific OpenDocViewer overrides in this artifact configuration file.
(function (w) {
  w.__ODV_SITE_CONFIG__ = w.__ODV_SITE_CONFIG__ || {};
})(window);
'@
}

function New-OpenDocViewerArtifactPackage {
    param(
        [Parameter(Mandatory = $true)][string]$PayloadZip,
        [Parameter(Mandatory = $true)][string]$Destination,
        [string]$SiteConfigPath,
        [Parameter(Mandatory = $true)][string]$BuildRoot
    )

    $stagingRoot = Join-Path $BuildRoot ('odv-artifact-package-' + [Guid]::NewGuid().ToString('N'))
    $payloadDestination = Join-Path $stagingRoot 'payload\artifact.zip'
    $configurationDestination = Join-Path $stagingRoot 'configuration\000-odv.site.config.js'

    try {
        Copy-RequiredFile -Source $PayloadZip -Destination $payloadDestination
        New-Item -ItemType Directory -Path (Split-Path -Parent $configurationDestination) -Force | Out-Null

        if ([string]::IsNullOrWhiteSpace($SiteConfigPath)) {
            [IO.File]::WriteAllText($configurationDestination, (New-NeutralOpenDocViewerSiteConfig).Replace("`r`n", "`n"), [Text.UTF8Encoding]::new($false))
        }
        else {
            Copy-RequiredFile -Source $SiteConfigPath -Destination $configurationDestination
        }

        New-ArtifactPackage -PayloadZip $PayloadZip -Destination $Destination -BuildRoot $BuildRoot -ConfigurationFiles @(
            @{ RelativePath = 'odv.site.config.js'; SourcePath = $configurationDestination; PackageSourcePath = 'configuration/000-odv.site.config.js' }
        )
    }
    finally {
        Remove-Item -LiteralPath $stagingRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}

function Get-OpenDocViewerWebComponent {
    param(
        [Parameter(Mandatory = $true)][string]$OpenDocViewerRoot
    )

    # The canonical OpenDocViewer artifact version source is the
    # opendocviewer-web component version in the OpenDocViewer repository's
    # omp-components.json. ODV artifact identity is component manifest version
    # plus SHA-256 content hash, so a zip named from package.json (for example
    # 2.6.9) creates an identity that matches no component version.
    $manifestPath = Join-Path $OpenDocViewerRoot 'omp-components.json'
    if (-not (Test-Path -LiteralPath $manifestPath -PathType Leaf)) {
        return $null
    }

    $manifest = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
    foreach ($component in @($manifest.components)) {
        if ($null -eq $component) {
            continue
        }

        $componentKey = Get-ManifestPropertyValue -Object $component -Name 'componentKey'
        if ([string]::Equals($componentKey, 'opendocviewer-web', [StringComparison]::OrdinalIgnoreCase)) {
            return $component
        }
    }

    return $null
}

function Resolve-OpenDocViewerArtifactVersion {
    param(
        [object]$Component,
        [string]$ConfiguredVersion = '',
        [Parameter(Mandatory = $true)][string]$OpenDocViewerRoot
    )

    $manifestPath = Join-Path $OpenDocViewerRoot 'omp-components.json'
    $manifestVersion = ''
    if ($null -ne $Component) {
        $manifestVersion = [string](Get-ManifestPropertyValue -Object $Component -Name 'version')
    }

    if (-not [string]::IsNullOrWhiteSpace($manifestVersion)) {
        $version = $manifestVersion.Trim()
        if (-not [string]::IsNullOrWhiteSpace($ConfiguredVersion) `
                -and -not [string]::Equals($ConfiguredVersion.Trim(), $version, [StringComparison]::OrdinalIgnoreCase)) {
            Write-Warning ("Configured OpenDocViewer version '{0}' differs from the canonical opendocviewer-web component version '{1}' in '{2}'. The component manifest version is used." -f $ConfiguredVersion.Trim(), $version, $manifestPath)
        }

        return $version
    }

    if (-not [string]::IsNullOrWhiteSpace($ConfiguredVersion)) {
        # Explicit fallback when the OpenDocViewer component manifest is unavailable.
        $version = $ConfiguredVersion.Trim()
        Write-Warning "OpenDocViewer component 'opendocviewer-web' was not found in '$manifestPath'; using the configured OpenDocViewer version '$version' as an explicit fallback."
        return $version
    }

    throw "OpenDocViewer artifact version could not be determined: no opendocviewer-web component version in '$manifestPath' and no configured OpenDocViewer Version override."
}

function Get-ProjectNameFromComponent {
    param(
        [Parameter(Mandatory = $true)][string]$RepositoryRoot,
        [Parameter(Mandatory = $true)][object]$Component
    )

    $projectPath = Join-Path $RepositoryRoot ([string]$Component.projectPath)
    if (Test-Path -LiteralPath $projectPath -PathType Leaf) {
        return [System.IO.Path]::GetFileNameWithoutExtension($projectPath)
    }

    if (-not (Test-Path -LiteralPath $projectPath -PathType Container)) {
        throw "Component '$($Component.componentKey)' project file was not found below $projectPath."
    }
    $project = Get-ChildItem -LiteralPath $projectPath -Filter '*.csproj' -File | Select-Object -First 1
    if ($null -eq $project) {
        throw "Component '$($Component.componentKey)' project file was not found below $projectPath."
    }

    return [System.IO.Path]::GetFileNameWithoutExtension($project.FullName)
}

function Add-ArtifactEntry {
    param(
        [System.Collections.ArrayList]$Artifacts,
        [string]$Source,
        [string]$Target,
        [bool]$IsExample = $false,
        [bool]$Overwrite = $true,
        [bool]$RemoveRuntimeConfigurationFiles = $true
    )

    [void]$Artifacts.Add([ordered]@{
            source = $Source.Replace('\', '/')
            target = $Target.Replace('\', '/')
            overwrite = $Overwrite
            removeRuntimeConfigurationFiles = $RemoveRuntimeConfigurationFiles
            isExample = $IsExample
        })
}

function Copy-AdditionalArtifactFiles {
    param(
        [object[]]$Entries,
        [Parameter(Mandatory = $true)][string]$ConfigDirectory,
        [Parameter(Mandatory = $true)][string]$PackageRoot,
        [Parameter(Mandatory = $true)][System.Collections.ArrayList]$Artifacts,
        [Parameter(Mandatory = $true)][string]$AvailableArtifactsRoot,
        [Parameter(Mandatory = $true)][hashtable]$AvailableArtifactPackageFiles
    )

    foreach ($entry in $Entries) {
        $sourcePath = ''
        $payloadPath = ''
        $targetPath = ''
        $isExample = $false
        $overwrite = $true
        $removeRuntimeConfigurationFiles = $true

        if ($entry -is [hashtable]) {
            # Hashtable indexing returns $null for optional keys even under
            # StrictMode; member access throws before the documented default
            # payload path can be applied.
            $sourcePath = [string]$entry['Source']
            $payloadPath = [string]$entry['Payload']
            $targetPath = [string]$entry['Target']
            if ($entry.ContainsKey('IsExample')) {
                $isExample = [bool]$entry.IsExample
            }
            if ($entry.ContainsKey('Overwrite')) {
                $overwrite = [bool]$entry.Overwrite
            }
            if ($entry.ContainsKey('RemoveRuntimeConfigurationFiles')) {
                $removeRuntimeConfigurationFiles = [bool]$entry.RemoveRuntimeConfigurationFiles
            }
        }
        else {
            $sourcePath = [string]$entry
        }

        if ([string]::IsNullOrWhiteSpace($sourcePath)) {
            continue
        }
        if ([string]::IsNullOrWhiteSpace($targetPath)) {
            throw "Additional artifact entry '$sourcePath' is missing Target."
        }

        $resolvedSource = Resolve-DeploymentPath -Path $sourcePath -BasePath $ConfigDirectory
        if ([string]::IsNullOrWhiteSpace($payloadPath)) {
            $payloadPath = 'data/global/artifacts/' + [System.IO.Path]::GetFileName($resolvedSource)
        }

        $payloadPath = $payloadPath.Replace('\', '/')
        if ([System.IO.Path]::IsPathRooted($payloadPath) `
                -or $payloadPath.Contains('../') `
                -or $payloadPath.IndexOf('..\', [StringComparison]::Ordinal) -ge 0) {
            throw "Additional artifact payload path must be relative and stay inside the package: $payloadPath"
        }

        Invoke-OmpComponentSigning -ReleaseSigning:$ReleaseSigning -Mode VerifyArchive -Path $resolvedSource -ExpectedSignerSubject $script:ReleaseExpectedSignerSubject
        $destination = Join-Path $PackageRoot $payloadPath
        Copy-RequiredFile -Source $resolvedSource -Destination $destination
        Add-ArtifactEntry `
            -Artifacts $Artifacts `
            -Source $payloadPath `
            -Target $targetPath `
            -IsExample $isExample `
            -Overwrite $overwrite `
            -RemoveRuntimeConfigurationFiles $removeRuntimeConfigurationFiles
        Copy-AvailableArtifactPackage `
            -Source $destination `
            -DestinationRoot $AvailableArtifactsRoot `
            -CopiedFiles $AvailableArtifactPackageFiles
    }
}

function Add-VersionOverride {
    param(
        [hashtable]$Overrides,
        [string]$ScriptPath,
        [string]$Version
    )

    if (-not [string]::IsNullOrWhiteSpace($Version)) {
        $Overrides[$ScriptPath.Replace('\', '/')] = $Version
    }
}

function Add-VersionVariableOverride {
    param(
        [hashtable]$Overrides,
        [string]$ScriptPath,
        [string]$VariableName,
        [string]$Version
    )

    if ([string]::IsNullOrWhiteSpace($VariableName) -or [string]::IsNullOrWhiteSpace($Version)) {
        return
    }

    $key = $ScriptPath.Replace('\', '/')
    if (-not $Overrides.ContainsKey($key)) {
        $Overrides[$key] = @{}
    }

    $Overrides[$key][$VariableName.Trim().TrimStart([char]'@')] = $Version
}

$config = Import-DeploymentConfig -Path $ConfigPath
$configPathForResolution = if (Test-Path -LiteralPath $ConfigPath -PathType Leaf) { [System.IO.Path]::GetFullPath($ConfigPath) } else { Join-Path $PSScriptRoot 'hostagent-first.local.psd1' }
$configDirectory = Split-Path -Parent $configPathForResolution
$scriptRootParent = Split-Path -Parent $PSScriptRoot
$defaultRepositoryRoot = Split-Path -Parent $scriptRootParent

if ([string]::IsNullOrWhiteSpace($RepositoryRoot)) {
    $RepositoryRoot = [string](Get-ConfigValue -Config $config -Name 'RepositoryRoot' -DefaultValue $defaultRepositoryRoot)
}
if ([string]::IsNullOrWhiteSpace($RepositoryRoot)) {
    $RepositoryRoot = $defaultRepositoryRoot
}
$RepositoryRoot = Resolve-DeploymentPath -Path $RepositoryRoot -BasePath $configDirectory

$workspaceRoot = Split-Path -Parent $RepositoryRoot
if ([string]::IsNullOrWhiteSpace($OpenDocViewerRoot)) {
    $OpenDocViewerRoot = [string](Get-ConfigValue -Config $config -Name 'OpenDocViewerRoot' -DefaultValue (Join-Path $workspaceRoot 'OpenDocViewer'))
}
if ([string]::IsNullOrWhiteSpace($OpenDocViewerRoot)) {
    $OpenDocViewerRoot = Join-Path $workspaceRoot 'OpenDocViewer'
}
$OpenDocViewerRoot = Resolve-DeploymentPath -Path $OpenDocViewerRoot -BasePath $configDirectory

$developerSourceRootText = [string](Get-NestedConfigValue -Config $config -Section 'DeveloperSource' -Name 'SourceRoot' -DefaultValue $RepositoryRoot)
$developerSourceRoots = Get-DeveloperSourceRoots `
    -ConfiguredRootsText "$developerSourceRootText;$AdditionalSourceRoots" `
    -ConfigDirectory $configDirectory `
    -RepositoryRoot $RepositoryRoot `
    -OpenDocViewerRoot $OpenDocViewerRoot

# C:\OMP is the neutral HostAgent-first default, the same value the sample package
# configuration and the sample bootstrap profile use. Real installer packages should
# set RuntimeRoot in their private package configuration or bootstrap profile.
$defaultRuntimeRoot = 'C:\OMP'
$runtimeRoot = [string](Get-ConfigValue -Config $config -Name 'RuntimeRoot' -DefaultValue $defaultRuntimeRoot)
$artifactArchiveRoots = Get-ArtifactArchiveRoots `
    -ConfiguredRoots @((Get-NestedConfigValue -Config $config -Section 'HostAgentFirst' -Name 'AvailableArtifactArchiveRoots' -DefaultValue @())) `
    -ConfigDirectory $configDirectory `
    -RuntimeRoot (Resolve-DeploymentPath -Path $runtimeRoot -BasePath $configDirectory) `
    -SourceRoots $developerSourceRoots

$componentManifestPath = Join-Path $RepositoryRoot 'omp-components.json'
if (-not (Test-Path -LiteralPath $componentManifestPath -PathType Leaf)) {
    throw "Component manifest was not found: $componentManifestPath"
}
$componentManifest = Get-Content -LiteralPath $componentManifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
$components = @($componentManifest.components)

# Precedence: -Version, then a non-empty Version in the package configuration, then
# repositoryVersion from omp-components.json (the documented package identity). A blank
# configuration value means "use the repository version", not "0.0.0-dev".
if ([string]::IsNullOrWhiteSpace($Version)) {
    $Version = [string](Get-ConfigValue -Config $config -Name 'Version' -DefaultValue '')
}
if ([string]::IsNullOrWhiteSpace($Version)) {
    $Version = [string]$componentManifest.repositoryVersion
}
if ([string]::IsNullOrWhiteSpace($Version)) {
    $Version = '0.0.0-dev'
}
if ([string]::IsNullOrWhiteSpace($Configuration)) {
    $Configuration = [string](Get-ConfigValue -Config $config -Name 'Configuration' -DefaultValue 'Release')
}
if ([string]::IsNullOrWhiteSpace($OutputRoot)) {
    $OutputRoot = [string](Get-NestedConfigValue -Config $config -Section 'Package' -Name 'OutputRoot' -DefaultValue (Join-Path $RepositoryRoot 'artifacts\hostagent-first'))
}
if ([string]::IsNullOrWhiteSpace($OutputRoot)) {
    $OutputRoot = Join-Path $RepositoryRoot 'artifacts\hostagent-first'
}

if (-not $PSBoundParameters.ContainsKey('SkipRestore')) {
    $SkipRestore = [bool](Get-NestedConfigValue -Config $config -Section 'Package' -Name 'SkipRestore' -DefaultValue $false)
}
if (-not $PSBoundParameters.ContainsKey('SkipOpenDocViewerBuild')) {
    $SkipOpenDocViewerBuild = [bool](Get-NestedConfigValue -Config $config -Section 'Package' -Name 'SkipOpenDocViewerBuild' -DefaultValue $false)
}
if (-not $PSBoundParameters.ContainsKey('SkipOpenDocViewerNpmInstall')) {
    $SkipOpenDocViewerNpmInstall = [bool](Get-NestedConfigValue -Config $config -Section 'Package' -Name 'SkipOpenDocViewerNpmInstall' -DefaultValue $false)
}
if (-not $PSBoundParameters.ContainsKey('SkipZip')) {
    $SkipZip = [bool](Get-NestedConfigValue -Config $config -Section 'Package' -Name 'SkipZip' -DefaultValue $false)
}
if (-not $PSBoundParameters.ContainsKey('KeepStaging')) {
    $KeepStaging = [bool](Get-NestedConfigValue -Config $config -Section 'Package' -Name 'KeepStaging' -DefaultValue $false)
}

$OutputRoot = Resolve-DeploymentPath -Path $OutputRoot -BasePath $RepositoryRoot
$packageRoot = Join-Path $OutputRoot ("OpenModulePlatformHostAgentFirst-$Version")
$globalDataRoot = Join-Path (Join-Path $packageRoot 'data') 'global'
$defaultProfileName = 'bootstrap.local.sample'
$defaultProfileDataRoot = Join-Path (Join-Path (Join-Path $packageRoot 'data') 'hosts') $defaultProfileName
$payloadRoot = Join-Path $globalDataRoot 'artifacts'
$sqlRoot = Join-Path $globalDataRoot 'sql'
$profileSqlRoot = Join-Path $defaultProfileDataRoot 'sql'
$toolsRoot = Join-Path $packageRoot 'tools'
$availableModuleDefinitionsRoot = Join-Path $globalDataRoot 'module-definitions'
$availableArtifactsRoot = $payloadRoot
$availableHostConfigurationsRoot = Join-Path $globalDataRoot 'host-configs'
$availableConfigOverlaysRoot = Join-Path $globalDataRoot 'config-overlays'
$availableArtifactPackageFiles = @{}
$buildRoot = Join-Path ([System.IO.Path]::GetTempPath()) ('omp-hostagent-first-build-' + [Guid]::NewGuid().ToString('N'))
$zipPath = Join-Path $OutputRoot ("OpenModulePlatformHostAgentFirst-$Version.zip")

# Clear out build roots abandoned by earlier runs.
#
# The cleanup at the end of this script is not in a finally block, so every failed run
# since this script was written left its staging tree behind -- 1.06 GB across four failed
# runs on 2026-08-11 alone (R7-G16). Wrapping the eleven hundred lines below in try/finally
# would re-indent them all and bury the change in whitespace, so the leak is closed from
# the other end instead: each run removes what previous runs abandoned. Anything older than
# a day cannot belong to a run still in progress.
$staleBuildRootCutoff = (Get-Date).AddDays(-1)
foreach ($staleBuildRoot in @(Get-ChildItem -Path ([System.IO.Path]::GetTempPath()) -Directory -Filter 'omp-hostagent-first-build-*' -ErrorAction SilentlyContinue)) {
    if ($staleBuildRoot.LastWriteTime -lt $staleBuildRootCutoff) {
        try {
            Assert-SafeToClean -Path $staleBuildRoot.FullName -RepositoryRoot $RepositoryRoot
        }
        catch {
            Write-Warning "Leaving abandoned build root in place: $($_.Exception.Message)"
            continue
        }
        Write-Host "Removing abandoned build root from an earlier run: $($staleBuildRoot.FullName)"
        Remove-Item -LiteralPath $staleBuildRoot.FullName -Recurse -Force -ErrorAction SilentlyContinue
    }
}

if (Test-Path -LiteralPath $packageRoot) {
    Assert-SafeToClean -Path $packageRoot -RepositoryRoot $RepositoryRoot
    Remove-Item -LiteralPath $packageRoot -Recurse -Force
}
New-Item -ItemType Directory -Path $payloadRoot -Force | Out-Null
New-Item -ItemType Directory -Path $sqlRoot -Force | Out-Null
New-Item -ItemType Directory -Path $profileSqlRoot -Force | Out-Null
New-Item -ItemType Directory -Path $toolsRoot -Force | Out-Null
New-Item -ItemType Directory -Path $availableModuleDefinitionsRoot -Force | Out-Null
New-Item -ItemType Directory -Path $availableArtifactsRoot -Force | Out-Null
New-Item -ItemType Directory -Path $availableHostConfigurationsRoot -Force | Out-Null
New-Item -ItemType Directory -Path $availableConfigOverlaysRoot -Force | Out-Null

Write-Step 'Publishing OpenModulePlatform'
$publishScript = Join-Path $RepositoryRoot 'publish-all.ps1'
$publishRoot = Join-Path $buildRoot 'omp-publish'
$publishArgs = @{
    Root = $RepositoryRoot
    Configuration = $Configuration
    OutputRoot = $publishRoot
    CleanOutput = $true
}
if (-not $SkipRestore) {
    $publishArgs.Restore = $true
}
& $publishScript @publishArgs
# publish-all.ps1 throws on a failed publish, but check the exit code too -- the sibling
# sign step a thousand lines above does, and this call site was the one place a non-zero
# result could pass through silently (R7-G2).
if ($LASTEXITCODE -ne 0) {
    throw "publish-all.ps1 failed with exit code $LASTEXITCODE."
}

Write-Step 'Copying component payloads'
$componentPayloadSources = @{}
$directComponentArchives = @()
$componentPayloadRoot = Join-Path $buildRoot 'component-payloads'
New-Item -ItemType Directory -Path $componentPayloadRoot -Force | Out-Null
$workerProcessHostComponent = $components | Where-Object { $_.componentKey -eq 'omp-workerprocesshost' } | Select-Object -First 1

function New-WorkerManagerArtifactConfigurationFile {
    param(
        [Parameter(Mandatory = $true)][string]$BuildRoot
    )

    $configurationPath = Join-Path $BuildRoot 'worker-manager-appsettings.json'
    $configuration = [ordered]@{
        ConnectionStrings = [ordered]@{
            OmpDb = '{{Omp.Json.ConnectionStrings.OmpDb}}'
        }
        WorkerManager = [ordered]@{
            CatalogMode = 'OmpDatabase'
            HostKey = '{{Omp.Json.HostKey}}'
            HostName = ''
            RefreshSeconds = 15
            # An empty path makes WorkerManager resolve the provisioned
            # WorkerProcessHost from the OMP database each cycle. Baking a
            # version-pinned cache path here strands the config when artifact
            # retention later reclaims that superseded cache folder.
            WorkerProcessPath = ''
            StopTimeoutSeconds = 15
            RestartDelaySeconds = 5
            RestartWindowSeconds = 300
            MaxRestartsPerWindow = 5
            OmpDatabase = [ordered]@{
                RuntimeKind = 'windows-worker-plugin'
                RunningDesiredState = 1
                UseHostArtifactCache = $true
            }
            HostAgentRpc = [ordered]@{
                Enabled = $true
                PipeName = ''
                TimeoutSeconds = 60
            }
            Workers = @()
        }
        Logging = [ordered]@{
            LogLevel = [ordered]@{
                Default = 'Information'
                'Microsoft.Hosting.Lifetime' = 'Information'
            }
        }
        NLog = [ordered]@{
            autoReload = $true
            throwConfigExceptions = $true
            variables = [ordered]@{
                appName = 'OpenModulePlatform.WorkerManager.WindowsService'
                logDirectory = '${basedir}/logs'
            }
            targets = [ordered]@{
                logfile = [ordered]@{
                    type = 'File'
                    fileName = '${var:logDirectory}/${var:appName}-${shortdate}.log'
                    # The same 14-day limit as every other platform file target. This
                    # file is registered on the WorkerManager artifact and replaces the
                    # template HostAgent has built in, so the limit has to be here too.
                    maxArchiveDays = 14
                    layout = '${longdate}|${uppercase:${level}}|${logger}|${message}${onexception:inner= ${exception:format=tostring}}'
                }
                console = [ordered]@{
                    type = 'Console'
                    layout = '${longdate}|${uppercase:${level}}|${logger}|${message}${onexception:inner= ${exception:format=tostring}}'
                }
            }
            rules = @(
                [ordered]@{
                    logger = 'Microsoft.Hosting.Lifetime'
                    minLevel = 'Info'
                    writeTo = 'console,logfile'
                    final = $true
                },
                [ordered]@{
                    logger = 'Microsoft.*'
                    maxLevel = 'Info'
                    final = $true
                },
                [ordered]@{
                    logger = '*'
                    minLevel = 'Info'
                    writeTo = 'console,logfile'
                }
            )
        }
    }

    Write-OmpCanonicalJson -Path $configurationPath -Value $configuration
    return [ordered]@{
        RelativePath = 'appsettings.json'
        SourcePath = $configurationPath
        # Index prefix 000 keeps the entry outside the runtime-configuration
        # guard (a bare configuration/appsettings.json fails validation) and
        # cannot collide with manifest-declared files, whose indexes start at 1.
        PackageSourcePath = 'configuration/000-appsettings.json'
    }
}

foreach ($component in $components) {
    $packageTemplate = [string]$component.packageFileTemplate
    if ([string]::IsNullOrWhiteSpace($packageTemplate)) {
        continue
    }

    $componentKey = [string]$component.componentKey
    $projectName = Get-ProjectNameFromComponent -RepositoryRoot $RepositoryRoot -Component $component
    $source = Join-Path $publishRoot $projectName
    if ($ReleaseSigning -and $script:SignedPublishRoots.Add([IO.Path]::GetFullPath($source))) {
        Invoke-OmpComponentSigning -ReleaseSigning -Mode Sign -Path $source -ConfigPath $CodeSigningConfigPath -ExpectedSignerSubject $script:ReleaseExpectedSignerSubject
    }
    $payloadZip = Join-Path $componentPayloadRoot "$componentKey.zip"
    Compress-FolderToZip -Source $source -Destination $payloadZip
    Invoke-OmpComponentSigning -ReleaseSigning:$ReleaseSigning -Mode VerifyArchive -Path $payloadZip -ExpectedSignerSubject $script:ReleaseExpectedSignerSubject

    if (Test-ComponentHasArtifactIdentity -Component $component) {
        $artifactPayloadZip = Join-Path $componentPayloadRoot "$componentKey.artifact.zip"
        Compress-ArtifactPayloadFolderToZip -Source $source -Destination $artifactPayloadZip -BuildRoot $buildRoot
        $artifactPackageName = Get-ArtifactPackageFileName `
            -ModuleKey ([string]$component.moduleKey) `
            -AppKey ([string]$component.appKey) `
            -PackageType ([string]$component.packageType) `
            -TargetName ([string]$component.targetName) `
            -Version ([string]$component.version)
        $destination = Join-Path $payloadRoot $artifactPackageName
        $configurationFiles = @()
        foreach ($configurationFile in @(Get-ComponentArtifactConfigurationFiles -Component $component -RepositoryRoot $RepositoryRoot)) {
            $configurationFiles += $configurationFile
        }

        if ([string]::Equals($componentKey, 'omp-workermanager-service', [StringComparison]::OrdinalIgnoreCase)) {
            if ($null -eq $workerProcessHostComponent) {
                throw "Component manifest must include omp-workerprocesshost before packaging omp-workermanager-service."
            }

            $configurationFiles += New-WorkerManagerArtifactConfigurationFile -BuildRoot $buildRoot
        }

        $minModuleDefinitionVersion = Get-ManifestPropertyValue -Object $component -Name 'minModuleDefinitionVersion'
        $minWorkerHostVersion = Get-ManifestPropertyValue -Object $component -Name 'minWorkerHostVersion'
        New-ArtifactPackage `
            -PayloadZip $artifactPayloadZip `
            -Destination $destination `
            -BuildRoot $buildRoot `
            -ConfigurationFiles $configurationFiles `
            -MinModuleDefinitionVersion $minModuleDefinitionVersion `
            -MinWorkerHostVersion $minWorkerHostVersion
        Assert-OmpArtifactPackageHasNoRuntimeConfiguration `
            -ZipPath $destination `
            -Description "Artifact package for $componentKey"
        Copy-AvailableArtifactPackage -Source $destination -DestinationRoot $availableArtifactsRoot -CopiedFiles $availableArtifactPackageFiles
        $componentPayloadSources[$componentKey] = "data/global/artifacts/$artifactPackageName"

        if ([string]::Equals($componentKey, 'omp-hostagent-service', [StringComparison]::OrdinalIgnoreCase)) {
            # The bootstrapper itself still needs a direct HostAgent service zip
            # for first install/repair. The manifest artifact package above is
            # what OMP stores for later HostAgent self-upgrade.
            $bootstrapDestination = Join-Path $packageRoot $packageTemplate
            Copy-RequiredFile -Source $payloadZip -Destination $bootstrapDestination
            $directComponentArchives += $bootstrapDestination
        }
    }
    else {
        # Bootstrap infrastructure that is not represented by normal OMP app
        # metadata remains a direct payload zip for the installer itself.
        $destination = Join-Path $packageRoot $packageTemplate
        Copy-RequiredFile -Source $payloadZip -Destination $destination
        $directComponentArchives += $destination
        $componentPayloadSources[$componentKey] = $packageTemplate.Replace('\', '/')
    }
}

$openDocViewerPackageZip = [string](Get-NestedConfigValue -Config $config -Section 'Package' -Name 'OpenDocViewerPackageZip' -DefaultValue '')
$openDocViewerPackageZip = Resolve-DeploymentPath -Path $openDocViewerPackageZip -BasePath $configDirectory
$openDocViewerComponent = Get-OpenDocViewerWebComponent -OpenDocViewerRoot $OpenDocViewerRoot
$openDocViewerConfigVersion = [string](Get-NestedConfigValue -Config $config -Section 'OpenDocViewer' -Name 'Version' -DefaultValue '')
$openDocViewerVersion = Resolve-OpenDocViewerArtifactVersion `
    -Component $openDocViewerComponent `
    -ConfiguredVersion $openDocViewerConfigVersion `
    -OpenDocViewerRoot $OpenDocViewerRoot
$openDocViewerSiteConfigPath = [string](Get-NestedConfigValue -Config $config -Section 'OpenDocViewer' -Name 'SiteConfigPath' -DefaultValue '')
$openDocViewerSiteConfigPath = Resolve-DeploymentPath -Path $openDocViewerSiteConfigPath -BasePath $configDirectory
if ($null -ne $openDocViewerComponent -and (Test-ComponentHasArtifactIdentity -Component $openDocViewerComponent)) {
    $openDocViewerArtifactPackageName = Get-ArtifactPackageFileName `
        -ModuleKey ([string]$openDocViewerComponent.moduleKey) `
        -AppKey ([string]$openDocViewerComponent.appKey) `
        -PackageType ([string]$openDocViewerComponent.packageType) `
        -TargetName ([string]$openDocViewerComponent.targetName) `
        -Version $openDocViewerVersion
}
else {
    $openDocViewerArtifactPackageName = "opendocviewer__opendocviewer_webapp__web-app__opendocviewer__$openDocViewerVersion.zip"
}
$openDocViewerArtifactPackagePath = Join-Path $payloadRoot $openDocViewerArtifactPackageName

Write-Step 'Publishing OpenDocViewer'
if (-not (Test-Path -LiteralPath $OpenDocViewerRoot -PathType Container)) {
    throw "OpenDocViewer repository root was not found: $OpenDocViewerRoot"
}
Write-Host "OpenDocViewer version: $openDocViewerVersion"

if (-not [string]::IsNullOrWhiteSpace($openDocViewerPackageZip)) {
    Assert-OpenDocViewerPackageVersion -ZipPath $openDocViewerPackageZip -ExpectedVersion $openDocViewerVersion
    Invoke-OmpComponentSigning -ReleaseSigning:$ReleaseSigning -Mode VerifyArchive -Path $openDocViewerPackageZip -ExpectedSignerSubject $script:ReleaseExpectedSignerSubject
    if (Test-ZipContainsEntry -ZipPath $openDocViewerPackageZip -EntryName 'omp-artifact-package.json') {
        Copy-RequiredFile -Source $openDocViewerPackageZip -Destination $openDocViewerArtifactPackagePath
    }
    else {
        New-OpenDocViewerArtifactPackage `
            -PayloadZip $openDocViewerPackageZip `
            -Destination $openDocViewerArtifactPackagePath `
            -SiteConfigPath $openDocViewerSiteConfigPath `
            -BuildRoot $buildRoot
    }
}
else {
    if (-not $SkipOpenDocViewerBuild) {
        Push-Location $OpenDocViewerRoot
        try {
            if (-not $SkipOpenDocViewerNpmInstall) {
                Invoke-NativeChecked npm 'ci'
            }
            Invoke-NativeChecked npm 'run' 'build'
        }
        finally {
            Pop-Location
        }
    }

    $openDocViewerDistZip = Join-Path $buildRoot 'OpenDocViewer.dist.zip'
    Compress-FolderToZip -Source (Join-Path $OpenDocViewerRoot 'dist') -Destination $openDocViewerDistZip
    Invoke-OmpComponentSigning -ReleaseSigning:$ReleaseSigning -Mode VerifyArchive -Path $openDocViewerDistZip -ExpectedSignerSubject $script:ReleaseExpectedSignerSubject
    New-OpenDocViewerArtifactPackage `
        -PayloadZip $openDocViewerDistZip `
        -Destination $openDocViewerArtifactPackagePath `
        -SiteConfigPath $openDocViewerSiteConfigPath `
        -BuildRoot $buildRoot
}
Assert-OmpArtifactPackageHasNoRuntimeConfiguration `
    -ZipPath $openDocViewerArtifactPackagePath `
    -Description 'OpenDocViewer artifact package'
Copy-AvailableArtifactPackage -Source $openDocViewerArtifactPackagePath -DestinationRoot $availableArtifactsRoot -CopiedFiles $availableArtifactPackageFiles

Write-Step 'Copying SQL scripts'
$sqlFiles = @(
    @{ Source = 'sql\1-setup-openmoduleplatform.sql'; Destination = 'OpenModulePlatform\1-setup-openmoduleplatform.sql' },
    @{ Source = 'sql\2-initialize-openmoduleplatform.sql'; Destination = 'OpenModulePlatform\2-initialize-openmoduleplatform.sql' },
    @{ Source = 'OpenModulePlatform.Auth\sql\2-initialize-omp-auth.sql'; Destination = 'OpenModulePlatform.Auth\2-initialize-omp-auth.sql' },
    @{ Source = 'OpenModulePlatform.Portal\sql\1-setup-omp-portal.sql'; Destination = 'OpenModulePlatform.Portal\1-setup-omp-portal.sql' },
    @{ Source = 'OpenModulePlatform.Portal\sql\2-initialize-omp-portal.sql'; Destination = 'OpenModulePlatform.Portal\2-initialize-omp-portal.sql' },
    @{ Source = 'OpenModulePlatform.Portal\sql\3-sync-omp-portal-entries.sql'; Destination = 'OpenModulePlatform.Portal\3-sync-omp-portal-entries.sql' },
    @{ Source = 'OpenModulePlatform.Portal\sql\4-ensure-topbar-hover-user-setting.sql'; Destination = 'OpenModulePlatform.Portal\4-ensure-topbar-hover-user-setting.sql' },
    @{ Source = 'OpenModulePlatform.Web.ContentWebAppModule\Sql\1-setup-content-webapp.sql'; Destination = 'OpenModulePlatform.Web.ContentWebAppModule\1-setup-content-webapp.sql' },
    @{ Source = 'OpenModulePlatform.Web.ContentWebAppModule\Sql\2-initialize-content-webapp.sql'; Destination = 'OpenModulePlatform.Web.ContentWebAppModule\2-initialize-content-webapp.sql' },
    @{ Source = 'OpenModulePlatform.Web.ContentWebAppModule\Sql\3-add-server-report-support.sql'; Destination = 'OpenModulePlatform.Web.ContentWebAppModule\3-add-server-report-support.sql' },
    @{ Source = 'OpenModulePlatform.Web.iFrameWebAppModule\Sql\1-setup-iframe-webapp.sql'; Destination = 'OpenModulePlatform.Web.iFrameWebAppModule\1-setup-iframe-webapp.sql' },
    @{ Source = 'OpenModulePlatform.Web.iFrameWebAppModule\Sql\2-initialize-iframe-webapp.sql'; Destination = 'OpenModulePlatform.Web.iFrameWebAppModule\2-initialize-iframe-webapp.sql' },
    @{ Source = 'examples\WebAppModule\Sql\1-setup-example-webapp.sql'; Destination = 'examples\WebAppModule\1-setup-example-webapp.sql' },
    @{ Source = 'examples\WebAppModule\Sql\2-initialize-example-webapp.sql'; Destination = 'examples\WebAppModule\2-initialize-example-webapp.sql' },
    @{ Source = 'examples\WebAppBlazorModule\Sql\1-setup-example-webapp-blazor.sql'; Destination = 'examples\WebAppBlazorModule\1-setup-example-webapp-blazor.sql' },
    @{ Source = 'examples\WebAppBlazorModule\Sql\2-initialize-example-webapp-blazor.sql'; Destination = 'examples\WebAppBlazorModule\2-initialize-example-webapp-blazor.sql' },
    @{ Source = 'examples\ServiceAppModule\Sql\1-setup-example-serviceapp.sql'; Destination = 'examples\ServiceAppModule\1-setup-example-serviceapp.sql' },
    @{ Source = 'examples\ServiceAppModule\Sql\2-initialize-example-serviceapp.sql'; Destination = 'examples\ServiceAppModule\2-initialize-example-serviceapp.sql' },
    @{ Source = 'examples\WorkerAppModule\Sql\1-setup-example-workerapp.sql'; Destination = 'examples\WorkerAppModule\1-setup-example-workerapp.sql' },
    @{ Source = 'examples\WorkerAppModule\Sql\2-initialize-example-workerapp.sql'; Destination = 'examples\WorkerAppModule\2-initialize-example-workerapp.sql' }
)

foreach ($file in $sqlFiles) {
    Copy-RequiredFile -Source (Join-Path $RepositoryRoot $file.Source) -Destination (Join-Path $sqlRoot $file.Destination)
}

# The module repository owns its seed SQL. Keep the installer destination stable,
# and require the current source even when a prebuilt app package is supplied.
Copy-RequiredFile `
    -Source (Join-Path $OpenDocViewerRoot 'sql\3-initialize-opendocviewer.sql') `
    -Destination (Join-Path $sqlRoot 'OpenModulePlatform\3-initialize-opendocviewer.sql')

Write-Step 'Copying module definitions'
$moduleDefinitionsDestination = $availableModuleDefinitionsRoot
New-Item -ItemType Directory -Path $moduleDefinitionsDestination -Force | Out-Null
$moduleDefinitionSourceRoots = @(@($RepositoryRoot, $OpenDocViewerRoot) + @($developerSourceRoots) |
    ForEach-Object { [System.IO.Path]::GetFullPath($_).TrimEnd('\', '/') } | Select-Object -Unique)
Test-ModuleDefinitionSources -RepositoryRoots $moduleDefinitionSourceRoots
foreach ($sourceRoot in $moduleDefinitionSourceRoots) {
    Copy-ModuleDefinitionsFromManifest `
        -ManifestPath (Join-Path $sourceRoot 'omp-components.json') `
        -RepositoryRoot $sourceRoot `
        -Destination $availableModuleDefinitionsRoot
}

$additionalModuleDefinitionFiles = @((Get-NestedConfigValue -Config $config -Section 'HostAgentFirst' -Name 'AdditionalModuleDefinitionFiles' -DefaultValue @()))
foreach ($entry in $additionalModuleDefinitionFiles) {
    $sourcePath = ''
    $destinationName = ''
    if ($entry -is [hashtable]) {
        $sourcePath = [string]$entry.Source
        $destinationName = [string]$entry.Destination
    }
    else {
        $sourcePath = [string]$entry
    }

    if ([string]::IsNullOrWhiteSpace($sourcePath)) {
        continue
    }

    $resolvedSource = Resolve-DeploymentPath -Path $sourcePath -BasePath $configDirectory
    if ([string]::IsNullOrWhiteSpace($destinationName)) {
        $destinationName = [System.IO.Path]::GetFileName($resolvedSource)
    }

    Copy-RequiredFile -Source $resolvedSource -Destination (Join-Path $moduleDefinitionsDestination $destinationName)
}

$additionalHostConfigurationFiles = @((Get-NestedConfigValue -Config $config -Section 'HostAgentFirst' -Name 'AdditionalHostConfigurationFiles' -DefaultValue @()))
foreach ($entry in $additionalHostConfigurationFiles) {
    $sourcePath = ''
    $destinationName = ''
    if ($entry -is [hashtable]) {
        $sourcePath = [string]$entry.Source
        $destinationName = [string]$entry.Destination
    }
    else {
        $sourcePath = [string]$entry
    }

    if ([string]::IsNullOrWhiteSpace($sourcePath)) {
        continue
    }

    $resolvedSource = Resolve-DeploymentPath -Path $sourcePath -BasePath $configDirectory
    if ([string]::IsNullOrWhiteSpace($destinationName)) {
        $destinationName = [System.IO.Path]::GetFileName($resolvedSource)
    }

    Copy-RequiredFile -Source $resolvedSource -Destination (Join-Path $availableHostConfigurationsRoot $destinationName)
}

$additionalConfigOverlayFiles = @((Get-NestedConfigValue -Config $config -Section 'HostAgentFirst' -Name 'AdditionalConfigOverlayFiles' -DefaultValue @()))
foreach ($entry in $additionalConfigOverlayFiles) {
    $sourcePath = ''
    $destinationName = ''
    if ($entry -is [hashtable]) {
        $sourcePath = [string]$entry.Source
        $destinationName = [string]$entry.Destination
    }
    else {
        $sourcePath = [string]$entry
    }

    if ([string]::IsNullOrWhiteSpace($sourcePath)) {
        continue
    }

    $resolvedSource = Resolve-DeploymentPath -Path $sourcePath -BasePath $configDirectory
    if ([string]::IsNullOrWhiteSpace($destinationName)) {
        $destinationName = [System.IO.Path]::GetFileName($resolvedSource)
    }

    Copy-RequiredFile -Source $resolvedSource -Destination (Join-Path $availableConfigOverlaysRoot $destinationName)
}

$additionalSqlScriptPaths = @()
$additionalSqlFiles = @((Get-NestedConfigValue -Config $config -Section 'HostAgentFirst' -Name 'AdditionalSqlFiles' -DefaultValue @()))
foreach ($entry in $additionalSqlFiles) {
    $sourcePath = ''
    $destinationName = ''
    if ($entry -is [hashtable]) {
        $sourcePath = [string]$entry.Source
        $destinationName = [string]$entry.Destination
    }
    else {
        $sourcePath = [string]$entry
    }

    if ([string]::IsNullOrWhiteSpace($sourcePath)) {
        continue
    }

    $resolvedSource = Resolve-DeploymentPath -Path $sourcePath -BasePath $configDirectory
    if ([string]::IsNullOrWhiteSpace($destinationName)) {
        $destinationName = Join-Path 'Customer' ([System.IO.Path]::GetFileName($resolvedSource))
    }

    Copy-RequiredFile -Source $resolvedSource -Destination (Join-Path $profileSqlRoot $destinationName)
    $additionalSqlScriptPaths += 'sql/' + $destinationName.Replace('\', '/')
}

$bootstrapSql = @'
/*
Package-local HostAgent-first bootstrap.

OpenModulePlatform.Bootstrapper expands these SQLCMD-style includes and patches
database name, bootstrap administrator, and component artifact versions from
bootstrap.local.sample.json.
*/

:r OpenModulePlatform\1-setup-openmoduleplatform.sql
:r OpenModulePlatform\2-initialize-openmoduleplatform.sql
:r OpenModulePlatform.Auth\2-initialize-omp-auth.sql
:r OpenModulePlatform.Portal\1-setup-omp-portal.sql
:r OpenModulePlatform.Portal\2-initialize-omp-portal.sql
:r OpenModulePlatform.Portal\4-ensure-topbar-hover-user-setting.sql
:r OpenModulePlatform.Web.ContentWebAppModule\1-setup-content-webapp.sql
:r OpenModulePlatform.Web.ContentWebAppModule\3-add-server-report-support.sql
:r OpenModulePlatform.Web.ContentWebAppModule\2-initialize-content-webapp.sql
:r OpenModulePlatform.Web.iFrameWebAppModule\1-setup-iframe-webapp.sql
:r OpenModulePlatform.Web.iFrameWebAppModule\2-initialize-iframe-webapp.sql
:r OpenModulePlatform\3-initialize-opendocviewer.sql
:r examples\WebAppModule\1-setup-example-webapp.sql
:r examples\WebAppModule\2-initialize-example-webapp.sql
:r examples\WebAppBlazorModule\1-setup-example-webapp-blazor.sql
:r examples\WebAppBlazorModule\2-initialize-example-webapp-blazor.sql
:r examples\ServiceAppModule\1-setup-example-serviceapp.sql
:r examples\ServiceAppModule\2-initialize-example-serviceapp.sql
:r examples\WorkerAppModule\1-setup-example-workerapp.sql
:r examples\WorkerAppModule\2-initialize-example-workerapp.sql
'@
$bootstrapSql += [Environment]::NewLine
$bootstrapSql += '/* Final Portal navigation sync after all app instances have been registered. */'
$bootstrapSql += [Environment]::NewLine
$bootstrapSql += ':r OpenModulePlatform.Portal\3-sync-omp-portal-entries.sql'
$bootstrapSql += [Environment]::NewLine
Set-Content -LiteralPath (Join-Path $sqlRoot 'bootstrap-local.sql') -Value $bootstrapSql -Encoding UTF8

Write-Step 'Copying bootstrapper'
Invoke-ReleaseCodeSigning -PublishFolder (Join-Path $publishRoot 'OpenModulePlatform.Bootstrapper') -ZipPath (Join-Path $toolsRoot 'OpenModulePlatform.Bootstrapper.zip')
Copy-Item -LiteralPath (Join-Path $publishRoot 'OpenModulePlatform.Bootstrapper') -Destination (Join-Path $toolsRoot 'OpenModulePlatform.Bootstrapper') -Recurse -Force

$rootBootstrapperPublishRoot = Join-Path $buildRoot 'bootstrapper-root'
Invoke-NativeChecked dotnet 'publish' (Join-Path $RepositoryRoot 'OpenModulePlatform.Bootstrapper\OpenModulePlatform.Bootstrapper.csproj') `
    '-c' $Configuration `
    '-o' $rootBootstrapperPublishRoot `
    '-r' 'win-x64' `
    '--self-contained' 'false' `
    '-p:PublishSingleFile=true' `
    '-p:IncludeNativeLibrariesForSelfExtract=true' `
    '-p:DebugType=None' `
    '-p:DebugSymbols=false'
Invoke-ReleaseCodeSigning -PublishFolder $rootBootstrapperPublishRoot
Copy-Item -Path (Join-Path $rootBootstrapperPublishRoot '*') -Destination $packageRoot -Recurse -Force

Write-Step 'Writing bootstrap manifest'
$artifacts = [System.Collections.ArrayList]::new()
foreach ($component in $components) {
    $componentKey = [string]$component.componentKey
    $packageTemplate = [string]$component.packageFileTemplate
    # Not every component has an artifact identity (omp-hostagent-sentinel ships in the
    # installer payload only); under Set-StrictMode a direct property read would throw.
    $relativeTemplate = [string](Get-ManifestPropertyValue -Object $component -Name 'relativePathTemplate')
    $componentVersion = [string]$component.version
    if ([string]::IsNullOrWhiteSpace($packageTemplate) -or [string]::IsNullOrWhiteSpace($relativeTemplate)) {
        continue
    }

    $artifactSource = [string]$componentPayloadSources[$componentKey]
    if ([string]::IsNullOrWhiteSpace($artifactSource)) {
        $artifactSource = $packageTemplate.Replace('\', '/')
    }

    $isExample = $packageTemplate -like '*Example*' -or $relativeTemplate -like '*example-*'
    Add-ArtifactEntry -Artifacts $artifacts -Source $artifactSource -Target ($relativeTemplate.Replace('{version}', $componentVersion)) -IsExample $isExample
}
Add-ArtifactEntry -Artifacts $artifacts -Source "data/global/artifacts/$openDocViewerArtifactPackageName" -Target "opendocviewer/web/$openDocViewerVersion"

$additionalArtifactFiles = @((Get-NestedConfigValue -Config $config -Section 'HostAgentFirst' -Name 'AdditionalArtifactFiles' -DefaultValue @()))
Copy-AdditionalArtifactFiles `
    -Entries $additionalArtifactFiles `
    -ConfigDirectory $configDirectory `
    -PackageRoot $packageRoot `
    -Artifacts $artifacts `
    -AvailableArtifactsRoot $availableArtifactsRoot `
    -AvailableArtifactPackageFiles $availableArtifactPackageFiles

foreach ($sourceRoot in $developerSourceRoots) {
    Copy-AvailableArtifactPackagesFromManifest `
        -ManifestPath (Join-Path $sourceRoot 'omp-components.json') `
        -ArchiveRoots $artifactArchiveRoots `
        -DestinationRoot $availableArtifactsRoot `
        -CopiedFiles $availableArtifactPackageFiles
}

if ($ReleaseSigning) {
    $componentArchives = @($availableArtifactPackageFiles.Keys | ForEach-Object {
        Join-Path $availableArtifactsRoot $_
    })
    $componentArchives += @($artifacts | ForEach-Object { Join-Path $packageRoot $_.source })
    $componentArchives += $directComponentArchives
    Invoke-OmpComponentSigning -ReleaseSigning -Mode VerifyArchive -Path ($componentArchives | Sort-Object -Unique) -ExpectedSignerSubject $script:ReleaseExpectedSignerSubject
}

$versionOverrides = @{}
$versionVariableOverrides = @{}
$hostAgentVersion = [string]($components | Where-Object { $_.componentKey -eq 'omp-hostagent-service' } | Select-Object -First 1).version
Add-VersionOverride -Overrides $versionOverrides -ScriptPath 'OpenModulePlatform/2-initialize-openmoduleplatform.sql' -Version $hostAgentVersion
Add-VersionVariableOverride -Overrides $versionVariableOverrides -ScriptPath 'OpenModulePlatform/2-initialize-openmoduleplatform.sql' -VariableName 'WorkerManagerArtifactVersion' -Version ([string]($components | Where-Object { $_.componentKey -eq 'omp-workermanager-service' } | Select-Object -First 1).version)
Add-VersionVariableOverride -Overrides $versionVariableOverrides -ScriptPath 'OpenModulePlatform/2-initialize-openmoduleplatform.sql' -VariableName 'WorkerProcessHostArtifactVersion' -Version ([string]($components | Where-Object { $_.componentKey -eq 'omp-workerprocesshost' } | Select-Object -First 1).version)
Add-VersionOverride -Overrides $versionOverrides -ScriptPath 'OpenModulePlatform.Auth/2-initialize-omp-auth.sql' -Version ([string]($components | Where-Object { $_.componentKey -eq 'omp-auth-web' } | Select-Object -First 1).version)
Add-VersionOverride -Overrides $versionOverrides -ScriptPath 'OpenModulePlatform.Portal/2-initialize-omp-portal.sql' -Version ([string]($components | Where-Object { $_.componentKey -eq 'omp-portal-web' } | Select-Object -First 1).version)
Add-VersionOverride -Overrides $versionOverrides -ScriptPath 'OpenModulePlatform.Web.ContentWebAppModule/2-initialize-content-webapp.sql' -Version ([string]($components | Where-Object { $_.componentKey -eq 'content-webapp' } | Select-Object -First 1).version)
Add-VersionOverride -Overrides $versionOverrides -ScriptPath 'OpenModulePlatform.Web.iFrameWebAppModule/2-initialize-iframe-webapp.sql' -Version ([string]($components | Where-Object { $_.componentKey -eq 'iframe-webapp' } | Select-Object -First 1).version)
Add-VersionOverride -Overrides $versionOverrides -ScriptPath 'examples/WebAppModule/2-initialize-example-webapp.sql' -Version ([string]($components | Where-Object { $_.componentKey -eq 'example-webapp' } | Select-Object -First 1).version)
Add-VersionOverride -Overrides $versionOverrides -ScriptPath 'examples/WebAppBlazorModule/2-initialize-example-webapp-blazor.sql' -Version ([string]($components | Where-Object { $_.componentKey -eq 'example-webapp-blazor' } | Select-Object -First 1).version)
Add-VersionVariableOverride -Overrides $versionVariableOverrides -ScriptPath 'examples/ServiceAppModule/2-initialize-example-serviceapp.sql' -VariableName 'WebArtifactVersion' -Version ([string]($components | Where-Object { $_.componentKey -eq 'example-serviceapp-web' } | Select-Object -First 1).version)
Add-VersionVariableOverride -Overrides $versionVariableOverrides -ScriptPath 'examples/ServiceAppModule/2-initialize-example-serviceapp.sql' -VariableName 'ServiceArtifactVersion' -Version ([string]($components | Where-Object { $_.componentKey -eq 'example-serviceapp-service' } | Select-Object -First 1).version)
Add-VersionVariableOverride -Overrides $versionVariableOverrides -ScriptPath 'examples/WorkerAppModule/2-initialize-example-workerapp.sql' -VariableName 'WebArtifactVersion' -Version ([string]($components | Where-Object { $_.componentKey -eq 'example-workerapp-web' } | Select-Object -First 1).version)
Add-VersionVariableOverride -Overrides $versionVariableOverrides -ScriptPath 'examples/WorkerAppModule/2-initialize-example-workerapp.sql' -VariableName 'WorkerArtifactVersion' -Version ([string]($components | Where-Object { $_.componentKey -eq 'example-workerapp-worker' } | Select-Object -First 1).version)

$webRoot = [string](Get-ConfigValue -Config $config -Name 'WebRoot' -DefaultValue (Join-DeploymentPath -Root $runtimeRoot -Child 'Sites'))
$webAppsRoot = [string](Get-ConfigValue -Config $config -Name 'WebAppsRoot' -DefaultValue (Join-DeploymentPath -Root $runtimeRoot -Child 'WebApps'))
$servicesRoot = [string](Get-ConfigValue -Config $config -Name 'ServicesRoot' -DefaultValue (Join-DeploymentPath -Root $runtimeRoot -Child 'Services'))
$artifactStoreRoot = [string](Get-ConfigValue -Config $config -Name 'ArtifactStoreRoot' -DefaultValue (Join-DeploymentPath -Root $runtimeRoot -Child 'ArtifactStore'))
$artifactCacheRoot = [string](Get-ConfigValue -Config $config -Name 'ArtifactCacheRoot' -DefaultValue (Join-DeploymentPath -Root $runtimeRoot -Child 'ArtifactCache'))
$artifactZipImportEnabled = [bool](Get-NestedConfigValue -Config $config -Section 'HostAgent' -Name 'ArtifactZipImportEnabled' -DefaultValue $false)
$artifactZipImportPath = [string](Get-NestedConfigValue -Config $config -Section 'HostAgent' -Name 'ArtifactZipImportPath' -DefaultValue (Join-DeploymentPath -Root $runtimeRoot -Child 'ArtifactImports'))
$artifactZipImportProcessedPath = [string](Get-NestedConfigValue -Config $config -Section 'HostAgent' -Name 'ArtifactZipImportProcessedPath' -DefaultValue '')
$artifactZipImportFailedPath = [string](Get-NestedConfigValue -Config $config -Section 'HostAgent' -Name 'ArtifactZipImportFailedPath' -DefaultValue '')
$defaultWebAppDataProtectionKeyPath = [string](Get-ConfigValue -Config $config -Name 'DataProtectionKeyPath' -DefaultValue (Join-DeploymentPath -Root $runtimeRoot -Child 'DataProtectionKeys'))
$webAppDataProtectionKeyPath = [string](Get-ConfigValue -Config $config -Name 'WebAppDataProtectionKeyPath' -DefaultValue $defaultWebAppDataProtectionKeyPath)
$webAppUseForwardedHeaders = [bool](Get-NestedConfigValue -Config $config -Section 'Portal' -Name 'UseForwardedHeaders' -DefaultValue $false)
$webAppForwardedHeadersTrustAllProxies = [bool](Get-NestedConfigValue -Config $config -Section 'Portal' -Name 'ForwardedHeadersTrustAllProxies' -DefaultValue $false)
$webAppForwardedHeadersKnownProxies = @((Get-NestedConfigValue -Config $config -Section 'Portal' -Name 'ForwardedHeadersKnownProxies' -DefaultValue @()))
$webAppForwardedHeadersKnownNetworks = @((Get-NestedConfigValue -Config $config -Section 'Portal' -Name 'ForwardedHeadersKnownNetworks' -DefaultValue @()))
$portalPhysicalPath = [string](Get-NestedConfigValue -Config $config -Section 'Iis' -Name 'PortalPhysicalPath' -DefaultValue '')
if ([string]::IsNullOrWhiteSpace($portalPhysicalPath)) {
    $portalPhysicalPath = Join-DeploymentPath -Root $webRoot -Child 'Portal'
}
$iisSiteName = [string](Get-NestedConfigValue -Config $config -Section 'Iis' -Name 'SiteName' -DefaultValue 'OpenModulePlatform')
$iisProtocol = [string](Get-NestedConfigValue -Config $config -Section 'Iis' -Name 'Protocol' -DefaultValue 'http')
$iisPort = [int](Get-NestedConfigValue -Config $config -Section 'Iis' -Name 'Port' -DefaultValue 80)
$iisHostHeader = [string](Get-NestedConfigValue -Config $config -Section 'Iis' -Name 'HostHeader' -DefaultValue '')
$iisCertificateThumbprint = [string](Get-NestedConfigValue -Config $config -Section 'Iis' -Name 'CertificateThumbprint' -DefaultValue ([string](Get-NestedConfigValue -Config $config -Section 'Portal' -Name 'CertificateThumbprint' -DefaultValue '')))
$iisCertificateSerialNumber = [string](Get-NestedConfigValue -Config $config -Section 'Iis' -Name 'CertificateSerialNumber' -DefaultValue ([string](Get-NestedConfigValue -Config $config -Section 'Portal' -Name 'CertificateSerialNumber' -DefaultValue '')))
$iisCertificateStoreName = [string](Get-NestedConfigValue -Config $config -Section 'Iis' -Name 'CertificateStoreName' -DefaultValue ([string](Get-NestedConfigValue -Config $config -Section 'Portal' -Name 'CertificateStoreName' -DefaultValue 'My')))
$contentWebAppPath = [string](Get-NestedConfigValue -Config $config -Section 'Iis' -Name 'ContentWebAppPath' -DefaultValue 'content')
$contentWebAppServerReportsPath = [string](Get-NestedConfigValue -Config $config -Section 'ContentWebApp' -Name 'ServerReportsPath' -DefaultValue 'App_Data/ContentReports')
$contentWebAppHtmlFilesPath = [string](Get-NestedConfigValue -Config $config -Section 'ContentWebApp' -Name 'HtmlFilesPath' -DefaultValue 'App_Data/ContentPages')
$contentWebAppSharedServerReportsPath = [string](Get-NestedConfigValue -Config $config -Section 'ContentWebApp' -Name 'SharedServerReportsPath' -DefaultValue '')
$contentWebAppSharedHtmlFilesPath = [string](Get-NestedConfigValue -Config $config -Section 'ContentWebApp' -Name 'SharedHtmlFilesPath' -DefaultValue '')
$contentWebAppFileMirrors = Get-ContentWebAppFileMirrors `
    -SharedServerReportsPath $contentWebAppSharedServerReportsPath `
    -SharedHtmlFilesPath $contentWebAppSharedHtmlFilesPath `
    -ServerReportsPath $contentWebAppServerReportsPath `
    -HtmlFilesPath $contentWebAppHtmlFilesPath `
    -WebAppsRoot $webAppsRoot `
    -ContentWebAppPath $contentWebAppPath
$hostAgentServiceName = [string](Get-NestedConfigValue -Config $config -Section 'Services' -Name 'HostAgent' -DefaultValue 'OMP.HostAgent')
$additionalServiceNamesToRemove = [System.Collections.Generic.List[string]]::new()
foreach ($name in @(
        [string](Get-NestedConfigValue -Config $config -Section 'Services' -Name 'WorkerManager' -DefaultValue 'OMP.WorkerManager'),
        [string](Get-NestedConfigValue -Config $config -Section 'Services' -Name 'ExampleService' -DefaultValue 'OMP.Service.ExampleServiceAppModule'),
        'OMP.Service.ExampleServiceAppModule',
        'OpenModulePlatform.HostAgent',
        'OpenModulePlatform.WorkerManager',
        'OpenModulePlatform.Service.ExampleServiceAppModule'
    )) {
    if (-not [string]::IsNullOrWhiteSpace($name) -and -not $additionalServiceNamesToRemove.Contains($name.Trim())) {
        $additionalServiceNamesToRemove.Add($name.Trim())
    }
}
foreach ($name in @((Get-NestedConfigValue -Config $config -Section 'HostAgentFirst' -Name 'AdditionalServiceNamesToRemove' -DefaultValue @()))) {
    $nameText = [string]$name
    if (-not [string]::IsNullOrWhiteSpace($nameText) -and -not $additionalServiceNamesToRemove.Contains($nameText.Trim())) {
        $additionalServiceNamesToRemove.Add($nameText.Trim())
    }
}
$runAsUser = [string](Get-ConfigValue -Config $config -Name 'RunAsUser' -DefaultValue '')
$runAsPassword = [string](Get-ConfigValue -Config $config -Name 'RunAsPassword' -DefaultValue '')
$hostAgentServiceAccountName = [string](Get-NestedConfigValue -Config $config -Section 'HostAgent' -Name 'ServiceAccountName' -DefaultValue $runAsUser)
$hostAgentServiceAccountPassword = [string](Get-NestedConfigValue -Config $config -Section 'HostAgent' -Name 'ServiceAccountPassword' -DefaultValue $runAsPassword)
$iisAppPoolUserName = [string](Get-NestedConfigValue -Config $config -Section 'HostAgent' -Name 'IisAppPoolUserName' -DefaultValue $runAsUser)
$iisAppPoolPassword = [string](Get-NestedConfigValue -Config $config -Section 'HostAgent' -Name 'IisAppPoolPassword' -DefaultValue $runAsPassword)
$serviceAppUserName = [string](Get-NestedConfigValue -Config $config -Section 'HostAgent' -Name 'ServiceAppUserName' -DefaultValue $hostAgentServiceAccountName)
$serviceAppPassword = [string](Get-NestedConfigValue -Config $config -Section 'HostAgent' -Name 'ServiceAppPassword' -DefaultValue $hostAgentServiceAccountPassword)
$credentialAutomationMode = [string](Get-NestedConfigValue -Config $config -Section 'HostAgent' -Name 'CredentialAutomationMode' -DefaultValue '')
$iisAppPoolOverrides = Get-NestedConfigValue -Config $config -Section 'HostAgent' -Name 'IisAppPoolOverrides' -DefaultValue @{}
$serviceAppIdentityOverrides = Get-NestedConfigValue -Config $config -Section 'HostAgent' -Name 'ServiceAppIdentityOverrides' -DefaultValue @{}
$bootstrapPrincipal = @((Get-ConfigValue -Config $config -Name 'BootstrapPortalAdminPrincipals' -DefaultValue @('DOMAIN\UserOrGroup')))[0]
$bootstrapPrincipalType = [string](Get-ConfigValue -Config $config -Name 'BootstrapPortalAdminPrincipalType' -DefaultValue 'ADUser')
$sqlServer = [string](Get-ConfigValue -Config $config -Name 'SqlServer' -DefaultValue 'localhost')
$database = [string](Get-ConfigValue -Config $config -Name 'Database' -DefaultValue 'OpenModulePlatform')
$sqlAuthentication = [string](Get-ConfigValue -Config $config -Name 'SqlAuthentication' -DefaultValue 'Integrated')
$sqlIntegrated = -not [string]::Equals($sqlAuthentication, 'SqlLogin', [StringComparison]::OrdinalIgnoreCase)
$sqlTrustServerCertificate = [bool](Get-ConfigValue -Config $config -Name 'SqlTrustServerCertificate' -DefaultValue $false)
$grantRuntimeDatabaseAccess = [bool](Get-NestedConfigValue -Config $config -Section 'Options' -Name 'GrantRunAsDatabaseAccess' -DefaultValue $false)
$includeExampleApps = [bool](Get-NestedConfigValue -Config $config -Section 'Options' -Name 'InstallExamples' -DefaultValue $false)
$hostAgentHostKey = [string](Get-ConfigValue -Config $config -Name 'HostKey' -DefaultValue '')
if ([string]::IsNullOrWhiteSpace($hostAgentHostKey)) {
    $hostAgentHostKey = 'sample-host'
}
$hostAgentHostName = [string](Get-ConfigValue -Config $config -Name 'HostName' -DefaultValue '')
$hostDisplayName = if ([string]::IsNullOrWhiteSpace($hostAgentHostName)) { $hostAgentHostKey } else { $hostAgentHostName }
$hostEnvironmentName = [string](Get-ConfigValue -Config $config -Name 'EnvironmentName' -DefaultValue 'Development')
Add-VersionVariableOverride -Overrides $versionVariableOverrides -ScriptPath 'OpenModulePlatform/2-initialize-openmoduleplatform.sql' -VariableName 'DefaultHostKey' -Version $hostAgentHostKey
Add-VersionVariableOverride -Overrides $versionVariableOverrides -ScriptPath 'OpenModulePlatform/2-initialize-openmoduleplatform.sql' -VariableName 'DefaultHostDisplayName' -Version $hostDisplayName
Add-VersionVariableOverride -Overrides $versionVariableOverrides -ScriptPath 'OpenModulePlatform/2-initialize-openmoduleplatform.sql' -VariableName 'DefaultHostEnvironment' -Version $hostEnvironmentName
$developerSourceRoot = if ([string]::IsNullOrWhiteSpace($developerSourceRootText)) { $RepositoryRoot } else { $developerSourceRootText }
$developerPackageConfigPath = [string](Get-NestedConfigValue -Config $config -Section 'DeveloperSource' -Name 'PackageConfigPath' -DefaultValue $ConfigPath)
$developerPackageOutputRoot = [string](Get-NestedConfigValue -Config $config -Section 'DeveloperSource' -Name 'PackageOutputRoot' -DefaultValue $OutputRoot)
$portableEncryptionKey = [string](Get-NestedConfigValue -Config $config -Section 'Security' -Name 'PortableEncryptionKey' -DefaultValue '')
$portableEncryptionKeyEnvironmentVariable = [string](Get-NestedConfigValue -Config $config -Section 'Security' -Name 'PortableEncryptionKeyEnvironmentVariable' -DefaultValue '')

$bootstrapSqlScripts = [System.Collections.Generic.List[object]]::new()
$bootstrapSqlScripts.Add([ordered]@{ path = 'sql/bootstrap-local.sql' }) | Out-Null
foreach ($scriptPath in $additionalSqlScriptPaths) {
    $bootstrapSqlScripts.Add([ordered]@{ path = $scriptPath }) | Out-Null
}

$bootstrapConfig = [ordered]@{
    schema = 'OpenModulePlatform.HostAgentFirstBootstrap.v1'
    security = [ordered]@{
        portableEncryptionKey = $portableEncryptionKey
        portableEncryptionKeyEnvironmentVariable = $portableEncryptionKeyEnvironmentVariable
    }
    developerSource = [ordered]@{
        sourceRoot = $developerSourceRoot
        packageConfigPath = $developerPackageConfigPath
        packageOutputRoot = $developerPackageOutputRoot
    }
    sql = [ordered]@{
        enabled = $true
        server = $sqlServer
        database = $database
        integratedSecurity = $sqlIntegrated
        userId = [string](Get-ConfigValue -Config $config -Name 'SqlUser' -DefaultValue '')
        password = [string](Get-ConfigValue -Config $config -Name 'SqlPassword' -DefaultValue '')
        trustServerCertificate = $sqlTrustServerCertificate
        createDatabase = [bool](Get-NestedConfigValue -Config $config -Section 'Options' -Name 'CreateDatabase' -DefaultValue $false)
        grantRuntimeDatabaseAccess = $grantRuntimeDatabaseAccess
        commandTimeoutSeconds = 3600
        bootstrapPortalAdminPrincipal = [string]$bootstrapPrincipal
        bootstrapPortalAdminPrincipalType = $bootstrapPrincipalType
        scripts = @($bootstrapSqlScripts)
        artifactVersionOverrides = $versionOverrides
        artifactVersionVariableOverrides = $versionVariableOverrides
    }
    artifactStoreRoot = $artifactStoreRoot
    includeExampleApps = $includeExampleApps
    artifacts = @($artifacts)
    hostAgent = [ordered]@{
        enabled = $true
        serviceName = $hostAgentServiceName
        additionalServiceNamesToRemove = @($additionalServiceNamesToRemove)
        displayName = 'OMP HostAgent'
        description = 'OpenModulePlatform artifact provisioning agent.'
        serviceAccountName = $hostAgentServiceAccountName
        serviceAccountPassword = $hostAgentServiceAccountPassword
        installPath = (Join-DeploymentPath -Root $servicesRoot -Child 'HostAgent')
        packagePath = 'payload/OpenModulePlatform.HostAgent.WindowsService.zip'
        backupExistingInstall = $true
        startService = $true
        settingsFileName = 'appsettings.Production.json'
        localArtifactCacheRoot = $artifactCacheRoot
        hostKey = $hostAgentHostKey
        hostName = $hostAgentHostName
        refreshSeconds = 30
        deployWebApps = $true
        iisSiteName = $iisSiteName
        ensureIisSite = $true
        iisBindingProtocol = $iisProtocol
        iisBindingPort = $iisPort
        iisBindingHostHeader = $iisHostHeader
        iisBindingCertificateThumbprint = $iisCertificateThumbprint
        iisBindingCertificateSerialNumber = $iisCertificateSerialNumber
        iisBindingCertificateStoreName = $iisCertificateStoreName
        webAppsRoot = $webAppsRoot
        portalPhysicalPath = $portalPhysicalPath
        iisAppPoolNamePrefix = 'OMP_'
        iisAppPoolUserName = $iisAppPoolUserName
        iisAppPoolPassword = $iisAppPoolPassword
        iisAppPoolOverrides = $iisAppPoolOverrides
        deployServiceApps = $true
        servicesRoot = $servicesRoot
        serviceAppUserName = $serviceAppUserName
        serviceAppPassword = $serviceAppPassword
        serviceAppIdentityOverrides = $serviceAppIdentityOverrides
        credentialStore = [ordered]@{
            automationMode = $credentialAutomationMode
            filePath = ''
            protectionScope = 'LocalMachine'
            entropyPurpose = 'OpenModulePlatform.HostAgent.CredentialStore.v1'
        }
        appSettings = [ordered]@{
            ConnectionStrings = [ordered]@{
                OmpDb = '{SqlConnectionString}'
            }
            HostAgent = [ordered]@{
                ServiceName = $hostAgentServiceName
                Version = $hostAgentVersion
                HostKey = '{HostAgent.HostKey}'
                HostName = '{HostAgent.HostName}'
                RefreshSeconds = 30
                CentralArtifactRoot = '{ArtifactStoreRoot}'
                LocalArtifactCacheRoot = '{HostAgent.LocalArtifactCacheRoot}'
                MaterializeTemplates = $true
                ProcessHostDeployments = $true
                ProvisionAppInstanceArtifacts = $true
                ProvisionExplicitRequirements = $true
                ArtifactZipImport = [ordered]@{
                    IsEnabled = $artifactZipImportEnabled
                    ImportPath = $artifactZipImportPath
                    ProcessedPath = $artifactZipImportProcessedPath
                    FailedPath = $artifactZipImportFailedPath
                    MaxFilesPerCycle = 10
                    CopyConfigurationFilesFromPreviousVersion = $true
                }
                DeployWebApps = $true
                IisSiteName = $iisSiteName
                EnsureIisSite = $true
                IisBindingProtocol = $iisProtocol
                IisBindingPort = $iisPort
                IisBindingHostHeader = $iisHostHeader
                IisBindingCertificateThumbprint = $iisCertificateThumbprint
                IisBindingCertificateSerialNumber = $iisCertificateSerialNumber
                IisBindingCertificateStoreName = $iisCertificateStoreName
                WebAppsRoot = $webAppsRoot
                PortalPhysicalPath = $portalPhysicalPath
                IisAppPoolNamePrefix = 'OMP_'
                IisAppPoolUserName = $iisAppPoolUserName
                IisAppPoolPasswordCredentialKey = ''
                IisAppPoolOverrides = @{}
                WebAppDataProtectionKeyPath = $webAppDataProtectionKeyPath
                WebAppUseForwardedHeaders = $webAppUseForwardedHeaders
                WebAppForwardedHeadersTrustAllProxies = $webAppForwardedHeadersTrustAllProxies
                WebAppForwardedHeadersKnownProxies = @($webAppForwardedHeadersKnownProxies)
                WebAppForwardedHeadersKnownNetworks = @($webAppForwardedHeadersKnownNetworks)
                DeployServiceApps = $true
                ServicesRoot = $servicesRoot
                ServiceAppUserName = $serviceAppUserName
                ServiceAppPasswordCredentialKey = ''
                FileMirrors = @($contentWebAppFileMirrors)
                SelfUpgrade = [ordered]@{
                    IsEnabled = $true
                    InstallRoot = $servicesRoot
                    ServiceNamePrefix = $hostAgentServiceName
                    ServiceAccountName = $hostAgentServiceAccountName
                    ServiceAccountPasswordCredentialKey = ''
                    TakeoverStopTimeoutSeconds = 45
                    DeletePreviousServiceAfterTakeover = $true
                    StartPreparedService = $true
                }
                CredentialStore = [ordered]@{
                    AutomationMode = $credentialAutomationMode
                    FilePath = ''
                    ProtectionScope = 'LocalMachine'
                    EntropyPurpose = 'OpenModulePlatform.HostAgent.CredentialStore.v1'
                }
                EnableRpc = $true
                RpcPipeName = ''
                RpcAllowedClientServiceNames = @()
                RpcRequestTimeoutSeconds = 60
            }
        }
    }
}

$configsRoot = Join-Path $packageRoot 'configs'
New-Item -ItemType Directory -Force -Path $configsRoot | Out-Null

# R5S-G5: bootstrap.local.sample.json is a redistributed template. If the
# packaging .psd1 filled in SqlPassword/RunAsPassword/ServiceApp/IisAppPool
# secrets, per-app override passwords or the portable encryption key, they would
# otherwise be baked in as plaintext and shipped to every recipient. Leave the
# secret fields blank - the target operator supplies them at install time and
# they are DPAPI-protected on the target.
$bootstrapConfigJson = ConvertTo-RedistributableBootstrapJson -Config $bootstrapConfig
$rootBootstrapConfigPath = Join-Path $packageRoot 'bootstrap.local.sample.json'
$profileBootstrapConfigPath = Join-Path $configsRoot 'bootstrap.local.sample.json'
$bootstrapConfigJson | Set-Content -LiteralPath $profileBootstrapConfigPath -Encoding UTF8
# Keep the root-level file for command-line and older package automation while
# the GUI now locks onto the configs\*.json profile matching the local computer.
$bootstrapConfigJson | Set-Content -LiteralPath $rootBootstrapConfigPath -Encoding UTF8

$cmd = @'
@echo off
setlocal
set ROOT=%~dp0
"%ROOT%tools\OpenModulePlatform.Bootstrapper\OpenModulePlatform.Bootstrapper.exe" --gui --config-dir "%ROOT%configs"
endlocal
'@
Set-Content -LiteralPath (Join-Path $packageRoot 'install-hostagent-first.cmd') -Value $cmd -Encoding ASCII

$consoleCmd = @'
@echo off
setlocal
set ROOT=%~dp0
"%ROOT%tools\OpenModulePlatform.Bootstrapper\OpenModulePlatform.Bootstrapper.exe" --config "%ROOT%bootstrap.local.sample.json"
endlocal
'@
Set-Content -LiteralPath (Join-Path $packageRoot 'install-hostagent-first-console.cmd') -Value $consoleCmd -Encoding ASCII

$uninstallScript = @'
param(
    [string]$ConfigPath = '',
    [switch]$RemoveRuntimeFiles,
    [switch]$Yes
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$scriptRoot = if ($PSScriptRoot) { $PSScriptRoot } else { Split-Path -Parent $MyInvocation.MyCommand.Path }

function Write-Step {
    param([string]$Message)
    Write-Host ''
    Write-Host "== $Message ==" -ForegroundColor Cyan
}

function Resolve-ConfiguredPath {
    param([string]$Path)

    if ([string]::IsNullOrWhiteSpace($Path)) {
        return ''
    }

    return [System.IO.Path]::GetFullPath($Path)
}

function Confirm-Action {
    param([string]$Prompt)

    if ($Yes) {
        return $true
    }

    Write-Host "$Prompt [Y/N, default N]: " -NoNewline
    $answer = Read-Host
    return [string]::Equals($answer.Trim(), 'Y', [StringComparison]::OrdinalIgnoreCase)
}

function Get-PropertyValue {
    param(
        $Object,
        [string]$Name,
        $DefaultValue = ''
    )

    if ($null -eq $Object) {
        return $DefaultValue
    }

    $property = $Object.PSObject.Properties[$Name]
    if ($null -eq $property -or $null -eq $property.Value) {
        return $DefaultValue
    }

    return $property.Value
}

function Get-ServiceExecutablePath {
    param([string]$PathName)

    if ([string]::IsNullOrWhiteSpace($PathName)) {
        return ''
    }

    $trimmed = $PathName.Trim()
    if ($trimmed.StartsWith('"', [StringComparison]::Ordinal)) {
        $endQuote = $trimmed.IndexOf('"', 1)
        if ($endQuote -gt 1) {
            return $trimmed.Substring(1, $endQuote - 1)
        }
    }

    $exeIndex = $trimmed.IndexOf('.exe', [StringComparison]::OrdinalIgnoreCase)
    if ($exeIndex -ge 0) {
        return $trimmed.Substring(0, $exeIndex + 4)
    }

    return $trimmed
}

function Stop-AndDeleteService {
    param([string]$Name)

    if ([string]::IsNullOrWhiteSpace($Name)) {
        return
    }

    $service = Get-Service -Name $Name -ErrorAction SilentlyContinue
    if ($null -ne $service -and $service.Status -ne [System.ServiceProcess.ServiceControllerStatus]::Stopped) {
        Write-Host "Stopping service $Name"
        Stop-Service -Name $Name -Force -ErrorAction Stop
        $service.WaitForStatus([System.ServiceProcess.ServiceControllerStatus]::Stopped, [TimeSpan]::FromSeconds(60))
    }

    if ($null -ne (Get-Service -Name $Name -ErrorAction SilentlyContinue)) {
        Write-Host "Deleting service $Name"
        & sc.exe delete $Name | Out-Host
        if ($LASTEXITCODE -ne 0) {
            throw "Failed to delete service '$Name'. sc.exe exit code: $LASTEXITCODE"
        }
    }
}

function Test-ReparsePoint {
    param([System.IO.FileSystemInfo]$Item)

    return (($Item.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0)
}

# Some Windows PowerShell 5.1 builds follow junctions and symbolic links during
# a recursive Remove-Item and delete the content they point at. Walk the tree
# without entering links and delete each link as a link first, so the
# recursive delete below only ever sees ordinary folders and files.
function Remove-LinksBelowDirectory {
    param([string]$Directory)

    foreach ($child in ([System.IO.DirectoryInfo]::new($Directory)).GetFileSystemInfos()) {
        if (Test-ReparsePoint -Item $child) {
            Write-Host "Removing link $($child.FullName) (the content it points at is kept)"
            if ($child -is [System.IO.DirectoryInfo]) {
                [System.IO.Directory]::Delete($child.FullName, $false)
            }
            else {
                [System.IO.File]::Delete($child.FullName)
            }
        }
        elseif ($child -is [System.IO.DirectoryInfo]) {
            Remove-LinksBelowDirectory -Directory $child.FullName
        }
    }
}

function Remove-ConfiguredDirectory {
    param([string]$Path)

    $resolved = Resolve-ConfiguredPath -Path $Path
    if ([string]::IsNullOrWhiteSpace($resolved) -or -not (Test-Path -LiteralPath $resolved)) {
        return
    }

    $pathRoot = [System.IO.Path]::GetPathRoot($resolved)
    if (-not [string]::IsNullOrEmpty($pathRoot) -and [string]::Equals($resolved.TrimEnd('\', '/'), $pathRoot.TrimEnd('\', '/'), [StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing to remove '$resolved': it is a drive root. Point the configured runtime folder at a dedicated folder and run the uninstall again."
    }

    $item = Get-Item -LiteralPath $resolved -Force
    if (Test-ReparsePoint -Item $item) {
        throw "Refusing to remove '$resolved': it is a reparse point (junction or symbolic link), and removing it could reach content outside the runtime. Remove the link itself (rmdir `"$resolved`") or point the configuration at the real folder, then run the uninstall again."
    }

    Write-Host "Removing $resolved"
    if ($item -is [System.IO.DirectoryInfo]) {
        Remove-LinksBelowDirectory -Directory $resolved
    }
    Remove-Item -LiteralPath $resolved -Recurse -Force
}

function Test-NetworkPath {
    param([string]$Path)

    if ($Path.StartsWith('\\', [StringComparison]::Ordinal)) {
        return $true
    }

    $pathRoot = [System.IO.Path]::GetPathRoot($Path)
    if ($pathRoot -notmatch '^[A-Za-z]:') {
        return $false
    }

    return ([System.IO.DriveInfo]::new($pathRoot)).DriveType -eq [System.IO.DriveType]::Network
}

# ArtifactStore, the Data Protection key ring and the import folders are network
# shares in a multi-node installation, so removing one node must not empty them.
function Get-RuntimeDirectories {
    param($Config)

    $hostAgentConfig = Get-PropertyValue -Object $Config -Name 'hostAgent' -DefaultValue $null
    $hostAgentSettings = Get-PropertyValue -Object (Get-PropertyValue -Object $hostAgentConfig -Name 'appSettings' -DefaultValue $null) -Name 'HostAgent' -DefaultValue $null
    $artifactZipImport = Get-PropertyValue -Object $hostAgentSettings -Name 'ArtifactZipImport' -DefaultValue $null
    $configuredPaths = @(
        (Get-PropertyValue -Object $hostAgentConfig -Name 'portalPhysicalPath'),
        (Get-PropertyValue -Object $hostAgentConfig -Name 'webAppsRoot'),
        (Get-PropertyValue -Object $hostAgentConfig -Name 'localArtifactCacheRoot'),
        (Get-PropertyValue -Object $Config -Name 'artifactStoreRoot'),
        (Get-PropertyValue -Object $hostAgentConfig -Name 'servicesRoot'),
        (Get-PropertyValue -Object $hostAgentSettings -Name 'WebAppDataProtectionKeyPath'),
        (Get-PropertyValue -Object $artifactZipImport -Name 'ImportPath'),
        (Get-PropertyValue -Object $artifactZipImport -Name 'ProcessedPath'),
        (Get-PropertyValue -Object $artifactZipImport -Name 'FailedPath')
    )

    $seen = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($configuredPath in $configuredPaths) {
        $resolved = Resolve-ConfiguredPath -Path ([string]$configuredPath)
        if ([string]::IsNullOrWhiteSpace($resolved) -or -not $seen.Add($resolved)) {
            continue
        }

        [pscustomobject]@{
            Path = $resolved
            IsShared = [bool](Test-NetworkPath -Path $resolved)
        }
    }
}

function Get-LocalComputerNames {
    foreach ($name in @([Environment]::MachineName, [System.Net.Dns]::GetHostName())) {
        $name
        $name.Split('.')[0]
    }
}

# The same places as the graphical installer searches: configs\*.json,
# hosts\<profile>\bootstrap.json and configs\hosts\<profile>\bootstrap.json in
# the package folder and up to three parents.
function Get-HostProfilePaths {
    param([string]$PackageRoot)

    $directory = $PackageRoot
    for ($level = 0; $level -le 3 -and -not [string]::IsNullOrWhiteSpace($directory); $level++) {
        $configDirectories = @(Join-Path $directory 'configs')
        foreach ($hostsRoot in @((Join-Path $directory 'hosts'), (Join-Path $directory 'configs\hosts'))) {
            if (-not (Test-Path -LiteralPath $hostsRoot -PathType Container)) {
                continue
            }

            foreach ($profileDirectory in @(Get-ChildItem -LiteralPath $hostsRoot -Directory)) {
                $bootstrapPath = Join-Path $profileDirectory.FullName 'bootstrap.json'
                if (Test-Path -LiteralPath $bootstrapPath -PathType Leaf) {
                    $bootstrapPath
                }
                else {
                    $configDirectories += $profileDirectory.FullName
                }
            }
        }

        foreach ($configDirectory in $configDirectories) {
            if (Test-Path -LiteralPath $configDirectory -PathType Container) {
                Get-ChildItem -LiteralPath $configDirectory -File |
                    Where-Object { $_.Extension -eq '.json' } |
                    ForEach-Object { $_.FullName }
            }
        }

        $directory = Split-Path -Parent $directory
    }
}

function Test-ProfileMatchesComputer {
    param(
        [string]$Path,
        [string[]]$ComputerNames
    )

    try {
        $profileConfig = Get-Content -LiteralPath $Path -Raw -Encoding UTF8 | ConvertFrom-Json
    }
    catch {
        # The parser message can quote file content, which may hold secrets.
        throw "Host profile '$Path' could not be read as JSON. Fix the file, or run uninstall-hostagent-first.ps1 with -ConfigPath."
    }

    $hostAgentConfig = Get-PropertyValue -Object $profileConfig -Name 'hostAgent' -DefaultValue $null
    $profileSection = Get-PropertyValue -Object $profileConfig -Name 'profile' -DefaultValue $null
    $profileNames = @(Get-PropertyValue -Object $profileSection -Name 'machineNames' -DefaultValue @())
    $profileNames += Get-PropertyValue -Object $hostAgentConfig -Name 'hostName'
    $profileNames += Get-PropertyValue -Object $hostAgentConfig -Name 'hostKey'
    foreach ($profileName in $profileNames) {
        $nameText = ([string]$profileName).Trim()
        if ($nameText.Length -gt 0 -and ($ComputerNames -contains $nameText -or $ComputerNames -contains $nameText.Split('.')[0])) {
            return $true
        }
    }

    return $false
}

function Resolve-UninstallConfigPath {
    param(
        [string]$PackageRoot,
        [string[]]$ComputerNames
    )

    $profilePaths = @(Get-HostProfilePaths -PackageRoot $PackageRoot)
    $samplePaths = @($profilePaths | Where-Object { $_.EndsWith('.sample.json', [StringComparison]::OrdinalIgnoreCase) })
    $realPaths = @($profilePaths | Where-Object { $samplePaths -notcontains $_ })

    # A sample counts only when no real profile matches this computer.
    $matchingPaths = @($realPaths | Where-Object { Test-ProfileMatchesComputer -Path $_ -ComputerNames $ComputerNames })
    if ($matchingPaths.Count -eq 0) {
        $matchingPaths = @($samplePaths | Where-Object { Test-ProfileMatchesComputer -Path $_ -ComputerNames $ComputerNames })
    }

    if ($matchingPaths.Count -eq 1) {
        return $matchingPaths[0]
    }

    if ($matchingPaths.Count -gt 1) {
        throw "More than one host profile matches this computer: $($matchingPaths -join ', '). Nothing was removed. Run uninstall-hostagent-first.ps1 with -ConfigPath set to the profile this computer was installed from."
    }

    if ($realPaths.Count -gt 0) {
        throw "No host profile matches this computer ($(@($ComputerNames | Select-Object -Unique) -join ', ')). Nothing was removed. Run uninstall-hostagent-first.ps1 with -ConfigPath set to the profile this computer was installed from."
    }

    # Without host profiles the package is installed from its own sample config.
    return Join-Path $PackageRoot 'bootstrap.local.sample.json'
}

if ([string]::IsNullOrWhiteSpace($ConfigPath)) {
    $ConfigPath = Resolve-UninstallConfigPath -PackageRoot $scriptRoot -ComputerNames @(Get-LocalComputerNames)
}

if (-not (Test-Path -LiteralPath $ConfigPath -PathType Leaf)) {
    throw "Bootstrap config was not found: $ConfigPath"
}

$config = Get-Content -LiteralPath $ConfigPath -Raw -Encoding UTF8 | ConvertFrom-Json
$hostAgent = $config.hostAgent
$serviceName = [string](Get-PropertyValue -Object $hostAgent -Name 'serviceName')
$additionalServiceNamesToRemove = @((Get-PropertyValue -Object $hostAgent -Name 'additionalServiceNamesToRemove' -DefaultValue @()))
$servicesRoot = [string](Get-PropertyValue -Object $hostAgent -Name 'servicesRoot')
$iisSiteName = [string](Get-PropertyValue -Object $hostAgent -Name 'iisSiteName')
$appPoolPrefix = [string](Get-PropertyValue -Object $hostAgent -Name 'iisAppPoolNamePrefix' -DefaultValue 'OMP_')

Write-Host 'OpenModulePlatform HostAgent-first uninstall'
Write-Host "Config:              $ConfigPath"
Write-Host "HostAgent service:   $serviceName"
Write-Host "IIS site:            $iisSiteName"
Write-Host "Remove runtime files: $RemoveRuntimeFiles"

$runtimeDirectories = @(if ($RemoveRuntimeFiles) { Get-RuntimeDirectories -Config $config })
if ($RemoveRuntimeFiles) {
    Write-Host 'Folders to delete with all content (no other node may use them):'
    foreach ($directory in @($runtimeDirectories | Where-Object { -not $_.IsShared })) {
        Write-Host "  $($directory.Path)"
    }
    foreach ($directory in @($runtimeDirectories | Where-Object { $_.IsShared })) {
        Write-Host "Shared folder, kept: $($directory.Path)"
        Write-Host '  Other nodes can depend on it. Delete it by hand after the last node is removed.'
    }
}

if (-not (Confirm-Action -Prompt 'Continue with uninstall')) {
    Write-Host 'Uninstall cancelled.'
    exit 2
}

Write-Step 'Removing Windows services'
$serviceNames = [System.Collections.Generic.List[string]]::new()
if (-not [string]::IsNullOrWhiteSpace($serviceName)) {
    $serviceNames.Add($serviceName)
}
foreach ($configuredServiceName in $additionalServiceNamesToRemove) {
    $configuredServiceNameText = [string]$configuredServiceName
    if (-not [string]::IsNullOrWhiteSpace($configuredServiceNameText) -and -not $serviceNames.Contains($configuredServiceNameText.Trim())) {
        $serviceNames.Add($configuredServiceNameText.Trim())
    }
}

$resolvedServicesRoot = Resolve-ConfiguredPath -Path $servicesRoot
if (-not [string]::IsNullOrWhiteSpace($resolvedServicesRoot)) {
    $normalizedRoot = $resolvedServicesRoot.TrimEnd('\') + '\'
    $runtimeServices = @(Get-CimInstance Win32_Service | Where-Object {
            $servicePath = Get-ServiceExecutablePath -PathName $_.PathName
            -not [string]::IsNullOrWhiteSpace($servicePath) -and
            $servicePath.StartsWith($normalizedRoot, [StringComparison]::OrdinalIgnoreCase)
        })
    foreach ($runtimeService in $runtimeServices) {
        if (-not $serviceNames.Contains([string]$runtimeService.Name)) {
            $serviceNames.Add([string]$runtimeService.Name)
        }
    }
}

$foundAnything = $false
foreach ($name in @($serviceNames)) {
    if ($null -ne (Get-Service -Name $name -ErrorAction SilentlyContinue)) {
        $foundAnything = $true
    }
    Stop-AndDeleteService -Name $name
}

Write-Step 'Removing IIS site and app pools'
$appcmd = Join-Path $env:windir 'system32\inetsrv\appcmd.exe'
if (Test-Path -LiteralPath $appcmd -PathType Leaf) {
    if (-not [string]::IsNullOrWhiteSpace($iisSiteName)) {
        & $appcmd list site /name:$iisSiteName | Out-Null
        if ($LASTEXITCODE -eq 0) {
            $foundAnything = $true
            Write-Host "Deleting IIS site $iisSiteName"
            & $appcmd delete site /site.name:$iisSiteName | Out-Host
            if ($LASTEXITCODE -ne 0) {
                throw "Failed to delete IIS site '$iisSiteName'. appcmd.exe exit code: $LASTEXITCODE"
            }
        }
    }

    if (-not [string]::IsNullOrWhiteSpace($appPoolPrefix)) {
        $appPools = @(& $appcmd list apppool /text:name | Where-Object {
                $_.StartsWith($appPoolPrefix, [StringComparison]::OrdinalIgnoreCase)
            })
        foreach ($appPool in $appPools) {
            $foundAnything = $true
            Write-Host "Deleting IIS app pool $appPool"
            & $appcmd delete apppool /apppool.name:$appPool | Out-Host
            if ($LASTEXITCODE -ne 0) {
                throw "Failed to delete IIS app pool '$appPool'. appcmd.exe exit code: $LASTEXITCODE"
            }
        }
    }
}
else {
    Write-Warning "IIS appcmd.exe was not found. Skipping IIS cleanup."
}

if ($RemoveRuntimeFiles) {
    Write-Step 'Removing runtime folders'
    foreach ($directory in $runtimeDirectories) {
        if ($directory.IsShared) {
            Write-Host "Keeping shared folder $($directory.Path)"
            continue
        }

        if (Test-Path -LiteralPath $directory.Path) {
            $foundAnything = $true
        }
        Remove-ConfiguredDirectory -Path $directory.Path
    }
}

Write-Host ''
if (-not $foundAnything) {
    Write-Warning "Nothing was uninstalled: no service, IIS site, app pool or runtime folder from '$ConfigPath' was found on this computer. If OpenModulePlatform is installed here, run uninstall-hostagent-first.ps1 with -ConfigPath set to the host profile it was installed from."
    exit 1
}
Write-Host 'OpenModulePlatform local runtime uninstall completed.' -ForegroundColor Green
'@
Set-Content -LiteralPath (Join-Path $packageRoot 'uninstall-hostagent-first.ps1') -Value $uninstallScript -Encoding UTF8

$uninstallCmd = @'
@echo off
setlocal
set ROOT=%~dp0
powershell.exe -NoLogo -NoProfile -ExecutionPolicy Bypass -File "%ROOT%uninstall-hostagent-first.ps1"
endlocal
'@
Set-Content -LiteralPath (Join-Path $packageRoot 'uninstall-hostagent-first.cmd') -Value $uninstallCmd -Encoding ASCII

$uninstallCleanCmd = @'
@echo off
setlocal
set ROOT=%~dp0
powershell.exe -NoLogo -NoProfile -ExecutionPolicy Bypass -File "%ROOT%uninstall-hostagent-first.ps1" -RemoveRuntimeFiles
endlocal
'@
Set-Content -LiteralPath (Join-Path $packageRoot 'uninstall-hostagent-first-clean.cmd') -Value $uninstallCleanCmd -Encoding ASCII

$manifest = [ordered]@{
    schema = 'OpenModulePlatform.HostAgentFirstPackage.v1'
    createdUtc = [DateTime]::UtcNow.ToString('o')
    version = $Version
    repository = [ordered]@{
        key = [string]$componentManifest.repositoryKey
        version = [string]$componentManifest.repositoryVersion
    }
    openDocViewerVersion = $openDocViewerVersion
    bootstrapConfig = 'configs/bootstrap.local.sample.json'
    bootstrapper = 'tools/OpenModulePlatform.Bootstrapper/OpenModulePlatform.Bootstrapper.exe'
    payloads = @($artifacts | ForEach-Object { $_.source })
    availableModuleDefinitions = @(
        Get-ChildItem -LiteralPath $availableModuleDefinitionsRoot -Filter '*.json' -File |
            Sort-Object Name |
            ForEach-Object { 'data/global/module-definitions/' + $_.Name }
    )
    availableArtifactPackages = @(
        Get-ChildItem -LiteralPath $availableArtifactsRoot -Filter '*.zip' -File |
            Sort-Object Name |
            ForEach-Object { 'data/global/artifacts/' + $_.Name }
    )
    availableHostConfigurations = @(
        Get-ChildItem -LiteralPath $availableHostConfigurationsRoot -File |
            Where-Object { $_.Extension -in @('.json', '.zip') } |
            Sort-Object Name |
            ForEach-Object { 'data/global/host-configs/' + $_.Name }
    )
    availableConfigOverlays = @(
        Get-ChildItem -LiteralPath $availableConfigOverlaysRoot -File |
            Where-Object { $_.Extension -in @('.json', '.zip') } |
            Sort-Object Name |
            ForEach-Object { 'data/global/config-overlays/' + $_.Name }
    )
}
$manifest | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $packageRoot 'manifest.json') -Encoding UTF8

Copy-RequiredFile -Source (Join-Path $RepositoryRoot 'docs\HOST_AGENT_FIRST_INSTALL.md') -Destination (Join-Path $packageRoot 'INSTALLATION.md')

if ($SkipZip) {
    if (Test-Path -LiteralPath $zipPath -PathType Leaf) {
        Remove-Item -LiteralPath $zipPath -Force
    }
}
else {
    Compress-PackageRootToZip -PackageRoot $packageRoot -Destination $zipPath
}

if (-not $KeepStaging) {
    Remove-Item -LiteralPath $buildRoot -Recurse -Force -ErrorAction SilentlyContinue
}

Write-Host ''
Write-Host 'OpenModulePlatform HostAgent-first package created.' -ForegroundColor Green
Write-Host "Package root: $packageRoot"
if ($SkipZip) {
    Write-Host 'Package zip:  skipped'
}
else {
    Write-Host "Package zip:  $zipPath"
}

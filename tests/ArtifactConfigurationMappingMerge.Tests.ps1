# Pester 6's 'Should -Be/-Throw' parameters are provided by the pinned
# Pester module (6.1.0), not by the inbox Pester 3.4.0 profile the compatibility
# rule measures against; suppress for the whole file, not per assertion.
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseCompatibleCommands', '',
    Justification = 'Pester 6 dialect: parameters come from the pinned Pester module, not the inbox 3.4.0 profile.')]
param()

# The B029-0 duplicate: build-repository-objects.ps1 concatenated the manifest
# artifactConfigurationFiles mappings and the -ArtifactConfigurationFile caller
# mappings, so a component whose manifest already mapped appsettings.json got a
# second manifest entry for it and ArtifactPackageExtractor threw on the
# duplicate at import. Merge-ComponentConfigurationMappings de-duplicates by
# normalized relative path with the caller mapping winning.

Describe 'Artifact configuration mapping merge' {
    BeforeAll {
        $scriptsRoot = Join-Path (Split-Path -Parent $PSScriptRoot) 'scripts\omp'
        $repositoryRoot = Split-Path -Parent $PSScriptRoot
        . (Join-Path $scriptsRoot 'runtime-configuration-files.ps1')
        $builderScript = Join-Path $scriptsRoot 'build-repository-objects.ps1'
        $builderAst = [System.Management.Automation.Language.Parser]::ParseFile($builderScript, [ref]$null, [ref]$null)
        $mergeDefinition = $builderAst.Find({ param($node)
            $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and
                $node.Name -eq 'Merge-ComponentConfigurationMappings'
        }, $true)
        if ($null -eq $mergeDefinition) {
            throw 'Merge-ComponentConfigurationMappings was not found in build-repository-objects.ps1.'
        }
        . ([scriptblock]::Create($mergeDefinition.Extent.Text))
        $guardDefinition = $builderAst.Find({ param($node)
            $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and
                $node.Name -eq 'Assert-ConfigurationMappingsHaveNoLiteralConnectionStrings'
        }, $true)
        . ([scriptblock]::Create($guardDefinition.Extent.Text))

        $packageScript = Join-Path (Split-Path -Parent $PSScriptRoot) 'scripts\deployment\new-omp-artifact-package.ps1'

        $placeholderManifest = '{ "ConnectionStrings": { "OmpDb": "{{Omp.Json.ConnectionStrings.OmpDb}}" }, "Title": "manifest" }'
        $placeholderCaller = '{ "ConnectionStrings": { "OmpDb": "{{Omp.Json.ConnectionStrings.OmpDb}}" }, "Title": "caller" }'
        $literalSettings = '{ "ConnectionStrings": { "OmpDb": "Data Source=localhost;Initial Catalog=OpenModulePlatform;Integrated Security=true;" } }'

        # The extractor side of the round-trip lives in the C# suite
        # (OpenModulePlatform.Installation.Tests references Artifacts): a
        # net10.0 assembly cannot load under Windows PowerShell 5.1, which
        # this suite also runs on.

        function New-MergeFakeRepository {
            param(
                [Parameter(Mandatory = $true)][string]$Root,
                [object[]]$ArtifactConfigurationFiles = @()
            )

            $null = New-Item -ItemType Directory -Path (Join-Path $Root 'artifacts') -Force
            $component = [ordered]@{
                componentKey = 'fake-web'
                moduleKey    = 'fake_module'
                appKey       = 'fake_app'
                packageType  = 'web-app'
                targetName   = 'fake-target'
                version      = '9.9.9'
            }
            if ($ArtifactConfigurationFiles.Count -gt 0) {
                $component.artifactConfigurationFiles = $ArtifactConfigurationFiles
            }

            $manifest = [ordered]@{
                manifestVersion   = 1
                repositoryKey     = 'fakerepo'
                repositoryVersion = '1.0.0'
                moduleDefinitions = @()
                components        = @($component)
            }
            ($manifest | ConvertTo-Json -Depth 6) |
                Set-Content -LiteralPath (Join-Path $Root 'omp-components.json') -Encoding UTF8
        }

        function Get-MergePackageManifest {
            param([Parameter(Mandatory = $true)][string]$PackagePath)

            Add-Type -AssemblyName System.IO.Compression.FileSystem
            $archive = [System.IO.Compression.ZipFile]::OpenRead($PackagePath)
            try {
                $entry = $archive.Entries | Where-Object {
                    [string]::Equals(
                        $_.FullName.Replace('\', '/'),
                        'omp-artifact-package.json',
                        [StringComparison]::OrdinalIgnoreCase)
                } | Select-Object -First 1
                if ($null -eq $entry) {
                    throw "Package manifest is missing from '$PackagePath'."
                }

                $reader = [System.IO.StreamReader]::new($entry.Open())
                try {
                    return ($reader.ReadToEnd() | ConvertFrom-Json)
                }
                finally {
                    $reader.Dispose()
                }
            }
            finally {
                $archive.Dispose()
            }
        }

        function Get-MergePackageEntryText {
            param(
                [Parameter(Mandatory = $true)][string]$PackagePath,
                [Parameter(Mandatory = $true)][string]$EntryName
            )

            Add-Type -AssemblyName System.IO.Compression.FileSystem
            $archive = [System.IO.Compression.ZipFile]::OpenRead($PackagePath)
            try {
                $entry = $archive.Entries | Where-Object {
                    [string]::Equals(
                        $_.FullName.Replace('\', '/'),
                        $EntryName.Replace('\', '/'),
                        [StringComparison]::OrdinalIgnoreCase)
                } | Select-Object -First 1
                if ($null -eq $entry) {
                    throw "Package entry '$EntryName' is missing from '$PackagePath'."
                }

                $reader = [System.IO.StreamReader]::new($entry.Open())
                try {
                    return $reader.ReadToEnd()
                }
                finally {
                    $reader.Dispose()
                }
            }
            finally {
                $archive.Dispose()
            }
        }

        function New-MergePackageLayout {
            param([Parameter(Mandatory = $true)][string]$Root)

            $manifestFile = Join-Path $Root 'manifest-appsettings.json'
            $callerFile = Join-Path $Root 'caller-appsettings.json'
            $manifestSite = Join-Path $Root 'manifest-site.json'
            $callerSite = Join-Path $Root 'caller-site.json'
            [System.IO.File]::WriteAllText($manifestFile, $placeholderManifest)
            [System.IO.File]::WriteAllText($callerFile, $placeholderCaller)
            [System.IO.File]::WriteAllText($manifestSite, $placeholderManifest)
            [System.IO.File]::WriteAllText($callerSite, $placeholderCaller)

            $payload = Join-Path $Root 'payload'
            $null = New-Item -ItemType Directory -Path $payload -Force
            [System.IO.File]::WriteAllText((Join-Path $payload 'plugin.txt'), 'fixture')

            return [ordered]@{
                ManifestAppSettings = "appsettings.json=$manifestFile"
                CallerAppSettings   = "AppSettings.json=$callerFile"
                ManifestSite        = "config\site.json=$manifestSite"
                CallerSite          = "config/site.json=$callerSite"
            }
        }
    }

    BeforeEach {
        $tempRoot = Join-Path ([System.IO.Path]::GetTempPath()) ('omp-merge-test-' + [Guid]::NewGuid().ToString('N'))
        $null = New-Item -ItemType Directory -Path $tempRoot -Force
    }

    AfterEach {
        if (Test-Path -LiteralPath $tempRoot -PathType Container) {
            Remove-Item -LiteralPath $tempRoot -Recurse -Force
        }
    }

    It 'Replaces the manifest mapping with the caller mapping for the same path, keeping order stable' {
        $layout = New-MergePackageLayout -Root $tempRoot
        $merged = Merge-ComponentConfigurationMappings `
            -ComponentKey 'fake-web' `
            -ManifestMappings @($layout.ManifestAppSettings, 'other.json=C:\x\other.json') `
            -CallerMappings @($layout.CallerAppSettings)

        $merged.Count | Should -Be 2
        $merged[0] | Should -Be $layout.CallerAppSettings
        $merged[1] | Should -Be 'other.json=C:\x\other.json'
    }

    It 'Treats case and slash variants as the same relative path' {
        $layout = New-MergePackageLayout -Root $tempRoot
        $merged = Merge-ComponentConfigurationMappings `
            -ComponentKey 'fake-web' `
            -ManifestMappings @($layout.ManifestSite) `
            -CallerMappings @($layout.CallerSite)

        $merged.Count | Should -Be 1
        $merged[0] | Should -Be $layout.CallerSite
    }

    It 'Fails when the caller names the same normalized path twice' {
        $layout = New-MergePackageLayout -Root $tempRoot
        $message = ''
        try {
            Merge-ComponentConfigurationMappings `
                -ComponentKey 'fake-web' `
                -ManifestMappings @() `
                -CallerMappings @($layout.CallerAppSettings, $layout.ManifestAppSettings) | Out-Null
        }
        catch {
            $message = $_.Exception.Message
        }

        $message | Should -Match "component 'fake-web'"
        $message | Should -Match 'appsettings\.json'
    }

    It 'Fails when the manifest names the same normalized path twice' {
        $layout = New-MergePackageLayout -Root $tempRoot
        $message = ''
        try {
            Merge-ComponentConfigurationMappings `
                -ComponentKey 'fake-web' `
                -ManifestMappings @($layout.ManifestAppSettings, $layout.CallerAppSettings) `
                -CallerMappings @() | Out-Null
        }
        catch {
            $message = $_.Exception.Message
        }

        $message | Should -Match "component 'fake-web'"
        $message | Should -Match 'appsettings\.json'
    }

    It 'Names the component when a <Source> mapping uses the path <Path>' -ForEach @(
        @{ Source = 'manifest'; Path = './config/site.json' }
        @{ Source = 'caller'; Path = './config/site.json' }
        @{ Source = 'caller'; Path = 'config\..\site.json' }
        @{ Source = 'caller'; Path = 'C:\config\site.json' }
    ) {
        $mappings = @{ ManifestMappings = @('config/site.json=C:\x\site.json'); CallerMappings = @() }
        $mappings["$($Source)Mappings"] = @("$Path=C:\y\site.json")

        { Merge-ComponentConfigurationMappings -ComponentKey 'fake-web' @mappings } |
            Should -Throw "*component 'fake-web'*must stay inside the package*"
    }

    It 'Builds one package entry from merged mappings and the extractor reads back the caller content' {
        $layout = New-MergePackageLayout -Root $tempRoot
        $merged = Merge-ComponentConfigurationMappings `
            -ComponentKey 'fake-web' `
            -ManifestMappings @($layout.ManifestAppSettings, $layout.ManifestSite) `
            -CallerMappings @($layout.CallerAppSettings, $layout.CallerSite)

        { Assert-ConfigurationMappingsHaveNoLiteralConnectionStrings -ComponentKey 'fake-web' -Mappings $merged } |
            Should -Not -Throw

        $zipPath = Join-Path $tempRoot 'merged.zip'
        & $packageScript `
            -ModuleKey 'fake_module' `
            -AppKey 'fake_app' `
            -PackageType 'web-app' `
            -TargetName 'fake-target' `
            -Version '9.9.9' `
            -PayloadPath (Join-Path $tempRoot 'payload') `
            -OutputPath $zipPath `
            -ConfigurationFile $merged | Out-Null

        $manifest = Get-MergePackageManifest -PackagePath $zipPath
        @($manifest.configurationFiles).Count | Should -Be 2
        @($manifest.configurationFiles | ForEach-Object { $_.relativePath }) | Should -Be @('AppSettings.json', 'config/site.json')

        # One manifest entry per normalized path, each carrying the caller
        # content; the C# suite proves the extractor reads this shape back.
        $sources = @($manifest.configurationFiles | ForEach-Object { $_.source })
        $sources.Count | Should -Be 2
        Get-MergePackageEntryText -PackagePath $zipPath -EntryName $sources[0] | Should -Be $placeholderCaller
        Get-MergePackageEntryText -PackagePath $zipPath -EntryName $sources[1] | Should -Be $placeholderCaller
    }

    It 'Keeps both manifest entries for the raw concatenation' {
        # Documents the pre-fix shape: two entries for one normalized path.
        # The C# suite proves the extractor rejects a package shaped this way.
        $layout = New-MergePackageLayout -Root $tempRoot
        $concatenated = @($layout.ManifestAppSettings, $layout.CallerAppSettings)

        $zipPath = Join-Path $tempRoot 'concatenated.zip'
        & $packageScript `
            -ModuleKey 'fake_module' `
            -AppKey 'fake_app' `
            -PackageType 'web-app' `
            -TargetName 'fake-target' `
            -Version '9.9.9' `
            -PayloadPath (Join-Path $tempRoot 'payload') `
            -OutputPath $zipPath `
            -ConfigurationFile $concatenated | Out-Null

        $manifest = Get-MergePackageManifest -PackagePath $zipPath
        @($manifest.configurationFiles).Count | Should -Be 2
    }

    It 'Passes the full builder when the caller overrides a manifest literal with a clean file' {
        $repo = Join-Path $tempRoot 'repo'
        $manifestFile = Join-Path $tempRoot 'manifest-appsettings.json'
        [System.IO.File]::WriteAllText($manifestFile, $literalSettings)
        $null = New-Item -ItemType Directory -Path (Join-Path $repo 'Packaging') -Force
        Copy-Item -LiteralPath $manifestFile -Destination (Join-Path $repo 'Packaging\appsettings.json') -Force
        New-MergeFakeRepository -Root $repo -ArtifactConfigurationFiles @(
            [ordered]@{ relativePath = 'appsettings.json'; sourcePath = 'Packaging/appsettings.json' })

        $callerFile = Join-Path $tempRoot 'caller-appsettings.json'
        [System.IO.File]::WriteAllText($callerFile, $placeholderCaller)

        { & $builderScript -RepositoryRoot $repo -OmpRepositoryRoot $repositoryRoot -AllComponents `
                -OutputRoot (Join-Path $tempRoot 'out') `
                -ArtifactConfigurationFile "fake-web:appsettings.json=$callerFile" 3>$null } |
            Should -Not -Throw
    }

    It 'Fails the full builder when the caller file sets a literal connection string' {
        $repo = Join-Path $tempRoot 'repo'
        New-MergeFakeRepository -Root $repo
        $callerFile = Join-Path $tempRoot 'caller-appsettings.json'
        [System.IO.File]::WriteAllText($callerFile, $literalSettings)

        { & $builderScript -RepositoryRoot $repo -OmpRepositoryRoot $repositoryRoot -AllComponents `
                -OutputRoot (Join-Path $tempRoot 'out') `
                -ArtifactConfigurationFile "fake-web:appsettings.json=$callerFile" 3>$null } |
            Should -Throw -ExpectedMessage "*component 'fake-web'*literal connection string*"
    }
}


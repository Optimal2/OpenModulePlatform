# Pester 6's 'Should -Be/-Match' parameters are provided by the pinned Pester
# module (6.1.0), not by the inbox Pester 3.4.0 profile the compatibility rule
# measures against; suppress for the whole file, not per assertion.
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseCompatibleCommands', '',
    Justification = 'Pester 6 dialect: parameters come from the pinned Pester module, not the inbox 3.4.0 profile.')]
param()

# Exports a synthetic repository with the real exporter, object builder and
# module definition validator. The SQL guard and the version validator are
# stubs, so no .NET build runs.

Describe 'export-universal-package.ps1 gates' {
    BeforeAll {
        . (Join-Path $PSScriptRoot 'Universal-Package-Provenance.TestHelpers.ps1')
        . (Join-Path $PSScriptRoot 'Validate-ModuleDefinitions.TestHelpers.ps1')

        function New-ExportRepository {
            param(
                [string[]]$RequiredTables = @('First', 'Second'),
                [switch]$WithoutObjects
            )

            $root = Join-Path $TestDrive ([Guid]::NewGuid().ToString('N'))
            New-ModuleDefinitionFixture -RootPath $root -RequiredTables $RequiredTables
            [System.IO.File]::WriteAllText((Join-Path $root 'omp-components.json'), @'
{
  "manifestVersion": 1,
  "repositoryKey": "export-gates",
  "repositoryVersion": "1.0.0",
  "moduleDefinitions": [
    { "moduleKey": "sample", "definitionVersion": "1.0.0", "path": "sample.module-definition.json" }
  ],
  "components": []
}
'@)
            if ($WithoutObjects) {
                [System.IO.File]::WriteAllText((Join-Path $root 'omp-components.json'),
                    '{ "manifestVersion": 1, "repositoryKey": "export-gates", "repositoryVersion": "1.0.0", "moduleDefinitions": [], "components": [] }')
            }

            $scriptsRoot = Join-Path $root 'scripts\omp'
            $null = New-Item -ItemType Directory -Path $scriptsRoot -Force
            foreach ($name in @(
                    'build-universal-package.ps1',
                    'export-universal-package.ps1',
                    'build-repository-objects.ps1',
                    'runtime-configuration-files.ps1',
                    'source-provenance.ps1',
                    'validate-module-definitions.ps1')) {
                Copy-Item -LiteralPath (Join-Path $script:RepoRoot "scripts\omp\$name") -Destination $scriptsRoot
            }
            [System.IO.File]::WriteAllText((Join-Path $scriptsRoot 'Test-ModuleSqlGuards.ps1'),
                'param([string[]]$Path, [string]$RepositoryRoot, [switch]$NoBuild) $global:LASTEXITCODE = 0')
            [System.IO.File]::WriteAllText((Join-Path $scriptsRoot 'validate-component-versions.ps1'), 'exit 0')

            foreach ($arguments in @(
                    @('init', '-q'),
                    @('config', 'core.autocrlf', 'false'),
                    @('add', '-A'),
                    @('-c', 'user.name=Export Fixture', '-c', 'user.email=export-fixture@example.local',
                        '-c', 'commit.gpgsign=false', 'commit', '-q', '-m', 'fixture baseline'))) {
                $null = Invoke-ProvenanceGit -Root $root -Arguments $arguments
            }

            return $root
        }

        function New-HostProfile {
            param([string]$TargetHostProfile = '')

            $folder = Join-Path $TestDrive ('profile-' + [Guid]::NewGuid().ToString('N'))
            $null = New-Item -ItemType Directory -Path $folder -Force
            [System.IO.File]::WriteAllText((Join-Path $folder 'overlay.json'),
                '{ "hostKey": "test-host.example.com", "overlayVersion": "1.0.0" }')
            $hostProfile = [ordered]@{ configOverlayFiles = @('overlay.json') }
            if (-not [string]::IsNullOrEmpty($TargetHostProfile)) {
                $hostProfile.targetHostProfile = $TargetHostProfile
            }

            $path = Join-Path $folder 'profile.json'
            [System.IO.File]::WriteAllText($path, ($hostProfile | ConvertTo-Json -Depth 4))
            return $path
        }

        function Invoke-RepositoryExport {
            param(
                [Parameter(Mandatory = $true)][string]$Root,
                [hashtable]$ExtraArguments = @{},
                [string]$OutputFolder = $TestDrive
            )

            $packagePath = Join-Path $OutputFolder ([Guid]::NewGuid().ToString('N') + '.zip')
            $message = ''
            try {
                & (Join-Path $Root 'scripts\omp\export-universal-package.ps1') `
                    -RepositoryRoot $Root `
                    -OmpRepositoryRoot $script:RepoRoot `
                    -OutputPath $packagePath `
                    @ExtraArguments 3>$null 6>$null | Out-Null
            }
            catch {
                $message = $_.Exception.Message
            }

            return [pscustomobject]@{ Message = $message; PackagePath = $packagePath }
        }
    }

    It 'Exports a valid repository as a global package' {
        $result = Invoke-RepositoryExport -Root (New-ExportRepository)

        $result.Message | Should -BeNullOrEmpty
        $manifest = Read-UniversalManifest -PackagePath $result.PackagePath
        $manifest.targetHostProfile | Should -BeNullOrEmpty
        @($manifest.items | ForEach-Object { $_.path }) | Should -Be @('module-definitions/sample.module-definition.json')
    }

    It 'Does not count its own earlier package as a source change' {
        $root = New-ExportRepository
        # A folder name outside ASCII, written so that this file needs no byte order mark.
        $folder = Join-Path $root ('out\p' + [char]0xE5 + [char]0xE4 + [char]0xF6)
        $first = Invoke-RepositoryExport -Root $root -OutputFolder $folder
        $first.Message | Should -BeNullOrEmpty

        $second = Invoke-RepositoryExport -Root $root -OutputFolder $folder

        $second.Message | Should -BeNullOrEmpty
        (Read-UniversalManifest -PackagePath $second.PackagePath).sourceDirty | Should -BeFalse
        $first.PackagePath | Should -Exist
    }

    It 'Still counts <Name> in the package folder as a source change' -ForEach @(
        @{ Name = 'a text file'; File = 'notes.txt' }
        @{ Name = 'a zip that is not a package'; File = 'other.zip' }
        @{ Name = 'a package from another repository'; File = 'foreign.zip'; Manifest = '{ "objectType": "universal-module-package", "sourceRepositoryKey": "another", "items": [ { "path": "data.json" } ] }' }
        @{ Name = 'a package with files its manifest does not list'; File = 'changed.zip'; Manifest = '{ "objectType": "universal-module-package", "sourceRepositoryKey": "export-gates", "items": [ { "path": "other.json" } ] }' }
        @{ Name = 'a zip with only a package manifest'; File = 'empty.zip'; Manifest = '{ "objectType": "universal-module-package", "sourceRepositoryKey": "export-gates" }'; NoData = $true }
    ) {
        $root = New-ExportRepository
        $folder = Join-Path $root 'out'
        $null = New-Item -ItemType Directory -Path $folder
        $path = Join-Path $folder $File
        if ($Manifest) {
            Add-Type -AssemblyName System.IO.Compression
            Add-Type -AssemblyName System.IO.Compression.FileSystem
            $archive = [System.IO.Compression.ZipFile]::Open($path, [System.IO.Compression.ZipArchiveMode]::Create)
            try {
                $writer = [System.IO.StreamWriter]::new($archive.CreateEntry('omp-universal-package.json').Open())
                try { $writer.Write($Manifest) } finally { $writer.Dispose() }
                if (-not $NoData) { $null = $archive.CreateEntry('data.json') }
            }
            finally { $archive.Dispose() }
        }
        else {
            [System.IO.File]::WriteAllText($path, 'content')
        }

        $result = Invoke-RepositoryExport -Root $root -OutputFolder $folder

        $result.Message | Should -Match 'dirty source tree'
        $result.Message | Should -Match ([regex]::Escape("untracked: out/$File"))
    }

    It 'Still counts an own package outside the package folder, or in a folder with tracked files, as a source change' {
        $root = New-ExportRepository
        (Invoke-RepositoryExport -Root $root -OutputFolder (Join-Path $root 'out')).Message | Should -BeNullOrEmpty
        (Invoke-RepositoryExport -Root $root -OutputFolder (Join-Path $root 'elsewhere')).Message | Should -Match 'untracked: out/'

        $web = New-ExportRepository
        # Another project may publish everything under such a folder.
        # Windows accepts the folder name in another case.
        $folder = Join-Path $web 'TOOLS\packages'
        $null = New-Item -ItemType Directory -Path (Join-Path $web 'tools')
        [System.IO.File]::WriteAllText((Join-Path $web 'tools\readme.txt'), 'published')
        $null = Invoke-ProvenanceGit -Root $web -Arguments @('add', '-A')
        $null = Invoke-ProvenanceGit -Root $web -Arguments @('-c', 'user.name=Export Fixture', '-c', 'user.email=export-fixture@example.local',
            '-c', 'commit.gpgsign=false', 'commit', '-q', '-m', 'add a tracked file')
        (Invoke-RepositoryExport -Root $web -OutputFolder $folder).Message | Should -BeNullOrEmpty
        (Invoke-RepositoryExport -Root $web -OutputFolder $folder).Message | Should -Match 'untracked: tools/packages/'

        $atRoot = New-ExportRepository
        (Invoke-RepositoryExport -Root $atRoot -OutputFolder $atRoot).Message | Should -BeNullOrEmpty
        (Invoke-RepositoryExport -Root $atRoot -OutputFolder $atRoot).Message | Should -Match 'untracked: [^/]+\.zip'
    }

    It 'Refuses to write a package without any objects' {
        $result = Invoke-RepositoryExport -Root (New-ExportRepository -WithoutObjects)

        $result.Message | Should -Match 'No portable objects'
        Test-Path -LiteralPath $result.PackagePath | Should -BeFalse
    }

    It 'Refuses a definition whose setup creates an undeclared table' {
        $result = Invoke-RepositoryExport -Root (New-ExportRepository -RequiredTables First)

        $result.Message | Should -Match 'Module definition validation failed'
        Test-Path -LiteralPath $result.PackagePath | Should -BeFalse
    }

    It 'Refuses a host profile that names no target' {
        $result = Invoke-RepositoryExport -Root (New-ExportRepository) -ExtraArguments @{
            HostProfilePath = New-HostProfile
        }

        $result.Message | Should -Match 'targetHostProfile'
        Test-Path -LiteralPath $result.PackagePath | Should -BeFalse
    }

    It 'Stamps the target and includes host objects when it comes from the <Source>' -TestCases @(
        @{ Source = 'profile' }
        @{ Source = 'parameter' }
    ) {
        param($Source)
        if ($Source -eq 'profile') {
            $extra = @{ HostProfilePath = New-HostProfile -TargetHostProfile 'synthetic-target' }
        }
        else {
            $extra = @{ HostProfilePath = New-HostProfile; TargetHostProfile = 'synthetic-target' }
        }

        $result = Invoke-RepositoryExport -Root (New-ExportRepository) -ExtraArguments $extra

        $result.Message | Should -BeNullOrEmpty
        $manifest = Read-UniversalManifest -PackagePath $result.PackagePath
        $manifest.targetHostProfile | Should -Be 'synthetic-target'
        @($manifest.items | ForEach-Object { $_.path }) | Should -Contain 'config-overlays/overlay.json'
    }

    It 'Names the package after the target in the host profile' {
        $root = New-ExportRepository
        $outputDirectory = Join-Path $TestDrive ([Guid]::NewGuid().ToString('N'))

        & (Join-Path $root 'scripts\omp\build-universal-package.ps1') `
            -RepositoryRoot $root `
            -OmpRepositoryRoot $script:RepoRoot `
            -OutputDirectory $outputDirectory `
            -HostProfilePath (New-HostProfile -TargetHostProfile 'synthetic-target') 3>$null 6>$null | Out-Null

        Test-Path -LiteralPath (Join-Path $outputDirectory 'export-gates__synthetic-target__1.0.0.zip') -PathType Leaf |
            Should -BeTrue
    }
}

[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseCompatibleCommands', '',
    Justification = 'Assertions use the repository-pinned Pester 6.1.0 module.')]
param()

Describe 'Version bump checks require a strict System.Version increase' {
    BeforeAll {
        . (Join-Path $PSScriptRoot 'Validate-ComponentVersions.TestHelpers.ps1')
        $script:baseTemplate = New-ValidatorBaseTemplate
        $script:cascadeTemplate = New-ValidatorCascadeTemplate

        function Set-ManifestVersions {
            param(
                [Parameter(Mandatory = $true)][string]$RootPath,
                [Parameter(Mandatory = $false)][string]$ComponentVersion = '',
                [Parameter(Mandatory = $false)][string]$RepositoryVersion = '',
                [Parameter(Mandatory = $false)][string]$ModuleDefinitionVersion = '',
                [Parameter(Mandatory = $false)][string]$MinimumModuleVersion = ''
            )

            $manifestPath = Join-Path $RootPath 'omp-components.json'
            $manifest = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
            if (-not [string]::IsNullOrWhiteSpace($ComponentVersion)) {
                $manifest.components[0].version = $ComponentVersion
            }
            if (-not [string]::IsNullOrWhiteSpace($RepositoryVersion)) {
                $manifest.repositoryVersion = $RepositoryVersion
            }
            if (-not [string]::IsNullOrWhiteSpace($ModuleDefinitionVersion)) {
                $manifest.moduleDefinitions[0].definitionVersion = $ModuleDefinitionVersion
            }
            if (-not [string]::IsNullOrWhiteSpace($MinimumModuleVersion)) {
                $manifest.components[0].minModuleDefinitionVersion = $MinimumModuleVersion
            }
            [System.IO.File]::WriteAllText($manifestPath, ($manifest | ConvertTo-Json -Depth 10), [System.Text.Encoding]::UTF8)
        }

        function Set-DefinitionVersion {
            param(
                [Parameter(Mandatory = $true)][string]$RootPath,
                [Parameter(Mandatory = $true)][string]$Version
            )

            $definitionPath = Join-Path $RootPath 'TestModule\test.module-definition.json'
            $definition = Get-Content -LiteralPath $definitionPath -Raw -Encoding UTF8 | ConvertFrom-Json
            $definition.definitionVersion = $Version
            [System.IO.File]::WriteAllText($definitionPath, ($definition | ConvertTo-Json -Depth 10), [System.Text.Encoding]::UTF8)
        }

        function Add-ComponentSourceChange {
            param([Parameter(Mandatory = $true)][string]$RootPath)

            [System.IO.File]::WriteAllText((Join-Path $RootPath 'TestApp\Changed.cs'), 'public sealed class Changed { }', [System.Text.Encoding]::UTF8)
        }

        function Complete-ValidatorCommit {
            param(
                [Parameter(Mandatory = $true)][string]$RootPath,
                [Parameter(Mandatory = $true)][string]$Message
            )

            & git -C $RootPath add -A
            if ($LASTEXITCODE -ne 0) { throw 'git add failed.' }
            & git -C $RootPath commit -m $Message --quiet
            if ($LASTEXITCODE -ne 0) { throw 'git commit failed.' }
        }
    }

    BeforeEach {
        $script:repoRoot = Join-Path ([System.IO.Path]::GetTempPath()) ([Guid]::NewGuid().ToString('N'))
    }

    AfterEach {
        Remove-TemporaryTestRepository -RootPath $script:repoRoot
    }

    AfterAll {
        Remove-ValidatorTemplate -Template $script:baseTemplate
        Remove-ValidatorTemplate -Template $script:cascadeTemplate
    }

    It 'Rejects a source change on a branch whose fork version is below the origin/main tip' {
        $validatorPath = Copy-ValidatorBaseRepo -Template $script:baseTemplate -RootPath $script:repoRoot
        $forkCommit = (& git -C $script:repoRoot rev-parse HEAD).Trim()

        Set-ManifestVersions -RootPath $script:repoRoot -ComponentVersion '1.0.1' -RepositoryVersion '1.0.1'
        Complete-ValidatorCommit -RootPath $script:repoRoot -Message 'Advance the base tip'
        $baseTip = (& git -C $script:repoRoot rev-parse HEAD).Trim()
        & git -C $script:repoRoot branch stale $forkCommit
        if ($LASTEXITCODE -ne 0) { throw 'git branch failed.' }
        & git -C $script:repoRoot update-ref refs/remotes/origin/main $baseTip
        if ($LASTEXITCODE -ne 0) { throw 'git update-ref failed.' }
        & git -C $script:repoRoot checkout --quiet stale
        if ($LASTEXITCODE -ne 0) { throw 'git checkout failed.' }

        Add-ComponentSourceChange -RootPath $script:repoRoot
        Complete-ValidatorCommit -RootPath $script:repoRoot -Message 'Change source without rebasing or bumping'

        $result = Invoke-ValidatorWithOutput -ValidatorPath $validatorPath

        $result.ExitCode | Should -Not -Be 0
        $result.Output | Should -Match "Component 'test_app' version must be strictly greater than the baseline version: baseline '1\.0\.1', current '1\.0\.0'"
    }

    It 'Rejects a lowered component version even when repositoryVersion increases' {
        $validatorPath = Copy-ValidatorBaseRepo -Template $script:baseTemplate -RootPath $script:repoRoot
        $baseCommit = $script:baseTemplate.HeadCommit
        Add-ComponentSourceChange -RootPath $script:repoRoot
        Set-ManifestVersions -RootPath $script:repoRoot -ComponentVersion '0.9.9' -RepositoryVersion '1.0.1'
        Complete-ValidatorCommit -RootPath $script:repoRoot -Message 'Lower the component version'

        $result = Invoke-ValidatorWithOutput -ValidatorPath $validatorPath -BaseCommit $baseCommit

        $result.ExitCode | Should -Not -Be 0
        $result.Output | Should -Match "Component 'test_app' version must be strictly greater than the baseline version: baseline '1\.0\.0', current '0\.9\.9'"
    }

    It 'Rejects a lowered repositoryVersion even when the component version increases' {
        $validatorPath = Copy-ValidatorBaseRepo -Template $script:baseTemplate -RootPath $script:repoRoot
        $baseCommit = $script:baseTemplate.HeadCommit
        Add-ComponentSourceChange -RootPath $script:repoRoot
        Set-ManifestVersions -RootPath $script:repoRoot -ComponentVersion '1.0.1' -RepositoryVersion '0.9.9'
        Complete-ValidatorCommit -RootPath $script:repoRoot -Message 'Lower the repository version'

        $result = Invoke-ValidatorWithOutput -ValidatorPath $validatorPath -BaseCommit $baseCommit

        $result.ExitCode | Should -Not -Be 0
        $result.Output | Should -Match "repositoryVersion must be strictly greater than the baseline version: baseline '1\.0\.0', current '0\.9\.9'"
    }

    It 'Rejects lowered manifest and module-definition versions after SQL changes' {
        $validatorPath = Copy-ValidatorBaseRepo -Template $script:baseTemplate -RootPath $script:repoRoot
        $baseCommit = $script:baseTemplate.HeadCommit
        [System.IO.File]::WriteAllText((Join-Path $script:repoRoot 'TestModule\sql\init.sql'), 'SELECT 2;', [System.Text.Encoding]::UTF8)
        Set-DefinitionVersion -RootPath $script:repoRoot -Version '0.9.9'
        Set-ManifestVersions -RootPath $script:repoRoot -ModuleDefinitionVersion '0.9.9' -MinimumModuleVersion '0.9.9'
        Complete-ValidatorCommit -RootPath $script:repoRoot -Message 'Lower the module definition version'

        $result = Invoke-ValidatorWithOutput -ValidatorPath $validatorPath -BaseCommit $baseCommit

        $result.ExitCode | Should -Not -Be 0
        $result.Output | Should -Match "Manifest definitionVersion for module 'test_module' must be strictly greater than the baseline version: baseline '1\.0\.0', current '0\.9\.9'"
        $result.Output | Should -Match "Definition version for 'TestModule/test\.module-definition\.json' must be strictly greater than the baseline version: baseline '1\.0\.0', current '0\.9\.9'"
    }

    It 'Fails closed when a baseline version cannot be parsed' {
        $validatorPath = Copy-ValidatorBaseRepo -Template $script:baseTemplate -RootPath $script:repoRoot
        Set-ManifestVersions -RootPath $script:repoRoot -ComponentVersion 'invalid-base' -RepositoryVersion 'invalid-base'
        Complete-ValidatorCommit -RootPath $script:repoRoot -Message 'Create an invalid baseline'
        $baseCommit = (& git -C $script:repoRoot rev-parse HEAD).Trim()

        Add-ComponentSourceChange -RootPath $script:repoRoot
        Set-ManifestVersions -RootPath $script:repoRoot -ComponentVersion '1.0.0' -RepositoryVersion '1.0.0'
        Complete-ValidatorCommit -RootPath $script:repoRoot -Message 'Repair versions and change source'

        $result = Invoke-ValidatorWithOutput -ValidatorPath $validatorPath -BaseCommit $baseCommit

        $result.ExitCode | Should -Not -Be 0
        $result.Output | Should -Match "could not be compared as \[System\.Version\]: baseline 'invalid-base', current '1\.0\.0'"
    }

    It 'Rejects a lowered shared-project consumer version' {
        $repo = Copy-ValidatorCascadeRepo -Template $script:cascadeTemplate -RootPath $script:repoRoot
        Write-AndCommitTestFile -RootPath $script:repoRoot -Path (Join-Path $repo.SharedDirectory 'Shared.cs') -Content 'class Shared { int value; }'
        Set-ManifestVersions -RootPath $script:repoRoot -ComponentVersion '0.9.9' -RepositoryVersion '1.0.1'
        Complete-ValidatorCommit -RootPath $script:repoRoot -Message 'Lower the shared-project consumer version'

        $result = Invoke-ValidatorWithOutput -ValidatorPath $repo.ValidatorPath -BaseCommit $repo.BaseCommit

        $result.ExitCode | Should -Not -Be 0
        $result.Output | Should -Match "Component 'test_app' version must be strictly greater than the baseline version: baseline '1\.0\.0', current '0\.9\.9'"
    }

    It 'Accepts strictly greater component and repository versions for a source change' {
        $validatorPath = Copy-ValidatorBaseRepo -Template $script:baseTemplate -RootPath $script:repoRoot
        $baseCommit = $script:baseTemplate.HeadCommit
        Add-ComponentSourceChange -RootPath $script:repoRoot
        Set-ManifestVersions -RootPath $script:repoRoot -ComponentVersion '1.0.1' -RepositoryVersion '1.0.1'
        Complete-ValidatorCommit -RootPath $script:repoRoot -Message 'Bump versions with the source change'

        $result = Invoke-ValidatorWithOutput -ValidatorPath $validatorPath -BaseCommit $baseCommit

        $result.ExitCode | Should -Be 0
    }
}

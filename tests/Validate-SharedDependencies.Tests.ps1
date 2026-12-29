[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseCompatibleCommands', '',
    Justification = 'Assertions use the repository-pinned Pester 6.1.0 module.')]
param()

Describe 'Check 14 ties a re-recorded treeId to the consumer bumps' {
    BeforeAll {
        . (Join-Path $PSScriptRoot 'Universal-Package-Provenance.TestHelpers.ps1')
        $script:validator = Join-Path $script:RepoRoot 'scripts\omp\validate-shared-dependencies.ps1'

        function Get-SharedTreeId {
            return ((Invoke-ProvenanceGit -Root $script:sibling.Root -Arguments @('rev-parse', 'HEAD:SharedProject')) -join '').Trim()
        }

        function Set-SharedSource {
            param([Parameter(Mandatory = $true)][string]$Content)
            $path = Join-Path $script:sibling.Root 'SharedProject/shared.txt'
            $null = New-Item -ItemType Directory -Path (Split-Path -Parent $path) -Force
            [System.IO.File]::WriteAllText($path, $Content)
            $null = Invoke-ProvenanceGit -Root $script:sibling.Root -Arguments @('add', '-A')
            $null = Invoke-ProvenanceGit -Root $script:sibling.Root -Arguments @('commit', '-q', '-m', 'shared change')
        }

        function Set-ConsumerManifest {
            param(
                [Parameter(Mandatory = $true)][string]$TreeId,
                [Parameter(Mandatory = $true)][string]$Version
            )
            $text = @'
{
  "repositoryVersion": "1.0.0",
  "sharedDependencies": [
    {
      "repositoryPathHint": "../unused",
      "projectPath": "SharedProject",
      "treeId": "TREE_ID",
      "consumers": [ "consumer-app" ]
    }
  ],
  "components": [
    { "componentKey": "consumer-app", "version": "APP_VERSION" }
  ]
}
'@
            [System.IO.File]::WriteAllText($script:manifestPath, $text.Replace('TREE_ID', $TreeId).Replace('APP_VERSION', $Version))
        }

        function Invoke-Check14 {
            param(
                [string]$BaseCommit = 'HEAD',
                [switch]$Update
            )
            $arguments = @(
                '-ConsumerRepositoryRoot', $script:consumer.Root,
                '-OpenModulePlatformRoot', $script:sibling.Root,
                '-BaseCommit', $BaseCommit,
                '-Strict')
            if ($Update) {
                $arguments += '-UpdateSharedDependencies'
            }
            return Invoke-ChildScript -ScriptPath $script:validator -Arguments $arguments
        }

        $script:siblingTemplate = New-ProvenanceRepo
        $script:consumerTemplate = New-ProvenanceRepo
    }

    BeforeEach {
        # Baseline: the consumer is at 1.0.0 and has recorded the sibling's first
        # tree. The sibling then moves on.
        $script:sibling = Copy-ProvenanceRepo -Template $script:siblingTemplate
        $script:consumer = Copy-ProvenanceRepo -Template $script:consumerTemplate
        $script:manifestPath = Join-Path $script:consumer.Root 'omp-components.json'
        Set-SharedSource -Content 'first'
        $script:firstTreeId = Get-SharedTreeId
        Set-ConsumerManifest -TreeId $script:firstTreeId -Version '1.0.0'
        $null = Invoke-ProvenanceGit -Root $script:consumer.Root -Arguments @('add', '-A')
        $null = Invoke-ProvenanceGit -Root $script:consumer.Root -Arguments @('commit', '-q', '-m', 'consumer baseline')
        Set-SharedSource -Content 'second'
        $script:secondTreeId = Get-SharedTreeId
    }

    AfterEach {
        Remove-ProvenanceRepo -Repo $script:sibling
        Remove-ProvenanceRepo -Repo $script:consumer
    }

    AfterAll {
        Remove-ProvenanceTemplate -Template $script:siblingTemplate
        Remove-ProvenanceTemplate -Template $script:consumerTemplate
    }

    It 'Fails when the treeId was re-recorded but the consumer was not bumped' {
        Set-ConsumerManifest -TreeId $script:secondTreeId -Version '1.0.0'

        $result = Invoke-Check14

        $result.ExitCode | Should -Be 1
        ($result.Output -replace '\s+', '') | Should -Match "re-recordedsince'HEAD'.*'consumer-app'isstillat'1\.0\.0'"
    }

    It 'Does not write the treeId while the consumer bump is missing' {
        $before = [System.IO.File]::ReadAllText($script:manifestPath)

        $first = Invoke-Check14 -Update
        $second = Invoke-Check14

        $first.ExitCode | Should -Be 1
        $second.ExitCode | Should -Be 1
        [System.IO.File]::ReadAllText($script:manifestPath) | Should -BeExactly $before
    }

    It 'Re-records the treeId after the bump, and the next run passes' {
        Set-ConsumerManifest -TreeId $script:firstTreeId -Version '1.0.1'

        $update = Invoke-Check14 -Update
        $check = Invoke-Check14

        $update.ExitCode | Should -Be 0
        [System.IO.File]::ReadAllText($script:manifestPath).Contains($script:secondTreeId) | Should -BeTrue
        $check.ExitCode | Should -Be 0
    }

    It 'Re-records a treeId written with other spacing and keeps non-ASCII text' {
        # Build the letters from code points: 5.1 reads this file as ANSI.
        $name = 'Bl' + [char]0xE5 + 'b' + [char]0xE4 + 'r'
        Set-ConsumerManifest -TreeId $script:firstTreeId -Version '1.0.1'
        $text = [System.IO.File]::ReadAllText($script:manifestPath).
            Replace('"treeId": "', '"treeId" :  "').
            Replace('"version": "1.0.1"', '"version": "1.0.1", "displayName": "' + $name + '"')
        [System.IO.File]::WriteAllText($script:manifestPath, $text)

        $update = Invoke-Check14 -Update

        $update.ExitCode | Should -Be 0
        $expected = $text.Replace($script:firstTreeId, $script:secondTreeId)
        [System.IO.File]::ReadAllText($script:manifestPath) | Should -BeExactly $expected
    }

    It 'Fails instead of reporting an update when the treeId text cannot be found' {
        Set-ConsumerManifest -TreeId $script:firstTreeId -Version '1.0.1'
        $escaped = '\u' + ([int][char]$script:firstTreeId[0]).ToString('x4') + $script:firstTreeId.Substring(1)
        $text = [System.IO.File]::ReadAllText($script:manifestPath).Replace($script:firstTreeId, $escaped)
        [System.IO.File]::WriteAllText($script:manifestPath, $text)

        $update = Invoke-Check14 -Update

        $update.ExitCode | Should -Be 1
        ($update.Output -replace '\s+', '') | Should -Match 'couldnotbere-recorded'
        [System.IO.File]::ReadAllText($script:manifestPath) | Should -BeExactly $text
    }

    It 'Fails with the re-record instruction when the consumer is bumped but the treeId is old' {
        Set-ConsumerManifest -TreeId $script:firstTreeId -Version '1.0.1'

        $result = Invoke-Check14
        $output = $result.Output -replace '\s+', ''

        $result.ExitCode | Should -Be 1
        $output | Should -Match 'Re-recordwith'
        $output | Should -Not -Match 'nobaselineisavailable'
    }

    It 'Passes when nothing moved since the baseline' {
        Set-ConsumerManifest -TreeId $script:secondTreeId -Version '1.0.1'
        $null = Invoke-ProvenanceGit -Root $script:consumer.Root -Arguments @('add', '-A')
        $null = Invoke-ProvenanceGit -Root $script:consumer.Root -Arguments @('commit', '-q', '-m', 'bump and re-record')

        $result = Invoke-Check14

        $result.ExitCode | Should -Be 0
        ($result.Output -replace '\s+', '') | Should -Match 'isunchangedsincetherecordedstate'
    }

    It 'Accepts a dependency that the baseline does not declare yet' {
        $manifest = [System.IO.File]::ReadAllText($script:manifestPath)
        $undeclared = $manifest.Replace('"sharedDependencies"', '"formerDependencies"')
        [System.IO.File]::WriteAllText($script:manifestPath, $undeclared)
        $null = Invoke-ProvenanceGit -Root $script:consumer.Root -Arguments @('add', '-A')
        $null = Invoke-ProvenanceGit -Root $script:consumer.Root -Arguments @('commit', '-q', '-m', 'no dependencies')
        Set-ConsumerManifest -TreeId $script:secondTreeId -Version '1.0.0'

        (Invoke-Check14).ExitCode | Should -Be 0
    }
}

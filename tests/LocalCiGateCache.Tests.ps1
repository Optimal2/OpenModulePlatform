# Pester assertions are supplied by the repository's pinned module.
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseCompatibleCommands', '',
    Justification = 'Pester 6 assertions are provided by the pinned module.')]
param()

Describe 'Local CI gate cache stamp' {
    BeforeAll {
        $source = Split-Path -Parent $PSScriptRoot
        . (Join-Path $source 'scripts/omp/local-ci-gate-cache.ps1')

        function New-GateCacheFixture {
            param([Parameter(Mandatory = $true)][string]$Base)
            $root = Join-Path $Base ([Guid]::NewGuid().ToString('N'))
            $trxRoot = Join-Path $root 'TestResults/local-ci'
            $null = New-Item -ItemType Directory -Path $trxRoot -Force
            $trxPath = Join-Path $trxRoot 'Sample.Tests.trx'
            [System.IO.File]::WriteAllText($trxPath, '<TestRun><ResultSummary><Counters total="4" executed="4" passed="4" failed="0" /></ResultSummary></TestRun>')
            $steps = @()
            foreach ($name in (Get-LocalCiGateCacheRequiredSteps)) {
                $steps += [pscustomobject]@{ name = $name; result = 'PASS' }
            }
            $stampDir = Join-Path $root 'local-ci-pass'
            $stamp = Write-LocalCiGateStamp -StampDirectory $stampDir -StampName 'tree-sha baseline-sha' `
                -RepositoryRoot $root -TreeSha 'tree-sha' -BaselineSha 'baseline-sha' `
                -Steps $steps -TrxRoot $trxRoot -RunId 'run-id' -StartedUtc '2026-12-16T00:00:00.0000000Z'
            return [pscustomobject]@{ Root = $root; TrxRoot = $trxRoot; TrxPath = $trxPath; StampDir = $stampDir; Stamp = $stamp }
        }

        function New-GateCacheStamp {
            param($Stamp, [Parameter(Mandatory = $true)][string]$Path)
            ($Stamp | ConvertTo-Json -Compress -Depth 6) | Set-Content -LiteralPath $Path -Encoding ascii
        }

        function Read-GateCacheStamp {
            param([Parameter(Mandatory = $true)][string]$Path)
            return (Get-Content -LiteralPath $Path -Raw | ConvertFrom-Json)
        }

        function New-PassingGateCacheSteps {
            $steps = @()
            foreach ($name in (Get-LocalCiGateCacheRequiredSteps)) {
                $steps += [pscustomobject]@{ name = $name; result = 'PASS' }
            }
            return $steps
        }
    }

    It 'accepts a stamp written by a green run (cache hit)' {
        $fixture = New-GateCacheFixture -Base $TestDrive
        $verdict = Test-LocalCiGateStamp -StampPath $fixture.Stamp -ExpectedTreeSha 'tree-sha' -ExpectedBaselineSha 'baseline-sha' -RepositoryRoot $fixture.Root
        $verdict.Accepted | Should -BeTrue
    }

    It 'rejects an empty stamp (hand-made or legacy) and names why' {
        $fixture = New-GateCacheFixture -Base $TestDrive
        Set-Content -LiteralPath $fixture.Stamp -Value ''
        $verdict = Test-LocalCiGateStamp -StampPath $fixture.Stamp -ExpectedTreeSha 'tree-sha' -ExpectedBaselineSha 'baseline-sha' -RepositoryRoot $fixture.Root
        $verdict.Accepted | Should -BeFalse
        $verdict.Reason | Should -Match 'empty file'
    }

    It 'rejects a legacy timestamp-only stamp' {
        $fixture = New-GateCacheFixture -Base $TestDrive
        Set-Content -LiteralPath $fixture.Stamp -Value '2026-12-16T10:00:00.0000000+01:00'
        $verdict = Test-LocalCiGateStamp -StampPath $fixture.Stamp -ExpectedTreeSha 'tree-sha' -ExpectedBaselineSha 'baseline-sha' -RepositoryRoot $fixture.Root
        $verdict.Accepted | Should -BeFalse
    }

    It 'rejects a stamp whose recorded .trx SHA-256 differs from the file on disk' {
        $fixture = New-GateCacheFixture -Base $TestDrive
        [System.IO.File]::WriteAllText($fixture.TrxPath, '<TestRun><ResultSummary><Counters total="4" executed="4" passed="4" failed="0" /></ResultSummary></TestRun><!-- touched -->')
        $verdict = Test-LocalCiGateStamp -StampPath $fixture.Stamp -ExpectedTreeSha 'tree-sha' -ExpectedBaselineSha 'baseline-sha' -RepositoryRoot $fixture.Root
        $verdict.Accepted | Should -BeFalse
        $verdict.Reason | Should -Match 'changed since the stamped run'
    }

    It 'rejects a stamp whose recorded .trx counters no longer match' {
        $fixture = New-GateCacheFixture -Base $TestDrive
        $stamp = Read-GateCacheStamp -Path $fixture.Stamp
        $stamp.trx_files[0].failed = 1
        New-GateCacheStamp -Stamp $stamp -Path $fixture.Stamp
        $verdict = Test-LocalCiGateStamp -StampPath $fixture.Stamp -ExpectedTreeSha 'tree-sha' -ExpectedBaselineSha 'baseline-sha' -RepositoryRoot $fixture.Root
        $verdict.Accepted | Should -BeFalse
        $verdict.Reason | Should -Match 'counters no longer match'
    }

    It 'rejects a .trx that records failures even when every step is PASS' {
        $root = Join-Path $TestDrive ([Guid]::NewGuid().ToString('N'))
        $trxRoot = Join-Path $root 'TestResults/local-ci'
        $null = New-Item -ItemType Directory -Path $trxRoot -Force
        [System.IO.File]::WriteAllText((Join-Path $trxRoot 'Bad.trx'), '<TestRun><ResultSummary><Counters total="4" executed="4" passed="3" failed="1" /></ResultSummary></TestRun>')
        $stamp = Write-LocalCiGateStamp -StampDirectory (Join-Path $root 'local-ci-pass') -StampName 's' `
            -RepositoryRoot $root -TreeSha 't' -BaselineSha 'b' `
            -Steps (New-PassingGateCacheSteps) -TrxRoot $trxRoot -RunId 'r' -StartedUtc '2026-12-16T00:00:00.0000000Z'
        $verdict = Test-LocalCiGateStamp -StampPath $stamp -ExpectedTreeSha 't' -ExpectedBaselineSha 'b' -RepositoryRoot $root
        $verdict.Accepted | Should -BeFalse
        $verdict.Reason | Should -Match 'records failures'
    }

    It 'rejects a stamp with a FAIL step' {
        $fixture = New-GateCacheFixture -Base $TestDrive
        $stamp = Read-GateCacheStamp -Path $fixture.Stamp
        $stamp.steps[0].result = 'FAIL'
        New-GateCacheStamp -Stamp $stamp -Path $fixture.Stamp
        $verdict = Test-LocalCiGateStamp -StampPath $fixture.Stamp -ExpectedTreeSha 'tree-sha' -ExpectedBaselineSha 'baseline-sha' -RepositoryRoot $fixture.Root
        $verdict.Accepted | Should -BeFalse
        $verdict.Reason | Should -Match 'not PASS'
    }

    It 'rejects a stamp when the listed .trx file is missing' {
        $fixture = New-GateCacheFixture -Base $TestDrive
        Remove-Item -LiteralPath $fixture.TrxPath -Force
        $verdict = Test-LocalCiGateStamp -StampPath $fixture.Stamp -ExpectedTreeSha 'tree-sha' -ExpectedBaselineSha 'baseline-sha' -RepositoryRoot $fixture.Root
        $verdict.Accepted | Should -BeFalse
        $verdict.Reason | Should -Match 'missing'
    }

    It 'rejects a stamp for another tree or baseline' {
        $fixture = New-GateCacheFixture -Base $TestDrive
        $verdict = Test-LocalCiGateStamp -StampPath $fixture.Stamp -ExpectedTreeSha 'other-tree' -ExpectedBaselineSha 'baseline-sha' -RepositoryRoot $fixture.Root
        $verdict.Accepted | Should -BeFalse
        $verdict = Test-LocalCiGateStamp -StampPath $fixture.Stamp -ExpectedTreeSha 'tree-sha' -ExpectedBaselineSha 'other-baseline' -RepositoryRoot $fixture.Root
        $verdict.Accepted | Should -BeFalse
        $verdict.Reason | Should -Match 'baseline'
    }

    It 'rejects a stamp missing a required field' {
        $fixture = New-GateCacheFixture -Base $TestDrive
        $stamp = Read-GateCacheStamp -Path $fixture.Stamp
        $null = $stamp.PSObject.Properties.Remove('validator_key')
        New-GateCacheStamp -Stamp $stamp -Path $fixture.Stamp
        $verdict = Test-LocalCiGateStamp -StampPath $fixture.Stamp -ExpectedTreeSha 'tree-sha' -ExpectedBaselineSha 'baseline-sha' -RepositoryRoot $fixture.Root
        $verdict.Accepted | Should -BeFalse
        $verdict.Reason | Should -Match 'validator_key'
    }

    It 'rejects the pre-JavaScript gate key even with complete steps' {
        $fixture = New-GateCacheFixture -Base $TestDrive
        $stamp = Read-GateCacheStamp -Path $fixture.Stamp
        $stamp.validator_key = 'local-ci-v1'
        New-GateCacheStamp -Stamp $stamp -Path $fixture.Stamp
        $verdict = Test-LocalCiGateStamp -StampPath $fixture.Stamp -ExpectedTreeSha 'tree-sha' -ExpectedBaselineSha 'baseline-sha' -RepositoryRoot $fixture.Root
        $verdict.Accepted | Should -BeFalse
        $verdict.Reason | Should -Match 'validator key mismatch'
    }

    It 'accepts SKIP only for the shared-file-propagation step' {
        $fixture = New-GateCacheFixture -Base $TestDrive
        $stamp = Read-GateCacheStamp -Path $fixture.Stamp
        ($stamp.steps | Where-Object { $_.name -eq 'Validate shared file propagation' }).result = 'SKIP'
        New-GateCacheStamp -Stamp $stamp -Path $fixture.Stamp
        $verdict = Test-LocalCiGateStamp -StampPath $fixture.Stamp -ExpectedTreeSha 'tree-sha' -ExpectedBaselineSha 'baseline-sha' -RepositoryRoot $fixture.Root
        $verdict.Accepted | Should -BeTrue

        $stamp = Read-GateCacheStamp -Path $fixture.Stamp
        ($stamp.steps | Where-Object { $_.name -eq 'Tests' }).result = 'SKIP'
        New-GateCacheStamp -Stamp $stamp -Path $fixture.Stamp
        $verdict = Test-LocalCiGateStamp -StampPath $fixture.Stamp -ExpectedTreeSha 'tree-sha' -ExpectedBaselineSha 'baseline-sha' -RepositoryRoot $fixture.Root
        $verdict.Accepted | Should -BeFalse
    }

    It 'rejects a stamp that lists no .trx evidence for a passing Tests step' {
        $fixture = New-GateCacheFixture -Base $TestDrive
        $stamp = Read-GateCacheStamp -Path $fixture.Stamp
        $stamp.trx_files = @()
        New-GateCacheStamp -Stamp $stamp -Path $fixture.Stamp
        $verdict = Test-LocalCiGateStamp -StampPath $fixture.Stamp -ExpectedTreeSha 'tree-sha' -ExpectedBaselineSha 'baseline-sha' -RepositoryRoot $fixture.Root
        $verdict.Accepted | Should -BeFalse
        $verdict.Reason | Should -Match 'no .trx evidence'
    }

    It 'rejects a stamp that lists an absolute .trx path' {
        $fixture = New-GateCacheFixture -Base $TestDrive
        $stamp = Read-GateCacheStamp -Path $fixture.Stamp
        $stamp.trx_files[0].path = $fixture.TrxPath
        New-GateCacheStamp -Stamp $stamp -Path $fixture.Stamp
        $verdict = Test-LocalCiGateStamp -StampPath $fixture.Stamp -ExpectedTreeSha 'tree-sha' -ExpectedBaselineSha 'baseline-sha' -RepositoryRoot $fixture.Root
        $verdict.Accepted | Should -BeFalse
    }

    It 'writes atomically and keeps the existing retention pruning' {
        $root = Join-Path $TestDrive ([Guid]::NewGuid().ToString('N'))
        $trxRoot = Join-Path $root 'TestResults/local-ci'
        $null = New-Item -ItemType Directory -Path $trxRoot -Force
        [System.IO.File]::WriteAllText((Join-Path $trxRoot 'Sample.trx'), '<TestRun><ResultSummary><Counters total="1" executed="1" passed="1" failed="0" /></ResultSummary></TestRun>')
        $stampDir = Join-Path $root 'local-ci-pass'
        $null = New-Item -ItemType Directory -Path $stampDir -Force
        $oldest = $null
        for ($i = 20; $i -ge 1; $i--) {
            $dummy = Join-Path $stampDir ("dummy-{0:00}" -f $i)
            Set-Content -LiteralPath $dummy -Value 'dummy'
            (Get-Item -LiteralPath $dummy).LastWriteTime = [DateTime]::Now.AddMinutes(-$i)
            if ($i -eq 20) { $oldest = $dummy }
        }
        $stamp = Write-LocalCiGateStamp -StampDirectory $stampDir -StampName 'new' `
            -RepositoryRoot $root -TreeSha 't' -BaselineSha 'b' `
            -Steps (New-PassingGateCacheSteps) -TrxRoot $trxRoot -RunId 'r' -StartedUtc '2026-12-16T00:00:00.0000000Z'
        @(Get-ChildItem -LiteralPath $stampDir -File).Count | Should -Be 20
        Test-Path -LiteralPath $oldest | Should -BeFalse
        Test-Path -LiteralPath $stamp | Should -BeTrue
        @(Get-ChildItem -LiteralPath $stampDir -Filter '*.tmp' -File).Count | Should -Be 0
        @(Get-ChildItem -LiteralPath $stampDir -Filter '*.bak' -File).Count | Should -Be 0
        (Read-GateCacheStamp -Path $stamp).schema_version | Should -Be 1
    }

    It 'keeps the required step list in sync with the New-GateStep names in local-ci.ps1' {
        $ast = (Get-Command (Join-Path $source 'scripts/local-ci.ps1')).ScriptBlock.Ast
        $names = @($ast.FindAll({
            param($node)
            $node -is [Management.Automation.Language.CommandAst] -and
                $node.GetCommandName() -eq 'New-GateStep'
        }, $true) | ForEach-Object {
            $first = $_.CommandElements[1]
            if ($first -is [Management.Automation.Language.StringConstantExpressionAst]) { $first.Value }
        } | Where-Object { $_ })
        (Get-LocalCiGateCacheRequiredSteps) | Should -Contain 'JavaScript tests'
        $expected = @((Get-LocalCiGateCacheRequiredSteps) + @('Browser UI tests'))
        foreach ($name in $names) { $expected | Should -Contain $name }
        foreach ($name in $expected) { $names | Should -Contain $name }
    }
}

# Pester assertions are supplied by the repository's pinned module.
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseCompatibleCommands', '',
    Justification = 'Pester 6 assertions are provided by the pinned module.')]
param()

# Runs the real hook in a throwaway repository whose scripts/local-ci.ps1 is a
# stub that always fails, so the exit code tells whether the gate was skipped.
Describe 'Pre-push gate cache baseline for the first push of a branch' {
    BeforeAll {
        . (Join-Path $PSScriptRoot 'Universal-Package-Provenance.TestHelpers.ps1')
        . (Join-Path $script:RepoRoot 'scripts\omp\local-ci-gate-cache.ps1')

        function Invoke-FixtureGit {
            param(
                [Parameter(Mandatory = $true)][string]$Root,
                [Parameter(Mandatory = $true)][string[]]$Arguments
            )

            return ((Invoke-ProvenanceGit -Root $Root -Arguments $Arguments) -join "`n").Trim()
        }

        function Invoke-FirstPush {
            param([Parameter(Mandatory = $true)][string]$StampedBaseline)

            $root = Join-Path $TestDrive ([Guid]::NewGuid().ToString('N'))
            $null = New-Item -ItemType Directory -Path (Join-Path $root 'scripts\omp') -Force
            [System.IO.File]::WriteAllText((Join-Path $root 'scripts\local-ci.ps1'), "param([switch]`$IncludeUi)`nexit 3`n")
            Copy-Item -LiteralPath (Join-Path $script:RepoRoot 'scripts\omp\local-ci-gate-cache.ps1') -Destination (Join-Path $root 'scripts\omp')

            $null = Invoke-FixtureGit -Root $root -Arguments @('init', '-q')
            $null = Invoke-FixtureGit -Root $root -Arguments @('config', 'core.autocrlf', 'false')
            foreach ($name in @('base', 'first', 'second')) {
                [System.IO.File]::WriteAllText((Join-Path $root "$name.txt"), $name)
                $null = Invoke-FixtureGit -Root $root -Arguments @('add', '-A')
                $null = Invoke-FixtureGit -Root $root -Arguments @(
                    '-c', 'user.name=Pre-Push Test', '-c', 'user.email=pre-push-test@example.com',
                    '-c', 'commit.gpgsign=false', 'commit', '-q', '-m', $name)
                if ($name -eq 'base') {
                    $null = Invoke-FixtureGit -Root $root -Arguments @('update-ref', 'refs/remotes/origin/main', 'HEAD')
                }
            }

            $headSha = Invoke-FixtureGit -Root $root -Arguments @('rev-parse', 'HEAD')
            $treeSha = Invoke-FixtureGit -Root $root -Arguments @('rev-parse', 'HEAD^{tree}')
            $baselineSha = Invoke-FixtureGit -Root $root -Arguments @('rev-parse', $StampedBaseline)

            $trxRoot = Join-Path $root 'TestResults\local-ci'
            $null = New-Item -ItemType Directory -Path $trxRoot -Force
            [System.IO.File]::WriteAllText((Join-Path $trxRoot 'Sample.Tests.trx'),
                '<TestRun><ResultSummary><Counters total="1" executed="1" passed="1" failed="0" /></ResultSummary></TestRun>')
            $steps = @(Get-LocalCiGateCacheRequiredSteps | ForEach-Object { [pscustomobject]@{ name = $_; result = 'PASS' } })
            $null = Write-LocalCiGateStamp -StampDirectory (Join-Path $root '.git\local-ci-pass') `
                -StampName "$treeSha-$baselineSha" -RepositoryRoot $root -TreeSha $treeSha -BaselineSha $baselineSha `
                -Steps $steps -TrxRoot $trxRoot -RunId 'run-id' -StartedUtc '2026-01-01T00:00:00.0000000Z'

            # The .githooks/pre-push wrapper uses Windows PowerShell.
            $startInfo = New-Object System.Diagnostics.ProcessStartInfo
            $startInfo.FileName = 'powershell.exe'
            $startInfo.Arguments = '-NoProfile -NonInteractive -ExecutionPolicy RemoteSigned -File "' +
                (Join-Path $script:RepoRoot '.githooks\pre-push.ps1') + '"'
            $startInfo.WorkingDirectory = $root
            $startInfo.UseShellExecute = $false
            $startInfo.RedirectStandardInput = $true
            $startInfo.RedirectStandardOutput = $true
            $startInfo.CreateNoWindow = $true
            $startInfo.EnvironmentVariables.Remove('OMP_GATE_NOCACHE')
            $process = [System.Diagnostics.Process]::Start($startInfo)
            try {
                $process.StandardInput.Write("refs/heads/feature $headSha refs/heads/feature $('0' * 40)`n")
                $process.StandardInput.Close()
                $output = $process.StandardOutput.ReadToEnd()
                $process.WaitForExit()
                return [pscustomobject]@{ ExitCode = $process.ExitCode; Output = $output }
            }
            finally {
                $process.Dispose()
            }
        }
    }

    It 'accepts a green run measured from where the branch left origin/main' {
        $result = Invoke-FirstPush -StampedBaseline 'refs/remotes/origin/main'

        $result.Output | Should -Match 'GATE CACHE HIT'
        $result.ExitCode | Should -Be 0 -Because $result.Output
    }

    It 'runs the gate when the green run measured only the last commit' {
        $result = Invoke-FirstPush -StampedBaseline 'HEAD^'

        $result.Output | Should -Match 'Push blocked'
        $result.ExitCode | Should -Be 3 -Because $result.Output
    }
}

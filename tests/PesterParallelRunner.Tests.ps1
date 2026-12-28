#Requires -Version 5.1
# Pester 6's 'Should -Be/-Not -Be/-Match/-BeTrue' parameters are provided by
# the pinned Pester module (6.1.0), not by the inbox Pester 3.4.0 profile the
# compatibility rule measures against; suppress for the whole file, not per
# assertion.
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseCompatibleCommands', '',
    Justification = 'Pester 6 dialect: parameters come from the pinned Pester module, not the inbox 3.4.0 profile.')]
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSAvoidUsingInvokeExpression', '',
    Justification = 'The weight-inventory test evaluates only the AST-selected literal hashtable, never the runner entry point.')]
param()
<#
.SYNOPSIS
    Proves run-script-tests.ps1 -MaxParallel runs suites in bounded parallel
    child processes under the same engine and still holds every gate guard over the
    COMBINED result.

.DESCRIPTION
    Every test drives the runner as a child process against a temporary
    fixture directory (-TestsPath) with -MaxParallel 2, so the fan-out,
    hidden child processes, result files and merged guards are measured, not
    the in-process sequential path. Fixtures with two suites land in two
    children (longest-first greedy puts the alphabetically first suite in
    child 0 and the second in child 1 at equal weight), which keeps the
    killed-child proof deterministic.

    Pester 6 runs every container in a separate session state, so the shared
    harness (fixture builders, child-process invoker) lives in
    PesterBootstrap.TestHelpers.ps1 and PesterParallelRunner.TestHelpers.ps1
    and is dot-sourced from each Describe block's BeforeAll.
#>

Set-StrictMode -Version Latest

Describe 'run-script-tests parallel: suite weight inventory' {
    BeforeAll {
        . (Join-Path (Split-Path -Parent $PSScriptRoot) 'scripts\omp\pester-bootstrap.ps1')
        $runnerPath = Join-Path (Split-Path -Parent $PSScriptRoot) 'scripts\omp\run-script-tests.ps1'
        $parseErrors = $null
        $runnerAst = [System.Management.Automation.Language.Parser]::ParseFile($runnerPath, [ref]$null, [ref]$parseErrors)
        $weightAssignment = $runnerAst.Find({
            param($node)
            $node -is [System.Management.Automation.Language.AssignmentStatementAst] -and
                $node.Left.Extent.Text -eq '$script:PesterParallelSuiteWeights'
        }, $true) | Select-Object -First 1
    }

    It 'Has no weight for a suite missing from the tests inventory' {
        $parseErrors.Count | Should -Be 0
        $weightAssignment | Should -Not -BeNullOrEmpty
        $weights = Invoke-Expression $weightAssignment.Right.Extent.Text
        $weights.Count | Should -BeGreaterThan 0
        $inventory = Get-PesterScriptInventory -Path $PSScriptRoot
        $suiteNames = @($inventory.Files |
            Where-Object { [System.IO.Path]::GetFileName($_) -like '*.Tests.ps1' } |
            ForEach-Object { [System.IO.Path]::GetFileName($_) })
        $missing = @($weights.Keys | Where-Object { $suiteNames -notcontains $_ } | Sort-Object)
        ($missing -join ', ') | Should -Be ''
    }
}

Describe 'run-script-tests parallel: green fixtures' {
    BeforeAll {
        . (Join-Path $PSScriptRoot 'PesterBootstrap.TestHelpers.ps1')
        . (Join-Path $PSScriptRoot 'PesterParallelRunner.TestHelpers.ps1')
        # One two-child launch supplies the nested, hidden, allowed-skipped and
        # engine-probe results. The exact two-suite and sequential cases below
        # keep their own launches because their assertions are incompatible.
        $script:sharedGreenTestsDir = $null
        $script:sharedGreenResult = $null
        if (Test-PinnedPesterSeedAvailable) {
            $expectedEdition = $PSVersionTable.PSEdition
            $expectedExe = [System.Diagnostics.Process]::GetCurrentProcess().MainModule.FileName
            $script:sharedGreenTestsDir = New-SuiteFixture -Files @{
                'Good.Tests.ps1'        = $script:ParallelPassingSuiteBody
                'nested/Deep.Tests.ps1' = "Describe 'nested fixture' { It 'runs from a subdirectory' { 1 | Should -Be 1 } }`n"
                'Hidden.Tests.ps1'      = "Describe 'hidden fixture' { It 'runs although hidden' { 1 | Should -Be 1 } }`n"
                'Skipped.Tests.ps1'     = "# omp-pester: allow-all-skipped needs a resource this fixture does not have`r`n" + $script:ParallelSkippedSuiteBody
                'Engine.Tests.ps1'      = "Describe 'engine probe' {`n    It 'runs under the parent edition' { `$PSVersionTable.PSEdition | Should -Be '$expectedEdition' }`n    It 'runs as the parent executable' { [System.Diagnostics.Process]::GetCurrentProcess().MainModule.FileName | Should -Be '$expectedExe' }`n}`n"
            }
            Set-HiddenFile -Path (Join-Path $script:sharedGreenTestsDir 'Hidden.Tests.ps1')
            $script:sharedGreenResult = Invoke-ParallelRunnerAgainst -TestsPath $script:sharedGreenTestsDir -MaxParallel 2
        }
    }
    AfterAll {
        Remove-TestDirectory -Path $script:sharedGreenTestsDir
    }

    It 'Runs two suites in parallel and prints per-suite seconds and totals' {
        Skip-UnlessPinnedPesterSeedAvailable
        $testsDir = New-SuiteFixture -Files @{
            'Good.Tests.ps1'  = $script:ParallelPassingSuiteBody
            'Other.Tests.ps1' = "Describe 'other fixture' { It 'passes too' { 2 | Should -Be 2 } }`n"
        }
        try {
            $result = Invoke-ParallelRunnerAgainst -TestsPath $testsDir -MaxParallel 2
            $result.ExitCode | Should -Be 0
            $result.Output | Should -Match 'Parallel plan: 2 suite\(s\) in 2 hidden child'
            $result.Output | Should -Match 'Good\.Tests\.ps1: \d+(\.\d+)? s'
            $result.Output | Should -Match 'Other\.Tests\.ps1: \d+(\.\d+)? s'
            $result.Output | Should -Match 'Suite time \(sum\): \d+(\.\d+)? s; Wall clock: \d+(\.\d+)? s; Children: 2'
        }
        finally {
            Remove-TestDirectory -Path $testsDir
        }
    }

    It 'Runs a nested suite in parallel and counts it' {
        Skip-UnlessPinnedPesterSeedAvailable
        $result = $script:sharedGreenResult
        $result.ExitCode | Should -Be 0
        $result.Output | Should -Match 'Deep\.Tests\.ps1'
    }

    It 'Runs a hidden suite in parallel' {
        Skip-UnlessPinnedPesterSeedAvailable
        $result = $script:sharedGreenResult
        $result.ExitCode | Should -Be 0
        $result.Output | Should -Match 'Hidden\.Tests\.ps1'
    }

    It 'Honors an allow-all-skipped exception in parallel with a visible warning' {
        Skip-UnlessPinnedPesterSeedAvailable
        $result = $script:sharedGreenResult
        $result.ExitCode | Should -Be 0
        $result.Output | Should -Match 'WARNING: .*Skipped\.Tests\.ps1.*needs a resource this fixture does not have'
    }

    It 'Runs children under the same engine as the parent' {
        Skip-UnlessPinnedPesterSeedAvailable
        # The probe fixture asserts the parent engine values, so a child on the
        # wrong engine turns its own suite red and this gate with it. Run this
        # proof under powershell.exe and, when installed, under pwsh.
        $result = $script:sharedGreenResult
        $result.ExitCode | Should -Be 0
        $result.Output | Should -Match 'Engine\.Tests\.ps1'
    }

    It 'Runs sequentially with -MaxParallel 1 and starts no child process' {
        Skip-UnlessPinnedPesterSeedAvailable
        $testsDir = New-SuiteFixture -Files @{
            'Good.Tests.ps1' = $script:ParallelPassingSuiteBody
        }
        try {
            $result = Invoke-ParallelRunnerAgainst -TestsPath $testsDir -MaxParallel 1
            $result.ExitCode | Should -Be 0
            $result.Output | Should -Not -Match 'Parallel plan'
        }
        finally {
            Remove-TestDirectory -Path $testsDir
        }
    }
}

Describe 'run-script-tests parallel: red fixtures' {
    BeforeAll {
        . (Join-Path $PSScriptRoot 'PesterBootstrap.TestHelpers.ps1')
        . (Join-Path $PSScriptRoot 'PesterParallelRunner.TestHelpers.ps1')
        # Parallel merging reports every guard rather than exiting at the first
        # one, so failure, empty and all-skipped evidence can share one launch.
        $script:sharedRedTestsDir = $null
        $script:sharedRedResult = $null
        if (Test-PinnedPesterSeedAvailable) {
            $marker = 'OMP-PARALLEL-7f3a9c1e'
            $script:sharedRedTestsDir = New-SuiteFixture -Files @{
                'Good.Tests.ps1'    = $script:ParallelPassingSuiteBody
                'Failing.Tests.ps1' = "Describe 'parallel failure' { It 'fails' { 'actual-$marker' | Should -Be 'expected-$marker' } }`n"
                'Empty.Tests.ps1'   = "Describe 'emptied' { }`n"
                'Skipped.Tests.ps1' = $script:ParallelSkippedSuiteBody
            }
            $script:sharedRedResult = Invoke-ParallelRunnerAgainst -TestsPath $script:sharedRedTestsDir -MaxParallel 2
        }
    }
    AfterAll {
        Remove-TestDirectory -Path $script:sharedRedTestsDir
    }

    It 'Fails red when one suite fails next to a passing one' {
        Skip-UnlessPinnedPesterSeedAvailable
        $result = $script:sharedRedResult
        $result.ExitCode | Should -Be 1
        $result.Output | Should -Match "GATE FAIL: parallel child .*overall Pester result 'Failed', FailedCount 1"
        $result.Output | Should -Match 'Failing\.Tests\.ps1'
    }

    It 'Fails red when a child process is killed mid-run' {
        Skip-UnlessPinnedPesterSeedAvailable
        # The killer suite ends its own runner child process, so that child
        # leaves a non-zero exit and no result file. The parent must fail the
        # gate instead of treating the missing result as zero failures.
        $testsDir = New-SuiteFixture -Files @{
            'Good.Tests.ps1' = $script:ParallelPassingSuiteBody
            'Kill.Tests.ps1' = $script:ParallelKillerSuiteBody
        }
        try {
            $result = Invoke-ParallelRunnerAgainst -TestsPath $testsDir -MaxParallel 2
            $result.ExitCode | Should -Be 1
            $result.Output | Should -Match 'GATE FAIL: parallel child .*exited with code'
            $result.Output | Should -Match '===== end child \d+ log ====='
            $result.Output | Should -Match 'GATE FAIL: parallel child .*missing or partial result'
        }
        finally {
            Remove-TestDirectory -Path $testsDir
        }
    }

    It 'Rejects a missing report even when the child exits successfully' {
        Skip-UnlessPinnedPesterSeedAvailable
        $testsDir = New-SuiteFixture -Files @{
            'Good.Tests.ps1' = $script:ParallelPassingSuiteBody
            'Early.Tests.ps1' = "Describe 'early exit' { It 'ends before reporting' { [Environment]::Exit(0) } }"
        }
        try {
            $result = Invoke-ParallelRunnerAgainst -TestsPath $testsDir
            $result.ExitCode | Should -Be 1
            $result.Output | Should -Match 'GATE FAIL: parallel child .*missing or partial result'
            $result.Output | Should -Not -Match 'exited with code'
        }
        finally {
            Remove-TestDirectory -Path $testsDir
        }
    }

    It 'Fails red when one suite runs zero tests next to a passing one' {
        Skip-UnlessPinnedPesterSeedAvailable
        $result = $script:sharedRedResult
        $result.ExitCode | Should -Be 1
        $result.Output | Should -Match 'GATE FAIL'
        $result.Output | Should -Match 'Empty\.Tests\.ps1'
        $result.Output | Should -Match 'GATE FAIL: 1 suite file\(s\) ran zero tests'
    }

    It 'Fails red when every test in one suite is skipped next to a passing suite' {
        Skip-UnlessPinnedPesterSeedAvailable
        $result = $script:sharedRedResult
        $result.ExitCode | Should -Be 1
        $result.Output | Should -Match 'GATE FAIL: .*passed no test'
        $result.Output | Should -Match 'Skipped\.Tests\.ps1'
        $result.Output | Should -Match 'GATE FAIL: 3 suite file\(s\) passed no test'
        $result.Output | Should -Match 'Skipped\.Tests\.ps1 \(skipped: 1, not run: 0\)'
    }

    It 'Prints the failing child log content into the parent output' {
        Skip-UnlessPinnedPesterSeedAvailable
        # The marker only exists in the failing assertion message, which
        # Pester prints to the child stdout capture -- so matching it in the
        # parent output proves the child log tail was printed, not just the
        # GATE FAIL line pointing at a TEMP file that is gone on CI.
        $marker = 'OMP-PARALLEL-7f3a9c1e'
        $result = $script:sharedRedResult
        $result.ExitCode | Should -Be 1
        $result.Output | Should -Match $marker
        $result.Output | Should -Match '===== child \d+ log '
    }

    It 'Fails red when a suite is renamed away from *.Tests.ps1' {
        Skip-UnlessPinnedPesterSeedAvailable
        $testsDir = New-SuiteFixture -Files @{
            'Good.Tests.ps1'   = $script:ParallelPassingSuiteBody
            'Renamed.Test.ps1' = $script:ParallelPassingSuiteBody
        }
        try {
            $result = Invoke-ParallelRunnerAgainst -TestsPath $testsDir -MaxParallel 2
            $result.ExitCode | Should -Be 1
            $result.Output | Should -Match 'Renamed\.Test\.ps1'
        }
        finally {
            Remove-TestDirectory -Path $testsDir
        }
    }
}

Describe 'run-script-tests parallel: shared machine state and early failures' {
    BeforeAll {
        $runnerPath = Join-Path (Split-Path -Parent $PSScriptRoot) 'scripts\omp\run-script-tests.ps1'
        $runnerAst = [System.Management.Automation.Language.Parser]::ParseFile($runnerPath, [ref]$null, [ref]$null)
        foreach ($functionName in @('Initialize-PesterRegistryRoot', 'Write-PesterChildLogTail')) {
            $definition = $runnerAst.Find({ param($node)
                $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $functionName
            }, $true)
            if ($null -eq $definition) {
                throw "$functionName was not found in run-script-tests.ps1."
            }
            . ([scriptblock]::Create($definition.Extent.Text))
        }
        $parentFunction = $runnerAst.Find({ param($node)
            $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Invoke-PesterParallelParent'
        }, $true)
    }

    It 'Creates a missing registry root and keeps the content of an existing one' {
        if ([System.Environment]::OSVersion.Platform -ne [System.PlatformID]::Win32NT) {
            Set-ItResult -Skipped -Because 'the registry exists on Windows only'
            return
        }
        $subKey = 'Software\omp-pester-root-test-' + [Guid]::NewGuid().ToString('N')
        $currentUser = [Microsoft.Win32.Registry]::CurrentUser
        try {
            Initialize-PesterRegistryRoot -SubKey $subKey
            $key = $currentUser.OpenSubKey($subKey, $true)
            $null -ne $key | Should -BeTrue
            $key.SetValue('kept', 'yes')
            $key.Dispose()

            Initialize-PesterRegistryRoot -SubKey $subKey
            $key = $currentUser.OpenSubKey($subKey)
            $key.GetValue('kept') | Should -Be 'yes'
            $key.Dispose()
        }
        finally {
            $currentUser.DeleteSubKeyTree($subKey, $false)
        }
    }

    It 'Creates the registry root before the first child process starts' {
        $create = $parentFunction.Find({ param($node)
            $node -is [System.Management.Automation.Language.CommandAst] -and $node.GetCommandName() -eq 'Initialize-PesterRegistryRoot'
        }, $true)
        $start = $parentFunction.Find({ param($node)
            $node -is [System.Management.Automation.Language.InvokeMemberExpressionAst] -and
                $node.Extent.Text -like '*Diagnostics.Process?::Start(*'
        }, $true)
        $null -ne $create | Should -BeTrue
        $null -ne $start | Should -BeTrue
        $create.Extent.StartOffset | Should -BeLessThan $start.Extent.StartOffset
    }

    It 'Prints an early failure that the log tail no longer reaches' {
        $logFile = Join-Path $TestDrive 'child.log'
        $escape = [string][char]27
        $content = @(
            'EARLY-GREEN-LINE'
            ($escape + '[91m[-] D:\repo\tests\First.Tests.ps1 failed with:' + $escape + '[0m')
            'EARLY-FAILURE-REASON'
        ) + @(1..60 | ForEach-Object { "filler $_" }) + @('TAIL-LINE')
        [System.IO.File]::WriteAllLines($logFile, [string[]]$content)

        $output = (Write-PesterChildLogTail -ChildIndex 0 -LogFile $logFile -ErrFile (Join-Path $TestDrive 'none.log') `
                -SuiteNames @('First.Tests.ps1') -Printed @{} -MaxLines 25 6>&1 | Out-String)

        $output | Should -Match 'EARLY-FAILURE-REASON'
        $output | Should -Match 'TAIL-LINE'
        $output | Should -Not -Match 'EARLY-GREEN-LINE'
        @([regex]::Matches($output, 'EARLY-FAILURE-REASON')).Count | Should -Be 1
    }
}

Describe 'run-script-tests parallel: hanging child time limit' {
    BeforeAll {
        . (Join-Path $PSScriptRoot 'PesterBootstrap.TestHelpers.ps1')
        . (Join-Path $PSScriptRoot 'PesterParallelRunner.TestHelpers.ps1')
    }

    It 'Kills a hanging parallel child within the per-child time limit' {
        Skip-UnlessPinnedPesterSeedAvailable
        $marker = 'OMP-HANG-MARKER-7b3e1a9c'
        $proofDir = New-TestDirectory
        $previousProofDir = $env:OMP_HANG_PROOF_DIR
        $env:OMP_HANG_PROOF_DIR = $proofDir
        $testsDir = $null
        try {
            # Literal template: single-quoted here-string, so nothing expands
            # here; the marker token is replaced below.
            $hangTemplate = @'
Describe 'hanging fixture' {
    It 'hangs forever' {
        $marker = 'HANGMARKER'
        $proofDir = $env:OMP_HANG_PROOF_DIR
        [IO.File]::WriteAllText((Join-Path $proofDir 'hang-child-pid.txt'), [string]$PID)
        # Only stdout carries the marker. Prove it has reached disk while
        # this very process is still alive, before any exit-time flush.
        [Console]::Out.WriteLine($marker)
        $grandchild = Start-Process -WindowStyle Hidden -FilePath (Join-Path $env:SystemRoot 'System32\ping.exe') -ArgumentList @('-n', '100000', '127.0.0.1') -PassThru
        if (-not [string]::IsNullOrEmpty($proofDir)) {
            [System.IO.File]::WriteAllText((Join-Path $proofDir 'hang-grandchild-pid.txt'), ([string]$grandchild.Id))
        }
        while ($true) {
            $file = [IO.File]::Open($env:OMP_CHILD_LOG_FILE, 'Open', 'Read', 'ReadWrite')
            $reader = [IO.StreamReader]::new($file)
            try { $contents = $reader.ReadToEnd() }
            finally { $reader.Dispose() }
            if ($contents.Contains($marker)) {
                [IO.File]::WriteAllText((Join-Path $proofDir 'live.log'), $contents)
                break
            }
            Start-Sleep -Milliseconds 100
        }
        while ($true) { Start-Sleep -Seconds 60 }
    }
}
'@
            $hangBody = $hangTemplate -replace 'HANGMARKER', $marker
            $testsDir = New-SuiteFixture -Files @{
                'Good.Tests.ps1' = $script:ParallelPassingSuiteBody
                'Hang.Tests.ps1' = $hangBody
            }
            # Include engine startup, module import and discovery under load.
            $childTimeout = 35
            $result = Invoke-ParallelRunnerAgainstWithTimeout -TestsPath $testsDir -MaxParallel 2 -ExtraArguments @('-ChildTimeoutSeconds', [string]$childTimeout) -DeadlineSeconds 180
            $result.TimedOut | Should -Be $false
            $result.ElapsedSeconds | Should -BeLessThan ($childTimeout + 130)
            $result.ExitCode | Should -Be 1
            $result.Output | Should -Match 'GATE FAIL: parallel child \d+ exceeded the per-child time limit'
            $result.Output | Should -Match 'Hang\.Tests\.ps1'
            $result.Output | Should -Match $marker
            [IO.File]::ReadAllText((Join-Path $proofDir 'live.log')) | Should -Match $marker
            # Require both PIDs so a fixture startup failure cannot pass.
            Start-Sleep -Seconds 5
            foreach ($pidFileName in @('hang-child-pid.txt', 'hang-grandchild-pid.txt')) {
                $pidFile = Join-Path $proofDir $pidFileName
                $pidToCheck = [int]([IO.File]::ReadAllText($pidFile).Trim())
                $pidToCheck | Should -BeGreaterThan 0
                @(Get-Process -Id $pidToCheck -ErrorAction SilentlyContinue).Count | Should -Be 0
            }
        }
        finally {
            # Best-effort cleanup of a leaked hang (red runs): kill leftovers
            # AFTER the assertions above judged them, so a leak still fails.
            foreach ($pidFileName in @('hang-child-pid.txt', 'hang-grandchild-pid.txt')) {
                $pidFile = Join-Path $proofDir $pidFileName
                if (Test-Path -LiteralPath $pidFile -PathType Leaf) {
                    $leftover = [int]([System.IO.File]::ReadAllText($pidFile).Trim())
                    if ($leftover -gt 0) {
                        Stop-RunnerProcessTree -ProcessId $leftover
                    }
                }
            }
            if ([string]::IsNullOrEmpty($previousProofDir)) {
                Remove-Item Env:OMP_HANG_PROOF_DIR -ErrorAction SilentlyContinue
            }
            else {
                $env:OMP_HANG_PROOF_DIR = $previousProofDir
            }
            Remove-TestDirectory -Path $testsDir
            Remove-TestDirectory -Path $proofDir
        }
    }
}

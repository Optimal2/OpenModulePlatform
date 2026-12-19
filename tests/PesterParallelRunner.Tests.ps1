#Requires -Version 5.1
# Pester 6's 'Should -Be/-Not -Be/-Match/-BeTrue' parameters are provided by
# the pinned Pester module (6.1.0), not by the inbox Pester 3.4.0 profile the
# compatibility rule measures against; suppress for the whole file, not per
# assertion.
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseCompatibleCommands', '',
    Justification = 'Pester 6 dialect: parameters come from the pinned Pester module, not the inbox 3.4.0 profile.')]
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

Describe 'run-script-tests parallel: green fixtures' {
    BeforeAll {
        . (Join-Path $PSScriptRoot 'PesterBootstrap.TestHelpers.ps1')
        . (Join-Path $PSScriptRoot 'PesterParallelRunner.TestHelpers.ps1')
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
        $testsDir = New-SuiteFixture -Files @{
            'Good.Tests.ps1'        = $script:ParallelPassingSuiteBody
            'nested/Deep.Tests.ps1' = "Describe 'nested fixture' { It 'runs from a subdirectory' { 1 | Should -Be 1 } }`n"
        }
        try {
            $result = Invoke-ParallelRunnerAgainst -TestsPath $testsDir -MaxParallel 2
            $result.ExitCode | Should -Be 0
            $result.Output | Should -Match 'Deep\.Tests\.ps1'
        }
        finally {
            Remove-TestDirectory -Path $testsDir
        }
    }

    It 'Runs a hidden suite in parallel' {
        Skip-UnlessPinnedPesterSeedAvailable
        $testsDir = New-SuiteFixture -Files @{
            'Good.Tests.ps1'   = $script:ParallelPassingSuiteBody
            'Hidden.Tests.ps1' = "Describe 'hidden fixture' { It 'runs although hidden' { 1 | Should -Be 1 } }`n"
        }
        try {
            Set-HiddenFile -Path (Join-Path $testsDir 'Hidden.Tests.ps1')
            $result = Invoke-ParallelRunnerAgainst -TestsPath $testsDir -MaxParallel 2
            $result.ExitCode | Should -Be 0
            $result.Output | Should -Match 'Hidden\.Tests\.ps1'
        }
        finally {
            Remove-TestDirectory -Path $testsDir
        }
    }

    It 'Honors an allow-all-skipped exception in parallel with a visible warning' {
        Skip-UnlessPinnedPesterSeedAvailable
        $testsDir = New-SuiteFixture -Files @{
            'Good.Tests.ps1'    = $script:ParallelPassingSuiteBody
            'Skipped.Tests.ps1' = "# omp-pester: allow-all-skipped needs a resource this fixture does not have`r`n" + $script:ParallelSkippedSuiteBody
        }
        try {
            $result = Invoke-ParallelRunnerAgainst -TestsPath $testsDir -MaxParallel 2
            $result.ExitCode | Should -Be 0
            $result.Output | Should -Match 'WARNING: .*Skipped\.Tests\.ps1.*needs a resource this fixture does not have'
        }
        finally {
            Remove-TestDirectory -Path $testsDir
        }
    }

    It 'Runs children under the same engine as the parent' {
        Skip-UnlessPinnedPesterSeedAvailable
        # The probe fixture asserts the parent engine values, so a child on the
        # wrong engine turns its own suite red and this gate with it. Run this
        # proof under powershell.exe and, when installed, under pwsh.
        $expectedEdition = $PSVersionTable.PSEdition
        $expectedExe = [System.Diagnostics.Process]::GetCurrentProcess().MainModule.FileName
        $testsDir = New-SuiteFixture -Files @{
            'Good.Tests.ps1'   = $script:ParallelPassingSuiteBody
            'Engine.Tests.ps1' = "Describe 'engine probe' {`n    It 'runs under the parent edition' { `$PSVersionTable.PSEdition | Should -Be '$expectedEdition' }`n    It 'runs as the parent executable' { [System.Diagnostics.Process]::GetCurrentProcess().MainModule.FileName | Should -Be '$expectedExe' }`n}`n"
        }
        try {
            $result = Invoke-ParallelRunnerAgainst -TestsPath $testsDir -MaxParallel 2
            $result.ExitCode | Should -Be 0
            $result.Output | Should -Match 'Engine\.Tests\.ps1'
        }
        finally {
            Remove-TestDirectory -Path $testsDir
        }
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
    }

    It 'Fails red when one suite fails next to a passing one' {
        Skip-UnlessPinnedPesterSeedAvailable
        $testsDir = New-SuiteFixture -Files @{
            'Good.Tests.ps1'    = $script:ParallelPassingSuiteBody
            'Failing.Tests.ps1' = $script:ParallelFailingSuiteBody
        }
        try {
            $result = Invoke-ParallelRunnerAgainst -TestsPath $testsDir -MaxParallel 2
            $result.ExitCode | Should -Be 1
            $result.Output | Should -Match "GATE FAIL: parallel child .*overall Pester result 'Failed', FailedCount 1"
            $result.Output | Should -Match 'Failing\.Tests\.ps1'
        }
        finally {
            Remove-TestDirectory -Path $testsDir
        }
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
        $testsDir = New-SuiteFixture -Files @{
            'Good.Tests.ps1'  = $script:ParallelPassingSuiteBody
            'Empty.Tests.ps1' = "Describe 'emptied' { }`n"
        }
        try {
            $result = Invoke-ParallelRunnerAgainst -TestsPath $testsDir -MaxParallel 2
            $result.ExitCode | Should -Be 1
            $result.Output | Should -Match 'GATE FAIL'
            $result.Output | Should -Match 'Empty\.Tests\.ps1'
        }
        finally {
            Remove-TestDirectory -Path $testsDir
        }
    }

    It 'Fails red when every test in one suite is skipped next to a passing suite' {
        Skip-UnlessPinnedPesterSeedAvailable
        $testsDir = New-SuiteFixture -Files @{
            'Good.Tests.ps1'    = $script:ParallelPassingSuiteBody
            'Skipped.Tests.ps1' = $script:ParallelSkippedSuiteBody
        }
        try {
            $result = Invoke-ParallelRunnerAgainst -TestsPath $testsDir -MaxParallel 2
            $result.ExitCode | Should -Be 1
            $result.Output | Should -Match 'GATE FAIL: .*passed no test'
            $result.Output | Should -Match 'Skipped\.Tests\.ps1'
        }
        finally {
            Remove-TestDirectory -Path $testsDir
        }
    }

    It 'Prints the failing child log content into the parent output' {
        Skip-UnlessPinnedPesterSeedAvailable
        # The marker only exists in the failing assertion message, which
        # Pester prints to the child stdout capture -- so matching it in the
        # parent output proves the child log tail was printed, not just the
        # GATE FAIL line pointing at a TEMP file that is gone on CI.
        $marker = 'OMP-PARALLEL-7f3a9c1e'
        $testsDir = New-SuiteFixture -Files @{
            'Good.Tests.ps1'    = $script:ParallelPassingSuiteBody
            'Failing.Tests.ps1' = "Describe 'parallel failure' { It 'fails' { 'actual-$marker' | Should -Be 'expected-$marker' } }`n"
        }
        try {
            $result = Invoke-ParallelRunnerAgainst -TestsPath $testsDir -MaxParallel 2
            $result.ExitCode | Should -Be 1
            $result.Output | Should -Match $marker
            $result.Output | Should -Match '===== child \d+ log '
        }
        finally {
            Remove-TestDirectory -Path $testsDir
        }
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

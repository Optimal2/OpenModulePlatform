# Shared setup for PesterParallelRunner.Tests.ps1.
# Dot-sourced from each Describe block's BeforeAll together with
# PesterBootstrap.TestHelpers.ps1: Pester 6 runs every container in a separate
# session state, so functions and variables defined at file scope are not
# visible inside It blocks. The fixture builders and child-process invoker
# from PesterBootstrap.TestHelpers.ps1 are reused, not duplicated.

$ErrorActionPreference = 'Stop'

# A suite with one passing test; the building block of every parallel fixture.
$script:ParallelPassingSuiteBody = "Describe 'parallel fixture' { It 'passes' { 1 | Should -Be 1 } }`n"
# A suite that fails when it runs: the gate must turn red in parallel mode.
$script:ParallelFailingSuiteBody = "Describe 'parallel failure' { It 'fails' { 1 | Should -Be 2 } }`n"
# A suite whose only test is skipped: proves nothing on its own.
$script:ParallelSkippedSuiteBody = "Describe 'parallel skipped' { It 'is skipped' -Skip { 1 | Should -Be 1 } }`n"
# A suite that ends its own runner child process mid-run: the parent must
# treat the missing result as a gate failure, never as zero failures. Only
# ever used against a fixture directory, so $PID is the disposable child
# powershell.exe process the fixture runs in -- never a system process.
$script:ParallelKillerSuiteBody = "Describe 'parallel killer' { It 'ends its own child process' { Stop-Process -Id `$PID -Force } }`n"

function Invoke-ParallelRunnerAgainst {
    <#
    .SYNOPSIS
    Runs run-script-tests.ps1 as a child process against a fixture directory
    in parallel mode (-MaxParallel greater than 1).
    #>
    param(
        [Parameter(Mandatory = $true)][string]$TestsPath,
        [Parameter(Mandatory = $false)][int]$MaxParallel = 2
    )

    return Invoke-ChildPowerShell -ScriptPath $script:RunnerScript -ScriptArguments @('-TestsPath', $TestsPath, '-MaxParallel', [string]$MaxParallel)
}

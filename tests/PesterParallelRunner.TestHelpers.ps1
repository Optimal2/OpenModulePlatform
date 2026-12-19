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
# child process the fixture runs in -- never a system process.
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

function Stop-RunnerProcessTree {
    <#
    .SYNOPSIS
    Kills a process and its whole process tree, hidden. Windows PowerShell
    5.1 / .NET Framework has no Process.Kill($true), so the tree kill goes
    through taskkill /T /F started hidden (CreateNoWindow).
    #>
    param(
        [Parameter(Mandatory = $true)][int]$ProcessId
    )

    try {
        $killInfo = New-Object System.Diagnostics.ProcessStartInfo
        $killInfo.FileName = (Join-Path $env:SystemRoot 'System32\taskkill.exe')
        $killInfo.Arguments = ('/T /F /PID ' + $ProcessId)
        $killInfo.UseShellExecute = $false
        $killInfo.CreateNoWindow = $true
        $killInfo.RedirectStandardOutput = $true
        $killInfo.RedirectStandardError = $true
        $killer = [System.Diagnostics.Process]::Start($killInfo)
        $null = $killer.WaitForExit(30000)
        $killer.Dispose()
    }
    catch {
        # Best effort: the caller verifies the processes are gone and kills
        # leftovers itself, so a failed taskkill must not throw here.
        Write-Warning ("Stop-RunnerProcessTree failed for PID " + $ProcessId + ": " + $_.Exception.Message)
    }
}

function Invoke-ParallelRunnerAgainstWithTimeout {
    <#
    .SYNOPSIS
    Runs run-script-tests.ps1 as a hidden child process with a hard external
    deadline of its own, so a hanging runner can never hang the gate. When
    the deadline passes the runner is killed together with its whole process
    tree and TimedOut is set. Both pipes are drained on threadpool tasks from
    the start, so a verbose runner can never fill a pipe and block; no
    PowerShell event handlers are used, so nothing needs the pipeline thread
    to pump. The engine is the same executable as this process, mirroring the
    runner's own fan-out.
    #>
    param(
        [Parameter(Mandatory = $true)][string]$TestsPath,
        [Parameter(Mandatory = $false)][int]$MaxParallel = 2,
        [Parameter(Mandatory = $false)][string[]]$ExtraArguments = @(),
        [Parameter(Mandatory = $false)][int]$DeadlineSeconds = 180
    )

    $engineExe = [System.Diagnostics.Process]::GetCurrentProcess().MainModule.FileName
    $allArgs = @('-NoProfile', '-File', $script:RunnerScript, '-TestsPath', $TestsPath, '-MaxParallel', [string]$MaxParallel) + $ExtraArguments
    $quoted = @()
    foreach ($a in $allArgs) {
        $quoted += ('"' + $a + '"')
    }
    $startInfo = New-Object System.Diagnostics.ProcessStartInfo
    $startInfo.FileName = $engineExe
    $startInfo.Arguments = ($quoted -join ' ')
    $startInfo.UseShellExecute = $false
    $startInfo.CreateNoWindow = $true
    $startInfo.RedirectStandardOutput = $true
    $startInfo.RedirectStandardError = $true
    $startInfo.StandardOutputEncoding = New-Object System.Text.UTF8Encoding($false)
    $startInfo.StandardErrorEncoding = New-Object System.Text.UTF8Encoding($false)
    $child = [System.Diagnostics.Process]::Start($startInfo)
    $stdoutTask = $child.StandardOutput.ReadToEndAsync()
    $stderrTask = $child.StandardError.ReadToEndAsync()
    $clock = [System.Diagnostics.Stopwatch]::StartNew()
    $timedOut = $false
    while (-not $child.WaitForExit(1000)) {
        if ($clock.Elapsed.TotalSeconds -ge $DeadlineSeconds) {
            $timedOut = $true
            Stop-RunnerProcessTree -ProcessId $child.Id
            $null = $child.WaitForExit(30000)
            break
        }
    }
    if (-not $child.HasExited) {
        $timedOut = $true
        Stop-RunnerProcessTree -ProcessId $child.Id
        $null = $child.WaitForExit(30000)
    }
    $clock.Stop()
    $exitCode = -1
    if ($child.HasExited) {
        $exitCode = $child.ExitCode
    }
    $child.Dispose()
    # Bounded reads: after a kill the pipes close and the tasks complete, but
    # a still-live process would block .Result forever and hang the gate.
    $outText = ''
    $errText = ''
    if ($stdoutTask.Wait(15000)) {
        $outText = [string]$stdoutTask.Result
    }
    if ($stderrTask.Wait(15000)) {
        $errText = [string]$stderrTask.Result
    }
    return @{ ExitCode = $exitCode; Output = ($outText + $errText); TimedOut = $timedOut; ElapsedSeconds = [Math]::Round($clock.Elapsed.TotalSeconds, 1) }
}

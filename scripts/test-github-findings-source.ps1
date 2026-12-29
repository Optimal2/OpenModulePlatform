[CmdletBinding()]
param(
    [ValidateSet('All', 'Bootstrapper', 'Installer', 'Node')]
    [string]$Suite = 'All',
    [string]$Filter = ''
)

# Pure source checks only: no database, service, web server or deployment.
# Compatible with Windows PowerShell 5.1. Every invocation gets its own output.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 2.0
$ScratchRoot = $env:AO_JOB_SCRATCH
if ([string]::IsNullOrWhiteSpace($ScratchRoot)) { $ScratchRoot = [IO.Path]::GetTempPath() }
$repoRoot = Split-Path -Parent $PSScriptRoot
$runRoot = Join-Path $ScratchRoot ('github-findings-source-' + [Guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($runRoot)
Write-Host "Evidence: $runRoot"

function Invoke-NativeCheck {
    param([string]$Program, [string[]]$Arguments, [string]$Name)
    $info = New-Object Diagnostics.ProcessStartInfo
    $info.FileName = (Get-Command $Program -ErrorAction Stop).Source
    # Arguments here are controlled paths, filters and switches, never shell code.
    $info.Arguments = ($Arguments | ForEach-Object { '"' + $_.Replace('"', '\"') + '"' }) -join ' '
    $info.WorkingDirectory = $repoRoot
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    $info.EnvironmentVariables['GIT_TERMINAL_PROMPT'] = '0'
    $info.EnvironmentVariables['DOTNET_CLI_TELEMETRY_OPTOUT'] = '1'
    $info.EnvironmentVariables['TMP'] = $runRoot
    $info.EnvironmentVariables['TEMP'] = $runRoot
    $command = "$Program $($info.Arguments)"
    Write-Host "$Name command: $command"
    $process = New-Object Diagnostics.Process
    $process.StartInfo = $info
    try {
        [void]$process.Start()
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        $process.WaitForExit()
        $output = $stdout.GetAwaiter().GetResult() + $stderr.GetAwaiter().GetResult()
        [IO.File]::WriteAllText((Join-Path $runRoot ($Name + '.log')),
            $command + [Environment]::NewLine + $output + [Environment]::NewLine + "Native exit: $($process.ExitCode)")
        Write-Host $output
        if ($process.ExitCode -ne 0) {
            Write-Error "$Name failed with native exit $($process.ExitCode)." -ErrorAction Continue
            exit $process.ExitCode
        }
        return $output
    }
    finally { $process.Dispose() }
}

foreach ($name in @('Bootstrapper', 'Installer')) {
    if ($Suite -ne 'All' -and $Suite -ne $name) { continue }
    $testFilter = if ($name -eq 'Bootstrapper') {
        'FullyQualifiedName~NoOverwriteFileTests'
    } else {
        'FullyQualifiedName~AccountValidationInvalidationTests|FullyQualifiedName~AccountPasswordValidatorTests|FullyQualifiedName~MainFormTests'
    }
    if ($Filter) { $testFilter = $Filter }
    $project = Join-Path $repoRoot ("OpenModulePlatform.$name.Tests\OpenModulePlatform.$name.Tests.csproj")
    $results = Join-Path $runRoot $name
    $arguments = @('test', $project, '--filter', $testFilter, '--configuration', 'Debug',
        '--results-directory', $results, '--logger', 'trx;LogFileName=tests.trx',
        '--verbosity', 'minimal', '-m:1', '-p:UseSharedCompilation=false',
        '-p:NuGetAudit=false', ('-p:OmpIsolatedBuildRoot=' + (Join-Path $runRoot 'build')))
    $null = Invoke-NativeCheck 'dotnet' $arguments $name
    [xml]$trx = Get-Content -LiteralPath (Join-Path $results 'tests.trx') -Raw
    $counts = $trx.TestRun.ResultSummary.Counters
    if ([int]$counts.total -le 0 -or [int]$counts.executed -ne [int]$counts.total -or
        [int]$counts.passed -ne [int]$counts.total) {
        throw "$name must execute and pass every selected test. Counters: $($counts.OuterXml)"
    }
    Write-Host "$name native exit 0; $($counts.passed)/$($counts.total) passed."
}

if ($Suite -eq 'All' -or $Suite -eq 'Node') {
    $arguments = @('--test', '--test-reporter=tap')
    if ($Filter) { $arguments += '--test-name-pattern=' + $Filter }
    $files = @(Get-ChildItem -LiteralPath (Join-Path $repoRoot 'tests') -File -Filter '*.test.cjs' -ErrorAction SilentlyContinue |
        Sort-Object Name)
    if ($files.Count -eq 0) { throw 'No JavaScript tests found in tests/*.test.cjs.' }
    if (-not (Get-Command node -CommandType Application -ErrorAction SilentlyContinue)) {
        throw 'JavaScript tests require node on PATH.'
    }
    $arguments += @($files | ForEach-Object { 'tests/' + $_.Name })
    $output = Invoke-NativeCheck 'node' $arguments 'Node'
    # Node reports an empty file as a passing test named after its path.
    # TAP escapes Windows backslashes. Exclude these synthetic passes.
    # This depends on the TAP format, verified on Node 22.23 and 26.15. A version
    # that also prints a line for files with tests makes this check stricter, so it
    # can fail a good run but never accept an empty one.
    $filePasses = [regex]::Matches($output, '(?m)^ok \d+ - (?:.*[\\/])?tests[\\/]+[^\\/\r\n]+\.test\.cjs\r?$').Count
    if ($output -notmatch '(?m)^# tests ([1-9][0-9]*)\s*$' -or
        $output -notmatch '(?m)^# fail 0\s*$' -or $output -notmatch '(?m)^# pass ([1-9][0-9]*)\s*$' -or
        [int]$Matches[1] -le $filePasses) {
        throw 'Node must report at least one executed, passing test and zero failures.'
    }
    Write-Host 'Node native exit 0; nonzero test count verified.'
}

# Pester assertions are supplied by the repository's pinned module.
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseCompatibleCommands', '',
    Justification = 'Pester 6 assertions are provided by the pinned module.')]
param()

Describe 'CMD wrapper process safety' {
    BeforeAll {
        $sourcePath = Join-Path $PSScriptRoot '..\scripts\omp\test-cmd-wrappers.ps1'
        $tokens = $null
        $errors = $null
        $ast = [System.Management.Automation.Language.Parser]::ParseFile($sourcePath, [ref]$tokens, [ref]$errors)
        $errors.Count | Should -Be 0
        # Import declarations only; never run repository discovery or packaging.
        foreach ($statement in $ast.EndBlock.Statements) {
            if ($statement -is [System.Management.Automation.Language.FunctionDefinitionAst] -or
                ($statement -is [System.Management.Automation.Language.AssignmentStatementAst] -and
                 $statement.Left.Extent.Text -match '^\$(MaximumCmdCommandLineLength|MinimumValidProcessId|TaskKill.*)$')) {
                . ([scriptblock]::Create($statement.Extent.Text))
            }
        }
        # Exercise the real call site as well as the guard: the original bug was
        # in its argument, not in the comparison inside the assertion function.
        $guardCalls = @($ast.FindAll({ param($node)
            $node -is [System.Management.Automation.Language.CommandAst] -and
                $node.GetCommandName() -eq 'Assert-CmdCommandLineLength'
        }, $true))
        $guardCalls.Count | Should -Be 1
        $preflight = [scriptblock]::Create($guardCalls[0].Extent.Text)
    }

    It 'accepts the exact 8191-character launch line and rejects one character more' {
        foreach ($cmdExePath in @('C:\Windows\System32\cmd.exe', 'C:\System Root\System32\cmd.exe')) {
            # Windows PowerShell 5.1 appends a space after ArgumentList; PowerShell
            # 7 joins it without a trailing space. Both quote the executable.
            $trailingSpaceLength = 0
            if ($PSVersionTable.PSVersion.Major -le 5) { $trailingSpaceLength = 1 }
            $prefixLength = ('"' + $cmdExePath + '" /d /c call ').Length + $trailingSpaceLength
            $cmdArguments = @('/d', '/c', ('call ' + ('x' * (8191 - $prefixLength))))
            { . $preflight } | Should -Not -Throw
            $cmdArguments[2] += 'x'
            { . $preflight } | Should -Throw '*8192*8191*'
        }
    }

    It 'measures the actual command line received by cmd.exe' {
        $cmdExePath = Join-Path $env:SystemRoot 'System32\cmd.exe'
        $gatePath = Join-Path $TestDrive 'cmdline-gate.txt'
        if (Test-Path -LiteralPath $gatePath) { Remove-Item -LiteralPath $gatePath -Force }
        $batchPath = Join-Path $TestDrive 'print-cmdline.cmd'
        # The batch prints the command line cmd.exe received and then waits
        # for the gate file, so cmd.exe cannot exit before the test has read
        # the process handle. Windows PowerShell 5.1 reports ExitCode only
        # for a handle obtained while the process is still running; a handle
        # read after a fast cmd.exe has exited loses the exit code. Both waits
        # are bounded: the batch gives up by itself after its tries run out,
        # and the test kills a straggler after its own timeout, so a failure
        # ends the test and leaves no process behind.
        # The batch and its arguments use relative ASCII names only, resolved
        # through -WorkingDirectory $TestDrive below: the batch file is
        # written as ASCII and cmd.exe prints the command line in the OEM
        # code page, so a TEMP path with a non-ASCII character would come
        # back corrupted, the gate file would never be found, and the test
        # would time out.
        [System.IO.File]::WriteAllLines($batchPath, @(
            '@echo off'
            'echo [%cmdcmdline%]'
            ':wait'
            'if exist cmdline-gate.txt exit /b 0'
            'set /a tries+=1'
            'if %tries% GEQ 120 exit /b 1'
            'ping -n 2 127.0.0.1 >nul'
            'goto wait'
        ), [System.Text.Encoding]::ASCII)
        $cmdArguments = @('/d', '/c', 'call .\print-cmdline.cmd')
        Mock Assert-CmdCommandLineLength { param($CommandLine) $script:measuredCommandLine = $CommandLine }
        . $preflight
        $stdout = Join-Path $TestDrive 'command-line.txt'
        $process = Start-Process -FilePath $cmdExePath -ArgumentList $cmdArguments -WorkingDirectory $TestDrive -WindowStyle Hidden -RedirectStandardOutput $stdout -PassThru
        try {
            # Read the handle while cmd.exe is still waiting for the gate
            # file, then release it and wait for the exit with a timeout.
            $null = $process.Handle
            Set-Content -LiteralPath $gatePath -Value 'go' -Encoding ASCII
            $completed = $process.WaitForExit(60000)
            $completed | Should -BeTrue
            $process.ExitCode | Should -Be 0
        }
        finally {
            if (-not $process.HasExited) {
                try { $process.Kill() } catch { $null = $_ }
            }
            $process.Dispose()
        }
        # Delimit the expansion: the batch echoes the command line inside
        # brackets, including the trailing space that 5.1 adds to its own
        # invocation. Preserve the space inside the brackets because it
        # belongs to lpCommandLine.
        $echoOutput = [System.IO.File]::ReadAllText($stdout).TrimEnd([char[]]" `r`n")
        $echoOutput | Should -BeLike '[[]*]'
        $received = $echoOutput.Substring(1, $echoOutput.Length - 2)
        $script:measuredCommandLine | Should -BeExactly $received
    }

    It 'returns the execution sentinel and availability warning when taskkill cannot be resolved' {
        $originalSystemRoot = $env:SystemRoot
        try {
            # No helper can start from this absent directory, even if PATH has
            # a taskkill executable. No actual process is terminated by this test.
            $env:SystemRoot = Join-Path $TestDrive 'missing-system-root'
            $result = Invoke-TaskKillTree -ProcessId 12345
        }
        finally { $env:SystemRoot = $originalSystemRoot }
        $result.ExitCode | Should -Be ([int]::MinValue)
        ($result.Output -join ' ') | Should -BeLike '*Could not resolve the system taskkill.exe*'
        $warnings = @(Write-TaskKillFailureWarning -RepositoryName probe -ExitCode $result.ExitCode -Output $result.Output 3>&1)
        $warnings.Count | Should -Be 1
        $warnings[0].Message | Should -BeLike '*taskkill could not be started*Could not resolve the system taskkill.exe*'
    }
}

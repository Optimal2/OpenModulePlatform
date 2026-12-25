[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseCompatibleCommands', '',
    Justification = 'Assertions use the repository-pinned Pester 6.1.0 module.')]
param()

# Runs scripts/omp/test-cmd-wrappers.ps1 against stub wrappers in a temporary
# workspace. The script always runs under Windows PowerShell 5.1, the engine it
# targets, whichever engine runs this suite.
Describe 'CMD wrapper validation reports the real process outcome' {
    BeforeAll {
        $script:validatorSource = Join-Path $PSScriptRoot '../scripts/omp/test-cmd-wrappers.ps1'

        function New-WrapperFixture {
            param([Parameter(Mandatory = $true)][string[]]$WrapperLines)

            $root = Join-Path $TestDrive ([Guid]::NewGuid().ToString('N'))
            $workspace = Join-Path $root 'workspace'
            $scripts = Join-Path $workspace 'repo/scripts/omp'
            $output = Join-Path $root 'packages'
            foreach ($folder in @($scripts, $output)) {
                $null = New-Item -ItemType Directory -Path $folder -Force
            }

            # The public minimum timeout of 60 seconds would make the timeout case
            # needlessly slow; only that bound differs from the shipped script.
            $text = [System.IO.File]::ReadAllText((Resolve-Path $script:validatorSource).Path)
            $shortened = $text.Replace('[ValidateRange(60, 3600)]', '[ValidateRange(1, 3600)]')
            if ($shortened -ceq $text) { throw 'The timeout bound to shorten was not found.' }
            $validator = Join-Path $scripts 'test-cmd-wrappers.ps1'
            [System.IO.File]::WriteAllText($validator, $shortened, [System.Text.UTF8Encoding]::new($true))

            [System.IO.File]::WriteAllText(
                (Join-Path $workspace 'repo/omp-components.json'),
                '{ "repositoryKey": "fixture", "repositoryVersion": "1.0.0" }')
            [System.IO.File]::WriteAllText(
                (Join-Path $scripts 'build-universal-package.cmd'),
                ((@('@echo off') + $WrapperLines) -join "`r`n") + "`r`n",
                [System.Text.Encoding]::ASCII)

            $driver = Join-Path $root 'driver.ps1'
            [System.IO.File]::WriteAllText($driver, @'
param([string]$Validator, [string]$Workspace, [string]$Output, [string]$Logs, [int]$TimeoutSeconds, [string]$ResultPath)
$ErrorActionPreference = 'Stop'
$results = @(& $Validator -WorkspaceRoot $Workspace -RepositoryName 'repo' -OutputRoot $Output -LogRoot $Logs -PerRepositoryTimeoutSeconds $TimeoutSeconds)
$json = ConvertTo-Json -InputObject @($results | Select-Object Repository, Status, ExitCode)
[System.IO.File]::WriteAllText($ResultPath, $json)
'@)

            return [pscustomobject]@{
                Validator = $validator
                Workspace = $workspace
                Output = $output
                Logs = Join-Path $root 'logs'
                Driver = $driver
                ResultPath = Join-Path $root 'results.json'
            }
        }

        function Invoke-WrapperFixture {
            param(
                [Parameter(Mandatory = $true)][psobject]$Fixture,
                [Parameter(Mandatory = $true)][int]$TimeoutSeconds
            )

            # Windows PowerShell 5.1 turns native stderr into a terminating error
            # under the Stop preference.
            $previous = $ErrorActionPreference
            $ErrorActionPreference = 'Continue'
            try {
                $log = & powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $Fixture.Driver `
                    -Validator $Fixture.Validator -Workspace $Fixture.Workspace -Output $Fixture.Output `
                    -Logs $Fixture.Logs -TimeoutSeconds $TimeoutSeconds -ResultPath $Fixture.ResultPath 2>&1 | Out-String
            }
            finally {
                $ErrorActionPreference = $previous
            }

            if (-not (Test-Path -LiteralPath $Fixture.ResultPath -PathType Leaf)) {
                throw "The validator returned no results: $log"
            }
            $parsed = [System.IO.File]::ReadAllText($Fixture.ResultPath) | ConvertFrom-Json
            return @($parsed)
        }
    }

    It 'Reports OK and exit code 0 for a wrapper that succeeds' {
        $fixture = New-WrapperFixture -WrapperLines @(
            '"%SystemRoot%\System32\ping.exe" -n 3 127.0.0.1 >nul'
            '>"%~3\fixture__global__1.0.0.zip" echo 0123456789012345678901234567890123456789'
            'exit /b 0'
        )

        $results = @(Invoke-WrapperFixture -Fixture $fixture -TimeoutSeconds 60)

        $results.Count | Should -Be 1
        $results[0].Repository | Should -Be 'repo'
        $results[0].Status | Should -Be 'OK'
        $results[0].ExitCode | Should -Be 0
    }

    It 'Reports Failed and the exit code of a wrapper that fails' {
        $fixture = New-WrapperFixture -WrapperLines @(
            '"%SystemRoot%\System32\ping.exe" -n 3 127.0.0.1 >nul'
            'exit /b 3'
        )

        $results = @(Invoke-WrapperFixture -Fixture $fixture -TimeoutSeconds 60)

        $results.Count | Should -Be 1
        $results[0].Status | Should -Be 'Failed'
        $results[0].ExitCode | Should -Be 3
    }

    It 'Stops the process tree and reports Timeout for a wrapper that hangs' {
        # Bounded, so a wrapper that is not stopped still ends on its own.
        $fixture = New-WrapperFixture -WrapperLines @(
            'for /L %%i in (1,1,40) do ('
            '  >>"%~3\beat.txt" echo beat'
            '  "%SystemRoot%\System32\ping.exe" -n 2 127.0.0.1 >nul'
            ')'
        )

        $results = @(Invoke-WrapperFixture -Fixture $fixture -TimeoutSeconds 3)

        $results.Count | Should -Be 1
        $results[0].Status | Should -Be 'Timeout'

        $beatPath = Join-Path $fixture.Output 'beat.txt'
        $beatLength = [System.IO.FileInfo]::new($beatPath).Length
        $beatLength | Should -BeGreaterThan 0
        Start-Sleep -Seconds 4
        [System.IO.FileInfo]::new($beatPath).Length | Should -Be $beatLength
    }
}

# Pester 6's 'Should -Be/-Match' parameters are provided by the pinned Pester
# module (6.1.0), not by the inbox Pester 3.4.0 profile the compatibility rule
# measures against; suppress for the whole file, not per assertion.
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseCompatibleCommands', '',
    Justification = 'Pester 6 dialect: parameters come from the pinned Pester module, not the inbox 3.4.0 profile.')]
param()

# Runs the gate in a synthetic repository whose module cache holds a stub
# analyzer that reports nothing. That is what the real one does with a syntax
# error under the Error/Warning selection in the settings file, and it keeps
# the test off the network.

Describe 'run-script-analyzer.ps1 syntax errors' {
    BeforeAll {
        . (Join-Path $PSScriptRoot 'Universal-Package-Provenance.TestHelpers.ps1')

        function Invoke-AnalyzerGate {
            param([Parameter(Mandatory = $true)][string]$ScriptText)

            $root = Join-Path $TestDrive ([Guid]::NewGuid().ToString('N'))
            $scriptsRoot = Join-Path $root 'scripts\omp'
            $moduleRoot = Join-Path $root '.psmodules\PSScriptAnalyzer\1.25.0'
            $null = New-Item -ItemType Directory -Path $scriptsRoot -Force
            $null = New-Item -ItemType Directory -Path $moduleRoot -Force
            foreach ($name in @('run-script-analyzer.ps1', 'pester-bootstrap.ps1', 'PSScriptAnalyzerSettings.psd1')) {
                Copy-Item -LiteralPath (Join-Path $script:RepoRoot "scripts\omp\$name") -Destination $scriptsRoot
            }
            [System.IO.File]::WriteAllText((Join-Path $moduleRoot 'PSScriptAnalyzer.psd1'),
                "@{ RootModule = 'PSScriptAnalyzer.psm1'; ModuleVersion = '1.25.0'; FunctionsToExport = @('Invoke-ScriptAnalyzer') }")
            [System.IO.File]::WriteAllText((Join-Path $moduleRoot 'PSScriptAnalyzer.psm1'),
                'function Invoke-ScriptAnalyzer { param([string]$Path, [string]$Settings) }')

            # No BOM, like most scripts in the repository.
            [System.IO.File]::WriteAllText((Join-Path $root 'scripts\sample.ps1'), $ScriptText,
                (New-Object System.Text.UTF8Encoding($false)))
            $null = Invoke-ProvenanceGit -Root $root -Arguments @('init', '-q')
            $null = Invoke-ProvenanceGit -Root $root -Arguments @('add', 'scripts')

            # A child process of the current engine: the gate ends with 'exit'
            # and imports a module.
            $engine = (Get-Process -Id $PID).Path
            $previousErrorActionPreference = $ErrorActionPreference
            $ErrorActionPreference = 'Continue'
            try {
                $output = & $engine -NoProfile -NonInteractive -File (Join-Path $scriptsRoot 'run-script-analyzer.ps1') 2>&1 |
                    Out-String -Width 4096
                $exitCode = $LASTEXITCODE
            }
            finally {
                $ErrorActionPreference = $previousErrorActionPreference
            }

            return [pscustomobject]@{ ExitCode = $exitCode; Output = $output }
        }
    }

    It 'Fails on a committed script with a missing brace and names the file' {
        $result = Invoke-AnalyzerGate -ScriptText "function Test-Sample {`n    'no closing brace'`n"

        $result.ExitCode | Should -Be 1 -Because $result.Output
        $result.Output | Should -Match 'ParseError: .*sample\.ps1:1:'
        $result.Output | Should -Match 'Script analyzer grind FAILED'
    }

    It 'Passes a valid script with UTF-8 punctuation and no BOM' {
        $dash = [string][char]0x2014
        $result = Invoke-AnalyzerGate -ScriptText "Write-Output `"left $dash right`"`n"

        $result.ExitCode | Should -Be 0 -Because $result.Output
        $result.Output | Should -Match 'Script analyzer grind PASSED'
    }
}

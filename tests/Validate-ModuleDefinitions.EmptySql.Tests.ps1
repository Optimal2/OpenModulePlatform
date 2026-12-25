# Pester assertions are supplied by the repository's pinned module.
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseCompatibleCommands', '',
    Justification = 'Pester 6 assertions are provided by the pinned module.')]
param()

Describe 'Module definition validator with empty SQL text' {
    BeforeAll {
        # Import only the two functions; the script itself validates a repository when it runs.
        $scriptPath = Join-Path (Split-Path -Parent $PSScriptRoot) 'scripts\omp\validate-module-definitions.ps1'
        $tokens = $null
        $parseErrors = $null
        $ast = [System.Management.Automation.Language.Parser]::ParseFile($scriptPath, [ref]$tokens, [ref]$parseErrors)
        $parseErrors.Count | Should -Be 0
        $definitions = @($ast.FindAll({
            param($node)
            $node -is [System.Management.Automation.Language.FunctionDefinitionAst]
        }, $true) | Where-Object { @('Get-Sha256Hex', 'ConvertTo-PortableModuleDefinitionSql') -contains $_.Name })
        $definitions.Count | Should -Be 2
        . ([scriptblock]::Create(($definitions | ForEach-Object { $_.Extent.Text }) -join "`n"))
    }

    It 'converts empty SQL text to empty text' {
        ConvertTo-PortableModuleDefinitionSql -SqlText '' | Should -BeExactly ''
    }

    It 'returns the SHA-256 hash of empty text' {
        Get-Sha256Hex -Text '' |
            Should -BeExactly 'e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855'
    }
}

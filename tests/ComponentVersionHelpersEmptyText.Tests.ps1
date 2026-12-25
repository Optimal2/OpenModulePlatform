# Pester assertions are supplied by the repository's pinned module.
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseCompatibleCommands', '',
    Justification = 'Pester 6 assertions are provided by the pinned module.')]
param()

Describe 'Component version helpers with empty text' {
    BeforeAll {
        . (Join-Path (Split-Path -Parent $PSScriptRoot) 'scripts\omp\validate-component-versions.helpers.ps1')
    }

    It 'converts empty SQL text to empty text' {
        ConvertTo-PortableModuleDefinitionSql -SqlText '' | Should -BeExactly ''
        ConvertTo-NormalizedSql -SqlText '' | Should -BeExactly ''
    }

    It 'returns the SHA-256 hash of empty text' {
        Get-Sha256Hex -Text '' |
            Should -BeExactly 'e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855'
    }
}

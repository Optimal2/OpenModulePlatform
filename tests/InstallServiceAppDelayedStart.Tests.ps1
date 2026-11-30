# Pester assertions are supplied by the repository's pinned module.
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseCompatibleCommands', '',
    Justification = 'Pester 6 assertions are provided by the pinned module.')]
param()

Describe 'Example service app startup mode' {
    BeforeAll {
        $sourcePath = Join-Path $PSScriptRoot '..\examples\ServiceAppModule\ServiceApp\Deploy\Install-Service.ps1'
        $tokens = $null
        $errors = $null
        $ast = [System.Management.Automation.Language.Parser]::ParseFile($sourcePath, [ref]$tokens, [ref]$errors)
        $errors.Count | Should -Be 0

        foreach ($name in 'Test-BuiltInServiceAccount', 'Get-ServiceStartMode') {
            $definition = $ast.Find({
                param($node)
                $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $name
            }, $true)
            . ([scriptblock]::Create($definition.Extent.Text))
        }
    }

    It 'classifies account <AccountName> as built-in: <BuiltIn>' -ForEach @(
        @{ AccountName = $null; BuiltIn = $true },
        @{ AccountName = ' '; BuiltIn = $true },
        @{ AccountName = 'LocalSystem'; BuiltIn = $true },
        @{ AccountName = '.\LocalSystem'; BuiltIn = $true },
        @{ AccountName = 'nt authority\system'; BuiltIn = $true },
        @{ AccountName = 'LocalService'; BuiltIn = $true },
        @{ AccountName = 'LOCAL SERVICE'; BuiltIn = $true },
        @{ AccountName = 'NT AUTHORITY\LocalService'; BuiltIn = $true },
        @{ AccountName = 'NT AUTHORITY\LOCAL SERVICE'; BuiltIn = $true },
        @{ AccountName = 'NetworkService'; BuiltIn = $true },
        @{ AccountName = 'NETWORK SERVICE'; BuiltIn = $true },
        @{ AccountName = 'NT AUTHORITY\NetworkService'; BuiltIn = $true },
        @{ AccountName = 'NT AUTHORITY\NETWORK SERVICE'; BuiltIn = $true },
        @{ AccountName = ' NT SERVICE\ExampleService '; BuiltIn = $true },
        @{ AccountName = '<domain>\<account>'; BuiltIn = $false },
        @{ AccountName = '.\<account>'; BuiltIn = $false }
    ) {
        Test-BuiltInServiceAccount -AccountName $AccountName | Should -Be $BuiltIn
    }

    It 'maps <StartupType> to <Expected> for account <AccountName> and opt-out <OptOut>' -ForEach @(
        @{ StartupType = 'Automatic'; AccountName = '<domain>\<account>'; OptOut = $false; Expected = 'delayed-auto' },
        @{ StartupType = 'Automatic'; AccountName = '<domain>\<account>'; OptOut = $true; Expected = 'auto' },
        @{ StartupType = 'Automatic'; AccountName = 'NT SERVICE\ExampleService'; OptOut = $false; Expected = 'auto' },
        @{ StartupType = 'Automatic'; AccountName = ''; OptOut = $false; Expected = 'auto' },
        @{ StartupType = 'Manual'; AccountName = '<domain>\<account>'; OptOut = $false; Expected = 'demand' },
        @{ StartupType = 'Disabled'; AccountName = '<domain>\<account>'; OptOut = $false; Expected = 'disabled' }
    ) {
        Get-ServiceStartMode -StartupType $StartupType -AccountName $AccountName `
            -NoDelayedAutoStartForCustomAccounts:$OptOut | Should -Be $Expected
    }
}

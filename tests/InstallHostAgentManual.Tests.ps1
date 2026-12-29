# Pester assertions are supplied by the repository's pinned module.
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseCompatibleCommands', '',
    Justification = 'Pester 6 assertions are provided by the pinned module.')]
param()

Describe 'Manual HostAgent installation service and path guards' {
    BeforeAll {
        $script:sourcePath = Join-Path $PSScriptRoot '..\scripts\deployment\install-hostagent-manual.ps1'
        $script:sourceText = [System.IO.File]::ReadAllText($script:sourcePath)
        $tokens = $null
        $errors = $null
        $ast = [System.Management.Automation.Language.Parser]::ParseFile($script:sourcePath, [ref]$tokens, [ref]$errors)
        $errors.Count | Should -Be 0
        $script:functionDefinitions = foreach ($name in @(
            'Get-ExistingHostAgentServices',
            'Resolve-ReferenceServiceName',
            'Stop-ServiceIfRunning',
            'Invoke-ScChecked',
            'Disable-OtherServices',
            'ConvertFrom-SecureStringToPlainText',
            'Install-OrUpdateService',
            'New-ServiceBinaryPath',
            'Quote-BinaryPathArgument',
            'Test-ServiceExists',
            'Test-BuiltInServiceAccount')) {
            $function = $ast.Find({ param($node)
                $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $name
            }, $true)
            $function.Extent.Text
        }
    }

    BeforeEach {
        . ([scriptblock]::Create($script:functionDefinitions -join [Environment]::NewLine))
    }

    It 'sets crash recovery when creating or updating a HostAgent service' -ForEach @(
        @{ Exists = $false; Verb = 'create' }
        @{ Exists = $true; Verb = 'config' }
    ) {
        Mock Test-ServiceExists { $Exists }
        Mock Invoke-ScChecked {}

        Install-OrUpdateService -Name 'Contoso.HostAgent.1.2.3' -DisplayName 'Contoso HostAgent' `
            -ExecutablePath 'C:\OMP\HostAgent.exe' -AccountName 'LocalSystem'

        Should -Invoke Invoke-ScChecked -Times 1 -Exactly -ParameterFilter { $Arguments[0] -eq $Verb }
        Should -Invoke Invoke-ScChecked -Times 1 -Exactly -ParameterFilter {
            ($Arguments -join ' ') -eq 'failure Contoso.HostAgent.1.2.3 reset= 86400 actions= restart/5000/restart/30000/none/0'
        }
    }

    It 'excludes Sentinel from HostAgent service enumeration' {
        Mock Get-CimInstance {
            @(
                [pscustomobject]@{ Name = 'OMP.HostAgent.1.2.3'; State = 'Running' },
                [pscustomobject]@{ Name = 'OMP.HostAgent.Sentinel'; State = 'Running' }
            )
        }

        $services = @(Get-ExistingHostAgentServices -Prefix 'OMP.HostAgent')

        $services.Name | Should -Be @('OMP.HostAgent.1.2.3')
    }

    It 'does not stop or disable Sentinel with the other HostAgent services' {
        Mock Get-CimInstance {
            @(
                [pscustomobject]@{ Name = 'OMP.HostAgent.1.2.2'; State = 'Running' },
                [pscustomobject]@{ Name = 'OMP.HostAgent.Sentinel'; State = 'Running' }
            )
        }
        Mock Stop-ServiceIfRunning {}
        Mock Invoke-ScChecked {}
        Mock Write-Host {}

        Disable-OtherServices -Prefix 'OMP.HostAgent' -TargetName 'OMP.HostAgent.1.2.3'

        Should -Invoke Stop-ServiceIfRunning -Times 1 -Exactly -ParameterFilter { $Name -eq 'OMP.HostAgent.1.2.2' }
        Should -Invoke Stop-ServiceIfRunning -Times 0 -Exactly -ParameterFilter { $Name -eq 'OMP.HostAgent.Sentinel' }
        Should -Invoke Invoke-ScChecked -Times 1 -Exactly -ParameterFilter {
            $Arguments[0] -eq 'config' -and $Arguments[1] -eq 'OMP.HostAgent.1.2.2' -and
                $Arguments[2] -eq 'start=' -and $Arguments[3] -eq 'disabled'
        }
    }

    It 'rejects Sentinel as an explicit account reference service' {
        { Resolve-ReferenceServiceName -ExplicitName 'OMP.HostAgent.Sentinel' -Prefix 'OMP.HostAgent' -TargetName 'OMP.HostAgent.1.2.3' } |
            Should -Throw '*Sentinel*reference*'
    }

    It 'recognizes built-in service account alias <AccountName> without a password' -ForEach @(
        @{ AccountName = 'LocalSystem' },
        @{ AccountName = '.\LocalSystem' },
        @{ AccountName = 'NT AUTHORITY\SYSTEM' },
        @{ AccountName = 'LocalService' },
        @{ AccountName = 'LOCAL SERVICE' },
        @{ AccountName = 'NT AUTHORITY\LocalService' },
        @{ AccountName = 'NT AUTHORITY\LOCAL SERVICE' },
        @{ AccountName = '.\LocalService' },
        @{ AccountName = 'NetworkService' },
        @{ AccountName = 'NETWORK SERVICE' },
        @{ AccountName = 'NT AUTHORITY\NetworkService' },
        @{ AccountName = 'NT AUTHORITY\NETWORK SERVICE' },
        @{ AccountName = '.\NetworkService' },
        @{ AccountName = 'nt authority\system' },
        @{ AccountName = ' NT SERVICE\ExampleService ' },
        @{ AccountName = ' ' },
        @{ AccountName = '' },
        @{ AccountName = $null }
    ) {
        Test-BuiltInServiceAccount -AccountName $AccountName | Should -BeTrue
    }

    It 'still requires credentials for a non-built-in service account' {
        Test-BuiltInServiceAccount -AccountName '<domain>\<account>' | Should -BeFalse
    }

    It 'uses <ExpectedMode> for <Operation> with account <AccountName> and opt-out <OptOut>' -ForEach @(
        @{ Operation = 'create'; AccountName = '<domain>\<account>'; OptOut = $false; ExpectedMode = 'delayed-auto' },
        @{ Operation = 'config'; AccountName = '<domain>\<account>'; OptOut = $false; ExpectedMode = 'delayed-auto' },
        @{ Operation = 'config'; AccountName = '<domain>\<account>'; OptOut = $true; ExpectedMode = 'auto' },
        @{ Operation = 'create'; AccountName = 'LocalSystem'; OptOut = $false; ExpectedMode = 'auto' },
        @{ Operation = 'config'; AccountName = 'NT SERVICE\ExampleService'; OptOut = $false; ExpectedMode = 'auto' }
    ) {
        Mock Test-ServiceExists { $Operation -eq 'config' }
        Mock Invoke-ScChecked {}
        Mock Read-Host { throw 'Unexpected password prompt.' }
        $password = $null
        if ($AccountName -eq '<domain>\<account>') {
            $password = New-Object System.Security.SecureString
            foreach ($character in 'fixture-only'.ToCharArray()) { $password.AppendChar($character) }
        }

        Install-OrUpdateService -Name 'OMP.HostAgent.1.2.3' -ExecutablePath 'HostAgent.exe' `
            -DisplayName 'HostAgent' -AccountName $AccountName -AccountPassword $password `
            -NoDelayedAutoStartForCustomAccounts:$OptOut

        Should -Invoke Invoke-ScChecked -Times 1 -Exactly -ParameterFilter {
            $Arguments[0] -eq $Operation -and $Arguments[4] -eq 'start=' -and
                $Arguments[5] -eq $ExpectedMode -and $Arguments -notcontains 'depend='
        }
    }

    It 'writes the credential-store setting for the final path rather than staging' {
        $script:sourceText | Should -Match '-TargetInstallPath\s+\$targetInstallPath\s+`'
        $script:sourceText | Should -Not -Match '-TargetInstallPath\s+\$stagingPath\s+`'
    }
}

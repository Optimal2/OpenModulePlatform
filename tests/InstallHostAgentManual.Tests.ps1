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
            'Find-HostAgentPayloadDirectory',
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

    It 'returns <Expected> for payload folders <Folders> below <Root>' -ForEach @(
        @{ Root = 'publish'; Folders = @('.'); Expected = 'publish' }
        @{ Root = '1.2.3'; Folders = @('.'); Expected = '1.2.3' }
        @{ Root = 'store'; Folders = @('HostAgent'); Expected = 'store\HostAgent' }
        @{ Root = 'store'; Folders = @('1.2.2', '1.2.3'); Expected = 'store\1.2.3' }
        @{ Root = 'store'; Folders = @('v1.2.3\win-x64', '1.2.2'); Expected = 'store\v1.2.3\win-x64' }
        @{ Root = 'empty'; Folders = @(); Expected = '' }
    ) {
        $caseRoot = Join-Path $TestDrive ([Guid]::NewGuid().ToString('N') + '\9.9.9')
        $inputRoot = Join-Path $caseRoot $Root
        $null = New-Item -ItemType Directory -Path $inputRoot -Force
        foreach ($folder in $Folders) {
            $null = New-Item -ItemType File -Path (Join-Path $inputRoot "$folder\OpenModulePlatform.HostAgent.WindowsService.exe") -Force
        }

        $result = Find-HostAgentPayloadDirectory -Root $inputRoot -VersionText '1.2.3'

        if ($Expected -eq '') { $result | Should -Be '' }
        else { $result | Should -Be (Join-Path $caseRoot $Expected) }
    }

    It 'stops when the payload folders <Folders> below <Root> do not name one HostAgent 1.2.3' -ForEach @(
        @{ Root = '1.2.2'; Folders = @('.'); Message = '*1.2.3 was not found*1.2.2*' }
        @{ Root = 'store'; Folders = @('1.2.2'); Message = '*1.2.3 was not found*1.2.2*' }
        @{ Root = 'store'; Folders = @('1.2.3-rc.1'); Message = '*1.2.3 was not found*1.2.3-rc.1*' }
        @{ Root = 'store'; Folders = @('new', 'old'); Message = '*Several HostAgent folders*new*old*' }
    ) {
        $inputRoot = Join-Path $TestDrive ([Guid]::NewGuid().ToString('N') + "\$Root")
        foreach ($folder in $Folders) {
            $null = New-Item -ItemType File -Path (Join-Path $inputRoot "$folder\OpenModulePlatform.HostAgent.WindowsService.exe") -Force
        }

        { Find-HostAgentPayloadDirectory -Root $inputRoot -VersionText '1.2.3' } | Should -Throw $Message
    }

    It 'prefers <Expected> among <Folders> for HostAgent <Version>' -ForEach @(
        @{ Folders = @('1.2.3', '1.2.3-rc.1'); Version = '1.2.3'; Expected = '1.2.3' }
        @{ Folders = @('1.2.3', '1.2.3-rc.1'); Version = '1.2.3-rc.1'; Expected = '1.2.3-rc.1' }
        @{ Folders = @('V1.2.3', '1.2.2', 'copy'); Version = '1.2.3'; Expected = 'V1.2.3' }
        @{ Folders = @('2025.1.1', 'copy'); Version = '2026.1.1'; Expected = 'copy' }
    ) {
        $inputRoot = Join-Path $TestDrive ([Guid]::NewGuid().ToString('N') + '\store')
        foreach ($folder in $Folders) {
            $null = New-Item -ItemType File -Path (Join-Path $inputRoot "$folder\OpenModulePlatform.HostAgent.WindowsService.exe") -Force
        }

        Find-HostAgentPayloadDirectory -Root $inputRoot -VersionText $Version | Should -Be (Join-Path $inputRoot $Expected)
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

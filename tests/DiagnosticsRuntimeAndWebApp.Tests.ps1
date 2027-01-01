# Pester assertions are supplied by the repository's pinned module.
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseCompatibleCommands', '',
    Justification = 'Pester 6 assertions are provided by the pinned module.')]
param()

# The diagnostics scripts inspect the machine as soon as they run, so these
# suites load only the functions and the statement under test from the source.
Describe 'Connection string redaction in <_>' -ForEach @(
    'Test-HostAgentAdminDiagnostics.ps1',
    'Test-HostAgentRuntimeIdentityDiagnostics.ps1',
    'Test-OmpWebAppDiagnostics.ps1'
) {
    BeforeAll {
        $ast = (Get-Command (Join-Path (Split-Path -Parent $PSScriptRoot) "scripts\diagnostics\$_")).ScriptBlock.Ast
        $definitions = @($ast.FindAll({
            param($node)
            $node -is [Management.Automation.Language.FunctionDefinitionAst]
        }, $true) | Where-Object { @('Protect-ConnectionString', 'Redact-ConfigValue') -contains $_.Name })
        . ([scriptblock]::Create(($definitions | ForEach-Object { $_.Extent.Text }) -join "`n"))
    }

    It 'masks the SQL login and keeps the server' {
        $result = Protect-ConnectionString 'Data Source=db.example;User ID=sample-login;Password=sample-value'

        $result | Should -Not -Match 'sample-value'
        $result | Should -Not -Match 'sample-login'
        $result | Should -Match 'password=\*\*\*'
        $result | Should -Match 'db\.example'
    }

    It 'masks a quoted password that contains a separator' {
        $result = Protect-ConnectionString 'Data Source=db.example;Pwd="first-part;second-part"'

        $result | Should -Not -Match 'first-part|second-part'
    }

    It 'keeps an integrated security connection string readable' {
        $result = Protect-ConnectionString 'Data Source=db.example;Integrated Security=True'

        $result | Should -Match 'data source=db\.example'
        $result | Should -Match 'integrated security=True'
        $result | Should -Not -Match '\*\*\*'
    }

    It 'masks the password of a flat connection string setting' {
        if (-not (Get-Command Redact-ConfigValue -ErrorAction SilentlyContinue)) {
            Set-ItResult -Skipped -Because 'this script reports no configuration values'
            return
        }
        $result = Redact-ConfigValue -Key 'ReportConnectionString' -Value 'Data Source=db.example;Password=sample-value'

        $result | Should -Not -Match 'sample-value'
        $result | Should -Match 'db\.example'
    }
}

Describe 'HostAgent runtime identity diagnostics' {
    BeforeAll {
        $ast = (Get-Command (Join-Path (Split-Path -Parent $PSScriptRoot) 'scripts\diagnostics\Test-HostAgentRuntimeIdentityDiagnostics.ps1')).ScriptBlock.Ast
        $definitions = @($ast.FindAll({
            param($node)
            $node -is [Management.Automation.Language.FunctionDefinitionAst]
        }, $true) | Where-Object { @('Convert-DataTableRows', 'Invoke-HostAgentRunOnce') -contains $_.Name })
        . ([scriptblock]::Create(($definitions | ForEach-Object { $_.Extent.Text }) -join "`n"))
    }

    Context 'procedure permission check' {
        BeforeAll {
            $statement = $ast.FindAll({
                param($node)
                $node -is [Management.Automation.Language.TryStatementAst]
            }, $true) |
                Where-Object { $_.Extent.Text.Contains("'HostAgent procedure permissions'") } |
                Sort-Object { $_.Extent.Text.Length } |
                Select-Object -First 1
            $runCheck = [scriptblock]::Create($statement.Extent.Text)

            function Invoke-SqlRows {
                param($ConnectionString, $Query, $Parameters)
                return Convert-DataTableRows -Table $procedureTable
            }
            function Add-Check {
                param($Area, $Name, $Status, $Detail, $Data)
                $recorded.Status = $Status
                $recorded.Data = $Data
            }
        }

        It 'reports <Expected> when ObjectExists is <Exists> and CanExecute is <CanExecute>' -ForEach @(
            @{ Exists = $true; CanExecute = 1; Expected = 'OK' }
            @{ Exists = $true; CanExecute = 0; Expected = 'Fail' }
            @{ Exists = $false; CanExecute = [DBNull]::Value; Expected = 'Fail' }
        ) {
            $connectionString = 'unused'
            $recorded = @{}
            $procedureTable = New-Object System.Data.DataTable
            [void]$procedureTable.Columns.Add('ObjectName', [string])
            [void]$procedureTable.Columns.Add('ObjectExists', [bool])
            [void]$procedureTable.Columns.Add('CanExecute', [int])
            [void]$procedureTable.Rows.Add('omp.MaterializeInstanceTemplate', $Exists, $CanExecute)

            & $runCheck

            $recorded.Status | Should -BeExactly $Expected
            $recorded.Data.ObjectName | Should -BeExactly 'omp.MaterializeInstanceTemplate'
        }
    }

    Context 'run-once cycle' {
        BeforeAll {
            # The function starts the exe directly when it exists. Its arguments
            # pass through Format-Argument, which here points a copy of cmd.exe
            # at a loop that prints far more than a pipe buffer holds (about
            # 32 KB against a ~4 KB buffer, measured): a blocked drain still
            # hangs it. A dotnet MSBuild project did this before, but dotnet
            # startup scales from seconds idle to ~50 s on two loaded CPUs and
            # past the 90 s limit on a contended hub (measured); cmd.exe starts
            # in milliseconds, so the timeout keeps catching a real hang
            # instead of a slow tool start.
            function Format-Argument {
                param([string]$Argument)
                if ($Argument -eq '--run-once') {
                    return '/d /c for /l %i in (1,1,150) do @echo line %i ' + ('x' * 200) + ' & @echo output complete'
                }
                return ''
            }

            $basePath = Join-Path $TestDrive 'hostagent'
            $null = New-Item -ItemType Directory -Path $basePath -Force
            Copy-Item -LiteralPath (Join-Path $env:SystemRoot 'System32\cmd.exe') -Destination (Join-Path $basePath 'OpenModulePlatform.HostAgent.WindowsService.exe')
        }

        It 'lets a process with much console output finish and returns all of it' {
            # 240 s is about twice the slowest true drain measured under the
            # prescribed loaded shape (125 s for the earlier 115 KB workload on
            # two contended CPUs; the 150-line workload usually drains in well
            # under a minute but its scheduling tail is load-, not volume-bound).
            $result = Invoke-HostAgentRunOnce -BasePath $basePath -ServiceName 'sample' -TimeoutSeconds 240

            $result.TimedOut | Should -BeFalse
            $result.ExitCode | Should -Be 0
            $result.StandardOutput | Should -Match 'line 1 '
            $result.StandardOutput | Should -Match 'output complete'
        }
    }
}

Describe 'HostAgent admin diagnostics service candidates' {
    BeforeAll {
        $ast = (Get-Command (Join-Path (Split-Path -Parent $PSScriptRoot) 'scripts\diagnostics\Test-HostAgentAdminDiagnostics.ps1')).ScriptBlock.Ast
        $definition = $ast.Find({
            param($node)
            $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Test-HostAgentServiceCandidate'
        }, $true)
        . ([scriptblock]::Create($definition.Extent.Text))
    }

    It 'returns <Expected> for service <Name> that runs <PathName>' -ForEach @(
        @{ Name = 'OMP.HostAgent.1.2.3'; PathName = $null; Expected = $true }
        @{ Name = 'Contoso.Agent'; PathName = '"C:\OMP Runtime\OpenModulePlatform.HostAgent.WindowsService.exe" --environment Production'; Expected = $true }
        @{ Name = 'Contoso.Agent'; PathName = 'C:\OMP\OpenModulePlatform.HostAgent.WindowsService.exe'; Expected = $true }
        @{ Name = 'Contoso.Agent'; PathName = 'dotnet C:\OMP\OpenModulePlatform.HostAgent.WindowsService.dll'; Expected = $true }
        @{ Name = 'Contoso.Other'; PathName = 'C:\OMP\OpenModulePlatform.HostAgent.WindowsService.exe.old\other.exe'; Expected = $false }
        @{ Name = 'Spooler'; PathName = 'C:\Windows\System32\spoolsv.exe'; Expected = $false }
    ) {
        Test-HostAgentServiceCandidate -Name $Name -PathName $PathName | Should -Be $Expected
    }
}

Describe 'HostAgent admin diagnostics procedure permission check' {
    BeforeAll {
        $ast = (Get-Command (Join-Path (Split-Path -Parent $PSScriptRoot) 'scripts\diagnostics\Test-HostAgentAdminDiagnostics.ps1')).ScriptBlock.Ast
        $definitions = @($ast.FindAll({
            param($node)
            $node -is [Management.Automation.Language.FunctionDefinitionAst]
        }, $true) | Where-Object { $_.Name -eq 'Convert-DataTableRows' })
        . ([scriptblock]::Create(($definitions | ForEach-Object { $_.Extent.Text }) -join "`n"))

        $statement = $ast.FindAll({
            param($node)
            $node -is [Management.Automation.Language.TryStatementAst]
        }, $true) |
            Where-Object { $_.Extent.Text.Contains("'HostAgent procedure permissions'") } |
            Sort-Object { $_.Extent.Text.Length } |
            Select-Object -First 1
        $runCheck = [scriptblock]::Create($statement.Extent.Text)

        function Invoke-SqlRows {
            param($ConnectionString, $Query, $Parameters)
            return Convert-DataTableRows -Table $procedureTable
        }
        function Add-Check {
            param($Area, $Name, $Status, $Detail, $Data)
            $recorded.Status = $Status
            $recorded.Data = $Data
        }
    }

    It 'reports <Expected> when ObjectExists is <Exists> and CanExecute is <CanExecute>' -ForEach @(
        @{ Exists = $true; CanExecute = 1; Expected = 'OK' }
        @{ Exists = $true; CanExecute = 0; Expected = 'Warn' }
        @{ Exists = $false; CanExecute = [DBNull]::Value; Expected = 'Warn' }
    ) {
        $connectionString = 'unused'
        $recorded = @{}
        $procedureTable = New-Object System.Data.DataTable
        [void]$procedureTable.Columns.Add('ObjectName', [string])
        [void]$procedureTable.Columns.Add('ObjectExists', [bool])
        [void]$procedureTable.Columns.Add('CanExecute', [int])
        [void]$procedureTable.Rows.Add('omp.MaterializeInstanceTemplate', $Exists, $CanExecute)

        & $runCheck

        $recorded.Status | Should -BeExactly $Expected
        $recorded.Data.ObjectName | Should -BeExactly 'omp.MaterializeInstanceTemplate'
    }
}

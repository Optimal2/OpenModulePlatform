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
            # The function starts the exe directly when it exists. Its
            # arguments pass through Format-Argument, which here points the
            # copied findstr.exe at a 105 KB input file: far more than a pipe
            # buffer holds, so an implementation that stops draining the
            # output while the process runs blocks it until the timeout.
            # findstr writes the file in large blocks, so the drain finishes
            # quickly and the timeout only catches a real hang, even on two
            # contended CPUs. No shell is copied or renamed; findstr.exe is a
            # text tool.
            $script:noisePath = Join-Path $TestDrive 'hostagent-noise.txt'
            $noiseLines = 1..500 | ForEach-Object { 'line ' + $_ + ' ' + ('x' * 200) }
            $noiseLines += 'output complete'
            Set-Content -LiteralPath $script:noisePath -Value $noiseLines -Encoding ASCII
            function Format-Argument {
                param([string]$Argument)
                if ($Argument -eq '--run-once') {
                    return '"^" "' + $script:noisePath + '"'
                }
                return ''
            }

            $basePath = Join-Path $TestDrive 'hostagent'
            $null = New-Item -ItemType Directory -Path $basePath -Force
            Copy-Item -LiteralPath (Join-Path $env:SystemRoot 'System32\findstr.exe') -Destination (Join-Path $basePath 'OpenModulePlatform.HostAgent.WindowsService.exe')
        }

        It 'lets a process with much console output finish and returns all of it' {
            # 30 s is about fifteen times the slowest drained run measured
            # for this workload (up to 2.0 s under load); a run that stops
            # draining blocks on the full pipe and hits the timeout instead.
            $result = Invoke-HostAgentRunOnce -BasePath $basePath -ServiceName 'sample' -TimeoutSeconds 30

            $result.TimedOut | Should -BeFalse
            $result.ExitCode | Should -Be 0
            $outputLines = @($result.StandardOutput -split "`r?`n" | Where-Object { $_ -ne '' })
            $outputLines[0] | Should -Match 'line 1 '
            $outputLines[-2] | Should -Match 'line 500 '
            $outputLines[-1] | Should -BeExactly 'output complete'
            ([regex]::Matches($result.StandardOutput, 'output complete')).Count | Should -Be 1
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

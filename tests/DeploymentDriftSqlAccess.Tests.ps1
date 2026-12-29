# Pester 6's 'Should -Be/-Not -Be/-Match' parameters are provided by the pinned
# Pester module (6.1.0), not by the inbox Pester 3.4.0 profile the compatibility
# rule measures against; suppress for the whole file, not per assertion.
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseCompatibleCommands', '',
    Justification = 'Pester 6 dialect: parameters come from the pinned Pester module, not the inbox 3.4.0 profile.')]
param()
<#
.SYNOPSIS
Pester tests for the SQL-access check in scripts/diagnostics/Get-OmpDeploymentDrift.ps1.

.DESCRIPTION
A web app whose pool account has no SQL login used to report in sync: the
drift script never looked at server principals. These suites dot-source the
shipping script -- its tail runs nothing when dot-sourced -- and prove the
SQL-access states (including login missing, database user missing, server or
database principals not readable) plus shared-identity reporting, with the SQL and IIS lookups
mocked. OMP_DRIFT_SCRIPT_PATH may point the suites at another copy of the
drift script (the red/green proof runs them against the pre-change script);
it defaults to the repository copy.
#>

Describe 'Deployment drift local SQL Server' {
    BeforeAll {
        $path = Join-Path $PSScriptRoot '../scripts/diagnostics/Get-OmpDeploymentDrift.ps1'
        if ($env:OMP_DRIFT_SCRIPT_PATH) { $path = $env:OMP_DRIFT_SCRIPT_PATH }
        . $path
    }

    It 'Checks dbo, a missing user and a renamed user by SID on localhost' {
        $db = 'DriftTest_' + [guid]::NewGuid().ToString('N')
        $connection = [System.Data.SqlClient.SqlConnection]::new(
            'Server=localhost;Database=master;Integrated Security=true;Connect Timeout=4;Pooling=false;TrustServerCertificate=true')
        $created = $false
        try {
            try { $connection.Open() }
            catch {
                Set-ItResult -Skipped -Because 'Local SQL Server unavailable'
                return
            }
            if ((Invoke-SqlScalar $connection "SELECT HAS_PERMS_BY_NAME(NULL,NULL,'CREATE ANY DATABASE')") -ne 1) {
                Set-ItResult -Skipped -Because 'Cannot create a local test database'
                return
            }
            $null = Invoke-SqlScalar $connection "CREATE DATABASE [$db]"
            $created = $true
            $connection.ChangeDatabase($db)
            $creator = Invoke-SqlScalar $connection 'SELECT SUSER_SNAME()'
            $dbo = Get-SqlAccountAccess $connection $creator $false
            $dbo.Access | Should -Be 'Ok'
            $dbo.UserPresent | Should -Be $true
            $dbo.RemediationSql.Count | Should -Be 0

            # Pass over logins whose Windows account SQL Server cannot look up, such
            # as a removed app pool or its own service account: IS_ROLEMEMBER fails
            # for them with error 15404. Same rule as OmpTestSqlLogins.cs.
            $login = $null
            $candidates = Invoke-Query $connection @'
SELECT name FROM sys.server_principals p
WHERE type IN ('S','U') AND name NOT LIKE '##%' AND is_disabled = 0
  AND IS_SRVROLEMEMBER('sysadmin', name) = 0
  AND NOT EXISTS (SELECT 1 FROM sys.database_principals d WHERE d.sid = p.sid)
ORDER BY type, principal_id
'@
            foreach ($candidate in $candidates.Rows) {
                $quoted = Format-TSqlBracketName $candidate.name
                $null = Invoke-SqlScalar $connection "CREATE USER [LoginCandidate] FOR LOGIN $quoted"
                try {
                    $null = Invoke-SqlScalar $connection "SELECT IS_ROLEMEMBER(N'db_owner', N'LoginCandidate')"
                    $login = $candidate.name
                }
                catch {
                    if ($_.Exception.GetBaseException().Number -ne 15404) { throw }
                }
                finally { $null = Invoke-SqlScalar $connection 'DROP USER [LoginCandidate]' }
                if ($login) { break }
            }
            if (-not $login) {
                Set-ItResult -Skipped -Because 'No existing non-sysadmin login for the alias test'
                return
            }
            $visible = Test-SqlServerPrincipalVisibility $connection
            (Get-SqlAccountAccess $connection $login $visible).Access | Should -Be 'UserMissing'
            $quoted = Format-TSqlBracketName $login
            $null = Invoke-SqlScalar $connection "CREATE USER [ExampleAlias] FOR LOGIN $quoted"
            $null = Invoke-SqlScalar $connection 'ALTER ROLE db_datareader ADD MEMBER [ExampleAlias]'
            $partial = Get-SqlAccountAccess $connection $login $visible
            $partial.Access | Should -Be 'RoleIncomplete'
            $partial.RemediationSql -join ' ' | Should -Be 'ALTER ROLE [db_datawriter] ADD MEMBER [ExampleAlias];'
            $null = Invoke-SqlScalar $connection 'ALTER ROLE db_datawriter ADD MEMBER [ExampleAlias]'
            (Get-SqlAccountAccess $connection $login $visible).Access | Should -Be 'Ok'
            (Get-SqlAccountAccess $connection $login $false).Access | Should -Be 'Ok'
        }
        finally {
            try {
                if ($created) {
                    $connection.ChangeDatabase('master')
                    $null = Invoke-SqlScalar $connection "DROP DATABASE [$db]"
                }
            }
            finally { $connection.Dispose() }
        }
    }
}

Describe 'drift SQL access: runtime account resolution' {
    BeforeAll {
        $repositoryRoot = Split-Path -Parent $PSScriptRoot
        $script:driftScript = Join-Path $repositoryRoot 'scripts/diagnostics/Get-OmpDeploymentDrift.ps1'
        if ($env:OMP_DRIFT_SCRIPT_PATH -and (Test-Path -LiteralPath $env:OMP_DRIFT_SCRIPT_PATH -PathType Leaf)) {
            $script:driftScript = $env:OMP_DRIFT_SCRIPT_PATH
        }
        . $script:driftScript
    }

    It 'Uses the configured account for a SpecificUser pool' {
        $resolved = Resolve-WebAppRuntimeAccount -PoolName 'portal-pool' -IdentityType 'SpecificUser' -UserName 'CONTOSO\svc-webapp'
        $resolved.Account | Should -Be 'CONTOSO\svc-webapp'
        $resolved.Kind | Should -Be 'SpecificUser'
    }

    It 'Maps an empty identity to the pool account' {
        $resolved = Resolve-WebAppRuntimeAccount -PoolName 'portal-pool' -IdentityType '' -UserName ''
        $resolved.Account | Should -Be 'IIS APPPOOL\portal-pool'
        $resolved.Kind | Should -Be 'AppPoolIdentity'
    }

    It 'Maps ApplicationPoolIdentity to the pool account' {
        $resolved = Resolve-WebAppRuntimeAccount -PoolName 'portal-pool' -IdentityType 'ApplicationPoolIdentity' -UserName ''
        $resolved.Account | Should -Be 'IIS APPPOOL\portal-pool'
        $resolved.Kind | Should -Be 'AppPoolIdentity'
    }

    It 'Reports a built-in identity as unverifiable, never as an account' {
        $resolved = Resolve-WebAppRuntimeAccount -PoolName 'portal-pool' -IdentityType 'NetworkService' -UserName ''
        $resolved.Account | Should -Be ''
        $resolved.Kind | Should -Be 'BuiltIn'
        $resolved.Reason | Should -Not -BeNullOrEmpty
    }

    It 'Reports an unrecognized identity type as unknown' {
        $resolved = Resolve-WebAppRuntimeAccount -PoolName 'portal-pool' -IdentityType 'CustomAccount' -UserName ''
        $resolved.Account | Should -Be ''
        $resolved.Kind | Should -Be 'Unknown'
    }

    It 'Reports a missing pool name as unknown' {
        $resolved = Resolve-WebAppRuntimeAccount -PoolName '' -IdentityType '' -UserName ''
        $resolved.Account | Should -Be ''
        $resolved.Kind | Should -Be 'Unknown'
    }

    It 'Bracket-quotes an account for T-SQL' {
        Format-TSqlBracketName 'CONTOSO\we]ird' | Should -Be '[CONTOSO\we]]ird]'
    }

    It 'Prints the full administrator SQL for a missing login' {
        $statements = @(Get-SqlAccessRemediationSql -AccountName 'IIS APPPOOL\portal-pool' `
            -LoginMissing $true -UserMissing $true -ReaderMissing $true -WriterMissing $true)
        $statements | Should -Be @(
            'CREATE LOGIN [IIS APPPOOL\portal-pool] FROM WINDOWS;'
            'CREATE USER [IIS APPPOOL\portal-pool] FOR LOGIN [IIS APPPOOL\portal-pool];'
            'ALTER ROLE [db_datareader] ADD MEMBER [IIS APPPOOL\portal-pool];'
            'ALTER ROLE [db_datawriter] ADD MEMBER [IIS APPPOOL\portal-pool];'
        )
    }

    It 'Omits CREATE LOGIN when only the database user is missing' {
        $statements = @(Get-SqlAccessRemediationSql -AccountName 'CONTOSO\svc-webapp' `
            -LoginMissing $false -UserMissing $true -ReaderMissing $true -WriterMissing $true)
        $statements | Should -Be @(
            'CREATE USER [CONTOSO\svc-webapp] FOR LOGIN [CONTOSO\svc-webapp];'
            'ALTER ROLE [db_datareader] ADD MEMBER [CONTOSO\svc-webapp];'
            'ALTER ROLE [db_datawriter] ADD MEMBER [CONTOSO\svc-webapp];'
        )
    }

    It 'Prints only the missing role grant when the roles are partial' {
        $statements = @(Get-SqlAccessRemediationSql -AccountName 'CONTOSO\svc-webapp' `
            -LoginMissing $false -UserMissing $false -ReaderMissing $false -WriterMissing $true)
        $statements | Should -Be @(
            'ALTER ROLE [db_datawriter] ADD MEMBER [CONTOSO\svc-webapp];'
        )
    }

    It 'Prints the CREATE LOGIN statement with FROM WINDOWS' {
        $statements = @(Get-SqlAccessRemediationSql -AccountName 'CONTOSO\svc-webapp' `
            -LoginMissing $true -UserMissing $false -ReaderMissing $false -WriterMissing $false)
        $statements -join "`n" | Should -Match 'CREATE LOGIN \[CONTOSO\\svc-webapp\] FROM WINDOWS;'
    }

    It 'Prints nothing when nothing is missing' {
        $statements = @(Get-SqlAccessRemediationSql -AccountName 'CONTOSO\svc-webapp' `
            -LoginMissing $false -UserMissing $false -ReaderMissing $false -WriterMissing $false)
        $statements.Count | Should -Be 0
    }
}

BeforeDiscovery {
    $legacy = '{"code":"SqlAccess.Unmeasured","params":["account"]}'
    $current = '{"code":"SqlAccess.Unmeasured","params":["account","cause"]}'
    $missing = '{"code":"SqlAccess.LoginMissing","params":["account"]}'
    $cases = @(
        @{ Name = 'legacy'; Text = $legacy; Info = @($legacy); Warning = '' }
        @{ Name = 'current'; Text = $current; Info = @($current); Warning = '' }
        @{ Name = 'mixed'; Text = "$current`r`nproblem`n$legacy"; Info = @($current, $legacy); Warning = 'problem' }
        @{ Name = 'warning'; Text = 'problem'; Info = @(); Warning = 'problem' }
        # Only SqlAccess.Unmeasured is information. A measured missing login is a warning.
        @{ Name = 'measured finding'; Text = $missing; Info = @(); Warning = $missing }
    )
}

Describe 'Deployment detail diagnostics' {
    BeforeAll {
        . (Join-Path $PSScriptRoot '../scripts/diagnostics/Get-OmpAppDeploymentDetail.ps1')
    }

    It 'Detail separates <Name>' -ForEach $cases {
        $row = Resolve-AppDeploymentDetail ([pscustomobject]@{
            Status = 'InSync'; LastError = [DBNull]::Value; LastWarning = $Text
        })
        $expected = if ($Warning) { 'Warning' } else { 'InSync' }
        $row.Status | Should -Be $expected
        $row.LastError | Should -Be $Warning
        ($row.Information -is [array]) | Should -Be $true
        $row.Information.Count | Should -Be $Info.Count
        ($row.Information -join '|') | Should -Be ($Info -join '|')
    }

    It 'Detail preserves failure' {
        $row = Resolve-AppDeploymentDetail ([pscustomobject]@{
            Status = 'Failed'; LastError = 'failure'; LastWarning = '{"code":"SqlAccess.Unmeasured","params":["account"]}'
        })
        $row.Status | Should -Be 'Failed'
        $row.LastError | Should -Be 'failure'
        $row.Information.Count | Should -Be 1
    }
}

Describe 'drift SQL access: end to end through Get-DriftSnapshot' {
    BeforeAll {
        $repositoryRoot = Split-Path -Parent $PSScriptRoot
        . (Join-Path $PSScriptRoot 'DeploymentDriftSqlAccess.TestHelpers.ps1')
        $script:driftScript = Join-Path $repositoryRoot 'scripts/diagnostics/Get-OmpDeploymentDrift.ps1'
        if ($env:OMP_DRIFT_SCRIPT_PATH -and (Test-Path -LiteralPath $env:OMP_DRIFT_SCRIPT_PATH -PathType Leaf)) {
            $script:driftScript = $env:OMP_DRIFT_SCRIPT_PATH
        }
        . $script:driftScript

        function Reset-E2EDriftSeam {
            $script:e2eVisibility = 1
            $script:e2eDatabaseVisibility = 1
            $script:e2eLoginPresent = $true
            $script:e2eUserPresent = $true
            $script:e2eReader = $true
            $script:e2eWriter = $true
            $script:e2ePoolIdentities = @{
                'portal-pool' = @{ IdentityType = 'ApplicationPoolIdentity'; UserName = '' }
            }
            $script:e2eSummary = New-DriftSqlAccessSummaryTable
            $script:e2eIdentity = New-DriftSqlAccessIdentityTable -Rows @(
                @{ AppInstanceKey = 'portal'; PoolName = 'portal-pool'; ActualRuntimeIdentity = ''; DesiredRuntimeIdentity = '' }
            )
        }
        Reset-E2EDriftSeam

        # The drift code only passes the connection through to the mocked
        # query seams, so a stub with Dispose is faithful and needs no
        # SqlClient assembly or live server.
        function Open-Connection {
            $stub = [pscustomobject]@{}
            Add-Member -InputObject $stub -MemberType ScriptMethod -Name Dispose -Value { } | Out-Null
            return $stub
        }

        function Invoke-Query {
            param($Connection, [string]$Sql)
            if ($Sql -like '*MaterializedWebIdentities*') {
                Write-Output $script:e2eIdentity -NoEnumerate
                return
            }
            if ($Sql -like '*DesiredAppCount*') {
                Write-Output $script:e2eSummary -NoEnumerate
                return
            }
            Write-Output (New-DriftSqlAccessEmptyTable) -NoEnumerate
        }

        function Invoke-SqlScalar {
            param($Connection, [string]$Sql, [hashtable]$Parameters)
            if ($Sql -like '*COL_LENGTH*') { return 1 }
            if ($Sql -like '*OBJECT_ID*') { return 1 }
            if ($Sql -like '*VIEW ANY DEFINITION*') { return $script:e2eVisibility }
            if ($Sql -like "*'DATABASE', 'VIEW DEFINITION'*") { return $script:e2eDatabaseVisibility }
            if ($Sql -like '*SUSER_ID*') {
                if ($Parameters['@account'] -eq 'CONTOSO\a-unresolved') {
                    $failure = [Exception]::new('sensitive provider message')
                    $failure | Add-Member -NotePropertyName Number -NotePropertyValue 15404
                    throw [Exception]::new('wrapper', $failure)
                }
                if ($script:e2eLoginPresent) { return 1 }
                return [System.DBNull]::Value
            }
            if ($Sql -like '*IS_SRVROLEMEMBER*' -or $Sql -like '*db_owner*') { return 0 }
            if ($Sql -like '*sys.database_principals*' -or $Sql -like '*DATABASE_PRINCIPAL_ID*') {
                if ($script:e2eUserPresent) { return 'app' }
                return [System.DBNull]::Value
            }
            if ($Sql -like "*db_datareader*") {
                if ($script:e2eReader) { return 1 }
                return 0
            }
            if ($Sql -like "*db_datawriter*") {
                if ($script:e2eWriter) { return 1 }
                return 0
            }
            throw "unexpected scalar query in test: $Sql"
        }

        function Get-IisAppPoolRunningAccount {
            param([string]$PoolName = '')
            if ($script:e2ePoolIdentities.ContainsKey($PoolName)) {
                $identity = $script:e2ePoolIdentities[$PoolName]
                return [pscustomobject]@{
                    Found        = $true
                    IdentityType = [string]$identity.IdentityType
                    UserName     = [string]$identity.UserName
                    Reason       = ''
                }
            }
            return [pscustomobject]@{
                Found = $false; IdentityType = ''; UserName = ''
                Reason = 'The IIS application pool could not be read on this machine, so the runtime account cannot be resolved.'
            }
        }
    }

    It 'Drift separates <Name>' -ForEach $cases {
        Reset-E2EDriftSeam
        [void]$script:e2eSummary.Columns.Add('AppDiagnostics', [string])
        $script:e2eSummary.Rows[0].AppDiagnostics = ConvertTo-Json -InputObject @(
            @{ Rank = 3; AppInstanceKey = 'app'; LastWarning = $Text }
        )
        $snapshot = Get-DriftSnapshot
        $snapshot.Hosts[0].InSync | Should -Be ([int](-not $Warning))
        $snapshot.Hosts[0].Warnings | Should -Be ([int][bool]$Warning)
        $snapshot.Converged | Should -Be (-not $Warning)
        ($snapshot.Information -is [array]) | Should -Be $true
        $snapshot.Information.Count | Should -Be $Info.Count
        foreach ($line in $Info) {
            $snapshot.Information | Should -Contain "webhost / app: $line"
        }
    }

    It 'Isolates one account lookup failure' {
        Reset-E2EDriftSeam
        $script:e2eIdentity = New-DriftSqlAccessIdentityTable -Rows @(
            @{ AppInstanceKey = 'a'; ActualRuntimeIdentity = 'CONTOSO\a-unresolved' }
            @{ AppInstanceKey = 'b'; ActualRuntimeIdentity = 'CONTOSO\b-working' }
        )
        $snapshot = Get-DriftSnapshot
        $snapshot.SqlAccess.Count | Should -Be 2
        $snapshot.SqlAccess[0].Access | Should -Be 'Unmeasured'
        $snapshot.SqlAccess[0].Reason | Should -Be 'SQL access check failed (SQL error 15404).'
        $snapshot.SqlAccess[0].RemediationSql.Count | Should -Be 0
        $snapshot.SqlAccess[1].Access | Should -Be 'Ok'
        $snapshot.Converged | Should -Be $true
        $snapshot.Notes.Count | Should -Be 0
    }

    It 'Stays converged when the pool account has a login and a user' {
        Reset-E2EDriftSeam
        $snapshot = Get-DriftSnapshot -MaxStateAgeSeconds 300
        $snapshot.Converged | Should -Be $true
        @($snapshot.SqlAccess).Count | Should -Be 1
        $snapshot.SqlAccess[0].Account | Should -Be 'IIS APPPOOL\portal-pool'
        $snapshot.SqlAccess[0].Kind | Should -Be 'AppPoolIdentity'
        $snapshot.SqlAccess[0].Access | Should -Be 'Ok'
        Get-DriftExitCode -Converged $snapshot.Converged | Should -Be 0
    }

    It 'Fails convergence when the pool account has no SQL login' {
        Reset-E2EDriftSeam
        $script:e2eLoginPresent = $false
        $script:e2eUserPresent = $false
        $script:e2eReader = $false
        $script:e2eWriter = $false
        $snapshot = Get-DriftSnapshot -MaxStateAgeSeconds 300
        $snapshot.Converged | Should -Be $false
        @($snapshot.SqlAccess).Count | Should -Be 1
        $snapshot.SqlAccess[0].Access | Should -Be 'LoginMissing'
        $snapshot.SqlAccess[0].RemediationSql -join "`n" | Should -Match 'CREATE LOGIN \[IIS APPPOOL\\portal-pool\] FROM WINDOWS;'
        $snapshot.Notes -join "`n" | Should -Match 'has no SQL Server login'
        Get-DriftExitCode -Converged $snapshot.Converged | Should -Be 2
        $output = (& { Write-Snapshot -Snapshot $snapshot } 6>&1 | Out-String)
        $output | Should -Match 'Remediation for'
        $output | Should -Match 'CREATE LOGIN'
    }

    It 'Fails convergence without CREATE LOGIN when only the user is missing' {
        Reset-E2EDriftSeam
        $script:e2eUserPresent = $false
        $script:e2eReader = $false
        $script:e2eWriter = $false
        $snapshot = Get-DriftSnapshot -MaxStateAgeSeconds 300
        $snapshot.Converged | Should -Be $false
        $snapshot.SqlAccess[0].Access | Should -Be 'UserMissing'
        $snapshot.SqlAccess[0].RemediationSql -join "`n" | Should -Match 'CREATE USER'
        $snapshot.SqlAccess[0].RemediationSql -join "`n" | Should -Not -Match 'CREATE LOGIN'
    }

    It 'Keeps hidden principals informational' {
        Reset-E2EDriftSeam
        $script:e2eVisibility = 0
        $script:e2eDatabaseVisibility = 0
        $snapshot = Get-DriftSnapshot -MaxStateAgeSeconds 300
        $snapshot.Converged | Should -Be $true
        $snapshot.SqlAccess[0].Access | Should -Be 'Unmeasured'
        $snapshot.SqlAccess[0].Reason | Should -Match 'VIEW ANY DEFINITION'
        $snapshot.Notes.Count | Should -Be 0
        Get-DriftExitCode -Converged $snapshot.Converged | Should -Be 0
    }

    It 'Reports unmeasured end to end when login is visible, database principals not visible' {
        Reset-E2EDriftSeam
        $script:e2eDatabaseVisibility = 0
        $snapshot = Get-DriftSnapshot -MaxStateAgeSeconds 300
        $snapshot.Converged | Should -Be $true
        $snapshot.SqlAccess[0].Access | Should -Be 'Unmeasured'
        $snapshot.SqlAccess[0].Access | Should -Not -Be 'UserMissing'
        $snapshot.SqlAccess[0].Access | Should -Not -Be 'RoleIncomplete'
        $snapshot.SqlAccess[0].LoginPresent | Should -Be $true
        $snapshot.SqlAccess[0].UserPresent | Should -Be $null
        $snapshot.SqlAccess[0].Reason | Should -Match 'database principals'
        $snapshot.SqlAccess[0].Reason | Should -Match 'VIEW DEFINITION'
        @($snapshot.SqlAccess[0].RemediationSql).Count | Should -Be 0
        $snapshot.Notes.Count | Should -Be 0
        Get-DriftExitCode -Converged $snapshot.Converged | Should -Be 0
    }

    It 'Reports two apps sharing one pool account exactly once' {
        Reset-E2EDriftSeam
        $script:e2eIdentity = New-DriftSqlAccessIdentityTable -Rows @(
            @{ AppInstanceKey = 'portal'; PoolName = 'portal-pool'; ActualRuntimeIdentity = ''; DesiredRuntimeIdentity = '' }
            @{ AppInstanceKey = 'auth-app'; PoolName = 'portal-pool'; ActualRuntimeIdentity = ''; DesiredRuntimeIdentity = '' }
        )
        $script:e2eLoginPresent = $false
        $script:e2eUserPresent = $false
        $script:e2eReader = $false
        $script:e2eWriter = $false
        $snapshot = Get-DriftSnapshot -MaxStateAgeSeconds 300
        $snapshot.Converged | Should -Be $false
        @($snapshot.SqlAccess).Count | Should -Be 1
        @($snapshot.SqlAccess[0].AppInstanceKeys).Count | Should -Be 2
        $snapshot.Notes -join "`n" | Should -Match 'portal'
        $snapshot.Notes -join "`n" | Should -Match 'auth-app'
    }

    It 'Falls back to the HostAgent-reported actual account without IIS' {
        Reset-E2EDriftSeam
        $script:e2ePoolIdentities = @{}
        $script:e2eIdentity = New-DriftSqlAccessIdentityTable -Rows @(
            @{ AppInstanceKey = 'portal'; PoolName = 'portal-pool'; ActualRuntimeIdentity = 'CONTOSO\svc-webapp'; DesiredRuntimeIdentity = '' }
        )
        $snapshot = Get-DriftSnapshot -MaxStateAgeSeconds 300
        $snapshot.Converged | Should -Be $true
        @($snapshot.SqlAccess).Count | Should -Be 1
        $snapshot.SqlAccess[0].Account | Should -Be 'CONTOSO\svc-webapp'
        $snapshot.SqlAccess[0].Kind | Should -Be 'Reported'
        $snapshot.SqlAccess[0].Access | Should -Be 'Ok'
    }

    It 'Falls back to the configured account when the pool cannot be read' {
        Reset-E2EDriftSeam
        $script:e2ePoolIdentities = @{}
        $script:e2eIdentity = New-DriftSqlAccessIdentityTable -Rows @(
            @{ AppInstanceKey = 'portal'; PoolName = 'portal-pool'; ActualRuntimeIdentity = ''; DesiredRuntimeIdentity = 'CONTOSO\svc-webapp' }
        )
        $snapshot = Get-DriftSnapshot -MaxStateAgeSeconds 300
        $snapshot.Converged | Should -Be $true
        $snapshot.SqlAccess[0].Account | Should -Be 'CONTOSO\svc-webapp'
        $snapshot.SqlAccess[0].Kind | Should -Be 'Desired'
        $snapshot.SqlAccess[0].Access | Should -Be 'Ok'
    }

    It 'Reports unmeasured when neither OMP nor IIS knows the account' {
        Reset-E2EDriftSeam
        $script:e2ePoolIdentities = @{}
        $snapshot = Get-DriftSnapshot -MaxStateAgeSeconds 300
        $snapshot.Converged | Should -Be $true
        @($snapshot.SqlAccess).Count | Should -Be 1
        $snapshot.SqlAccess[0].Access | Should -Be 'Unmeasured'
        $snapshot.SqlAccess[0].Account | Should -Be ''
        $snapshot.Notes.Count | Should -Be 0
    }
}

Describe 'drift SQL access: account check and merge' {
    BeforeAll {
        $repositoryRoot = Split-Path -Parent $PSScriptRoot
        $script:driftScript = Join-Path $repositoryRoot 'scripts/diagnostics/Get-OmpDeploymentDrift.ps1'
        if ($env:OMP_DRIFT_SCRIPT_PATH -and (Test-Path -LiteralPath $env:OMP_DRIFT_SCRIPT_PATH -PathType Leaf)) {
            $script:driftScript = $env:OMP_DRIFT_SCRIPT_PATH
        }
        . $script:driftScript

        $script:checkLoginPresent = $true
        $script:checkUserPresent = $true
        $script:checkIsReader = $true
        $script:checkIsWriter = $true
        $script:checkDatabaseVisibility = $true

        function Invoke-SqlScalar {
            param($Connection, [string]$Sql, [hashtable]$Parameters)
            if ($Sql -like "*'DATABASE', 'VIEW DEFINITION'*") { return $script:checkDatabaseVisibility }
            if ($Sql -like '*SUSER_ID*') {
                if ($script:checkLoginPresent) { return 1 }
                return [System.DBNull]::Value
            }
            if ($Sql -like '*IS_SRVROLEMEMBER*') { return $script:admin }
            if ($Sql -like '*DATABASE_PRINCIPAL_ID*') {
                if ($script:checkUserPresent -and $script:alias -eq $Parameters['@account']) { return 5 }
                return [System.DBNull]::Value
            }
            if ($Sql -like '*sys.database_principals*WHERE sid = SUSER_SID(@account)*') {
                if ($script:checkUserPresent) { return $script:alias }
                return [DBNull]::Value
            }
            if ($Sql -like '*IS_ROLEMEMBER*' -and $Parameters['@user'] -ne $script:alias) { return 0 }
            if ($Sql -like '*db_owner*') { return $script:owner }
            if ($Sql -like "*db_datareader*") {
                if ($script:checkIsReader) { return 1 }
                return 0
            }
            if ($Sql -like "*db_datawriter*") {
                if ($script:checkIsWriter) { return 1 }
                return 0
            }
            throw "unexpected scalar query in test: $Sql"
        }
    }

    BeforeEach {
        $script:checkDatabaseVisibility = $true
        $script:checkLoginPresent = $true
        $script:checkUserPresent = $true
        $script:checkIsReader = $false
        $script:checkIsWriter = $false
        $script:alias = 'app]user'
        $script:owner = 0
        $script:admin = 0
    }

    It 'Accepts <case> without remediation' -ForEach @(
        @{ case = 'dbo' }
        @{ case = 'renamed reader and writer' }
        @{ case = 'db_owner alone' }
        @{ case = 'sysadmin without user' }
        @{ case = 'reader and writer with hidden login' }
    ) {
        switch ($case) {
            'dbo' { $script:alias = 'dbo' }
            'db_owner alone' { $script:owner = 1 }
            'sysadmin without user' { $script:admin = 1; $script:checkUserPresent = $false }
            default { $script:checkIsReader = $true; $script:checkIsWriter = $true }
        }
        $visible = $case -ne 'reader and writer with hidden login'
        $check = Get-SqlAccountAccess $null 'CONTOSO\svc-webapp' $visible
        $check.Access | Should -Be 'Ok'
        if (-not $visible) { $check.LoginPresent | Should -Be $null }
        @($check.RemediationSql).Count | Should -Be 0
    }

    It 'Targets the existing alias when a role is missing' {
        $script:checkIsReader = $true
        $check = Get-SqlAccountAccess $null 'CONTOSO\svc-webapp' $true
        $check.RemediationSql -join ' ' | Should -Be 'ALTER ROLE [db_datawriter] ADD MEMBER [app]]user];'
    }

    It 'Reports a visible missing user with hidden login' {
        $script:checkUserPresent = $false
        $check = Get-SqlAccountAccess $null 'CONTOSO\svc-webapp' $false
        $check.Access | Should -Be 'UserMissing'
        $check.LoginPresent | Should -Be $null
        $check.RemediationSql -join ' ' | Should -Not -Match 'CREATE LOGIN'
    }

    It 'Suggests only a login when the SID already maps to dbo' {
        $script:checkLoginPresent = $false
        $script:alias = 'dbo'
        $check = Get-SqlAccountAccess $null 'CONTOSO\svc-webapp' $true
        $check.Access | Should -Be 'LoginMissing'
        $check.RemediationSql -join ' ' | Should -Be 'CREATE LOGIN [CONTOSO\svc-webapp] FROM WINDOWS;'
    }

    It 'Does not suggest a user when database metadata is hidden' {
        $script:checkLoginPresent = $false
        $script:checkDatabaseVisibility = $false
        $check = Get-SqlAccountAccess $null 'CONTOSO\svc-webapp' $true
        $check.UserPresent | Should -Be $null
        $check.RemediationSql -join ' ' | Should -Not -Match 'CREATE USER|ALTER ROLE'
    }

    It 'Keeps unreadable role membership unmeasured' {
        $script:owner = [DBNull]::Value
        $check = Get-SqlAccountAccess $null 'CONTOSO\svc-webapp' $true
        $check.Access | Should -Be 'Unmeasured'
        @($check.RemediationSql).Count | Should -Be 0
    }

    It 'Reports Ok when the login, user and roles are all present' {
        $script:checkLoginPresent = $true
        $script:checkUserPresent = $true
        $script:checkIsReader = $true
        $script:checkIsWriter = $true
        $check = Get-SqlAccountAccess -Connection $null -AccountName 'CONTOSO\svc-webapp' -CanSeeServerPrincipals $true
        $check.Access | Should -Be 'Ok'
        @($check.RemediationSql).Count | Should -Be 0
        $merged = Merge-SqlAccess -Converged $true -Notes @() -SqlAccess @($check)
        $merged.Converged | Should -Be $true
        @($merged.Notes).Count | Should -Be 0
        Get-DriftExitCode -Converged $merged.Converged | Should -Be 0
    }

    It 'Reports LoginMissing with login, user and role statements' {
        $script:checkLoginPresent = $false
        $script:checkUserPresent = $false
        $script:checkIsReader = $false
        $script:checkIsWriter = $false
        $check = Get-SqlAccountAccess -Connection $null -AccountName 'CONTOSO\svc-webapp' -CanSeeServerPrincipals $true
        $check.Access | Should -Be 'LoginMissing'
        $check.LoginPresent | Should -Be $false
        $check.RemediationSql -join "`n" | Should -Match 'CREATE LOGIN \[CONTOSO\\svc-webapp\] FROM WINDOWS;'
        $check.RemediationSql -join "`n" | Should -Match 'CREATE USER \[CONTOSO\\svc-webapp\] FOR LOGIN'
        $merged = Merge-SqlAccess -Converged $true -Notes @() -SqlAccess @($check)
        $merged.Converged | Should -Be $false
        $merged.Notes -join "`n" | Should -Match 'has no SQL Server login'
        Get-DriftExitCode -Converged $merged.Converged | Should -Be 2
    }

    It 'Reports UserMissing without a CREATE LOGIN statement' {
        $script:checkLoginPresent = $true
        $script:checkUserPresent = $false
        $script:checkIsReader = $false
        $script:checkIsWriter = $false
        $check = Get-SqlAccountAccess -Connection $null -AccountName 'CONTOSO\svc-webapp' -CanSeeServerPrincipals $true
        $check.Access | Should -Be 'UserMissing'
        $check.LoginPresent | Should -Be $true
        $check.UserPresent | Should -Be $false
        $check.RemediationSql -join "`n" | Should -Match 'CREATE USER \[CONTOSO\\svc-webapp\] FOR LOGIN'
        $check.RemediationSql -join "`n" | Should -Not -Match 'CREATE LOGIN'
        $merged = Merge-SqlAccess -Converged $true -Notes @() -SqlAccess @($check)
        $merged.Converged | Should -Be $false
        $merged.Notes -join "`n" | Should -Match 'no user in the OMP database'
    }

    It 'Reports RoleIncomplete when only a role membership is missing' {
        $script:checkLoginPresent = $true
        $script:checkUserPresent = $true
        $script:checkIsReader = $true
        $script:checkIsWriter = $false
        $check = Get-SqlAccountAccess -Connection $null -AccountName 'CONTOSO\svc-webapp' -CanSeeServerPrincipals $true
        $check.Access | Should -Be 'RoleIncomplete'
        $check.RemediationSql -join "`n" | Should -Match 'ALTER ROLE \[db_datawriter\] ADD MEMBER'
        $check.RemediationSql -join "`n" | Should -Not -Match 'CREATE LOGIN'
        $check.RemediationSql -join "`n" | Should -Not -Match 'CREATE USER'
        $merged = Merge-SqlAccess -Converged $true -Notes @() -SqlAccess @($check)
        $merged.Converged | Should -Be $false
    }

    It 'Reports Unmeasured when login visible, database principals not visible' {
        $script:checkLoginPresent = $true
        $script:checkUserPresent = $false
        $script:checkIsReader = $false
        $script:checkIsWriter = $false
        $script:checkDatabaseVisibility = $false
        $check = Get-SqlAccountAccess -Connection $null -AccountName 'CONTOSO\svc-webapp' -CanSeeServerPrincipals $true
        $check.Access | Should -Be 'Unmeasured'
        $check.Access | Should -Not -Be 'UserMissing'
        $check.Access | Should -Not -Be 'RoleIncomplete'
        $check.LoginPresent | Should -Be $true
        $check.UserPresent | Should -Be $null
        $check.IsReader | Should -Be $null
        $check.IsWriter | Should -Be $null
        $check.Reason | Should -Match 'database principals'
        $check.Reason | Should -Match 'VIEW DEFINITION'
        @($check.RemediationSql).Count | Should -Be 0
        $merged = Merge-SqlAccess -Converged $true -Notes @() -SqlAccess @($check)
        $merged.Converged | Should -Be $true
        $merged.Notes.Count | Should -Be 0
    }

    It 'Reports Unmeasured without claiming anything when the caller cannot see principals' {
        $script:checkDatabaseVisibility = $false
        $check = Get-SqlAccountAccess -Connection $null -AccountName 'CONTOSO\svc-webapp' -CanSeeServerPrincipals $false
        $check.Access | Should -Be 'Unmeasured'
        $check.LoginPresent | Should -Be $null
        @($check.RemediationSql).Count | Should -Be 0
        $merged = Merge-SqlAccess -Converged $true -Notes @('earlier note') -SqlAccess @($check)
        $merged.Converged | Should -Be $true
        $merged.Notes | Should -Be @('earlier note')
        $check.Reason | Should -Match 'VIEW ANY DEFINITION'
        Get-DriftExitCode -Converged $merged.Converged | Should -Be 0
    }
}

Describe 'Deployment status SQL ranking' {
    # The tests above feed a precomputed Rank, so they cannot see the SQL.
    # LastWarning must not rank a row in SQL: only Resolve-DeploymentDiagnostic
    # may promote a row, after unmeasured SQL access lines are set aside.
    It 'Does not rank on LastWarning in <Script>' -ForEach @(
        @{ Script = 'Get-OmpDeploymentDrift.ps1' }
        @{ Script = 'Get-OmpAppDeploymentDetail.ps1' }
    ) {
        $source = Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot "../scripts/diagnostics/$Script")
        $match = [regex]::Match($source, '(?s)Classified AS\s*\(.*?\bEND AS Rank\b')
        $match.Success | Should -Be $true
        $match.Value | Should -Match 'LastError IS NOT NULL'
        $match.Value | Should -Not -Match 'LastWarning\s+IS\s+NOT\s+NULL'
    }
}

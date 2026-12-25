# Pester 6's 'Should -Be/-Not -Be/-Match' parameters are provided by the pinned
# Pester module (6.1.0), not by the inbox Pester 3.4.0 profile the compatibility
# rule measures against; suppress for the whole file, not per assertion.
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSUseCompatibleCommands', '',
    Justification = 'Pester 6 dialect: parameters come from the pinned Pester module, not the inbox 3.4.0 profile.')]
param()
<#
.SYNOPSIS
Fake OMP-database tables for DeploymentDriftSqlAccess.Tests.ps1.

.DESCRIPTION
Builds the DataTables the drift snapshot reads, so the suites can prove the
SQL-access check end to end without a live SQL Server: one fresh, fully
in-sync host (nothing else may fail the gate), the materialized web-app
identity rows under test, and empty tables for every other issue source.
#>

function New-DriftSqlAccessSummaryTable {
    $table = New-Object System.Data.DataTable
    foreach ($name in @('HostKey', 'HostAgentDesired', 'HostAgentCurrent')) {
        [void]$table.Columns.Add($name, [string])
    }
    foreach ($name in @('DesiredApps', 'InSync', 'Pending', 'Failed', 'Warnings', 'Unclassified', 'HostAgentAgeSeconds', 'OldestAppStateAgeSeconds')) {
        [void]$table.Columns.Add($name, [int])
    }
    foreach ($name in @('HostAgentUpgradePending', 'HostAgentDesiredMissing')) {
        [void]$table.Columns.Add($name, [bool])
    }
    [void]$table.Columns.Add('HostAgentLastSeenUtc', [datetime])
    $row = $table.NewRow()
    $row.HostKey = 'webhost'
    $row.DesiredApps = 1
    $row.InSync = 1
    $row.Pending = 0
    $row.Failed = 0
    $row.Warnings = 0
    $row.Unclassified = 0
    $row.HostAgentDesired = '9.9.9'
    $row.HostAgentCurrent = '9.9.9'
    $row.HostAgentUpgradePending = $false
    $row.HostAgentDesiredMissing = $false
    $row.HostAgentLastSeenUtc = (Get-Date).ToUniversalTime()
    $row.HostAgentAgeSeconds = 10
    $row.OldestAppStateAgeSeconds = 10
    [void]$table.Rows.Add($row)
    Write-Output $table -NoEnumerate
}

function New-DriftSqlAccessIdentityTable {
    param([array]$Rows)
    $table = New-Object System.Data.DataTable
    foreach ($name in @('HostKey', 'AppInstanceKey', 'PoolName', 'ActualRuntimeIdentity', 'DesiredRuntimeIdentity')) {
        [void]$table.Columns.Add($name, [string])
    }
    foreach ($item in @($Rows)) {
        $row = $table.NewRow()
        $row.HostKey = 'webhost'
        $row.AppInstanceKey = [string]$item.AppInstanceKey
        $row.PoolName = [string]$item.PoolName
        $row.ActualRuntimeIdentity = [string]$item.ActualRuntimeIdentity
        $row.DesiredRuntimeIdentity = [string]$item.DesiredRuntimeIdentity
        [void]$table.Rows.Add($row)
    }
    Write-Output $table -NoEnumerate
}

function New-DriftSqlAccessEmptyTable {
    $table = New-Object System.Data.DataTable
    Write-Output $table -NoEnumerate
}

<#
.SYNOPSIS
Restores artifact pointers from a HostAgent import receipt.

.DESCRIPTION
Reads a <archived package name>.receipt.json file written beside an archived
universal package by the HostAgent folder import, and moves the artifact
pointers it lists (omp.InstanceTemplateAppInstances.DesiredArtifactId,
omp.AppInstances.ArtifactId, omp.WorkerInstances.ArtifactId and
omp.HostAgentDesiredStates.ArtifactId) back to the old artifact recorded in
the receipt.

Without -Apply the script only reads the receipt and prints the plan; nothing
is changed. With -Apply every restore runs in ONE transaction that is rolled
back on any error.

A pointer is only restored when it still holds the receipt's last new value. A
pointer that has moved again since the import is left alone and listed. Several
moves of the same row restore the FIRST old value when the current value equals
the LAST new value in receipt order.

Restoring the HostAgent's own pointer only changes the desired state row for
that host; it does not install, start or stop any service. The running
HostAgent keeps running its current version until self-upgrade acts on the
desired state again.

The newer artifact is NOT disabled by this script. Disable it (or re-import a
package that selects it) before restoring, or the next import moves the
pointer forward again. Only the pointers are restored: database schema,
artifact rows, configuration content and files are untouched.

Table and column names come from a fixed list in this script, never from the
receipt; values travel as SQL parameters. An unknown table or an unknown
receipt format version refuses the whole run before anything is changed.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$ReceiptPath,

    [string]$ServerInstance = 'localhost',

    [string]$Database = 'OpenModulePlatform',

    [switch]$Apply
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$ReceiptFormatVersion = 1

function Get-PointerMap {
    # Fixed allow-list: table -> row key column, pointer column, row type, nullable.
    $map = @{}
    $map['omp.InstanceTemplateAppInstances'] = @{
        RowColumn = 'InstanceTemplateAppInstanceId'
        PointerColumn = 'DesiredArtifactId'
        RowType = 'int'
        PointerNullable = $true
    }
    $map['omp.AppInstances'] = @{
        RowColumn = 'AppInstanceId'
        PointerColumn = 'ArtifactId'
        RowType = 'guid'
        PointerNullable = $true
    }
    $map['omp.WorkerInstances'] = @{
        RowColumn = 'WorkerInstanceId'
        PointerColumn = 'ArtifactId'
        RowType = 'guid'
        PointerNullable = $true
    }
    $map['omp.HostAgentDesiredStates'] = @{
        RowColumn = 'HostId'
        PointerColumn = 'ArtifactId'
        RowType = 'guid'
        PointerNullable = $false
    }
    return $map
}

function New-Connection {
    param([string]$ConnectionString)
    $connection = New-Object System.Data.SqlClient.SqlConnection
    $connection.ConnectionString = $ConnectionString
    return $connection
}

function Read-Receipt {
    param([string]$Path)
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) {
        throw "Receipt file was not found: $Path"
    }
    $raw = [System.IO.File]::ReadAllText($Path)
    $receipt = $raw | ConvertFrom-Json
    if ($null -eq $receipt) {
        throw "Receipt file is empty or is not JSON: $Path"
    }
    if ($receipt.formatVersion -ne $ReceiptFormatVersion) {
        throw ("Receipt format version '{0}' is not supported by this script (supports {1}): {2}" -f $receipt.formatVersion, $ReceiptFormatVersion, $Path)
    }
    if ($null -eq $receipt.pointerMoves) {
        throw "Receipt has no pointerMoves array: $Path"
    }
    return $receipt
}

function Convert-RowId {
    param([string]$Table, [hashtable]$Entry, [string]$Value)
    if ($Entry.RowType -eq 'int') {
        $parsed = 0
        if ([System.Int32]::TryParse($Value, [ref]$parsed)) {
            return $parsed
        }
        return $null
    }
    try {
        return [System.Guid]::Parse($Value)
    }
    catch {
        return $null
    }
}

function Convert-ArtifactId {
    param($Value)
    if ($null -eq $Value) {
        return $null
    }
    $text = [string]$Value
    if ([System.String]::IsNullOrWhiteSpace($text)) {
        return $null
    }
    $parsed = 0
    if ([System.Int32]::TryParse($text.Trim(), [ref]$parsed)) {
        return $parsed
    }
    return 'invalid'
}

# Entry point.
$pointerMap = Get-PointerMap
$receipt = Read-Receipt -Path $ReceiptPath
$rawMoves = @($receipt.pointerMoves)

Write-Output ("Receipt: {0}" -f $ReceiptPath)
$packageName = '<unknown>'
if (($null -ne $receipt.PSObject) -and ($null -ne $receipt.PSObject.Properties['packageFile'])) {
    $packageName = [string]$receipt.packageFile
}
Write-Output ("Package: {0}" -f $packageName)
Write-Output ("Server: {0}" -f $ServerInstance)
Write-Output ("Database: {0}" -f $Database)

# Collapse several moves of the same row to the FIRST old value with the LAST new
# value in receipt order: for A -> B -> C the pointer must hold C to be restored
# to A; a pointer holding B has moved again and is left alone.
$restores = @()
$indexByRow = @{}
foreach ($move in $rawMoves) {
    $table = [string]$move.table
    if (-not $pointerMap.ContainsKey($table)) {
        throw "Receipt names an unknown table '{0}'. Table and column names come from a fixed list in this script; refusing the whole run before anything is changed." -f $table
    }
    $rowKey = ("{0}|{1}" -f $table, [string]$move.rowId).ToLowerInvariant()
    if ($indexByRow.ContainsKey($rowKey)) {
        $first = $restores[$indexByRow[$rowKey]]
        $first.newArtifactId = $move.newArtifactId
        $first.newVersion = $move.newVersion
    }
    else {
        $indexByRow[$rowKey] = $restores.Count
        $restores += [pscustomobject]@{
            table = $table
            rowId = [string]$move.rowId
            oldArtifactId = $move.oldArtifactId
            oldVersion = $move.oldVersion
            newArtifactId = $move.newArtifactId
            newVersion = $move.newVersion
        }
    }
}

if ($restores.Count -eq 0) {
    Write-Output 'The receipt lists no pointer moves; nothing to do.'
    exit 0
}

$connectionString = "Server=$ServerInstance;Database=$Database;Integrated Security=True;Encrypt=False"
$connection = New-Connection -ConnectionString $connectionString
$connection.Open()
try {
    $transaction = $null
    if ($Apply) {
        $transaction = $connection.BeginTransaction()
    }

    # Refuse before anything is changed when a recorded old artifact no longer exists.
    # With -Apply the check runs in the restore's transaction, but READ COMMITTED
    # does not stop a concurrent delete between the two. The foreign key from each
    # pointer column to omp.Artifacts then fails the UPDATE, and everything rolls back.
    $wantedOldIds = @()
    foreach ($move in $restores) {
        $oldId = Convert-ArtifactId -Value $move.oldArtifactId
        if (($null -ne $oldId) -and ($oldId -ne 'invalid')) {
            $wantedOldIds += [int]$oldId
        }
    }
    $wantedOldIds = @($wantedOldIds | Sort-Object -Unique)
    if ($wantedOldIds.Count -gt 0) {
        $idList = [System.String]::Join(',', $wantedOldIds)
        $checkCommand = $connection.CreateCommand()
        if ($null -ne $transaction) {
            $checkCommand.Transaction = $transaction
        }
        $checkCommand.CommandText = "SELECT ArtifactId, IsEnabled FROM omp.Artifacts WHERE ArtifactId IN ($idList);"
        $reader = $checkCommand.ExecuteReader()
        $foundIds = @()
        $disabledIds = @()
        try {
            while ($reader.Read()) {
                $foundIds += $reader.GetInt32(0)
                if (-not $reader.GetBoolean(1)) {
                    $disabledIds += $reader.GetInt32(0)
                }
            }
        }
        finally {
            $reader.Close()
        }
        $missingIds = @($wantedOldIds | Where-Object { $foundIds -notcontains $_ })
        if ($missingIds.Count -gt 0) {
            throw ("Recorded old artifact id(s) no longer exist in omp.Artifacts: {0}. Refusing the whole run before anything is changed." -f ([System.String]::Join(', ', $missingIds)))
        }
        foreach ($disabledId in $disabledIds) {
            Write-Output ("Note: old artifact {0} is disabled; it is still restored." -f $disabledId)
        }
    }

    $restored = 0
    $skipped = @()
    $notRestorable = @()

    try {
        # Read every current value first, so the whole plan prints before the
        # first change, with -Apply too.
        $plan = @()
        foreach ($move in $restores) {
            $table = [string]$move.table
            $entry = $pointerMap[$table]
            $rowValue = Convert-RowId -Table $table -Entry $entry -Value ([string]$move.rowId)
            $oldId = Convert-ArtifactId -Value $move.oldArtifactId
            $newId = Convert-ArtifactId -Value $move.newArtifactId
            if (($null -eq $rowValue) -or ($oldId -eq 'invalid') -or ($newId -eq 'invalid') -or ($null -eq $newId)) {
                $notRestorable += ("{0} {1}: receipt value is not a valid row or artifact id." -f $table, [string]$move.rowId)
                continue
            }
            if (($null -eq $oldId) -and (-not $entry.PointerNullable)) {
                $notRestorable += ("{0} {1}: the old value is null but the pointer column does not allow null." -f $table, [string]$move.rowId)
                continue
            }

            $rowColumn = $entry.RowColumn
            $pointerColumn = $entry.PointerColumn
            if ($entry.RowType -eq 'int') {
                $rowDbType = [System.Data.SqlDbType]::Int
            }
            else {
                $rowDbType = [System.Data.SqlDbType]::UniqueIdentifier
            }

            # Read the current value first so the plan output can name it.
            $currentCommand = $connection.CreateCommand()
            if ($null -ne $transaction) {
                $currentCommand.Transaction = $transaction
            }
            $currentRowParameter = $currentCommand.Parameters.Add('@rowId', $rowDbType)
            $currentRowParameter.Value = $rowValue
            $currentCommand.CommandText = "SELECT $pointerColumn FROM $table WHERE $rowColumn = @rowId;"
            $currentReader = $currentCommand.ExecuteReader()
            $currentText = '<no row>'
            $currentIsNew = $false
            try {
                if ($currentReader.Read()) {
                    if ($currentReader.IsDBNull(0)) {
                        $currentText = 'null'
                        $currentIsNew = ($null -eq $newId)
                    }
                    else {
                        $currentText = [string]$currentReader.GetInt32(0)
                        $currentIsNew = (($null -ne $newId) -and ($currentReader.GetInt32(0) -eq [int]$newId))
                    }
                }
            }
            finally {
                $currentReader.Close()
            }

            $plan += [pscustomobject]@{
                Table = $table
                RowId = [string]$move.rowId
                RowDbType = $rowDbType
                RowColumn = $rowColumn
                PointerColumn = $pointerColumn
                RowValue = $rowValue
                OldId = $oldId
                NewId = $newId
                CurrentText = $currentText
                CurrentIsNew = $currentIsNew
            }
        }

        Write-Output ("Plan ({0} pointer move(s)):" -f $restores.Count)
        foreach ($p in $plan) {
            $planOldText = $(if ($null -eq $p.OldId) { 'null' } else { [string]$p.OldId })
            $planNewText = $(if ($null -eq $p.NewId) { 'null' } else { [string]$p.NewId })
            if ($p.CurrentIsNew) {
                Write-Output ("Would restore {0} {1}: {2} -> {3}." -f $p.Table, $p.RowId, $p.CurrentText, $planOldText)
            }
            else {
                Write-Output ("Would leave alone {0} {1}: current value is {2}, expected the receipt's last new value {3}." -f $p.Table, $p.RowId, $p.CurrentText, $planNewText)
            }
        }

        if ($Apply) {
            foreach ($p in $plan) {
                $command = $connection.CreateCommand()
                $command.Transaction = $transaction
                $rowParameter = $command.Parameters.Add('@rowId', $p.RowDbType)
                $rowParameter.Value = $p.RowValue
                $oldParameter = $command.Parameters.Add('@oldArtifactId', [System.Data.SqlDbType]::Int)
                if ($null -eq $p.OldId) {
                    $oldParameter.Value = [System.DBNull]::Value
                }
                else {
                    $oldParameter.Value = [int]$p.OldId
                }

                # Every mapped table carries UpdatedUtc: the import stamps it when it
                # moves a pointer, so the restore stamps it too.
                if ($null -eq $p.NewId) {
                    $command.CommandText = "UPDATE $($p.Table) SET $($p.PointerColumn) = @oldArtifactId, UpdatedUtc = SYSUTCDATETIME() WHERE $($p.RowColumn) = @rowId AND $($p.PointerColumn) IS NULL;"
                }
                else {
                    $newParameter = $command.Parameters.Add('@newArtifactId', [System.Data.SqlDbType]::Int)
                    $newParameter.Value = [int]$p.NewId
                    $command.CommandText = "UPDATE $($p.Table) SET $($p.PointerColumn) = @oldArtifactId, UpdatedUtc = SYSUTCDATETIME() WHERE $($p.RowColumn) = @rowId AND (($($p.PointerColumn) = @newArtifactId) OR ($($p.PointerColumn) IS NULL AND @newArtifactId IS NULL));"
                }

                $affected = $command.ExecuteNonQuery()
                $oldText = $(if ($null -eq $p.OldId) { 'null' } else { [string]$p.OldId })
                $newText = $(if ($null -eq $p.NewId) { 'null' } else { [string]$p.NewId })
                if ($affected -gt 0) {
                    $restored++
                    Write-Output ("Restored {0} {1}: {2} -> {3}." -f $p.Table, $p.RowId, $p.CurrentText, $oldText)
                }
                else {
                    $skipped += ("{0} {1}: current value is {2}, expected the receipt's last new value {3}; left alone." -f $p.Table, $p.RowId, $p.CurrentText, $newText)
                }
            }

            $transaction.Commit()
        }
    }
    catch {
        if ($null -ne $transaction) {
            $transaction.Rollback()
        }
        throw
    }
}
finally {
    $connection.Close()
}

if ($skipped.Count -gt 0) {
    Write-Output 'Skipped (a pointer that has moved again is left alone):'
    foreach ($line in $skipped) {
        Write-Output ("  {0}" -f $line)
    }
}
if ($notRestorable.Count -gt 0) {
    Write-Output 'Not restorable:'
    foreach ($line in $notRestorable) {
        Write-Output ("  {0}" -f $line)
    }
}

if ($Apply) {
    Write-Output ("Applied {0} pointer restore(s)." -f $restored)
}
else {
    Write-Output 'Plan only; nothing was changed. Re-run with -Apply to restore.'
}

Write-Output 'Note: the newer artifact stays enabled. Disable it or the next import moves the pointer forward again. Schema and data are not restored by this script.'
Write-Output 'Note: restoring the HostAgent desired-state pointer only changes what the host wants; the running HostAgent keeps its current version until self-upgrade acts.'

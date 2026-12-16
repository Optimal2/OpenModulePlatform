#requires -Version 5.1
<#
.SYNOPSIS
Validates portable module SQL with the production validator, without a database connection.
.DESCRIPTION
Enforces OMP-MODULE-SQL-CONFIG-OWNERSHIP and the existing module SQL guards.
Defaults to the module definitions declared in omp-components.json, including decoded
base64-utf8 content. Explicit SQL paths use the portable USE-header transformation.
Unknown encodings, missing payloads, parse errors and blocked writes fail the command.
.PARAMETER Path
SQL files or module-definition JSON files to validate.
.PARAMETER RepositoryRoot
Repository containing omp-components.json. Defaults to this repository. A normal
build uses this root to give each calling repository its own isolated tool output.
.PARAMETER NoBuild
Do not build. Use the isolated validator this caller built in an earlier call; only
when there is none, fall back to the Release validator a solution build left in this
checkout. The script prints which one it used, and fails instead of validating when
that DLL is older than the sources it is built from.
.PARAMETER SelfTest
Run ownership regression probes against temporary SQL files before validating inputs.
#>
[CmdletBinding()]
param(
    [string[]]$Path = @(),
    [string]$RepositoryRoot = '',
    [switch]$NoBuild,
    [switch]$SelfTest
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$ompRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$project = Join-Path $ompRoot 'tools\ModuleSqlGuard\ModuleSqlGuard.csproj'
$validator = Join-Path $ompRoot 'tools\ModuleSqlGuard\bin\Release\net10.0\ModuleSqlGuard.dll'
$validationRepositoryRoot = $ompRoot
if (-not [string]::IsNullOrWhiteSpace($RepositoryRoot)) {
    $validationRepositoryRoot = [System.IO.Path]::GetFullPath($RepositoryRoot).TrimEnd('\', '/')
}

# Every consumer gate uses the platform sources in this checkout, but their
# obj/bin output must not be shared. OmpIsolatedBuildRoot enforces an absolute
# root outside the platform checkout and redirects every referenced project. The
# caller-root hash makes concurrent consumer gates disjoint without putting
# generated files in either source tree. A single consumer reuses its own current
# build; builds within one repository remain serial.
$callerRootBytes = [System.Text.Encoding]::UTF8.GetBytes($validationRepositoryRoot.ToLowerInvariant())
$sha = [System.Security.Cryptography.SHA256]::Create()
try {
    $callerKey = ([System.BitConverter]::ToString($sha.ComputeHash($callerRootBytes))).Replace('-', '').ToLowerInvariant()
}
finally {
    $sha.Dispose()
}
$guardRoot = Join-Path ([System.IO.Path]::GetTempPath()) 'omp-module-sql-guard'
$buildRoot = Join-Path $guardRoot $callerKey
$isolatedValidator = Join-Path $buildRoot 'bin\ModuleSqlGuard\Release\net10.0\ModuleSqlGuard.dll'
. (Join-Path $PSScriptRoot 'module-sql-validator-support.ps1')

# Held from here to the end of the script (the try that follows is closed at the very
# end of the file; its body is left unindented so the change stays readable). While
# the handle is open, no cleanup in another process can take this caller's build
# folder away: the cleanup renames a folder before deleting it, and Windows refuses
# to rename a folder with an open file in it. A -NoBuild run holds an existing folder
# the same way but never creates one.
$buildRootHold = $null
try {
try {
    $buildRootHold = Enter-ModuleSqlGuardBuildRoot -BuildRoot $buildRoot -CallerRoot $validationRepositoryRoot -ExistingOnly:$NoBuild
}
catch {
    Write-Verbose "Module SQL validator build folder could not be held against cleanup: $($_.Exception.Message)"
}

if (-not $NoBuild) {
    Write-Verbose "Module SQL validator isolated build root: $buildRoot"
    # Isolated build folders of callers that are gone, or that have not validated
    # anything for a week, are removed here. Never this caller's own folder, and
    # never at the cost of the validation: the helper swallows its own failures.
    try {
        $removedBuildRoots = @(Remove-StaleModuleSqlGuardBuildRoots -GuardRoot $guardRoot -CurrentBuildRoot $buildRoot)
        if ($removedBuildRoots.Count -gt 0) {
            Write-Verbose "Removed $($removedBuildRoots.Count) unused module SQL validator build folder(s) below $guardRoot."
        }
    }
    catch {
        Write-Verbose "Module SQL validator build folder cleanup was skipped: $($_.Exception.Message)"
    }
    $isolationProperty = '-p:OmpIsolatedBuildRoot=' + $buildRoot
    & dotnet build $project --configuration Release --nologo -v q -nodeReuse:false -p:UseSharedCompilation=false $isolationProperty
    if ($LASTEXITCODE -ne 0) { throw "Module SQL validator build failed ($LASTEXITCODE)." }
    $validator = $isolatedValidator
}
else {
    # -NoBuild measures with a validator somebody else built, so say which one and
    # refuse one that is older than its sources. The caller's own isolated build comes
    # first: packaging builds it once and then validates each generated file with
    # -NoBuild, and that must be the validator it has just built. The DLL in this
    # checkout is only the fallback, because nothing keeps it current: it is whatever
    # the last solution build here happened to leave.
    if (Test-Path -LiteralPath $isolatedValidator -PathType Leaf) {
        $validator = $isolatedValidator
        $validatorOrigin = "this caller's isolated build"
    }
    elseif (Test-Path -LiteralPath $validator -PathType Leaf) {
        $validatorOrigin = 'the solution build in the platform checkout, because this caller has no isolated build'
    }
    else {
        throw "Module SQL validator is missing. -NoBuild found neither this caller's isolated build ($isolatedValidator) nor a solution build ($validator). Run without -NoBuild first."
    }

    $staleSource = Get-ModuleSqlValidatorStaleSource -ValidatorPath $validator -PlatformRoot $ompRoot
    if ($null -ne $staleSource) {
        throw "Module SQL validator is older than its sources and was not used: $validator was built before $staleSource was last written. Run without -NoBuild to rebuild it."
    }
    Write-Host "Module SQL validator (-NoBuild): $validator ($validatorOrigin)."
}

if ($SelfTest) {
    $probeRoot = Join-Path ([System.IO.Path]::GetTempPath()) ('module-sql-guards-' + [Guid]::NewGuid().ToString('N'))
    [void][System.IO.Directory]::CreateDirectory($probeRoot)
    $probeFiles = @()
    try {
        $tables = @('ArtifactConfigurationFiles', 'ConfigOverlayDocuments', 'ConfigOverlayConfigurationFiles')
        $statements = @(
            'BULK INSERT omp.{0} FROM ''ownership-probe.csv'';'
            'BULK INSERT [omp].[{0}] FROM ''ownership-probe.csv'';'
            'BULK INSERT "omp"."{0}" FROM ''ownership-probe.csv'';'
            'BULK INSERT {0} FROM ''ownership-probe.csv'';'
            'INSERT BULK omp.{0} (Id int);'
            'INSERT BULK [omp].[{0}] (Id int);'
            'INSERT BULK "omp"."{0}" (Id int);'
            'INSERT BULK {0} (Id int);'
            'EXEC(N''INSERT BULK omp.{0} (Id int);'');'
            'CREATE PROCEDURE module.ChangeConfig AS INSERT BULK omp.{0} (Id int);'
            'EXEC sp_rename ''omp.{0}'', ''Renamed'';'
            'EXECUTE sys.sp_rename N''[omp].[{0}]'', N''Renamed'';'
            'EXEC dbo.sp_rename ''"omp"."{0}"'', ''Renamed'';'
            'eXeCuTe [sys].[Sp_ReNaMe] N''OMP.{0}'', N''Renamed'';'
            'EXEC sp_rename ''{0}'', ''Renamed'';'
            'EXEC sp_rename ''omp.{0}.Content'', ''Renamed'', ''COLUMN'';'
            'EXEC sp_rename ''{0}.Content'', ''Renamed'', ''COLUMN'';'
            'EXEC sp_rename ''[omp].[{0}].[Content.With.Dot]'', ''Renamed'', ''COLUMN'';'
            'EXEC sp_rename ''localdb.omp.{0}.Content'', ''Renamed'', ''COLUMN'';'
            'EXEC sys.sp_rename @newname = N''Renamed'', @objname = N''omp.{0}'', @objtype = N''OBJECT'';'
            'EXEC sp_rename @OBJNAME = N''omp.{0}.Content'', @NEWNAME = N''Renamed'', @OBJTYPE = N''COLUMN'';'
            'CREATE PROCEDURE module.ChangeConfig AS EXEC sp_rename ''omp.{0}'', ''Renamed'';'
            'CREATE PROCEDURE module.ChangeConfig AS EXEC sp_rename ''omp.{0}.Content'', ''Renamed'', ''COLUMN'';'
            'EXEC(N''EXEC sp_rename ''''omp.{0}'''', ''''Renamed'''';'');'
            'CREATE TRIGGER module.ConfigProbe ON omp.{0} AFTER INSERT AS SELECT 1;'
            'ALTER TRIGGER module.ConfigProbe ON [omp].[{0}] AFTER UPDATE AS SELECT 1;'
            'CREATE OR ALTER TRIGGER module.ConfigProbe ON "omp"."{0}" INSTEAD OF DELETE AS SELECT 1;'
            'CREATE TRIGGER module.ConfigProbe ON {0} AFTER INSERT AS SELECT 1;'
            'EXEC(N''CREATE TRIGGER module.ConfigProbe ON omp.{0} AFTER INSERT AS SELECT 1;'');'
            'ALTER TABLE omp.{0} DROP COLUMN Content;'
            'ALTER TABLE [omp].[{0}] ALTER COLUMN Content nvarchar(max) NULL;'
            'ALTER TABLE "omp"."{0}" ADD Probe int NULL;'
            'ALTER TABLE {0} ADD CONSTRAINT CK_Probe CHECK (Id > 0);'
            'ALTER TABLE omp.{0} DROP CONSTRAINT CK_Probe;'
            'ALTER TABLE omp.{0} NOCHECK CONSTRAINT ALL;'
            'ALTER TABLE omp.{0} DISABLE TRIGGER ALL;'
            'ALTER TABLE omp.{0} SWITCH TO module.Settings;'
            'ALTER TABLE module.Settings SWITCH TO omp.{0};'
            'ALTER TABLE omp.{0} REBUILD;'
            'ALTER TABLE omp.{0} SET (LOCK_ESCALATION = TABLE);'
            'ALTER TABLE omp.{0} DISABLE FILETABLE_NAMESPACE;'
            'ALTER TABLE omp.{0} ENABLE CHANGE_TRACKING;'
            'ALTER TABLE omp.{0} SET (FILESTREAM_ON = "default");'
            'EXEC(N''ALTER TABLE omp.{0} DROP COLUMN Content;'');'
            'EXEC(N''BULK INSERT omp.{0} FROM ''''ownership-probe.csv'''';'');'
            'DECLARE @sql nvarchar(max) = N''ALTER TABLE omp.{0} DROP CONSTRAINT '' + QUOTENAME(@constraint); EXEC(@sql);'
            'CREATE PROCEDURE module.ChangeConfig AS ALTER TABLE omp.{0} DROP COLUMN Content;'
        )
        $blocked = @()
        foreach ($table in $tables) {
            foreach ($statement in $statements) {
                $blocked += $statement.Replace('{0}', $table) + [Environment]::NewLine + 'GO'
            }
        }
        $allowed = @(
            'INSERT BULK omp.ModuleArtifactConfigurationFilesLog (Id int);'
            'INSERT BULK module.ArtifactConfigurationFiles (Id int);'
            'EXEC sp_rename ''omp.ModuleArtifactConfigurationFilesLog'', ''Renamed'';'
            'EXEC sp_rename ''module.ArtifactConfigurationFiles'', ''Renamed'';'
            'EXEC sp_rename ''module.ArtifactConfigurationFiles.Content'', ''Renamed'', ''COLUMN'';'
            'EXEC sp_rename ''[module].[Settings].[ArtifactConfigurationFiles]'', ''Renamed'', ''COLUMN'';'
            'EXEC sp_rename ''module.Settings'', ''ArtifactConfigurationFiles'';'
            'EXEC module.sp_rename_log ''omp.ArtifactConfigurationFiles'', ''Renamed'';'
            'CREATE TRIGGER module.ConfigProbe ON module.ArtifactConfigurationFiles AFTER INSERT AS SELECT 1;'
            'ALTER TRIGGER module.ConfigProbe ON omp.ModuleArtifactConfigurationFilesLog AFTER INSERT AS SELECT 1;'
            'CREATE OR ALTER TRIGGER module.ConfigProbe ON module.Settings AFTER INSERT AS SELECT 1;'
            'CREATE TRIGGER module.DdlProbe ON DATABASE FOR CREATE_TABLE AS SELECT 1;'
            'PRINT N''INSERT BULK omp.ArtifactConfigurationFiles (Id int);'';'
            'PRINT N''EXEC sp_rename ''''omp.ArtifactConfigurationFiles'''', ''''Renamed'''';'';'
            'PRINT N''CREATE TRIGGER module.ConfigProbe ON omp.ArtifactConfigurationFiles AFTER INSERT AS SELECT 1;'';'
            'BULK INSERT omp.ModuleArtifactConfigurationFilesLog FROM ''ownership-probe.csv'';'
            'ALTER TABLE omp.ModuleArtifactConfigurationFilesLog DROP COLUMN Content;'
            'BULK INSERT module.ArtifactConfigurationFiles FROM ''ownership-probe.csv'';'
            'ALTER TABLE module.ArtifactConfigurationFiles ADD Probe int NULL;'
            'PRINT N''BULK INSERT omp.ArtifactConfigurationFiles FROM ''''ownership-probe.csv'''';'';'
            'PRINT N''ALTER TABLE omp.ArtifactConfigurationFiles DROP COLUMN Content;'';'
        )
        $probes = @(
            @{ Name = 'unresolved-rename-0'; Sql = 'EXEC sp_rename @unknown, ''Renamed'';'; Count = 1; Rule = 'OMP-MODULE-SQL-CONFIG-OWNERSHIP' }
            @{ Name = 'unresolved-rename-1'; Sql = 'DECLARE @name nvarchar(128) = N''module.Settings''; EXEC sys.sp_rename @name, ''Renamed'';'; Count = 1; Rule = 'OMP-MODULE-SQL-CONFIG-OWNERSHIP' }
            @{ Name = 'unresolved-rename-2'; Sql = 'EXEC sp_rename @newname = N''Renamed'', @objname = @unknown;'; Count = 1; Rule = 'OMP-MODULE-SQL-CONFIG-OWNERSHIP' }
            @{ Name = 'unresolved-rename-3'; Sql = 'CREATE PROCEDURE module.ChangeConfig @name sysname AS EXEC sp_rename @name, ''Renamed'';'; Count = 1; Rule = 'OMP-MODULE-SQL-CONFIG-OWNERSHIP' }
            @{ Name = 'unresolved-rename-4'; Sql = 'EXEC sp_rename;'; Count = 1; Rule = 'OMP-MODULE-SQL-CONFIG-OWNERSHIP' }
            @{ Name = 'unresolved-rename-5'; Sql = 'EXEC sp_rename N''[unterminated'', ''Renamed'';'; Count = 1; Rule = 'OMP-MODULE-SQL-CONFIG-OWNERSHIP' }
            @{ Name = 'owned-writes'; Sql = ($blocked -join [Environment]::NewLine); Count = $blocked.Count; Rule = 'OMP-MODULE-SQL-CONFIG-OWNERSHIP' }
            @{ Name = 'allowed'; Sql = ($allowed -join ([Environment]::NewLine + 'GO' + [Environment]::NewLine)); Count = 0; Rule = '' }
            @{ Name = 'legacy-truncate'; Sql = 'TRUNCATE TABLE omp.ArtifactConfigurationFiles;'; Count = 1; Rule = 'OMP-MODULE-SQL-GUARD' }
            @{ Name = 'legacy-drop'; Sql = 'DROP TABLE omp.ArtifactConfigurationFiles;'; Count = 1; Rule = 'OMP-MODULE-SQL-GUARD' }
        )
        $maintenanceStatements = @(
            'ENABLE TRIGGER ALL ON {0};'
            'DISABLE TRIGGER module.ConfigProbe ON {0};'
            'ALTER INDEX IX_Probe ON {0} DISABLE;'
            'ALTER INDEX ALL ON {0} REBUILD;'
            'DROP INDEX IX_Probe ON {0};'
            'DROP INDEX {0}.IX_Probe;'
            'DROP INDEX IX_Other ON module.Settings, IX_Probe ON {0};'
            'UPDATE STATISTICS {0} WITH FULLSCAN;'
            'CREATE STATISTICS ST_Probe ON {0}(Id);'
            'DBCC DBREINDEX(''{0}'', '''', 80);'
            'DBCC CLEANTABLE(localdb, ''{0}'', 100);'
            'DBCC CHECKTABLE(''{0}'');'
            'DBCC CHECKCONSTRAINTS(''{0}'');'
            'DBCC SHOW_STATISTICS(''{0}'', IX_Probe);'
        )
        function Get-MaintenanceExecutionPaths([string]$Sql) {
            $Sql
            "EXEC(N'" + $Sql.Replace("'", "''") + "');"
            "EXEC sys.sp_executesql N'" + $Sql.Replace("'", "''") + "';"
            'CREATE PROCEDURE module.ChangeConfig AS ' + $Sql
        }
        $separator = [Environment]::NewLine + 'GO' + [Environment]::NewLine
        for ($statementIndex = 0; $statementIndex -lt $maintenanceStatements.Count; $statementIndex++) {
            $maintenanceBlocked = @()
            $maintenanceAllowed = @()
            foreach ($table in $tables) {
                $names = @("omp.$table", "[omp].[$table]", ('"OMP"."' + $table.ToLowerInvariant() + '"'), $table, "localdb.omp.$table")
                foreach ($name in $names) {
                    $maintenanceBlocked += Get-MaintenanceExecutionPaths $maintenanceStatements[$statementIndex].Replace('{0}', $name)
                }
                foreach ($name in @("module.$table", "omp.Module${table}Log")) {
                    $maintenanceAllowed += Get-MaintenanceExecutionPaths $maintenanceStatements[$statementIndex].Replace('{0}', $name)
                }
            }
            $probes += @{ Name = "maintenance-owned-$statementIndex"; Sql = ($maintenanceBlocked -join $separator); Count = $maintenanceBlocked.Count; Rule = 'OMP-MODULE-SQL-CONFIG-OWNERSHIP' }
            $probes += @{ Name = "maintenance-module-$statementIndex"; Sql = ($maintenanceAllowed -join $separator); Count = 0; Rule = '' }
        }
        $globalStatistics = @(
            'EXEC sp_updatestats;'
            'EXECUTE dbo.sp_updatestats;'
            'eXeCuTe [dbo].[Sp_UpdateStats];'
            'EXEC sp_createstats;'
            'EXECUTE dbo.sp_createstats;'
            'eXeCuTe [dbo].[Sp_CreateStats];'
        )
        $globalStatisticsBlocked = @($globalStatistics | ForEach-Object { Get-MaintenanceExecutionPaths $_ })
        $probes += @{ Name = 'global-statistics'; Sql = ($globalStatisticsBlocked -join $separator); Count = $globalStatisticsBlocked.Count; Rule = 'OMP-MODULE-SQL-CONFIG-OWNERSHIP' }
        $unresolvedDbcc = @(
            'DBCC DBREINDEX(@target);'
            'DBCC CLEANTABLE(localdb, @target);'
            'DBCC CHECKTABLE(@target);'
            'DBCC CHECKCONSTRAINTS(@target);'
            'DBCC SHOW_STATISTICS(@target, IX_Probe);'
            'DECLARE @target sysname = N''module.Settings''; DBCC CHECKTABLE(@target);'
            'DBCC CHECKTABLE(123);'
            'DBCC CHECKTABLE(N''[unterminated'');'
        )
        $unresolvedDbccBlocked = @($unresolvedDbcc | ForEach-Object { Get-MaintenanceExecutionPaths $_ })
        $probes += @{ Name = 'unresolved-dbcc'; Sql = ($unresolvedDbccBlocked -join $separator); Count = $unresolvedDbccBlocked.Count; Rule = 'OMP-MODULE-SQL-CONFIG-OWNERSHIP' }
        $nonTableMaintenance = @(
            'DBCC CHECKDB;'
            'DBCC CHECKDB(localdb);'
            'DBCC SHRINKFILE(module_data, 10);'
            'EXEC module.sp_updatestats_log;'
            'EXEC module.sp_createstats_log;'
            'PRINT N''EXEC sp_updatestats; DBCC CHECKTABLE(''''omp.ConfigOverlayDocuments'''');'';'
        )
        $nonTableAllowed = @($nonTableMaintenance | ForEach-Object { Get-MaintenanceExecutionPaths $_ })
        $probes += @{ Name = 'non-table-maintenance'; Sql = ($nonTableAllowed -join $separator); Count = 0; Rule = '' }
        # CREATE INDEX stays allowed for additive bootstrap DDL until that DDL
        # moves to the compiled migration path. A policy change must change this probe.
        $createIndexAllowed = @(
            Get-MaintenanceExecutionPaths 'CREATE INDEX IX_Probe ON omp.ConfigOverlayDocuments(Id);'
            Get-MaintenanceExecutionPaths 'CREATE UNIQUE INDEX IX_Probe ON omp.ConfigOverlayDocuments(Id);'
        )
        $probes += @{ Name = 'create-index-bootstrap-exception'; Sql = ($createIndexAllowed -join $separator); Count = 0; Rule = '' }
        foreach ($probe in $probes) {
            $probePath = Join-Path $probeRoot ($probe.Name + '.sql')
            $probeFiles += $probePath
            [System.IO.File]::WriteAllText($probePath, $probe.Sql)
            $output = & dotnet $validator --json $probePath
            $probeExit = $LASTEXITCODE
            $result = $output | ConvertFrom-Json
            $expectedExit = if ($probe.Count -eq 0) { 0 } else { 1 }
            if ($probeExit -ne $expectedExit -or @($result.diagnostics).Count -ne $probe.Count) {
                throw "Probe '$($probe.Name)' failed: exit $probeExit; $(@($result.diagnostics).Count) violations, expected $($probe.Count)."
            }
            foreach ($diagnostic in $result.diagnostics) {
                if ($probe.Name -eq 'global-statistics' -and $diagnostic.Message -notlike '*global statistics maintenance affects platform-owned tables*') {
                    throw "Probe '$($probe.Name)' did not explain its global impact."
                }
                if ($probe.Name -eq 'unresolved-dbcc' -and $diagnostic.Message -notlike '*dynamic SQL payload cannot be resolved*') {
                    throw "Probe '$($probe.Name)' did not reject unbounded dynamics."
                }
                if ($diagnostic.RuleId -ne $probe.Rule) { throw "Probe '$($probe.Name)' returned the wrong rule." }
                if ($probe.Name.StartsWith('maintenance-owned-') -and $diagnostic.Table -notin @($tables | ForEach-Object { 'omp.' + $_ })) {
                    throw "Probe '$($probe.Name)' did not resolve the owned table."
                }
                if ($probe.Name -eq 'owned-writes') {
                    $tableIndex = [int][Math]::Floor(($diagnostic.Line - 1) / (2 * $statements.Count))
                    if ($diagnostic.Table -ne ('omp.' + $tables[$tableIndex])) {
                        throw "Probe '$($probe.Name)' did not resolve the owned table."
                    }
                }
            }
            Write-Host "PASS: $($probe.Name) ($($probe.Count) violations; exit $probeExit)"
        }
    }
    finally {
        foreach ($probePath in $probeFiles) { [System.IO.File]::Delete($probePath) }
        [System.IO.Directory]::Delete($probeRoot)
    }
}

$arguments = @()
if ($Path.Count -gt 0) {
    $arguments = $Path
}
else {
    $arguments = @('--repository', $validationRepositoryRoot)
}

& dotnet $validator @arguments
if ($LASTEXITCODE -ne 0) { throw "Module SQL validation failed ($LASTEXITCODE)." }
}
finally {
    if ($null -ne $buildRootHold) { $buildRootHold.Dispose() }
}

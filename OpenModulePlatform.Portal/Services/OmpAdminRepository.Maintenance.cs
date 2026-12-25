using Microsoft.Data.SqlClient;
using OpenModulePlatform.Artifacts;
using OpenModulePlatform.Portal.Models;
using System.Data;
using System.Text.Json;

namespace OpenModulePlatform.Portal.Services;

public sealed partial class OmpAdminRepository
{
    // Retention preview and cleanup jobs scan all historical artifact versions and every reference table.
    // Large installations can legitimately need a long-running query while the result is still bounded in C#.
    private const int ArtifactRetentionCommandTimeoutSeconds = 3600;

    // Findings an administrator can queue for cleanup or ignore: open (0), failed (4) and
    // skipped (5), plus queued ones (2) whose cleanup job is no longer pending or running. A job
    // that ends before it reaches a finding leaves that finding queued, and no other job picks it up.
    private const string ActionableMaintenanceFindingPredicate = @"(
      finding.Status IN (0, 4, 5)
      OR
      (
          finding.Status = 2
          AND NOT EXISTS
          (
              SELECT 1
              FROM omp.HostAgentJobs cleanupJob
              WHERE cleanupJob.HostAgentJobId = finding.CleanupHostAgentJobId
                AND cleanupJob.Status IN (0, 1)
          )
      )
  )";

    // The marker is replaced with protection clauses for module-owned foreign keys that reference
    // omp.Artifacts, so the preview counts the same pinned artifacts as protected that the HostAgent
    // cleanup job excludes. Twin logic lives in
    // OpenModulePlatform.HostAgent.Runtime/Services/ArtifactRetentionProtectedReferences.cs.
    private const string ArtifactRetentionCandidateSql = @"
DECLARE @RankedArtifacts TABLE
(
    ArtifactId int NOT NULL PRIMARY KEY,
    AppId int NOT NULL,
    ModuleKey nvarchar(100) NOT NULL,
    AppKey nvarchar(100) NOT NULL,
    Version nvarchar(50) NOT NULL,
    PackageType nvarchar(50) NOT NULL,
    TargetName nvarchar(100) NULL,
    RelativePath nvarchar(400) NULL,
    CreatedUtc datetime2(3) NOT NULL,
    RetentionRank int NOT NULL,
    TotalVersions int NOT NULL,
    ProtectedReferenceCount int NOT NULL,
    ProtectedReferenceSources nvarchar(max) NULL
);

-- The current deletion candidates. The operator-delta guard narrows this set:
-- a candidate whose configuration rows carry an operator edit that survives
-- byte-identically on no NEWER preserved version is kept. Twin of the
-- HostAgent cleanup in OmpHostArtifactRepository.
DECLARE @DeleteArtifacts TABLE
(
    ArtifactId int NOT NULL PRIMARY KEY,
    AppId int NOT NULL,
    PackageType nvarchar(50) NOT NULL,
    TargetName nvarchar(100) NULL,
    RetentionRank int NOT NULL
);

WITH RankedArtifacts AS
(
    SELECT ar.ArtifactId,
           ar.AppId,
           m.ModuleKey,
           a.AppKey,
           ar.Version,
           ar.PackageType,
           ar.TargetName,
           ar.RelativePath,
           ar.CreatedUtc,
           CAST(ROW_NUMBER() OVER
           (
               PARTITION BY ar.AppId, ar.PackageType, ISNULL(ar.TargetName, N'')
               ORDER BY TRY_CAST(PARSENAME(nv.NormalizedVersion, 4) AS bigint) DESC,
                        TRY_CAST(PARSENAME(nv.NormalizedVersion, 3) AS bigint) DESC,
                        TRY_CAST(PARSENAME(nv.NormalizedVersion, 2) AS bigint) DESC,
                        TRY_CAST(PARSENAME(nv.NormalizedVersion, 1) AS bigint) DESC,
                        ar.CreatedUtc DESC,
                        ar.ArtifactId DESC
           ) AS int) AS RetentionRank,
           CAST(COUNT(1) OVER
           (
               PARTITION BY ar.AppId, ar.PackageType, ISNULL(ar.TargetName, N'')
           ) AS int) AS TotalVersions,
           pr.ProtectedReferenceCount,
           pr.ProtectedReferenceSources
    FROM omp.Artifacts ar
    INNER JOIN omp.Apps a ON a.AppId = ar.AppId
    INNER JOIN omp.Modules m ON m.ModuleId = a.ModuleId
    CROSS APPLY
    (
        -- Rank by semantic version, not registration time: an older version
        -- imported later (legacy universal packages) must not outrank the
        -- actually-newest artifact. The version is normalized to four dot
        -- segments so PARSENAME can split it; non-numeric versions yield NULL
        -- segments and sort below every parseable version, after which the
        -- CreatedUtc/ArtifactId fallback keeps the order deterministic.
        SELECT CASE
                   WHEN ar.Version LIKE N'%[^0-9.]%' THEN NULL
                   WHEN LEN(ar.Version) - LEN(REPLACE(ar.Version, N'.', N'')) = 0 THEN ar.Version + N'.0.0.0'
                   WHEN LEN(ar.Version) - LEN(REPLACE(ar.Version, N'.', N'')) = 1 THEN ar.Version + N'.0.0'
                   WHEN LEN(ar.Version) - LEN(REPLACE(ar.Version, N'.', N'')) = 2 THEN ar.Version + N'.0'
                   WHEN LEN(ar.Version) - LEN(REPLACE(ar.Version, N'.', N'')) = 3 THEN ar.Version
                   ELSE NULL
               END AS NormalizedVersion
    ) nv
    OUTER APPLY
    (
        -- Grouped by source so operators can see WHAT protects a candidate,
        -- not just how many rows do. Keep this shape identical to the twin in
        -- OmpHostArtifactRepository so preview and cleanup stay in lockstep.
        SELECT ISNULL(SUM(grouped.ReferenceCount), 0) AS ProtectedReferenceCount,
               STRING_AGG(
                   CONCAT(grouped.SourceName, CASE WHEN grouped.ReferenceCount > 1 THEN CONCAT(N' x', grouped.ReferenceCount) ELSE N'' END),
                   N', ') AS ProtectedReferenceSources
        FROM
        (
            SELECT refs.SourceName, COUNT(1) AS ReferenceCount
            FROM
            (
                SELECT N'App instance' AS SourceName
                FROM omp.AppInstances ai
                WHERE ai.ArtifactId = ar.ArtifactId

                UNION ALL

                SELECT N'Worker instance'
                FROM omp.WorkerInstances wi
                WHERE wi.ArtifactId = ar.ArtifactId

                UNION ALL

                SELECT N'Template app instance'
                FROM omp.InstanceTemplateAppInstances tai
                WHERE tai.DesiredArtifactId = ar.ArtifactId

                UNION ALL

                SELECT N'Host requirement'
                FROM omp.HostArtifactRequirements har
                WHERE har.ArtifactId = ar.ArtifactId
                  AND har.IsEnabled = 1

                UNION ALL

                SELECT N'HostAgent desired state'
                FROM omp.HostAgentDesiredStates hadesired
                WHERE hadesired.ArtifactId = ar.ArtifactId

                UNION ALL

                SELECT N'App deployment state'
                FROM omp.HostAppDeploymentStates hdeploy
                WHERE hdeploy.ArtifactId = ar.ArtifactId

                UNION ALL

                SELECT N'Active HostAgent runtime'
                FROM omp.HostAgentRuntimeStates hars
                WHERE hars.ArtifactId = ar.ArtifactId
                  AND hars.IsActive = 1/*EXTERNAL_ARTIFACT_REFERENCES*/
            ) refs
            GROUP BY refs.SourceName
        ) grouped
    ) pr
)
INSERT INTO @RankedArtifacts
(
    ArtifactId,
    AppId,
    ModuleKey,
    AppKey,
    Version,
    PackageType,
    TargetName,
    RelativePath,
    CreatedUtc,
    RetentionRank,
    TotalVersions,
    ProtectedReferenceCount,
    ProtectedReferenceSources
)
SELECT ArtifactId,
       AppId,
       ModuleKey,
       AppKey,
       Version,
       PackageType,
       TargetName,
       RelativePath,
       CreatedUtc,
       RetentionRank,
       TotalVersions,
       ProtectedReferenceCount,
       ProtectedReferenceSources
FROM RankedArtifacts;

INSERT INTO @DeleteArtifacts
(
    ArtifactId,
    AppId,
    PackageType,
    TargetName,
    RetentionRank
)
SELECT ArtifactId,
       AppId,
       PackageType,
       TargetName,
       RetentionRank
FROM @RankedArtifacts
WHERE TotalVersions > @MaxVersionsToKeep
  AND RetentionRank > @MaxVersionsToKeep
  AND ProtectedReferenceCount = 0;

/*OPERATOR_DELTA_PROTECTION*/

SELECT ArtifactId,
       ModuleKey,
       AppKey,
       Version,
       PackageType,
       TargetName,
       RelativePath,
       CreatedUtc,
       RetentionRank,
       TotalVersions,
       ProtectedReferenceCount,
       ProtectedReferenceSources,
       CASE
           WHEN ProtectedReferenceCount = 0
                AND NOT EXISTS
                (
                    SELECT 1
                    FROM @DeleteArtifacts d
                    WHERE d.ArtifactId = ranked.ArtifactId
                )
               THEN 1
           ELSE 0
       END AS OperatorDeltaProtected
FROM @RankedArtifacts ranked
WHERE TotalVersions > @MaxVersionsToKeep
  AND RetentionRank > @MaxVersionsToKeep
ORDER BY ModuleKey,
         AppKey,
         PackageType,
         TargetName,
         RetentionRank DESC,
         CreatedUtc,
         ArtifactId;";

    public async Task<ArtifactRetentionPreview> GetArtifactRetentionPreviewAsync(
        int maxVersionsToKeep,
        CancellationToken ct)
    {
        var sql = ArtifactRetentionCandidateSql
            .Replace(
                ExternalArtifactReferenceMarker,
                BuildExternalArtifactReferenceClauses(await DiscoverExternalArtifactReferencesAsync(ct)))
            .Replace(
                "/*OPERATOR_DELTA_PROTECTION*/",
                ArtifactConfigurationFileImportSql.ProtectUniqueOperatorDeltaArtifacts);

        var candidates = await ReadArtifactRetentionCandidatesAsync(
            sql,
            maxVersionsToKeep,
            ct);

        return new ArtifactRetentionPreview
        {
            MaxVersionsToKeep = maxVersionsToKeep,
            Candidates = candidates
        };
    }

    private const string ExternalArtifactReferenceMarker = "/*EXTERNAL_ARTIFACT_REFERENCES*/";

    // Twin of ArtifactRetentionProtectedReferences.DiscoverySql in HostAgent.Runtime: finds
    // foreign keys referencing omp.Artifacts(ArtifactId) from tables the retention SQL does not
    // already handle, so module-pinned artifacts count as protected in the preview.
    private const string ExternalArtifactReferenceDiscoverySql = @"
SELECT s.name AS SchemaName,
       t.name AS TableName,
       c.name AS ColumnName
FROM sys.foreign_keys fk
INNER JOIN sys.foreign_key_columns fkc ON fkc.constraint_object_id = fk.object_id
INNER JOIN sys.tables t ON t.object_id = fk.parent_object_id
INNER JOIN sys.schemas s ON s.schema_id = t.schema_id
INNER JOIN sys.columns c ON c.object_id = fkc.parent_object_id AND c.column_id = fkc.parent_column_id
INNER JOIN sys.tables rt ON rt.object_id = fk.referenced_object_id
INNER JOIN sys.schemas rs ON rs.schema_id = rt.schema_id
INNER JOIN sys.columns rc ON rc.object_id = fkc.referenced_object_id AND rc.column_id = fkc.referenced_column_id
WHERE rs.name = N'omp'
  AND rt.name = N'Artifacts'
  AND rc.name = N'ArtifactId'
  AND NOT
  (
      s.name = N'omp'
      AND t.name IN
      (
          N'AppInstances',
          N'WorkerInstances',
          N'InstanceTemplateAppInstances',
          N'HostArtifactRequirements',
          N'HostAgentDesiredStates',
          N'HostAppDeploymentStates',
          N'HostAgentRuntimeStates',
          N'HostArtifactStates',
          N'ArtifactConfigurationFiles'
      )
  )
ORDER BY s.name, t.name, c.name;";

    private async Task<IReadOnlyList<(string SchemaName, string TableName, string ColumnName)>> DiscoverExternalArtifactReferencesAsync(
        CancellationToken ct)
    {
        var references = new List<(string SchemaName, string TableName, string ColumnName)>();

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(ExternalArtifactReferenceDiscoverySql, conn);
        await using var rdr = await cmd.ExecuteReaderAsync(ct);
        while (await rdr.ReadAsync(ct))
        {
            references.Add((rdr.GetString(0), rdr.GetString(1), rdr.GetString(2)));
        }

        return references;
    }

    private static string BuildExternalArtifactReferenceClauses(
        IReadOnlyList<(string SchemaName, string TableName, string ColumnName)> references)
    {
        if (references.Count == 0)
        {
            return string.Empty;
        }

        var builder = new System.Text.StringBuilder();
        foreach (var reference in references)
        {
            builder.AppendLine();
            builder.AppendLine();
            builder.AppendLine("                UNION ALL");
            builder.AppendLine();
            builder.AppendLine($"                SELECT {QuoteSqlStringLiteral($"{reference.SchemaName}.{reference.TableName}")}");
            builder.AppendLine($"                FROM {QuoteSqlIdentifier(reference.SchemaName)}.{QuoteSqlIdentifier(reference.TableName)} extref");
            builder.Append($"                WHERE extref.{QuoteSqlIdentifier(reference.ColumnName)} = ar.ArtifactId");
        }

        return builder.ToString();
    }

    private static string QuoteSqlIdentifier(string identifier)
        => "[" + identifier.Replace("]", "]]") + "]";

    private static string QuoteSqlStringLiteral(string value)
        => "N'" + value.Replace("'", "''") + "'";

    public async Task<long> QueueArtifactRetentionCleanupAsync(
        int maxVersionsToKeep,
        string? requestedBy,
        CancellationToken ct)
    {
        const string sql = @"
IF OBJECT_ID(N'omp.HostAgentJobs', N'U') IS NULL
BEGIN
    THROW 51000, 'HostAgent job queue is not available. Apply the core OMP schema before queueing maintenance jobs.', 1;
END;

DECLARE @PayloadJson nvarchar(max) =
(
    SELECT 1 AS schemaVersion,
           @MaxVersionsToKeep AS maxVersionsToKeep
    FOR JSON PATH, WITHOUT_ARRAY_WRAPPER
);

INSERT INTO omp.HostAgentJobs
(
    HostId,
    JobType,
    PayloadJson,
    Status,
    RequestedBy,
    MaxAttempts
)
OUTPUT inserted.HostAgentJobId
VALUES
(
    NULL,
    N'ArtifactRetentionCleanup',
    @PayloadJson,
    CAST(0 AS tinyint),
    @RequestedBy,
    3
);";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.Add("@MaxVersionsToKeep", SqlDbType.Int).Value = Math.Clamp(maxVersionsToKeep, 1, 100);
        AddRequestedBy(cmd, requestedBy);

        return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture);
    }

    public async Task<MaintenanceScanQueueResult> QueueMaintenanceScanAsync(
        string? requestedBy,
        CancellationToken ct)
    {
        const string sql = @"
IF OBJECT_ID(N'omp.HostAgentJobs', N'U') IS NULL
BEGIN
    THROW 51000, 'HostAgent job queue is not available. Apply the core OMP schema before queueing maintenance jobs.', 1;
END;

IF OBJECT_ID(N'omp.MaintenanceFindings', N'U') IS NULL
BEGIN
    THROW 51000, 'Maintenance findings are not available. Apply the core OMP schema before queueing a maintenance scan.', 1;
END;

DECLARE @CreatedJobs TABLE
(
    HostAgentJobId bigint NOT NULL,
    HostId uniqueidentifier NULL
);

INSERT INTO omp.HostAgentJobs
(
    HostId,
    JobType,
    PayloadJson,
    Status,
    RequestedBy,
    MaxAttempts
)
OUTPUT inserted.HostAgentJobId, inserted.HostId INTO @CreatedJobs(HostAgentJobId, HostId)
VALUES
(
    NULL,
    N'MaintenanceScan',
    N'{""schemaVersion"":1,""scope"":""Global""}',
    CAST(0 AS tinyint),
    @RequestedBy,
    3
);

INSERT INTO omp.HostAgentJobs
(
    HostId,
    JobType,
    PayloadJson,
    Status,
    RequestedBy,
    MaxAttempts
)
OUTPUT inserted.HostAgentJobId, inserted.HostId INTO @CreatedJobs(HostAgentJobId, HostId)
SELECT host.HostId,
       N'MaintenanceScan',
       N'{""schemaVersion"":1,""scope"":""Host""}',
       CAST(0 AS tinyint),
       @RequestedBy,
       3
FROM omp.Hosts host
WHERE host.IsEnabled = 1
  AND
  (
      EXISTS
      (
          SELECT 1
          FROM omp.HostAgentDesiredStates desired
          WHERE desired.HostId = host.HostId
            AND desired.IsEnabled = 1
      )
      OR EXISTS
      (
          SELECT 1
          FROM omp.HostAgentRuntimeStates runtime
          WHERE runtime.HostId = host.HostId
            AND runtime.IsActive = 1
      )
  );

SELECT
    MAX(CASE WHEN HostId IS NULL THEN HostAgentJobId END) AS GlobalHostAgentJobId,
    SUM(CASE WHEN HostId IS NOT NULL THEN 1 ELSE 0 END) AS HostJobCount
FROM @CreatedJobs;";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        AddRequestedBy(cmd, requestedBy);

        await using var rdr = await cmd.ExecuteReaderAsync(ct);
        if (!await rdr.ReadAsync(ct))
        {
            return new MaintenanceScanQueueResult();
        }

        return new MaintenanceScanQueueResult
        {
            GlobalHostAgentJobId = rdr.IsDBNull(0) ? null : rdr.GetInt64(0),
            HostJobCount = rdr.IsDBNull(1) ? 0 : rdr.GetInt32(1)
        };
    }

    public async Task<IReadOnlyList<MaintenanceFindingRow>> GetMaintenanceFindingsAsync(
        int limit,
        CancellationToken ct)
    {
        const string sql = @"
IF OBJECT_ID(N'omp.MaintenanceFindings', N'U') IS NULL
BEGIN
    SELECT TOP (0)
        CAST(NULL AS bigint) AS MaintenanceFindingId,
        CAST(NULL AS nvarchar(450)) AS FindingKey,
        CAST(NULL AS nvarchar(20)) AS Scope,
        CAST(NULL AS uniqueidentifier) AS HostId,
        CAST(NULL AS nvarchar(128)) AS HostKey,
        CAST(NULL AS nvarchar(200)) AS HostDisplayName,
        CAST(NULL AS nvarchar(100)) AS Category,
        CAST(NULL AS nvarchar(80)) AS TargetKind,
        CAST(NULL AS nvarchar(1000)) AS TargetIdentifier,
        CAST(NULL AS nvarchar(300)) AS Title,
        CAST(NULL AS nvarchar(max)) AS Detail,
        CAST(NULL AS nvarchar(300)) AS RecommendedAction,
        CAST(NULL AS nvarchar(max)) AS SafetyNotes,
        CAST(NULL AS tinyint) AS Status,
        CAST(NULL AS tinyint) AS Severity,
        CAST(NULL AS tinyint) AS Confidence,
        CAST(NULL AS datetime2(3)) AS DetectedUtc,
        CAST(NULL AS datetime2(3)) AS LastSeenUtc,
        CAST(NULL AS nvarchar(max)) AS ResultMessage;
    RETURN;
END;

SELECT TOP (@Limit)
       finding.MaintenanceFindingId,
       finding.FindingKey,
       finding.Scope,
       finding.HostId,
       host.HostKey,
       host.DisplayName AS HostDisplayName,
       finding.Category,
       finding.TargetKind,
       finding.TargetIdentifier,
       finding.Title,
       finding.Detail,
       finding.RecommendedAction,
       finding.SafetyNotes,
       CAST(CASE WHEN cleanup.HasEnded = 1 THEN 4 ELSE finding.Status END AS tinyint) AS Status,
       finding.Severity,
       finding.Confidence,
       finding.DetectedUtc,
       finding.LastSeenUtc,
       CASE
           WHEN cleanup.HasEnded = 1
           THEN COALESCE(NULLIF(job.LastError, N''), N'The cleanup job ended before this finding was processed.')
           ELSE finding.ResultMessage
       END AS ResultMessage
FROM omp.MaintenanceFindings finding
LEFT JOIN omp.Hosts host ON host.HostId = finding.HostId
LEFT JOIN omp.HostAgentJobs job ON job.HostAgentJobId = finding.CleanupHostAgentJobId
CROSS APPLY
(
    SELECT CASE
               WHEN finding.Status = 2 AND (job.HostAgentJobId IS NULL OR job.Status NOT IN (0, 1)) THEN 1
               ELSE 0
           END AS HasEnded
) cleanup
WHERE finding.Status IN (0, 2, 4, 5)
ORDER BY CASE
             WHEN finding.Status = 4 OR cleanup.HasEnded = 1 THEN 0
             WHEN finding.Status = 0 THEN 1
             WHEN finding.Status = 2 THEN 2
             ELSE 3
         END,
         finding.Severity DESC,
         finding.LastSeenUtc DESC,
         finding.MaintenanceFindingId DESC;";

        var rows = new List<MaintenanceFindingRow>();
        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.Add("@Limit", SqlDbType.Int).Value = Math.Clamp(limit, 1, 500);

        await using var rdr = await cmd.ExecuteReaderAsync(ct);
        while (await rdr.ReadAsync(ct))
        {
            rows.Add(new MaintenanceFindingRow
            {
                MaintenanceFindingId = rdr.GetInt64(0),
                FindingKey = rdr.GetString(1),
                Scope = rdr.GetString(2),
                HostId = rdr.IsDBNull(3) ? null : rdr.GetGuid(3),
                HostKey = rdr.IsDBNull(4) ? null : rdr.GetString(4),
                HostDisplayName = rdr.IsDBNull(5) ? null : rdr.GetString(5),
                Category = rdr.GetString(6),
                TargetKind = rdr.GetString(7),
                TargetIdentifier = rdr.GetString(8),
                Title = rdr.GetString(9),
                Detail = rdr.IsDBNull(10) ? null : rdr.GetString(10),
                RecommendedAction = rdr.IsDBNull(11) ? null : rdr.GetString(11),
                SafetyNotes = rdr.IsDBNull(12) ? null : rdr.GetString(12),
                Status = rdr.GetByte(13),
                Severity = rdr.GetByte(14),
                Confidence = rdr.GetByte(15),
                DetectedUtc = rdr.GetDateTime(16),
                LastSeenUtc = rdr.GetDateTime(17),
                ResultMessage = rdr.IsDBNull(18) ? null : rdr.GetString(18)
            });
        }

        return rows;
    }

    public async Task<int> IgnoreMaintenanceFindingsAsync(
        IReadOnlyCollection<long> findingIds,
        string? requestedBy,
        CancellationToken ct)
    {
        if (findingIds.Count == 0)
        {
            return 0;
        }

        const string sql = @"
IF OBJECT_ID(N'omp.MaintenanceFindings', N'U') IS NULL
BEGIN
    SELECT 0;
    RETURN;
END;

DECLARE @Ids TABLE(MaintenanceFindingId bigint NOT NULL PRIMARY KEY);

INSERT INTO @Ids(MaintenanceFindingId)
SELECT DISTINCT TRY_CONVERT(bigint, value)
FROM OPENJSON(@FindingIdsJson)
WHERE TRY_CONVERT(bigint, value) IS NOT NULL;

UPDATE finding
SET Status = 1,
    IgnoredBy = @RequestedBy,
    ResultMessage = N'Ignored by portal administrator.',
    UpdatedUtc = SYSUTCDATETIME()
FROM omp.MaintenanceFindings finding
INNER JOIN @Ids ids ON ids.MaintenanceFindingId = finding.MaintenanceFindingId
WHERE " + ActionableMaintenanceFindingPredicate + @";

SELECT @@ROWCOUNT;";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        AddFindingIdsJson(cmd, findingIds);
        AddRequestedBy(cmd, requestedBy);

        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture);
    }

    public async Task<MaintenanceCleanupQueueResult> QueueMaintenanceCleanupAsync(
        IReadOnlyCollection<long> findingIds,
        string? requestedBy,
        CancellationToken ct)
    {
        if (findingIds.Count == 0)
        {
            return new MaintenanceCleanupQueueResult();
        }

        var selectedIds = findingIds.Distinct().Order().ToArray();
        var queuedJobCount = 0;
        var queuedFindingCount = 0;

        // One transaction for the whole request. Each job insert is followed by a
        // separate UPDATE that marks its findings as queued; on separate
        // connections a failure in between left a pending cleanup job whose
        // findings were still selectable, so the next attempt queued a second job
        // for the same findings. The candidate read takes update locks, so a
        // concurrent request for the same findings waits and then sees them as
        // already queued instead of creating a duplicate job.
        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);
        try
        {
            var candidates = await GetMaintenanceCleanupCandidatesAsync(conn, tx, selectedIds, ct);
            foreach (var group in candidates.GroupBy(static row => row.JobHostId))
            {
                var ids = group.Select(static row => row.MaintenanceFindingId).Order().ToArray();
                if (ids.Length == 0)
                {
                    continue;
                }

                var payload = JsonSerializer.Serialize(new
                {
                    schemaVersion = 1,
                    findingIds = ids
                });

                var jobId = await QueueMaintenanceCleanupJobAsync(conn, tx, group.Key, payload, requestedBy, ct);
                var updated = await MarkMaintenanceFindingsCleanupQueuedAsync(conn, tx, ids, jobId, requestedBy, ct);
                queuedFindingCount += updated;
                queuedJobCount++;
            }

            await tx.CommitAsync(ct);
        }
        catch
        {
            await tx.RollbackAsync(CancellationToken.None);
            throw;
        }

        return new MaintenanceCleanupQueueResult
        {
            SelectedFindingCount = selectedIds.Length,
            QueuedFindingCount = queuedFindingCount,
            QueuedJobCount = queuedJobCount
        };
    }

    public async Task<IReadOnlyList<HostAgentJobRow>> GetRecentHostAgentJobsAsync(
        int limit,
        CancellationToken ct)
    {
        const string sql = @"
IF OBJECT_ID(N'omp.HostAgentJobs', N'U') IS NULL
BEGIN
    SELECT TOP (0)
        CAST(NULL AS bigint) AS HostAgentJobId,
        CAST(NULL AS uniqueidentifier) AS HostId,
        CAST(NULL AS nvarchar(128)) AS HostKey,
        CAST(NULL AS nvarchar(200)) AS DisplayName,
        CAST(NULL AS nvarchar(100)) AS JobType,
        CAST(NULL AS tinyint) AS Status,
        CAST(NULL AS nvarchar(256)) AS RequestedBy,
        CAST(NULL AS datetime2(3)) AS RequestedUtc,
        CAST(NULL AS nvarchar(200)) AS ClaimedByServiceName,
        CAST(NULL AS datetime2(3)) AS ClaimedUtc,
        CAST(NULL AS datetime2(3)) AS LeaseUntilUtc,
        CAST(NULL AS datetime2(3)) AS StartedUtc,
        CAST(NULL AS datetime2(3)) AS CompletedUtc,
        CAST(NULL AS int) AS AttemptCount,
        CAST(NULL AS int) AS MaxAttempts,
        CAST(NULL AS nvarchar(max)) AS ResultJson,
        CAST(NULL AS nvarchar(max)) AS LastError;
    RETURN;
END;

SELECT TOP (@Limit)
       job.HostAgentJobId,
       job.HostId,
       host.HostKey,
       host.DisplayName,
       job.JobType,
       job.Status,
       job.RequestedBy,
       job.RequestedUtc,
       job.ClaimedByServiceName,
       job.ClaimedUtc,
       job.LeaseUntilUtc,
       job.StartedUtc,
       job.CompletedUtc,
       job.AttemptCount,
       job.MaxAttempts,
       job.ResultJson,
       job.LastError
FROM omp.HostAgentJobs job
LEFT JOIN omp.Hosts host ON host.HostId = job.HostId
ORDER BY job.RequestedUtc DESC,
         job.HostAgentJobId DESC;";

        var rows = new List<HostAgentJobRow>();
        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.Add("@Limit", SqlDbType.Int).Value = Math.Clamp(limit, 1, 200);

        await using var rdr = await cmd.ExecuteReaderAsync(ct);
        while (await rdr.ReadAsync(ct))
        {
            rows.Add(new HostAgentJobRow
            {
                HostAgentJobId = rdr.GetInt64(0),
                HostId = rdr.IsDBNull(1) ? null : rdr.GetGuid(1),
                HostKey = rdr.IsDBNull(2) ? null : rdr.GetString(2),
                HostDisplayName = rdr.IsDBNull(3) ? null : rdr.GetString(3),
                JobType = rdr.GetString(4),
                Status = rdr.GetByte(5),
                RequestedBy = rdr.IsDBNull(6) ? null : rdr.GetString(6),
                RequestedUtc = rdr.GetDateTime(7),
                ClaimedByServiceName = rdr.IsDBNull(8) ? null : rdr.GetString(8),
                ClaimedUtc = rdr.IsDBNull(9) ? null : rdr.GetDateTime(9),
                LeaseUntilUtc = rdr.IsDBNull(10) ? null : rdr.GetDateTime(10),
                StartedUtc = rdr.IsDBNull(11) ? null : rdr.GetDateTime(11),
                CompletedUtc = rdr.IsDBNull(12) ? null : rdr.GetDateTime(12),
                AttemptCount = rdr.GetInt32(13),
                MaxAttempts = rdr.GetInt32(14),
                ResultJson = rdr.IsDBNull(15) ? null : rdr.GetString(15),
                LastError = rdr.IsDBNull(16) ? null : rdr.GetString(16)
            });
        }

        return rows;
    }

    private static async Task<IReadOnlyList<MaintenanceCleanupCandidate>> GetMaintenanceCleanupCandidatesAsync(
        SqlConnection conn,
        SqlTransaction tx,
        IReadOnlyCollection<long> findingIds,
        CancellationToken ct)
    {
        const string sql = @"
IF OBJECT_ID(N'omp.MaintenanceFindings', N'U') IS NULL
BEGIN
    SELECT TOP (0)
        CAST(NULL AS bigint) AS MaintenanceFindingId,
        CAST(NULL AS uniqueidentifier) AS JobHostId;
    RETURN;
END;

DECLARE @Ids TABLE(MaintenanceFindingId bigint NOT NULL PRIMARY KEY);

INSERT INTO @Ids(MaintenanceFindingId)
SELECT DISTINCT TRY_CONVERT(bigint, value)
FROM OPENJSON(@FindingIdsJson)
WHERE TRY_CONVERT(bigint, value) IS NOT NULL;

-- The findings are locked in a statement of their own. The job check must start after a concurrent
-- request for the same findings has committed; with row versioning, a statement that waited for
-- the lock would still not see that request's job and would treat the findings as abandoned.
DECLARE @LockedFindings TABLE
(
    MaintenanceFindingId bigint NOT NULL PRIMARY KEY,
    Status tinyint NOT NULL,
    CleanupHostAgentJobId bigint NULL,
    JobHostId uniqueidentifier NULL
);

INSERT INTO @LockedFindings(MaintenanceFindingId, Status, CleanupHostAgentJobId, JobHostId)
SELECT finding.MaintenanceFindingId,
       finding.Status,
       finding.CleanupHostAgentJobId,
       CASE WHEN finding.Scope = N'Host' THEN finding.HostId ELSE CAST(NULL AS uniqueidentifier) END
FROM omp.MaintenanceFindings finding WITH (UPDLOCK, ROWLOCK)
INNER JOIN @Ids ids ON ids.MaintenanceFindingId = finding.MaintenanceFindingId
WHERE finding.ActionJson IS NOT NULL
  AND
  (
      finding.Scope = N'Global'
      OR finding.HostId IS NOT NULL
  );

SELECT finding.MaintenanceFindingId,
       finding.JobHostId
FROM @LockedFindings finding
WHERE " + ActionableMaintenanceFindingPredicate + @"
ORDER BY finding.JobHostId,
         finding.MaintenanceFindingId;";

        var rows = new List<MaintenanceCleanupCandidate>();
        await using var cmd = new SqlCommand(sql, conn, tx);
        AddFindingIdsJson(cmd, findingIds);

        await using var rdr = await cmd.ExecuteReaderAsync(ct);
        while (await rdr.ReadAsync(ct))
        {
            rows.Add(new MaintenanceCleanupCandidate(
                rdr.GetInt64(0),
                rdr.IsDBNull(1) ? null : rdr.GetGuid(1)));
        }

        return rows;
    }

    private static async Task<long> QueueMaintenanceCleanupJobAsync(
        SqlConnection conn,
        SqlTransaction tx,
        Guid? hostId,
        string payloadJson,
        string? requestedBy,
        CancellationToken ct)
    {
        const string sql = @"
INSERT INTO omp.HostAgentJobs
(
    HostId,
    JobType,
    PayloadJson,
    Status,
    RequestedBy,
    MaxAttempts
)
OUTPUT inserted.HostAgentJobId
VALUES
(
    @HostId,
    N'MaintenanceCleanup',
    @PayloadJson,
    CAST(0 AS tinyint),
    @RequestedBy,
    3
);";

        await using var cmd = new SqlCommand(sql, conn, tx);
        cmd.Parameters.Add("@HostId", SqlDbType.UniqueIdentifier).Value = hostId.HasValue ? hostId.Value : DBNull.Value;
        cmd.Parameters.Add("@PayloadJson", SqlDbType.NVarChar, -1).Value = payloadJson;
        AddRequestedBy(cmd, requestedBy);

        return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task<int> MarkMaintenanceFindingsCleanupQueuedAsync(
        SqlConnection conn,
        SqlTransaction tx,
        IReadOnlyCollection<long> findingIds,
        long hostAgentJobId,
        string? requestedBy,
        CancellationToken ct)
    {
        const string sql = @"
DECLARE @Ids TABLE(MaintenanceFindingId bigint NOT NULL PRIMARY KEY);

INSERT INTO @Ids(MaintenanceFindingId)
SELECT DISTINCT TRY_CONVERT(bigint, value)
FROM OPENJSON(@FindingIdsJson)
WHERE TRY_CONVERT(bigint, value) IS NOT NULL;

UPDATE finding
SET Status = 2,
    CleanupHostAgentJobId = @HostAgentJobId,
    RequestedBy = @RequestedBy,
    ResultMessage = N'Cleanup queued.',
    UpdatedUtc = SYSUTCDATETIME()
FROM omp.MaintenanceFindings finding
INNER JOIN @Ids ids ON ids.MaintenanceFindingId = finding.MaintenanceFindingId
WHERE " + ActionableMaintenanceFindingPredicate + @";

SELECT @@ROWCOUNT;";

        await using var cmd = new SqlCommand(sql, conn, tx);
        AddFindingIdsJson(cmd, findingIds);
        cmd.Parameters.Add("@HostAgentJobId", SqlDbType.BigInt).Value = hostAgentJobId;
        AddRequestedBy(cmd, requestedBy);

        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture);
    }

    private async Task<IReadOnlyList<ArtifactRetentionCandidateRow>> ReadArtifactRetentionCandidatesAsync(
        string sql,
        int maxVersionsToKeep,
        CancellationToken ct)
    {
        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        cmd.CommandTimeout = ArtifactRetentionCommandTimeoutSeconds;
        cmd.Parameters.Add("@MaxVersionsToKeep", SqlDbType.Int).Value = maxVersionsToKeep;
        return await ReadArtifactRetentionCandidatesAsync(cmd, ct);
    }

    private static async Task<IReadOnlyList<ArtifactRetentionCandidateRow>> ReadArtifactRetentionCandidatesAsync(
        SqlCommand cmd,
        CancellationToken ct)
    {
        var rows = new List<ArtifactRetentionCandidateRow>();
        await using var rdr = await cmd.ExecuteReaderAsync(ct);
        while (await rdr.ReadAsync(ct))
        {
            rows.Add(ReadArtifactRetentionCandidate(rdr));
        }

        return rows;
    }

    private static ArtifactRetentionCandidateRow ReadArtifactRetentionCandidate(SqlDataReader rdr)
        => new()
        {
            ArtifactId = rdr.GetInt32(0),
            ModuleKey = rdr.GetString(1),
            AppKey = rdr.GetString(2),
            Version = rdr.GetString(3),
            PackageType = rdr.GetString(4),
            TargetName = rdr.IsDBNull(5) ? null : rdr.GetString(5),
            RelativePath = rdr.IsDBNull(6) ? null : rdr.GetString(6),
            CreatedUtc = rdr.GetDateTime(7),
            RetentionRank = rdr.GetInt32(8),
            TotalVersions = rdr.GetInt32(9),
            ProtectedReferenceCount = rdr.GetInt32(10),
            ProtectedReferenceSources = rdr.IsDBNull(11) ? null : rdr.GetString(11),
            OperatorDeltaProtected = rdr.GetInt32(12) == 1
        };

    // RequestedBy and IgnoredBy are nvarchar(256) on omp.HostAgentJobs and
    // omp.MaintenanceFindings; the value is trimmed and truncated to fit.
    private const int MaintenanceRequestedByLength = 256;

    private static void AddRequestedBy(SqlCommand cmd, string? requestedBy)
    {
        cmd.Parameters.Add("@RequestedBy", SqlDbType.NVarChar, MaintenanceRequestedByLength).Value =
            string.IsNullOrWhiteSpace(requestedBy)
                ? DBNull.Value
                : Truncate(requestedBy.Trim(), MaintenanceRequestedByLength);
    }

    private static void AddFindingIdsJson(SqlCommand cmd, IEnumerable<long> findingIds)
    {
        cmd.Parameters.Add("@FindingIdsJson", SqlDbType.NVarChar, -1).Value =
            JsonSerializer.Serialize(findingIds.Distinct().Order());
    }

    private sealed record MaintenanceCleanupCandidate(
        long MaintenanceFindingId,
        Guid? JobHostId);
}

using System.Security.Cryptography;
using System.Data;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OpenModulePlatform.Artifacts;
using OpenModulePlatform.ModuleDefinitions;
using OpenModulePlatform.HostAgent.Runtime.Models;

namespace OpenModulePlatform.HostAgent.Runtime.Services;

public sealed partial class OmpHostArtifactRepository : IOmpHostArtifactRepository, IArtifactZipImportRepository
{
    private const string BootstrapPortalAdminPrincipalPlaceholder = "__BOOTSTRAP_PORTAL_ADMIN_PRINCIPAL__";
    private const int MinimumLeaseSeconds = 30;
    private const int HostAgentRuntimeServiceNameMaxLength = 200;
    private const int HostAgentRuntimeRpcPipeNameMaxLength = 256;
    private const int HostAgentRuntimeVersionMaxLength = 50;
    private const int HostAgentRuntimeInstallPathMaxLength = 500;
    private const int HostAgentRuntimeModeMaxLength = 40;
    private const int HostAgentRuntimeStatusMessageMaxLength = 1000;
    private const int StoredDiagnosticMessageMaxLength = 4000;
    private const int EffectiveOmpAuthCookieNameMaxLength = 200;
    private const int EffectiveOmpAuthApplicationNameMaxLength = 200;
    private const int EffectiveOmpAuthDataProtectionKeyPathMaxLength = 400;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        WriteIndented = true
    };

    // Short repository-local alias for the SQL connection factory; all database access still creates scoped SqlConnection instances.
    private readonly ISqlConnectionFactory _db;
    private readonly ILogger<OmpHostArtifactRepository> _logger;

    public OmpHostArtifactRepository(ISqlConnectionFactory db)
        : this(db, NullLogger<OmpHostArtifactRepository>.Instance)
    {
    }

    public OmpHostArtifactRepository(ISqlConnectionFactory db, ILogger<OmpHostArtifactRepository> logger)
    {
        _db = db;
        _logger = logger;
    }

    public string GetConfiguredConnectionString()
        => _db.GetConnectionString();

    public async Task<HostAgentLeaseResult> TryAcquireHostAgentLeaseAsync(
        string hostKey,
        string serviceName,
        string runtimeMode,
        bool forceTakeover,
        int leaseSeconds,
        CancellationToken ct)
    {
        const string sql = @"
SET XACT_ABORT ON;
DECLARE @nowUtc datetime2(3) = SYSUTCDATETIME();
DECLARE @leaseUntilUtc datetime2(3) = DATEADD(second, @leaseSeconds, @nowUtc);
DECLARE @hostId uniqueidentifier;
DECLARE @existingServiceName nvarchar(200);
DECLARE @existingLeaseUntilUtc datetime2(3);

SELECT @hostId = HostId
FROM omp.Hosts
WHERE HostKey = @hostKey
  AND IsEnabled = 1;

IF @hostId IS NULL
BEGIN
    SELECT
        CAST(0 AS bit) AS Acquired,
        CAST(NULL AS uniqueidentifier) AS HostId,
        CAST(NULL AS uniqueidentifier) AS LeaseToken,
        CAST(NULL AS nvarchar(200)) AS ActiveServiceName;
    RETURN;
END;

SELECT
    @existingServiceName = ServiceName,
    @existingLeaseUntilUtc = LeaseUntilUtc
FROM omp.HostAgentLeases WITH (UPDLOCK, HOLDLOCK)
WHERE HostId = @hostId;

IF @existingServiceName IS NULL
BEGIN
    INSERT INTO omp.HostAgentLeases(HostId, ServiceName, LeaseToken, RuntimeMode, LeaseUntilUtc)
    VALUES(@hostId, @serviceName, @leaseToken, @runtimeMode, @leaseUntilUtc);

    SELECT CAST(1 AS bit) AS Acquired, @hostId AS HostId, @leaseToken AS LeaseToken, @serviceName AS ActiveServiceName;
    RETURN;
END;

IF @forceTakeover = 1
   OR @existingServiceName = @serviceName
   OR @existingLeaseUntilUtc < @nowUtc
BEGIN
    UPDATE omp.HostAgentLeases
    SET ServiceName = @serviceName,
        LeaseToken = @leaseToken,
        RuntimeMode = @runtimeMode,
        LeaseUntilUtc = @leaseUntilUtc,
        UpdatedUtc = @nowUtc
    WHERE HostId = @hostId;

    SELECT CAST(1 AS bit) AS Acquired, @hostId AS HostId, @leaseToken AS LeaseToken, @serviceName AS ActiveServiceName;
    RETURN;
END;

SELECT CAST(0 AS bit) AS Acquired, @hostId AS HostId, CAST(NULL AS uniqueidentifier) AS LeaseToken, @existingServiceName AS ActiveServiceName;";

        var token = Guid.NewGuid();
        await using var conn = _db.Create();
        await conn.OpenAsync(ct);

        // Hold the UPDLOCK/HOLDLOCK on the lease row from the existence check
        // through the INSERT/UPDATE. Without a transaction each statement
        // autocommits and the lock releases right after the SELECT, so two
        // services racing a takeover could both read the same expired/matching row
        // and both write — each returning Acquired=1 and running a full
        // convergence cycle concurrently until the loser's next renewal failed
        // (R5-D2). SET XACT_ABORT ON keeps a mid-batch error from leaving the
        // transaction open.
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);
        try
        {
            await using var cmd = new SqlCommand(sql, conn, tx);
            cmd.Parameters.AddWithValue("@hostKey", hostKey);
            cmd.Parameters.AddWithValue("@serviceName", serviceName);
            cmd.Parameters.AddWithValue("@runtimeMode", runtimeMode);
            cmd.Parameters.AddWithValue("@forceTakeover", forceTakeover);
            cmd.Parameters.AddWithValue("@leaseSeconds", Math.Max(5, leaseSeconds));
            cmd.Parameters.AddWithValue("@leaseToken", token);

            HostAgentLeaseResult result;
            await using (var rdr = await cmd.ExecuteReaderAsync(ct))
            {
                result = await rdr.ReadAsync(ct)
                    ? new HostAgentLeaseResult(
                        rdr.GetBoolean(0),
                        rdr.IsDBNull(1) ? null : rdr.GetGuid(1),
                        rdr.IsDBNull(2) ? null : rdr.GetGuid(2),
                        rdr.IsDBNull(3) ? null : rdr.GetString(3))
                    : new HostAgentLeaseResult(false, null, null, null);
            }

            await tx.CommitAsync(ct);
            return result;
        }
        catch
        {
            if (tx.Connection is not null)
            {
                await tx.RollbackAsync(CancellationToken.None);
            }

            throw;
        }
    }

    public async Task ReleaseHostAgentLeaseAsync(
        Guid hostId,
        string serviceName,
        Guid? leaseToken,
        CancellationToken ct)
    {
        // Scope the delete to the caller's own lease token when it has one. Acquire
        // deliberately allows the SAME service name to re-acquire with a fresh token,
        // so a slow shutdown that ran after the next process had already taken the
        // lease used to delete the NEW owner's row: its next renewal returned 0 rows,
        // it logged a spurious lease-loss and aborted its cycle, and the host was
        // briefly unleased (R6-D3). A null token keeps the unconditional delete for
        // the failed-takeover path, which has no token to match.
        const string sql = @"
DELETE FROM omp.HostAgentLeases
WHERE HostId = @hostId
  AND ServiceName = @serviceName
  AND (@leaseToken IS NULL OR LeaseToken = @leaseToken);";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("@hostId", hostId);
        cmd.Parameters.AddWithValue("@serviceName", serviceName);
        cmd.Parameters.AddWithValue("@leaseToken", (object?)leaseToken ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<bool> RenewHostAgentLeaseAsync(
        Guid hostId,
        Guid leaseToken,
        int leaseSeconds,
        CancellationToken ct)
    {
        const string sql = @"
DECLARE @nowUtc datetime2(3) = SYSUTCDATETIME();

UPDATE omp.HostAgentLeases
SET LeaseUntilUtc = DATEADD(second, @leaseSeconds, @nowUtc),
    UpdatedUtc = @nowUtc
WHERE HostId = @hostId
  AND LeaseToken = @leaseToken;

SELECT @@ROWCOUNT;";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("@hostId", hostId);
        cmd.Parameters.AddWithValue("@leaseToken", leaseToken);
        cmd.Parameters.AddWithValue("@leaseSeconds", Math.Max(30, leaseSeconds));
        var affected = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture);
        return affected > 0;
    }

    public async Task PublishHostAgentRuntimeStateAsync(
        Guid hostId,
        HostAgentProcessContext process,
        string runtimeMode,
        int? artifactId,
        string? installPath,
        bool isActive,
        string? statusMessage,
        CancellationToken ct,
        bool preserveExistingStatusMessage = false)
    {
        const string sql = @"
DECLARE @nowUtc datetime2(3) = SYSUTCDATETIME();

IF @isActive = 1
BEGIN
    UPDATE omp.HostAgentRuntimeStates
    SET IsActive = 0,
        UpdatedUtc = @nowUtc
    WHERE HostId = @hostId
      AND ServiceName <> @serviceName
      AND IsActive = 1;
END;

MERGE omp.HostAgentRuntimeStates AS target
USING (SELECT @hostId AS HostId, @serviceName AS ServiceName) AS source
ON target.HostId = source.HostId
AND target.ServiceName = source.ServiceName
WHEN MATCHED THEN
    UPDATE SET
        Version = @version,
        ArtifactId = @artifactId,
        InstallPath = @installPath,
        ProcessId = @processId,
        RuntimeMode = @runtimeMode,
        IsActive = @isActive,
        TakeoverFromServiceName = @takeoverFromServiceName,
        LastSeenUtc = @nowUtc,
        StatusMessage = CASE WHEN @preserveExistingStatusMessage = 1 THEN target.StatusMessage ELSE @statusMessage END,
        UpdatedUtc = @nowUtc
WHEN NOT MATCHED THEN
    INSERT
    (
        HostId,
        ServiceName,
        Version,
        ArtifactId,
        InstallPath,
        ProcessId,
        RuntimeMode,
        IsActive,
        TakeoverFromServiceName,
        LastSeenUtc,
        StatusMessage,
        CreatedUtc,
        UpdatedUtc
    )
    VALUES
    (
        @hostId,
        @serviceName,
        @version,
        @artifactId,
        @installPath,
        @processId,
        @runtimeMode,
        @isActive,
        @takeoverFromServiceName,
        @nowUtc,
        @statusMessage,
        @nowUtc,
        @nowUtc
    );

-- Dynamic SQL so a HostAgent running against a database that predates a column keeps
-- publishing its state; that column is then simply not written.
IF COL_LENGTH(N'omp.HostAgentRuntimeStates', N'RpcPipeName') IS NOT NULL
BEGIN
    EXEC sys.sp_executesql
        N'UPDATE omp.HostAgentRuntimeStates SET RpcPipeName = @rpcPipeName WHERE HostId = @hostId AND ServiceName = @serviceName;',
        N'@rpcPipeName nvarchar(256), @hostId uniqueidentifier, @serviceName nvarchar(200)',
        @rpcPipeName = @rpcPipeName,
        @hostId = @hostId,
        @serviceName = @serviceName;
END;

IF COL_LENGTH(N'omp.HostAgentRuntimeStates', N'RefreshSeconds') IS NOT NULL
BEGIN
    EXEC sys.sp_executesql
        N'UPDATE omp.HostAgentRuntimeStates SET RefreshSeconds = @refreshSeconds WHERE HostId = @hostId AND ServiceName = @serviceName;',
        N'@refreshSeconds int, @hostId uniqueidentifier, @serviceName nvarchar(200)',
        @refreshSeconds = @refreshSeconds,
        @hostId = @hostId,
        @serviceName = @serviceName;
END;";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        Add(cmd, "@rpcPipeName", SqlDbType.NVarChar, HostAgentRuntimeRpcPipeNameMaxLength, NullIfWhiteSpace(process.RpcPipeName));
        Add(cmd, "@refreshSeconds", SqlDbType.Int, process.RefreshSeconds);
        Add(cmd, "@hostId", SqlDbType.UniqueIdentifier, hostId);
        Add(cmd, "@serviceName", SqlDbType.NVarChar, HostAgentRuntimeServiceNameMaxLength, process.ServiceName);
        Add(cmd, "@version", SqlDbType.NVarChar, HostAgentRuntimeVersionMaxLength, NullIfWhiteSpace(process.Version));
        Add(cmd, "@artifactId", SqlDbType.Int, artifactId);
        Add(cmd, "@installPath", SqlDbType.NVarChar, HostAgentRuntimeInstallPathMaxLength, NullIfWhiteSpace(installPath));
        Add(cmd, "@processId", SqlDbType.Int, process.ProcessId);
        Add(cmd, "@runtimeMode", SqlDbType.NVarChar, HostAgentRuntimeModeMaxLength, runtimeMode);
        Add(cmd, "@isActive", SqlDbType.Bit, isActive);
        var takeoverFromServiceName = string.Equals(runtimeMode, HostAgentRuntimeMode.Normal, StringComparison.OrdinalIgnoreCase)
            ? null
            : process.TakeoverFromServiceName;
        Add(cmd, "@takeoverFromServiceName", SqlDbType.NVarChar, HostAgentRuntimeServiceNameMaxLength, NullIfWhiteSpace(takeoverFromServiceName));
        Add(cmd, "@statusMessage", SqlDbType.NVarChar, HostAgentRuntimeStatusMessageMaxLength, NullIfWhiteSpace(Truncate(statusMessage ?? string.Empty, HostAgentRuntimeStatusMessageMaxLength)));
        Add(cmd, "@preserveExistingStatusMessage", SqlDbType.Bit, preserveExistingStatusMessage);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task MarkHostAgentRetiredAsync(
        Guid hostId,
        string serviceName,
        string retiredByServiceName,
        CancellationToken ct)
    {
        const string sql = @"
UPDATE omp.HostAgentRuntimeStates
SET RuntimeMode = N'Quiesced',
    IsActive = 0,
    QuiescedUtc = COALESCE(QuiescedUtc, SYSUTCDATETIME()),
    StatusMessage = @statusMessage,
    UpdatedUtc = SYSUTCDATETIME()
WHERE HostId = @hostId
  AND ServiceName = @serviceName;";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("@hostId", hostId);
        cmd.Parameters.AddWithValue("@serviceName", serviceName);
        var retiredBy = SanitizeStatusMessageFragment(retiredByServiceName);
        Add(cmd, "@statusMessage", SqlDbType.NVarChar, HostAgentRuntimeStatusMessageMaxLength, Truncate($"Retired by {retiredBy}.", HostAgentRuntimeStatusMessageMaxLength));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task MarkHostAgentQuiescedAsync(
        Guid hostId,
        string serviceName,
        CancellationToken ct)
    {
        const string sql = @"
UPDATE omp.HostAgentRuntimeStates
SET RuntimeMode = N'Quiesced',
    IsActive = 0,
    QuiescedUtc = SYSUTCDATETIME(),
    UpdatedUtc = SYSUTCDATETIME()
WHERE HostId = @hostId
  AND ServiceName = @serviceName;";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("@hostId", hostId);
        cmd.Parameters.AddWithValue("@serviceName", serviceName);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task RequestHostAgentQuiesceAsync(
        Guid hostId,
        string serviceName,
        string requestedBy,
        CancellationToken ct)
    {
        const string sql = @"
UPDATE omp.HostAgentRuntimeStates
SET RuntimeMode = N'Quiescing',
    QuiesceRequestedUtc = SYSUTCDATETIME(),
    StatusMessage = @requestedBy,
    UpdatedUtc = SYSUTCDATETIME()
WHERE HostId = @hostId
  AND ServiceName = @serviceName;";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("@hostId", hostId);
        cmd.Parameters.AddWithValue("@serviceName", serviceName);
        cmd.Parameters.AddWithValue("@requestedBy", Truncate(requestedBy, 1000));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<HostAgentUpgradeDescriptor?> GetDesiredHostAgentUpgradeAsync(
        string hostKey,
        CancellationToken ct)
    {
        const string sql = @"
DECLARE @hostId uniqueidentifier;

SELECT @hostId = HostId
FROM omp.Hosts
WHERE HostKey = @hostKey
  AND IsEnabled = 1;

IF @hostId IS NULL
BEGIN
    SELECT TOP (0)
        CAST(NULL AS uniqueidentifier) AS HostId,
        CAST(NULL AS int) AS ArtifactId,
        CAST(NULL AS nvarchar(50)) AS Version,
        CAST(NULL AS nvarchar(50)) AS PackageType,
        CAST(NULL AS nvarchar(100)) AS TargetName,
        CAST(NULL AS nvarchar(400)) AS RelativePath,
        CAST(NULL AS nvarchar(128)) AS Sha256,
        CAST(NULL AS nvarchar(160)) AS ServiceNamePrefix,
        CAST(NULL AS nvarchar(500)) AS InstallRoot,
        CAST(NULL AS nvarchar(500)) AS SourceLocalPath,
        CAST(NULL AS nvarchar(128)) AS ContentSha256;
    RETURN;
END;

SELECT TOP (1)
    @hostId AS HostId,
    ar.ArtifactId,
    ar.Version,
    ar.PackageType,
    ar.TargetName,
    ar.RelativePath,
    ar.Sha256,
    desired.ServiceNamePrefix,
    desired.InstallRoot,
    has.LocalPath AS SourceLocalPath,
    has.ContentSha256
FROM omp.HostAgentDesiredStates desired
INNER JOIN omp.Artifacts ar ON ar.ArtifactId = desired.ArtifactId
LEFT JOIN omp.HostArtifactStates has
    ON has.HostId = @hostId
   AND has.ArtifactId = ar.ArtifactId
WHERE desired.HostId = @hostId
  AND desired.IsEnabled = 1
  AND ar.IsEnabled = 1
ORDER BY desired.UpdatedUtc DESC;";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("@hostKey", hostKey);

        await using var rdr = await cmd.ExecuteReaderAsync(ct);
        if (!await rdr.ReadAsync(ct))
        {
            return null;
        }

        return new HostAgentUpgradeDescriptor
        {
            HostId = rdr.GetGuid(0),
            ArtifactId = rdr.GetInt32(1),
            Version = rdr.GetString(2),
            PackageType = rdr.GetString(3),
            TargetName = rdr.IsDBNull(4) ? null : rdr.GetString(4),
            RelativePath = rdr.IsDBNull(5) ? null : rdr.GetString(5),
            Sha256 = rdr.IsDBNull(6) ? null : rdr.GetString(6),
            ServiceNamePrefix = rdr.IsDBNull(7) ? null : rdr.GetString(7),
            InstallRoot = rdr.IsDBNull(8) ? null : rdr.GetString(8),
            SourceLocalPath = rdr.IsDBNull(9) ? null : rdr.GetString(9),
            ContentSha256 = rdr.IsDBNull(10) ? null : rdr.GetString(10)
        };
    }

    public async Task<ArtifactCompatibilitySlot> RequireCompatibleArtifactSlotAsync(
        int appId,
        string version,
        string packageType,
        string targetName,
        CancellationToken ct)
    {
        const string contextSql = @"
SELECT TOP (1)
       m.ModuleKey,
       a.AppKey,
       d.ModuleDefinitionDocumentId,
       d.DefinitionVersion
FROM omp.Apps a
INNER JOIN omp.Modules m ON m.ModuleId = a.ModuleId
LEFT JOIN omp.ModuleDefinitionDocuments d
    ON d.ModuleKey = m.ModuleKey
   AND d.IsApplied = 1
WHERE a.AppId = @appId
  AND a.IsEnabled = 1
  AND m.IsEnabled = 1
ORDER BY d.AppliedUtc DESC, d.UpdatedUtc DESC, d.ModuleDefinitionDocumentId DESC;";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);

        string moduleKey;
        string appKey;
        int? moduleDefinitionDocumentId;
        string? definitionVersion;

        await using (var context = new SqlCommand(contextSql, conn))
        {
            context.Parameters.AddWithValue("@appId", appId);
            await using var rdr = await context.ExecuteReaderAsync(ct);
            if (!await rdr.ReadAsync(ct))
            {
                throw new InvalidOperationException("The selected app was not found.");
            }

            moduleKey = rdr.GetString(0);
            appKey = rdr.GetString(1);
            moduleDefinitionDocumentId = rdr.IsDBNull(2) ? null : rdr.GetInt32(2);
            definitionVersion = rdr.IsDBNull(3) ? null : rdr.GetString(3);
        }

        if (moduleDefinitionDocumentId is null || string.IsNullOrWhiteSpace(definitionVersion))
        {
            throw new InvalidOperationException(
                $"Module '{moduleKey}' has no applied module definition. Apply the module definition before importing artifacts for app '{appKey}'.");
        }

        const string slotSql = @"
SELECT AppKey,
       PackageType,
       TargetName,
       RelativePathTemplate,
       MinArtifactVersion,
       MaxArtifactVersion
FROM omp.ModuleDefinitionArtifactCompatibility
WHERE ModuleDefinitionDocumentId = @moduleDefinitionDocumentId
  AND AppKey = @appKey
  AND PackageType = @packageType
  AND ((TargetName = @targetName) OR (TargetName IS NULL AND @targetName IS NULL))
ORDER BY ModuleDefinitionArtifactCompatibilityId;";

        var slots = new List<ArtifactCompatibilitySlot>();
        await using (var slotCommand = new SqlCommand(slotSql, conn))
        {
            slotCommand.Parameters.AddWithValue("@moduleDefinitionDocumentId", moduleDefinitionDocumentId.Value);
            slotCommand.Parameters.AddWithValue("@appKey", appKey);
            slotCommand.Parameters.AddWithValue("@packageType", packageType);
            slotCommand.Parameters.AddWithValue("@targetName", string.IsNullOrWhiteSpace(targetName) ? DBNull.Value : targetName.Trim());

            await using var rdr = await slotCommand.ExecuteReaderAsync(ct);
            while (await rdr.ReadAsync(ct))
            {
                slots.Add(
                    new ArtifactCompatibilitySlot(
                        moduleKey,
                        definitionVersion,
                        rdr.GetString(0),
                        rdr.GetString(1),
                        rdr.IsDBNull(2) ? null : rdr.GetString(2),
                        rdr.IsDBNull(3) ? null : rdr.GetString(3),
                        rdr.IsDBNull(4) ? null : rdr.GetString(4),
                        rdr.IsDBNull(5) ? null : rdr.GetString(5)));
            }
        }

        if (slots.Count == 0)
        {
            throw new InvalidOperationException(
                $"Module definition '{moduleKey}' version {definitionVersion} does not allow artifacts for app '{appKey}', package type '{packageType}', and target '{targetName}'.");
        }

        var compatible = slots.FirstOrDefault(slot =>
            IsVersionInRange(version, slot.MinArtifactVersion, slot.MaxArtifactVersion));
        if (compatible is null)
        {
            throw new InvalidOperationException(
                $"Artifact version {version} is not compatible with module definition '{moduleKey}' version {definitionVersion}. " +
                $"Allowed range: {FormatArtifactVersionRanges(slots)}.");
        }

        return compatible;
    }

    /// <summary>
    /// One content-hash comparison shared by the import saves and the read-only
    /// preflight: stored and incoming hashes match, case-insensitively, and a
    /// missing stored hash never counts as a match.
    /// </summary>
    internal static bool StoredContentMatches(string? storedSha256, string incomingSha256)
        => !string.IsNullOrWhiteSpace(storedSha256)
            && string.Equals(storedSha256, incomingSha256, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True when a stored document and an incoming one are the same identity with
    /// different content: the same-version conflict both the import save and the
    /// preflight report. Identical content is a skip, never a conflict.
    /// </summary>
    internal static bool IsSameVersionContentConflict(string? storedSha256, string incomingSha256)
        => storedSha256 is not null && !StoredContentMatches(storedSha256, incomingSha256);

    internal static string BuildModuleDefinitionVersionConflictMessage()
        => "A module definition with the same module key and version already exists, but the imported JSON is different. Use a new definition version for unattended HostAgent folder imports.";

    internal static string BuildHostConfigurationVersionConflictMessage()
        => "A host configuration with the same host key and version already exists, but the imported JSON is different. Use a new configuration version for unattended HostAgent folder imports.";

    internal static string BuildConfigOverlayVersionConflictMessage()
        => "A config overlay with the same overlay key, host key, and version already exists, but the imported JSON is different. Use a new overlay version for unattended HostAgent folder imports.";

    public async Task<ModuleDefinitionSaveResult> SaveImportedModuleDefinitionAsync(
        ModuleDefinitionImportDocument input,
        bool replaceExisting,
        CancellationToken ct)
    {
        var findSql = OpenModulePlatform.ModuleDefinitions.ModuleRuntimeMaintenance.ModuleKeyCaseGuardSql("@moduleKey") + @"
SELECT ModuleDefinitionDocumentId,
       DefinitionSha256
FROM omp.ModuleDefinitionDocuments
WHERE ModuleKey = @moduleKey
  AND DefinitionVersion = @definitionVersion;";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);

        try
        {
            int? existingId = null;
            string? existingSha256 = null;
            await using (var find = new SqlCommand(findSql, conn, tx))
            {
                Add(find, "@moduleKey", input.ModuleKey);
                Add(find, "@definitionVersion", input.DefinitionVersion);
                await using var rdr = await find.ExecuteReaderAsync(ct);
                if (await rdr.ReadAsync(ct))
                {
                    existingId = rdr.GetInt32(0);
                    existingSha256 = rdr.GetString(1);
                }
            }

            var isIdentical = existingId.HasValue
                && StoredContentMatches(existingSha256, input.DefinitionSha256);
            if (existingId.HasValue && !replaceExisting && !isIdentical)
            {
                throw new InvalidOperationException(BuildModuleDefinitionVersionConflictMessage());
            }

            var documentId = existingId ?? await InsertModuleDefinitionDocumentAsync(conn, tx, input, ct);
            if (existingId.HasValue && (replaceExisting || !isIdentical))
            {
                await UpdateModuleDefinitionDocumentAsync(conn, tx, documentId, input, ct);
            }

            await ReplaceModuleDefinitionCompatibilityAsync(conn, tx, documentId, input.CompatibleArtifacts, ct);
            await ReplaceModuleDefinitionConsistentArtifactSetsAsync(conn, tx, documentId, input.ConsistentArtifactSets, ct);
            await tx.CommitAsync(ct);

            return new ModuleDefinitionSaveResult(
                documentId,
                !existingId.HasValue,
                existingId.HasValue && replaceExisting && !isIdentical,
                existingId.HasValue && isIdentical);
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }
    }

    public async Task<(int DocumentId, bool Created, bool Replaced, bool WasIdentical)> SaveImportedHostConfigurationAsync(
        PortableHostConfigurationDocument input,
        bool replaceExisting,
        CancellationToken ct)
    {
        const string findSql = @"
SELECT HostConfigurationDocumentId,
       ConfigurationSha256
FROM omp.HostConfigurationDocuments
WHERE HostKey = @hostKey
  AND ConfigurationVersion = @configurationVersion;";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);

        try
        {
            int? existingId = null;
            string? existingSha256 = null;
            await using (var find = new SqlCommand(findSql, conn, tx))
            {
                Add(find, "@hostKey", input.HostKey);
                Add(find, "@configurationVersion", input.ConfigurationVersion);
                await using var rdr = await find.ExecuteReaderAsync(ct);
                if (await rdr.ReadAsync(ct))
                {
                    existingId = rdr.GetInt32(0);
                    existingSha256 = rdr.GetString(1);
                }
            }

            var isIdentical = existingId.HasValue
                && StoredContentMatches(existingSha256, input.ConfigurationSha256);
            if (existingId.HasValue && !replaceExisting && !isIdentical)
            {
                throw new InvalidOperationException(BuildHostConfigurationVersionConflictMessage());
            }

            var documentId = existingId ?? await InsertHostConfigurationDocumentAsync(conn, tx, input, ct);
            if (existingId.HasValue && (replaceExisting || !isIdentical))
            {
                await UpdateHostConfigurationDocumentAsync(conn, tx, documentId, input, ct);
            }

            await tx.CommitAsync(ct);
            return (documentId, !existingId.HasValue, existingId.HasValue && replaceExisting && !isIdentical, existingId.HasValue && isIdentical);
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }
    }

    /// <summary>
    /// Read-only twin of the identity lookup in
    /// <see cref="SaveImportedModuleDefinitionAsync"/>: the stored content hash of one
    /// module definition document, if it exists. The preflight uses it to predict the
    /// same-version conflict without writing anything.
    /// </summary>
    public async Task<string?> FindModuleDefinitionDocumentShaAsync(
        string moduleKey,
        string definitionVersion,
        CancellationToken ct)
    {
        var findSql = OpenModulePlatform.ModuleDefinitions.ModuleRuntimeMaintenance.ModuleKeyCaseGuardSql("@moduleKey") + @"
SELECT DefinitionSha256
FROM omp.ModuleDefinitionDocuments
WHERE ModuleKey = @moduleKey
  AND DefinitionVersion = @definitionVersion;";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(findSql, conn);
        Add(cmd, "@moduleKey", moduleKey);
        Add(cmd, "@definitionVersion", definitionVersion);
        var value = await cmd.ExecuteScalarAsync(ct);
        return value is null or DBNull ? null : (string)value;
    }

    /// <summary>
    /// Read-only twin of the identity lookup in
    /// <see cref="SaveImportedHostConfigurationAsync"/>.
    /// </summary>
    public async Task<string?> FindHostConfigurationDocumentShaAsync(
        string hostKey,
        string configurationVersion,
        CancellationToken ct)
    {
        const string findSql = @"
SELECT ConfigurationSha256
FROM omp.HostConfigurationDocuments
WHERE HostKey = @hostKey
  AND ConfigurationVersion = @configurationVersion;";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(findSql, conn);
        Add(cmd, "@hostKey", hostKey);
        Add(cmd, "@configurationVersion", configurationVersion);
        var value = await cmd.ExecuteScalarAsync(ct);
        return value is null or DBNull ? null : (string)value;
    }

    /// <summary>
    /// Read-only twin of the identity lookup in
    /// <see cref="SaveImportedConfigOverlayAsync"/>.
    /// </summary>
    public async Task<string?> FindConfigOverlayDocumentShaAsync(
        string overlayKey,
        string hostKey,
        string overlayVersion,
        CancellationToken ct)
    {
        const string findSql = @"
SELECT OverlaySha256
FROM omp.ConfigOverlayDocuments
WHERE OverlayKey = @overlayKey
  AND HostKey = @hostKey
  AND OverlayVersion = @overlayVersion;";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(findSql, conn);
        Add(cmd, "@overlayKey", overlayKey);
        Add(cmd, "@hostKey", hostKey);
        Add(cmd, "@overlayVersion", overlayVersion);
        var value = await cmd.ExecuteScalarAsync(ct);
        return value is null or DBNull ? null : (string)value;
    }

    /// <summary>
    /// Finish time of the latest FULL backup of the current database, read from msdb
    /// when the HostAgent login may read it. The age is computed on the SQL Server
    /// side because <c>backup_finish_date</c> is server local time. A missing or
    /// unreadable history is reported as not readable, never thrown: the import must
    /// never block on the notice.
    /// </summary>
    public async Task<DatabaseBackupStatus> GetLatestFullDatabaseBackupStatusAsync(
        CancellationToken ct)
    {
        const string sql = @"
SELECT TOP (1)
    backup_finish_date,
    DATEDIFF(MINUTE, backup_finish_date, GETDATE())
FROM msdb.dbo.backupset
WHERE database_name = DB_NAME()
  AND [type] = 'D'
ORDER BY backup_finish_date DESC;";

        try
        {
            await using var conn = _db.Create();
            await conn.OpenAsync(ct);
            await using var cmd = new SqlCommand(sql, conn)
            {
                CommandTimeout = 15
            };
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct))
            {
                return new DatabaseBackupStatus(WasReadable: true, LatestFinish: null, AgeHours: null);
            }

            var finish = reader.GetDateTime(0);
            double? ageHours = reader.IsDBNull(1) ? null : reader.GetInt32(1) / 60.0;
            return new DatabaseBackupStatus(WasReadable: true, LatestFinish: finish, AgeHours: ageHours);
        }
        catch (Exception ex) when (ex is SqlException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return new DatabaseBackupStatus(
                WasReadable: false, LatestFinish: null, AgeHours: null, ReasonType: ex.GetType().Name);
        }
    }

    public async Task<(int DocumentId, bool Created, bool Replaced, bool WasIdentical)> SaveImportedConfigOverlayAsync(
        PortableConfigOverlayDocument input,
        bool replaceExisting,
        CancellationToken ct)
    {
        const string findSql = @"
SELECT ConfigOverlayDocumentId,
       OverlaySha256
FROM omp.ConfigOverlayDocuments
WHERE OverlayKey = @overlayKey
  AND HostKey = @hostKey
  AND OverlayVersion = @overlayVersion;";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);

        try
        {
            var hasHostScopeColumn = await ColumnExistsAsync(conn, tx, "omp", "ConfigOverlayDocuments", "HostScope", ct);
            ConfigOverlayHostScopeNames.RequireWritableSchema(input.HostScope, hasHostScopeColumn);
            int? existingId = null;
            string? existingSha256 = null;
            await using (var find = new SqlCommand(findSql, conn, tx))
            {
                Add(find, "@overlayKey", input.OverlayKey);
                Add(find, "@hostKey", input.HostKey);
                Add(find, "@overlayVersion", input.OverlayVersion);
                await using var rdr = await find.ExecuteReaderAsync(ct);
                if (await rdr.ReadAsync(ct))
                {
                    existingId = rdr.GetInt32(0);
                    existingSha256 = rdr.GetString(1);
                }
            }

            var isIdentical = existingId.HasValue
                && StoredContentMatches(existingSha256, input.OverlaySha256);
            if (existingId.HasValue && !replaceExisting && !isIdentical)
            {
                throw new InvalidOperationException(BuildConfigOverlayVersionConflictMessage());
            }

            int documentId;
            if (isIdentical)
            {
                // Fully idempotent re-import: no writes at all and never toggle IsEnabled
                // (must not re-enable a manually disabled row nor disable siblings).
                documentId = existingId!.Value;
            }
            else if (existingId.HasValue)
            {
                documentId = existingId.Value;
                // Disable the enabled siblings BEFORE this row is re-enabled: SQL Server
                // checks the filtered unique index per statement, so setting IsEnabled = 1
                // while a sibling is still enabled fails with 2601 mid-transaction.
                await DisableOtherEnabledConfigOverlayDocumentsAsync(conn, tx, input, documentId, ct);
                await UpdateConfigOverlayDocumentAsync(conn, tx, documentId, input, hasHostScopeColumn, ct);
                await ReplaceConfigOverlayConfigurationFilesAsync(conn, tx, documentId, input.ConfigurationFiles, ct);
            }
            else
            {
                var enableImported = await ShouldEnableImportedConfigOverlayAsync(conn, tx, input, ct);
                if (enableImported)
                {
                    // The new row does not exist yet, so -1 excludes nothing and disables
                    // ALL currently enabled siblings before the enabled insert below.
                    await DisableOtherEnabledConfigOverlayDocumentsAsync(conn, tx, input, -1, ct);
                }

                documentId = await InsertConfigOverlayDocumentAsync(conn, tx, input, enableImported, hasHostScopeColumn, ct);
                await ReplaceConfigOverlayConfigurationFilesAsync(conn, tx, documentId, input.ConfigurationFiles, ct);
            }

            await tx.CommitAsync(ct);
            return (documentId, !existingId.HasValue, existingId.HasValue && replaceExisting && !isIdentical, existingId.HasValue && isIdentical);
        }
        catch (SqlException ex) when (IsEnabledSiblingUniqueViolation(ex))
        {
            await tx.RollbackAsync(ct);
            throw new InvalidOperationException(
                $"Another config overlay version for overlay key '{input.OverlayKey}' on host '{input.HostKey}' is still enabled. Disable it before enabling this version.",
                ex);
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }
    }

    /// <summary>
    /// True when the failure is the filtered unique index on enabled overlay rows
    /// (2601/2627 naming UX_omp_ConfigOverlayDocuments_Enabled_Key_Host), as opposed
    /// to the per-version unique constraint, which means something else entirely.
    /// </summary>
    private static bool IsEnabledSiblingUniqueViolation(SqlException exception)
    {
        foreach (SqlError error in exception.Errors)
        {
            if (error.Number is 2601 or 2627
                && error.Message.Contains("UX_omp_ConfigOverlayDocuments_Enabled_Key_Host", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public async Task<(int CreatedCount, int UpdatedCount, int SkippedCount, int PermissionRowCount)> SaveImportedDashboardWidgetsAsync(
        PortableDashboardWidgetPackage input,
        CancellationToken ct)
    {
        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);

        try
        {
            await EnsureDashboardWidgetTablesAsync(conn, tx, ct);
            var created = 0;
            var updated = 0;
            var skipped = 0;
            var permissionRows = 0;

            foreach (var widget in input.Widgets)
            {
                var permissionIds = await ResolveDashboardWidgetPermissionIdsAsync(conn, tx, widget.PermissionNames, ct);
                var roleIds = await ResolveDashboardWidgetRoleIdsAsync(conn, tx, widget.RoleNames, ct);
                var existing = await FindDashboardWidgetAsync(conn, tx, widget, ct);
                if (existing is not null)
                {
                    var versionComparison = ArtifactVersionComparer.Compare(widget.WidgetVersion, existing.WidgetVersion);
                    if (versionComparison < 0)
                    {
                        skipped++;
                        continue;
                    }

                    if (versionComparison == 0)
                    {
                        if (DashboardWidgetMatches(existing, widget, permissionIds, roleIds))
                        {
                            skipped++;
                            continue;
                        }

                        if (!IsModuleFragmentPayloadRepair(existing, widget, permissionIds, roleIds))
                        {
                            throw new InvalidOperationException(
                                $"Dashboard widget '{widget.WidgetKey}' already exists with version {existing.WidgetVersion}, but the imported content is different. Use a new widgetVersion for unattended HostAgent folder imports.");
                        }
                    }

                    await UpdateDashboardWidgetAsync(conn, tx, existing.WidgetId, widget, ct);
                    await ReplaceDashboardWidgetPermissionRowsAsync(conn, tx, existing.WidgetId, permissionIds, roleIds, ct);
                    updated++;
                    permissionRows += permissionIds.Count + roleIds.Count;
                }
                else
                {
                    var widgetId = await InsertDashboardWidgetAsync(conn, tx, widget, ct);
                    await ReplaceDashboardWidgetPermissionRowsAsync(conn, tx, widgetId, permissionIds, roleIds, ct);
                    created++;
                    permissionRows += permissionIds.Count + roleIds.Count;
                }
            }

            await tx.CommitAsync(ct);
            return (created, updated, skipped, permissionRows);
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }
    }

    public async Task<(int DataDocumentCount, int InsertedBinaryDataCount, int ReusedBinaryDataCount, int EnabledStateUpdatedCount)> SaveImportedWidgetRuntimeDataAsync(
        PortableWidgetRuntimeDataPackage input,
        CancellationToken ct)
    {
        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);

        try
        {
            await EnsureWidgetRuntimeDataTablesAsync(conn, tx, ct);

            var insertedBinaryRows = 0;
            var reusedBinaryRows = 0;
            var enabledStateUpdatedRows = 0;
            var binaryIdMap = new Dictionary<long, long>();
            var binaryHashMap = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            foreach (var binary in input.BinaryData)
            {
                var targetId = await FindExistingWidgetRuntimeBinaryDataIdAsync(conn, tx, binary, ct);
                if (targetId.HasValue)
                {
                    reusedBinaryRows++;
                    enabledStateUpdatedRows += await UpdateWidgetRuntimeBinaryDataEnabledStateAsync(conn, tx, targetId.Value, binary.IsEnabled, ct);
                }
                else
                {
                    targetId = await InsertWidgetRuntimeBinaryDataAsync(conn, tx, binary, ct);
                    insertedBinaryRows++;
                }

                if (binary.SourceBinaryDataId > 0)
                {
                    binaryIdMap[binary.SourceBinaryDataId] = targetId.Value;
                }

                binaryHashMap[ToSha256Hex(binary.ContentHash)] = targetId.Value;
            }

            var dataDocuments = 0;
            foreach (var document in input.DataDocuments)
            {
                var widgetId = await GetWidgetRuntimeDataWidgetIdAsync(conn, tx, document.WidgetKey, ct)
                    ?? throw new InvalidOperationException($"Dashboard widget '{document.WidgetKey}' was not found. Import the widget definition before importing widget runtime data.");
                var jsonData = RemapWidgetRuntimeBinaryDataReferences(document.JsonData, binaryIdMap, binaryHashMap);
                await UpsertWidgetRuntimeDataAsync(conn, tx, widgetId, document.DataKey, jsonData, ct);
                dataDocuments++;
            }

            await tx.CommitAsync(ct);
            return (dataDocuments, insertedBinaryRows, reusedBinaryRows, enabledStateUpdatedRows);
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }
    }

    public async Task<string?> GetAppliedModuleDefinitionVersionAsync(
        string moduleKey,
        CancellationToken ct)
    {
        const string sql = @"
SELECT TOP (1) DefinitionVersion
FROM omp.ModuleDefinitionDocuments
WHERE ModuleKey = @moduleKey
  AND IsApplied = 1
ORDER BY AppliedUtc DESC, UpdatedUtc DESC, ModuleDefinitionDocumentId DESC;";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("@moduleKey", moduleKey);

        var value = await cmd.ExecuteScalarAsync(ct);
        return value is string version && !string.IsNullOrWhiteSpace(version)
            ? version
            : null;
    }

    public async Task<bool> ApplyImportedModuleDefinitionAsync(
        int moduleDefinitionDocumentId,
        CancellationToken ct)
    {
        var sql = @"
DECLARE @DefinitionJson nvarchar(max);
DECLARE @ModuleKey nvarchar(100);
DECLARE @ModuleDisplayName nvarchar(200);
DECLARE @ModuleType nvarchar(50);
DECLARE @SchemaName nvarchar(128);
DECLARE @Description nvarchar(500);
DECLARE @SortOrder int;
DECLARE @IsEnabled bit;
DECLARE @ModuleId int;

SELECT @DefinitionJson = DefinitionJson,
       @ModuleKey = ModuleKey
FROM omp.ModuleDefinitionDocuments
WHERE ModuleDefinitionDocumentId = @moduleDefinitionDocumentId;

IF @DefinitionJson IS NULL
BEGIN
    THROW 53230, N'Module definition document was not found.', 1;
END;
" + OpenModulePlatform.ModuleDefinitions.ModuleRuntimeMaintenance.ModuleKeyCaseGuardSql("@ModuleKey") + @"
SELECT @ModuleDisplayName = NULLIF(JSON_VALUE(@DefinitionJson, N'$.module.displayName'), N''),
       @ModuleType = NULLIF(JSON_VALUE(@DefinitionJson, N'$.module.moduleType'), N''),
       @SchemaName = NULLIF(JSON_VALUE(@DefinitionJson, N'$.module.schemaName'), N''),
       @Description = NULLIF(JSON_VALUE(@DefinitionJson, N'$.module.description'), N''),
       @SortOrder = TRY_CONVERT(int, JSON_VALUE(@DefinitionJson, N'$.module.sortOrder')),
       @IsEnabled = TRY_CONVERT(bit, JSON_VALUE(@DefinitionJson, N'$.module.isEnabled'));

IF @ModuleDisplayName IS NOT NULL
BEGIN
    MERGE omp.Modules AS target
    USING
    (
        SELECT @ModuleKey AS ModuleKey,
               @ModuleDisplayName AS DisplayName,
               COALESCE(@ModuleType, N'WebAppModule') AS ModuleType,
               COALESCE(@SchemaName, @ModuleKey) AS SchemaName,
               @Description AS Description,
               COALESCE(@SortOrder, 0) AS SortOrder,
               COALESCE(@IsEnabled, CONVERT(bit, 1)) AS IsEnabled
    ) AS source
    ON target.ModuleKey = source.ModuleKey
    WHEN MATCHED THEN
        UPDATE SET DisplayName = source.DisplayName,
                   ModuleType = source.ModuleType,
                   SchemaName = source.SchemaName,
                   Description = source.Description,
                   SortOrder = source.SortOrder,
                   -- IsEnabled is only seeded on insert: the operator owns it afterwards.
                   UpdatedUtc = SYSUTCDATETIME()
    WHEN NOT MATCHED THEN
        INSERT(ModuleKey, DisplayName, ModuleType, SchemaName, Description, SortOrder, IsEnabled)
        VALUES(source.ModuleKey, source.DisplayName, source.ModuleType, source.SchemaName, source.Description, source.SortOrder, source.IsEnabled);
END;

SELECT @ModuleId = ModuleId
FROM omp.Modules
WHERE ModuleKey = @ModuleKey;

IF @ModuleId IS NOT NULL
BEGIN
    ;WITH AppRows AS
    (
        SELECT AppKey,
               COALESCE(NULLIF(DisplayName, N''), AppKey) AS DisplayName,
               COALESCE(NULLIF(AppType, N''), N'WebApp') AS AppType,
               COALESCE(AllowMultipleActiveInstances, CONVERT(bit, 0)) AS AllowMultipleActiveInstances,
               NULLIF(Description, N'') AS Description,
               COALESCE(SortOrder, 0) AS SortOrder,
               COALESCE(IsEnabled, CONVERT(bit, 1)) AS IsEnabled
        FROM OPENJSON(@DefinitionJson, N'$.apps')
        WITH
        (
            AppKey nvarchar(100) N'$.appKey',
            DisplayName nvarchar(200) N'$.displayName',
            AppType nvarchar(50) N'$.appType',
            AllowMultipleActiveInstances bit N'$.allowMultipleActiveInstances',
            Description nvarchar(500) N'$.description',
            SortOrder int N'$.sortOrder',
            IsEnabled bit N'$.isEnabled'
        )
        WHERE AppKey IS NOT NULL
    )
    MERGE omp.Apps AS target
    USING AppRows AS source
    ON target.ModuleId = @ModuleId
    AND target.AppKey = source.AppKey
    WHEN MATCHED THEN
        UPDATE SET DisplayName = source.DisplayName,
                   AppType = source.AppType,
                   AllowMultipleActiveInstances = source.AllowMultipleActiveInstances,
                   Description = source.Description,
                   SortOrder = source.SortOrder,
                   -- IsEnabled is only seeded on insert: the operator owns it afterwards.
                   UpdatedUtc = SYSUTCDATETIME()
    WHEN NOT MATCHED THEN
        INSERT(ModuleId, AppKey, DisplayName, AppType, AllowMultipleActiveInstances, Description, SortOrder, IsEnabled)
        VALUES(@ModuleId, source.AppKey, source.DisplayName, source.AppType, source.AllowMultipleActiveInstances, source.Description, source.SortOrder, source.IsEnabled);
END;

UPDATE omp.ModuleDefinitionDocuments
SET IsApplied = CASE WHEN ModuleDefinitionDocumentId = @moduleDefinitionDocumentId THEN 1 ELSE 0 END,
    AppliedUtc = CASE WHEN ModuleDefinitionDocumentId = @moduleDefinitionDocumentId THEN SYSUTCDATETIME() ELSE AppliedUtc END,
    UpdatedUtc = SYSUTCDATETIME()
WHERE ModuleKey = @ModuleKey;";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);

        try
        {
            await using var cmd = new SqlCommand(sql, conn, tx);
            Add(cmd, "@moduleDefinitionDocumentId", moduleDefinitionDocumentId);
            await cmd.ExecuteNonQueryAsync(ct);
            await tx.CommitAsync(ct);
            return true;
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }
    }

    public async Task<int> ExecuteImportedModuleDefinitionSqlRepairsAsync(
        int moduleDefinitionDocumentId,
        CancellationToken ct)
        => await ExecuteImportedModuleDefinitionSqlRepairsAsync(moduleDefinitionDocumentId, scriptKeysToRepair: null, ct);

    /// <summary>
    /// Executes idempotent module-definition SQL repairs. When <paramref name="scriptKeysToRepair"/>
    /// is provided, only those script keys are executed; otherwise all repairable scripts run
    /// using the existing validation-driven path.
    /// </summary>
    public async Task<int> ExecuteImportedModuleDefinitionSqlRepairsAsync(
        int moduleDefinitionDocumentId,
        IReadOnlySet<string>? scriptKeysToRepair,
        CancellationToken ct)
    {
        await using var scope = await BeginModuleDefinitionSqlRepairAsync(ct);
        return await ExecuteImportedModuleDefinitionSqlRepairsAsync(moduleDefinitionDocumentId, scriptKeysToRepair, ct, scope.Connection);
    }

    internal Task<ModuleDefinitionSqlRepairScope> BeginModuleDefinitionSqlRepairAsync(CancellationToken ct)
        => ModuleDefinitionSqlRepairScope.AcquireAsync(_db.Create(), ct);

    internal async Task<int> ExecuteImportedModuleDefinitionSqlRepairsAsync(
        int moduleDefinitionDocumentId,
        IReadOnlySet<string>? scriptKeysToRepair,
        CancellationToken ct,
        SqlConnection conn)
    {
        var definitionJson = await GetModuleDefinitionJsonAsync(moduleDefinitionDocumentId, ct);
        if (string.IsNullOrWhiteSpace(definitionJson))
        {
            return 0;
        }

        var scripts = ReadPortableSqlScripts(definitionJson)
            .OrderBy(static script => script.Order)
            .ThenBy(static script => script.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (scripts.Count == 0)
        {
            return 0;
        }

        // HostAgent may receive platform-core repairs through universal-package imports.
        // Keep the same embedded SQL, hash, idempotency, and safety checks for those scripts.

        List<PortableModuleDefinitionSqlScript> repairScripts;
        if (scriptKeysToRepair is { Count: > 0 })
        {
            repairScripts = scripts
                .Where(script => !IsValidationScript(script) && scriptKeysToRepair.Contains(script.Key))
                .ToList();
        }
        else
        {
            var validationScripts = scripts.Where(IsValidationScript).ToList();
            if (validationScripts.Count > 0)
            {
                var needsRepair = false;
                foreach (var validationScript in validationScripts)
                {
                    var validationSql = ResolvePortableSqlText(validationScript)
                        ?? throw new InvalidOperationException(
                            $"Module definition validation script '{validationScript.Key}' has no SQL content.");
                    var validationSha256 = ComputeTextSha256(validationSql);
                    if (!string.IsNullOrWhiteSpace(validationScript.Sha256)
                        && !string.Equals(validationScript.Sha256, validationSha256, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException(
                            $"Module definition validation script '{validationScript.Key}' content does not match its declared SHA-256.");
                    }

                    var validationSafety = ValidateReadOnlyModuleDefinitionSql(validationSql);
                    if (validationSafety is not null)
                    {
                        throw new InvalidOperationException(
                            $"Module definition validation script '{validationScript.Key}' was blocked: {validationSafety}");
                    }

                    try
                    {
                        var validation = await ExecuteModuleDefinitionValidationSqlAsync(conn, validationSql, ct);
                        needsRepair = needsRepair || !validation.IsHealthy;
                    }
                    catch (Exception ex) when (ex is SqlException or InvalidOperationException)
                    {
                        needsRepair = true;
                    }
                }

                if (!needsRepair)
                {
                    // The validation probe only covers the objects it was
                    // written to check. A changed idempotent script (new
                    // content hash, e.g. adding a column the probe does not
                    // know about) must still run, or the document is marked
                    // applied while code and schema silently drift apart.
                    needsRepair = await AnyModuleDefinitionScriptWithoutSucceededExecutionAsync(
                        conn,
                        moduleDefinitionDocumentId,
                        scripts,
                        ct);
                }

                if (!needsRepair)
                {
                    return 0;
                }
            }

            repairScripts = scripts.Where(static script => !IsValidationScript(script)).ToList();
        }

        var executed = 0;
        foreach (var script in repairScripts)
        {
            if (!string.Equals(script.Execution, "idempotent", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"Module definition SQL script '{script.Key}' is not idempotent and cannot be executed by HostAgent folder import.");
            }

            var originalSqlText = ResolvePortableSqlText(script);
            if (string.IsNullOrWhiteSpace(originalSqlText))
            {
                continue;
            }

            var scriptSha256 = ComputeTextSha256(originalSqlText);
            if (!string.IsNullOrWhiteSpace(script.Sha256)
                && !string.Equals(script.Sha256, scriptSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"Module definition SQL script '{script.Key}' content does not match its declared SHA-256.");
            }

            var sqlText = await PatchBootstrapPortalAdminPrincipalAsync(conn, originalSqlText, ct);
            var safety = ValidateSafeModuleDefinitionSql(sqlText);
            if (safety is not null)
            {
                throw new InvalidOperationException($"Module definition SQL script '{script.Key}' was blocked: {safety}");
            }

            var executionId = await InsertModuleDefinitionSqlExecutionAsync(
                conn,
                moduleDefinitionDocumentId,
                script,
                scriptSha256,
                ct);

            try
            {
                await OpenModulePlatform.ModuleDefinitions.PlatformConfigurationMigration.ApplyForDefinitionAsync(conn, definitionJson, script.Key, ct);
                // Idempotency makes it safe to replay the script even if earlier batches committed.
                await ModuleDefinitionSqlDeadlockRetry.ExecuteAsync(
                    token => ExecuteSqlBatchesAsync(conn, sqlText, token),
                    (attempt, delay) => _logger.LogWarning(
                        "SQL deadlock in module definition script '{ScriptKey}'. Attempt {Attempt} starts in {DelaySeconds}s.",
                        script.Key, attempt, delay.TotalSeconds),
                    ct);
                await CompleteModuleDefinitionSqlExecutionAsync(conn, executionId, "Succeeded", null, ct);
                executed++;
            }
            catch (Exception ex) when (ex is SqlException or InvalidOperationException)
            {
                await CompleteModuleDefinitionSqlExecutionAsync(conn, executionId, "Failed", ex.Message, ct);
                throw new InvalidOperationException($"Module definition SQL script '{script.Key}' failed: {ex.Message}", ex);
            }
        }

        return executed;
    }

    private async Task<bool> AnyModuleDefinitionScriptWithoutSucceededExecutionAsync(
        SqlConnection conn,
        int moduleDefinitionDocumentId,
        IReadOnlyList<PortableModuleDefinitionSqlScript> scripts,
        CancellationToken ct)
        => (await GetModuleDefinitionScriptsWithoutSucceededExecutionAsync(
            conn,
            scripts,
            moduleDefinitionDocumentId,
            ct)).Count > 0;

    /// <summary>
    /// Keys of the definition's declared non-validation scripts that have no
    /// successful execution recorded for their current content hash. A changed
    /// script that declares no missing database object (for example a seed
    /// script that only inserts rows) is invisible to the missing-object
    /// witness, so this is the signal that still requires it to run.
    /// </summary>
    public async Task<IReadOnlyList<string>> GetModuleDefinitionScriptsWithoutSucceededExecutionAsync(
        int moduleDefinitionDocumentId,
        CancellationToken ct)
    {
        var definitionJson = await GetModuleDefinitionJsonAsync(moduleDefinitionDocumentId, ct);
        if (string.IsNullOrWhiteSpace(definitionJson))
        {
            return [];
        }

        var scripts = ReadPortableSqlScripts(definitionJson);
        if (scripts.Count == 0)
        {
            return [];
        }

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        return await GetModuleDefinitionScriptsWithoutSucceededExecutionAsync(
            conn,
            scripts,
            moduleDefinitionDocumentId,
            ct);
    }

    internal async Task<IReadOnlyList<string>> GetPendingDefinitionScriptsAsync(int documentId, SqlConnection conn, CancellationToken ct)
    {
        var json = await GetModuleDefinitionJsonAsync(documentId, ct);
        return string.IsNullOrWhiteSpace(json) ? [] : await GetModuleDefinitionScriptsWithoutSucceededExecutionAsync(
            conn, ReadPortableSqlScripts(json), documentId, ct);
    }

    private async Task<IReadOnlyList<string>> GetModuleDefinitionScriptsWithoutSucceededExecutionAsync(
        SqlConnection conn,
        IReadOnlyList<PortableModuleDefinitionSqlScript> scripts,
        int moduleDefinitionDocumentId,
        CancellationToken ct)
    {
        return await ModuleDefinitionSqlCompletion.GetPendingAsync(conn, moduleDefinitionDocumentId,
            scripts.Where(script => !IsValidationScript(script)).Select(script => (script.Key, ResolvePortableSqlText(script))), ct);
    }

    public async Task<ArtifactZipImportAppDescriptor?> ResolveArtifactZipImportAppAsync(
        string moduleKey,
        string appKey,
        CancellationToken ct)
    {
        const string sql = @"
SELECT TOP (1)
       a.AppId,
       m.ModuleKey,
       a.AppKey
FROM omp.Apps a
INNER JOIN omp.Modules m ON m.ModuleId = a.ModuleId
WHERE m.ModuleKey = @moduleKey
  AND a.AppKey = @appKey
  AND m.IsEnabled = 1
  AND a.IsEnabled = 1
ORDER BY a.AppId;";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("@moduleKey", moduleKey);
        cmd.Parameters.AddWithValue("@appKey", appKey);

        await using var rdr = await cmd.ExecuteReaderAsync(ct);
        if (!await rdr.ReadAsync(ct))
        {
            return null;
        }

        return new ArtifactZipImportAppDescriptor(
            rdr.GetInt32(0),
            rdr.GetString(1),
            rdr.GetString(2));
    }

    public async Task<ArtifactZipImportDuplicateInfo?> FindImportedArtifactBySha256Async(
        string sha256,
        int appId,
        string packageType,
        CancellationToken ct)
    {
        // The same-component row first: TOP (1) by ArtifactId alone returned whichever row
        // was registered first, so one older row of ANOTHER component with the same bytes
        // turned a legitimate empty-diff bump of this component into a rejection.
        const string sql = @"
SELECT TOP (1)
       ar.ArtifactId,
       ar.AppId,
       a.AppKey,
       ar.Version,
       ar.PackageType,
       ar.TargetName,
       ar.RelativePath,
       ar.Sha256
FROM omp.Artifacts ar
INNER JOIN omp.Apps a ON a.AppId = ar.AppId
WHERE ar.Sha256 = @sha256
ORDER BY CASE WHEN ar.AppId = @appId AND ar.PackageType = @packageType THEN 0 ELSE 1 END,
         ar.ArtifactId;";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("@sha256", sha256);
        cmd.Parameters.AddWithValue("@appId", appId);
        cmd.Parameters.AddWithValue("@packageType", packageType);

        await using var rdr = await cmd.ExecuteReaderAsync(ct);
        if (!await rdr.ReadAsync(ct))
        {
            return null;
        }

        return new ArtifactZipImportDuplicateInfo(
            rdr.GetInt32(0),
            rdr.GetInt32(1),
            rdr.GetString(2),
            rdr.GetString(3),
            rdr.GetString(4),
            rdr.IsDBNull(5) ? null : rdr.GetString(5),
            rdr.IsDBNull(6) ? null : rdr.GetString(6),
            rdr.IsDBNull(7) ? null : rdr.GetString(7));
    }

    public async Task<ArtifactZipImportDuplicateInfo?> FindImportedArtifactByIdentityAsync(
        int appId,
        string version,
        string packageType,
        string targetName,
        CancellationToken ct)
    {
        const string sql = @"
SELECT TOP (1)
       ar.ArtifactId,
       a.AppKey,
       ar.Version,
       ar.PackageType,
       ar.TargetName,
       ar.RelativePath,
       ar.Sha256
FROM omp.Artifacts ar
INNER JOIN omp.Apps a ON a.AppId = ar.AppId
WHERE ar.AppId = @appId
  AND ar.Version = @version
  AND ar.PackageType = @packageType
  AND ((ar.TargetName = @targetName) OR (ar.TargetName IS NULL AND @targetName IS NULL))
ORDER BY ar.ArtifactId;";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("@appId", appId);
        cmd.Parameters.AddWithValue("@version", version);
        cmd.Parameters.AddWithValue("@packageType", packageType);
        cmd.Parameters.AddWithValue("@targetName", targetName);

        await using var rdr = await cmd.ExecuteReaderAsync(ct);
        if (!await rdr.ReadAsync(ct))
        {
            return null;
        }

        return new ArtifactZipImportDuplicateInfo(
            rdr.GetInt32(0),
            appId,
            rdr.GetString(1),
            rdr.GetString(2),
            rdr.GetString(3),
            rdr.IsDBNull(4) ? null : rdr.GetString(4),
            rdr.IsDBNull(5) ? null : rdr.GetString(5),
            rdr.IsDBNull(6) ? null : rdr.GetString(6));
    }

    /// <summary>
    /// Registers a newly imported artifact atomically. The guarded insert is a
    /// single statement: the HOLDLOCK serializable range lock is held to the
    /// end of the implicit transaction, so two concurrent imports of the same
    /// identity serialize and the loser inserts zero rows instead of creating
    /// a duplicate. Returns the new artifact id, or <c>null</c> when the
    /// identity was registered by a concurrent import. The unique index
    /// UX_omp_Artifacts_App_Version_Package_Target is the last-line defense.
    /// </summary>
    public async Task<ImportedArtifactRegistration?> RegisterImportedArtifactWithConfigurationAsync(
        int appId,
        string version,
        string packageType,
        string targetName,
        string relativePath,
        string sha256,
        IReadOnlyList<ArtifactPackageConfigurationFile> configurationFiles,
        bool copyFromContinuitySource,
        CancellationToken ct)
    {
        // Registration and the configuration rows commit together. They used to be separate
        // round-trips: a crash after the register left the identity with no (or pristine) rows,
        // and the retry took the existing-identity path, which deliberately never carries
        // forward -- the previous version's operator edits were lost for good.
        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);

        var artifactId = await RegisterImportedArtifactCoreAsync(conn, tx, appId, version, packageType, targetName, relativePath, sha256, ct);
        if (artifactId is null)
        {
            await tx.RollbackAsync(ct);
            return null;
        }

        var carryForward = ArtifactConfigurationCarryForwardResult.Empty;
        ArtifactConfigurationContinuityCopyResult? continuityCopy = null;
        var configurationFileCount = 0;
        if (configurationFiles.Count > 0)
        {
            await ReplaceArtifactConfigurationFilesCoreAsync(conn, tx, artifactId.Value, configurationFiles, ct);
            carryForward = await CarryForwardArtifactConfigurationFilesCoreAsync(conn, tx, artifactId.Value, ct);
            configurationFileCount = configurationFiles.Count;
        }
        else if (copyFromContinuitySource)
        {
            continuityCopy = await CopyConfigurationFilesFromContinuitySourceCoreAsync(conn, tx, artifactId.Value, ct);
            configurationFileCount = continuityCopy.CopiedCount;
        }

        await tx.CommitAsync(ct);
        return new ImportedArtifactRegistration(artifactId.Value, configurationFileCount, carryForward, continuityCopy);
    }

    private static async Task<int?> RegisterImportedArtifactCoreAsync(
        SqlConnection conn,
        SqlTransaction tx,
        int appId,
        string version,
        string packageType,
        string targetName,
        string relativePath,
        string sha256,
        CancellationToken ct)
    {
        const string sql = @"
DECLARE @newArtifactIds TABLE (ArtifactId int NOT NULL);

INSERT INTO omp.Artifacts
(
    AppId,
    Version,
    PackageType,
    TargetName,
    RelativePath,
    Sha256,
    IsEnabled
)
OUTPUT INSERTED.ArtifactId INTO @newArtifactIds
SELECT @appId,
       @version,
       @packageType,
       @targetName,
       @relativePath,
       @sha256,
       1
WHERE NOT EXISTS
(
    SELECT 1
    FROM omp.Artifacts WITH (UPDLOCK, HOLDLOCK)
    WHERE AppId = @appId
      AND Version = @version
      AND PackageType = @packageType
      AND ((TargetName = @targetName) OR (TargetName IS NULL AND @targetName IS NULL))
);

SELECT ArtifactId FROM @newArtifactIds;";

        await using var cmd = new SqlCommand(sql, conn, tx);
        cmd.Parameters.AddWithValue("@appId", appId);
        cmd.Parameters.AddWithValue("@version", version);
        cmd.Parameters.AddWithValue("@packageType", packageType);
        cmd.Parameters.AddWithValue("@targetName", targetName);
        cmd.Parameters.AddWithValue("@relativePath", relativePath);
        cmd.Parameters.AddWithValue("@sha256", sha256);

        var result = await cmd.ExecuteScalarAsync(ct);
        return result is null or DBNull ? null : Convert.ToInt32(result);
    }

    public async Task UpdateImportedArtifactMetadataAsync(
        int artifactId,
        string relativePath,
        string sha256,
        CancellationToken ct)
    {
        const string sql = @"
UPDATE omp.Artifacts
SET RelativePath = @relativePath,
    Sha256 = @sha256,
    IsEnabled = 1,
    UpdatedUtc = SYSUTCDATETIME()
WHERE ArtifactId = @artifactId;";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("@artifactId", artifactId);
        cmd.Parameters.AddWithValue("@relativePath", relativePath);
        cmd.Parameters.AddWithValue("@sha256", sha256);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// Copies configuration rows onto a newly registered artifact whose package
    /// shipped no configuration files. The source is the artifact the slot's
    /// pointers referenced before the import (app instances, template rows,
    /// last successful deployment states); when no pointer names a source, the
    /// per-path fallback takes the newest operator-delta row for each relative
    /// path across all previous enabled versions. The SQL is shared with the
    /// Portal upload and the Bootstrapper so the rule cannot drift
    /// (ArtifactConfigurationFileImportSql.CopyConfigurationFilesFromContinuitySource).
    /// </summary>
    public async Task<ArtifactConfigurationContinuityCopyResult> CopyConfigurationFilesFromContinuitySourceAsync(
        int artifactId,
        CancellationToken ct)
    {
        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        return await CopyConfigurationFilesFromContinuitySourceCoreAsync(conn, null, artifactId, ct);
    }

    /// <summary>
    /// Resumes an interrupted zero-configuration import: when the artifact has no
    /// configuration rows yet (its identity committed but the continuity copy never
    /// ran), copies from the continuity source in the same transaction. Returns NULL
    /// when rows already exist, so a deliberate state is never overwritten. The probe
    /// takes UPDLOCK + HOLDLOCK so two concurrent resumes serialize and only one of
    /// them copies.
    /// </summary>
    public async Task<ArtifactConfigurationContinuityCopyResult?> CopyConfigurationFilesFromContinuitySourceIfEmptyAsync(
        int artifactId,
        CancellationToken ct)
    {
        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);

        bool isEmpty;
        await using (var probe = new SqlCommand(
            @"
SELECT CASE WHEN EXISTS
(
    SELECT 1
    FROM omp.ArtifactConfigurationFiles WITH (UPDLOCK, HOLDLOCK)
    WHERE ArtifactId = @ArtifactId
) THEN 0 ELSE 1 END;",
            conn,
            tx))
        {
            probe.Parameters.AddWithValue("@ArtifactId", artifactId);
            isEmpty = Convert.ToInt32(await probe.ExecuteScalarAsync(ct)) == 1;
        }

        ArtifactConfigurationContinuityCopyResult? copy = null;
        if (isEmpty)
        {
            copy = await CopyConfigurationFilesFromContinuitySourceCoreAsync(conn, tx, artifactId, ct);
        }

        await tx.CommitAsync(ct);
        return copy;
    }

    private static async Task<ArtifactConfigurationContinuityCopyResult> CopyConfigurationFilesFromContinuitySourceCoreAsync(
        SqlConnection conn,
        SqlTransaction? tx,
        int artifactId,
        CancellationToken ct)
    {
        await using var cmd = new SqlCommand(
            ArtifactConfigurationFileImportSql.CopyConfigurationFilesFromContinuitySource,
            conn,
            tx);
        cmd.Parameters.AddWithValue("@ArtifactId", artifactId);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            return new ArtifactConfigurationContinuityCopyResult(null, null, 0);
        }

        return new ArtifactConfigurationContinuityCopyResult(
            reader.IsDBNull(0) ? null : reader.GetInt32(0),
            reader.IsDBNull(1) ? null : reader.GetString(1),
            reader.GetInt32(2));
    }

    public async Task<int> ReplaceArtifactConfigurationFilesAsync(
        int artifactId,
        IReadOnlyList<ArtifactPackageConfigurationFile> configurationFiles,
        CancellationToken ct)
    {
        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);

        await ReplaceArtifactConfigurationFilesCoreAsync(conn, tx, artifactId, configurationFiles, ct);

        await tx.CommitAsync(ct);
        return configurationFiles.Count;
    }

    /// <summary>
    /// Replaces the package configuration rows of an artifact identity that is already
    /// registered. HostAgent now registers an identity and its rows in one transaction, but
    /// an identity left with NO configuration rows by an older interrupted import -- from an
    /// earlier HostAgent or from the Portal, which share this database -- still reaches this
    /// existing-identity path on the retry. In that case the interrupted carry-forward is
    /// resumed in the same transaction; when rows exist this stays a plain replace, so a
    /// deliberate operator revert is never overwritten. Same rule as the Portal's
    /// ReplaceArtifactConfigurationFilesResumingCarryForwardAsync.
    /// </summary>
    public async Task<(int ReplacedCount, ArtifactConfigurationCarryForwardResult CarryForward)> ReplaceArtifactConfigurationFilesResumingCarryForwardAsync(
        int artifactId,
        IReadOnlyList<ArtifactPackageConfigurationFile> configurationFiles,
        CancellationToken ct)
    {
        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);

        // UPDLOCK + HOLDLOCK keeps the probe and the replace serialized against a
        // concurrent import of the same artifact, so only one of them resumes.
        bool resumeCarryForward;
        await using (var probe = new SqlCommand(
            @"
SELECT CASE WHEN EXISTS
(
    SELECT 1
    FROM omp.ArtifactConfigurationFiles WITH (UPDLOCK, HOLDLOCK)
    WHERE ArtifactId = @ArtifactId
) THEN 0 ELSE 1 END;",
            conn,
            tx))
        {
            probe.Parameters.AddWithValue("@ArtifactId", artifactId);
            resumeCarryForward = Convert.ToInt32(await probe.ExecuteScalarAsync(ct)) == 1;
        }

        var reimportItems = await ReplaceArtifactConfigurationFilesCoreAsync(conn, tx, artifactId, configurationFiles, ct);

        // Without a resumed carry-forward the result reports what the re-import itself did to
        // operator-owned rows. There is no source version then: both texts belong to this artifact.
        ArtifactConfigurationCarryForwardResult carryForward;
        if (resumeCarryForward && configurationFiles.Count > 0)
        {
            carryForward = await CarryForwardArtifactConfigurationFilesCoreAsync(conn, tx, artifactId, ct);
        }
        else
        {
            carryForward = reimportItems.Count == 0
                ? ArtifactConfigurationCarryForwardResult.Empty
                : new ArtifactConfigurationCarryForwardResult(null, reimportItems);
        }

        await tx.CommitAsync(ct);
        return (configurationFiles.Count, carryForward);
    }

    /// <summary>
    /// Replaces the package-delivered configuration rows AND carries operator
    /// edits forward from the previous version in ONE transaction. The two used
    /// to be separate committed round-trips, so a crash between them left the new
    /// artifact registered with pristine rows while a re-import took the
    /// existing-identity path that never carries forward — dropping the previous
    /// version's operator edits permanently (R4-D4). Used by the new-registration
    /// import paths; the existing-identity re-import path keeps plain replace so
    /// carry-forward is never re-applied over a deliberate revert.
    /// </summary>
    public async Task<(int ReplacedCount, ArtifactConfigurationCarryForwardResult CarryForward)> ReplaceAndCarryForwardArtifactConfigurationFilesAsync(
        int artifactId,
        IReadOnlyList<ArtifactPackageConfigurationFile> configurationFiles,
        CancellationToken ct)
    {
        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);

        await ReplaceArtifactConfigurationFilesCoreAsync(conn, tx, artifactId, configurationFiles, ct);
        var carryForwardResult = await CarryForwardArtifactConfigurationFilesCoreAsync(conn, tx, artifactId, ct);

        await tx.CommitAsync(ct);
        return (configurationFiles.Count, carryForwardResult);
    }

    private static async Task<ArtifactConfigurationCarryForwardResult> CarryForwardArtifactConfigurationFilesCoreAsync(
        SqlConnection conn,
        SqlTransaction? tx,
        int artifactId,
        CancellationToken ct)
    {
        string? sourceVersion = null;
        var items = new List<ArtifactConfigurationCarryForwardItem>();
        await using var carryForward = new SqlCommand(
            ArtifactConfigurationFileImportSql.CarryForwardOperatorEdits,
            conn,
            tx);
        carryForward.Parameters.AddWithValue("@ArtifactId", artifactId);
        await using var reader = await carryForward.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            sourceVersion ??= reader.IsDBNull(0) ? null : reader.GetString(0);
            items.Add(new ArtifactConfigurationCarryForwardItem(
                reader.GetString(1),
                Enum.Parse<ArtifactConfigurationCarryForwardOutcome>(reader.GetString(2))));
        }

        return items.Count == 0
            ? ArtifactConfigurationCarryForwardResult.Empty
            : new ArtifactConfigurationCarryForwardResult(sourceVersion, items);
    }

    /// <summary>
    /// Replaces the package-delivered rows and returns the files where a row the operator
    /// owned was kept or was overwritten by a changed package file.
    /// </summary>
    private static async Task<IReadOnlyList<ArtifactConfigurationCarryForwardItem>> ReplaceArtifactConfigurationFilesCoreAsync(
        SqlConnection conn,
        SqlTransaction tx,
        int artifactId,
        IReadOnlyList<ArtifactPackageConfigurationFile> configurationFiles,
        CancellationToken ct)
    {
        // Only rows a package delivered (PackageFileContent set) are candidates for removal.
        // A row without a baseline was created by an operator in the Portal, or predates the
        // baseline column; the same-identity re-import used to delete it whenever the package
        // did not ship that path, which silently dropped operator-owned configuration.
        var existingPaths = new List<string>();
        await using (var select = new SqlCommand(
            ArtifactConfigurationFileImportSql.SelectPackageDeliveredConfigurationFilePaths,
            conn,
            tx))
        {
            select.Parameters.AddWithValue("@ArtifactId", artifactId);
            await using var reader = await select.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                existingPaths.Add(reader.GetString(0));
            }
        }

        var incomingPaths = configurationFiles
            .Select(static file => file.RelativePath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var items = new List<ArtifactConfigurationCarryForwardItem>();
        foreach (var stalePath in existingPaths.Where(path => !incomingPaths.Contains(path)))
        {
            await using var delete = new SqlCommand(
                ArtifactConfigurationFileImportSql.DeleteConfigurationFileByPath,
                conn,
                tx);
            delete.Parameters.AddWithValue("@ArtifactId", artifactId);
            delete.Parameters.AddWithValue("@RelativePath", stalePath);
            if (await delete.ExecuteScalarAsync(ct) is string outcome)
            {
                items.Add(new ArtifactConfigurationCarryForwardItem(
                    stalePath,
                    Enum.Parse<ArtifactConfigurationCarryForwardOutcome>(outcome)));
            }
        }

        foreach (var configurationFile in configurationFiles)
        {
            await using var upsert = new SqlCommand(
                ArtifactConfigurationFileImportSql.UpsertPackageConfigurationFile,
                conn,
                tx);
            upsert.Parameters.AddWithValue("@ArtifactId", artifactId);
            upsert.Parameters.AddWithValue("@RelativePath", configurationFile.RelativePath);
            upsert.Parameters.AddWithValue("@FileContent", configurationFile.FileContent);
            if (await upsert.ExecuteScalarAsync(ct) is string outcome)
            {
                items.Add(new ArtifactConfigurationCarryForwardItem(
                    configurationFile.RelativePath,
                    Enum.Parse<ArtifactConfigurationCarryForwardOutcome>(outcome)));
            }
        }

        return items;
    }

    public async Task<ArtifactConfigurationCarryForwardResult> CarryForwardArtifactConfigurationFilesAsync(
        int artifactId,
        CancellationToken ct)
    {
        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(
            ArtifactConfigurationFileImportSql.CarryForwardOperatorEdits,
            conn);
        cmd.Parameters.AddWithValue("@ArtifactId", artifactId);

        string? sourceVersion = null;
        var items = new List<ArtifactConfigurationCarryForwardItem>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            sourceVersion ??= reader.IsDBNull(0) ? null : reader.GetString(0);
            items.Add(new ArtifactConfigurationCarryForwardItem(
                reader.GetString(1),
                Enum.Parse<ArtifactConfigurationCarryForwardOutcome>(reader.GetString(2))));
        }

        return items.Count == 0
            ? ArtifactConfigurationCarryForwardResult.Empty
            : new ArtifactConfigurationCarryForwardResult(sourceVersion, items);
    }

    /// <summary>
    /// Re-run artifact auto-apply for every app of a module, using each app's newest enabled
    /// artifact that carries a content hash.
    /// </summary>
    /// <remarks>
    /// Exists because of an ORDERING gap, not because auto-apply was wrong.
    ///
    /// A universal import registers a module's artifacts FIRST and runs the module definition's
    /// own SQL afterwards (deliberately -- see the comment in ArtifactZipImportService: a seed
    /// that ran before registration recorded the previous import's version and never re-ran).
    /// Auto-apply fires during artifact registration and UPDATES rows; it does not create them.
    /// So any app instance or instance-template row that the definition SQL creates AFTERWARDS
    /// has already missed that pass, and its artifact pointer stays NULL.
    ///
    /// Until 2026-09-02 the consumer modules papered over this by seeding the pointers from
    /// their own SQL. The ownership guard forbids exactly that ("artifact selection is owned by
    /// artifact auto-apply"), and it is right to -- but the claim was only true for rows that
    /// already existed. This method makes it true for the rows the definition just created.
    ///
    /// Reuses <see cref="ApplyImportedArtifactToMatchingApplicationsAsync"/> per artifact rather
    /// than duplicating its SQL, so the two paths cannot drift. That method already treats NULL
    /// as "differs" (ISNULL(..., -1) &lt;&gt; @artifactId), so an empty pointer is filled and a
    /// pointer that already matches costs nothing.
    ///
    /// Artifacts without a Sha256 are skipped on purpose: those are the ghost rows the artifact
    /// ownership campaign exists to stop pointing production at.
    /// </remarks>
    public async Task<(int TemplateAppRowsUpdated, int AppInstanceRowsUpdated, int WorkerInstanceRowsUpdated, int ConfigurationRowsCarried, string? ConfigurationCarryMessage)> ApplyLatestModuleArtifactsAsync(
        string moduleKey,
        CancellationToken ct)
    {
        var batch = await ApplyLatestModuleArtifactsWithMovesAsync(moduleKey, ct);
        return (batch.TemplateAppRowsUpdated, batch.AppInstanceRowsUpdated, batch.WorkerInstanceRowsUpdated, batch.ConfigurationRowsCarried, batch.ConfigurationCarryMessage);
    }

    /// <summary>
    /// Same re-apply, reporting every committed pointer move with the old artifact id
    /// read atomically by the UPDATE itself (OUTPUT DELETED...), in commit order.
    /// </summary>
    public Task<ArtifactPointerMoveBatch> ApplyLatestModuleArtifactsWithMovesAsync(
        string moduleKey,
        CancellationToken ct)
        => ApplyLatestModuleArtifactsWithMovesAsync(moduleKey, ct, committedMoves: null);

    /// <summary>
    /// Same re-apply, but every committed move is appended to
    /// <paramref name="committedMoves" /> as soon as its UPDATE has committed, so
    /// a later artifact throwing cannot lose the earlier moves. When
    /// <paramref name="committedMoves" /> is not null the returned batch carries
    /// the row counts and an empty move list (the moves live in the sink).
    /// </summary>
    public async Task<ArtifactPointerMoveBatch> ApplyLatestModuleArtifactsWithMovesAsync(
        string moduleKey,
        CancellationToken ct,
        ICollection<ArtifactPointerMove>? committedMoves)
    {
        if (string.IsNullOrWhiteSpace(moduleKey))
        {
            return new ArtifactPointerMoveBatch(0, 0, 0, 0, null, []);
        }

        // "Newest" is decided in C# with ArtifactVersionComparer, the comparer the import
        // path itself uses to pick activation keys. A PARSENAME-based ORDER BY ranks
        // "1.2.3-beta" below "1.2.1" (the suffixed part converts to NULL -> 0) while the
        // comparer strips the suffix and ranks it above, so SQL and the import could have
        // disagreed on the winner whenever suffixed and plain versions coexist for an app.
        var candidates = new List<(int AppId, int ArtifactId, string Version)>();
        await using (var conn = _db.Create())
        {
            await conn.OpenAsync(ct);
            await using var command = conn.CreateCommand();
            command.CommandText = @"
SELECT ar.AppId, ar.ArtifactId, ar.Version, ar.PackageType, a.AppType
FROM omp.Artifacts ar
INNER JOIN omp.Apps a ON a.AppId = ar.AppId
INNER JOIN omp.Modules m ON m.ModuleId = a.ModuleId
WHERE m.ModuleKey = @moduleKey
  AND ar.IsEnabled = 1
  AND NULLIF(LTRIM(RTRIM(ar.Sha256)), N'') IS NOT NULL;";
            command.Parameters.Add("@moduleKey", System.Data.SqlDbType.NVarChar, 100).Value = moduleKey;

            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                // Metadata packages such as channel-type share the app with its runtime
                // package. They can never be applied, so they must not win the newest pick.
                if (!IsArtifactPackageCompatibleWithAppType(reader.GetString(3), reader.GetString(4)))
                {
                    continue;
                }

                candidates.Add((
                    reader.GetInt32(0),
                    reader.GetInt32(1),
                    reader.IsDBNull(2) ? string.Empty : reader.GetString(2)));
            }
        }

        var newestPerApp = SelectNewestArtifactPerApp(candidates);

        var templates = 0;
        var appInstances = 0;
        var workerInstances = 0;
        var configurationRowsCarried = 0;
        string? configurationCarryMessage = null;
        var moves = new List<ArtifactPointerMove>();
        foreach (var artifactId in newestPerApp)
        {
            // The sink carries the moves when the caller gave one (per-commit,
            // lossless); the local list only collects them otherwise.
            var applied = await ApplyImportedArtifactToMatchingApplicationsWithMovesAsync(artifactId, ct, committedMoves ?? moves);
            templates += applied.TemplateAppRowsUpdated;
            appInstances += applied.AppInstanceRowsUpdated;
            workerInstances += applied.WorkerInstanceRowsUpdated;
            configurationRowsCarried += applied.ConfigurationRowsCarried;
            if (!string.IsNullOrWhiteSpace(applied.ConfigurationCarryMessage))
            {
                configurationCarryMessage = configurationCarryMessage is null
                    ? applied.ConfigurationCarryMessage
                    : configurationCarryMessage + " " + applied.ConfigurationCarryMessage;
            }
        }

        return committedMoves is null
            ? new ArtifactPointerMoveBatch(templates, appInstances, workerInstances, configurationRowsCarried, configurationCarryMessage, moves)
            : new ArtifactPointerMoveBatch(templates, appInstances, workerInstances, configurationRowsCarried, configurationCarryMessage, []);
    }

    /// <summary>
    /// Per app, the artifact that wins under ArtifactVersionComparer (ties go to the higher
    /// ArtifactId). Kept apart from the query so the choice is testable without a database.
    /// </summary>
    internal static IReadOnlyList<int> SelectNewestArtifactPerApp(
        IEnumerable<(int AppId, int ArtifactId, string Version)> candidates)
        => candidates
            .GroupBy(static candidate => candidate.AppId)
            .Select(static group => group
                .OrderByDescending(static candidate => candidate.Version, ArtifactVersionComparer.Instance)
                .ThenByDescending(static candidate => candidate.ArtifactId)
                .First()
                .ArtifactId)
            .ToList();

    public async Task<(int TemplateAppRowsUpdated, int AppInstanceRowsUpdated, int WorkerInstanceRowsUpdated, int ConfigurationRowsCarried, string? ConfigurationCarryMessage)> ApplyImportedArtifactToMatchingApplicationsAsync(
        int artifactId,
        CancellationToken ct)
    {
        var batch = await ApplyImportedArtifactToMatchingApplicationsWithMovesAsync(artifactId, ct);
        return (batch.TemplateAppRowsUpdated, batch.AppInstanceRowsUpdated, batch.WorkerInstanceRowsUpdated, batch.ConfigurationRowsCarried, batch.ConfigurationCarryMessage);
    }

    /// <summary>
    /// Same pointer moves, but every committed move is reported with the old artifact
    /// id read atomically by the UPDATE itself (OUTPUT DELETED...), in commit order.
    /// The receipt needs exactly this: a move is recorded when its UPDATE commits,
    /// so a later throw still leaves the earlier moves on record, and the old value
    /// can never be stale.
    /// </summary>
    public Task<ArtifactPointerMoveBatch> ApplyImportedArtifactToMatchingApplicationsWithMovesAsync(
        int artifactId,
        CancellationToken ct)
        => ApplyImportedArtifactToMatchingApplicationsWithMovesAsync(artifactId, ct, committedMoves: null);

    /// <summary>
    /// Same pointer moves, but each move is appended to
    /// <paramref name="committedMoves" /> as soon as its UPDATE has committed, in
    /// commit order, so a later row or a later step throwing cannot lose the moves
    /// already made. The old version is read in the preceding SELECT (artifact
    /// rows are immutable per identity) and matched by old id with a null
    /// fallback, so no second query can lose a move either. When
    /// <paramref name="committedMoves" /> is not null the returned batch carries
    /// the row counts and an empty move list (the moves live in the sink).
    /// </summary>
    public async Task<ArtifactPointerMoveBatch> ApplyImportedArtifactToMatchingApplicationsWithMovesAsync(
        int artifactId,
        CancellationToken ct,
        ICollection<ArtifactPointerMove>? committedMoves)
    {
        await using var conn = _db.Create();
        await conn.OpenAsync(ct);

        var target = await ReadArtifactAutoApplyTargetAsync(conn, artifactId, ct);
        if (target is null || !IsArtifactPackageCompatibleWithAppType(target.PackageType, target.AppType))
        {
            return new ArtifactPointerMoveBatch(0, 0, 0, 0, null, []);
        }

        // Carry configuration continuity onto the new artifact BEFORE any
        // pointer moves: rows the target lacks entirely, and operator edits
        // sitting on the pointed-away-from artifact where the target row is
        // still a pristine package baseline. Without this a pointer move to an
        // artifact whose package ships no (or a changed) configuration silently
        // drops the running configuration at the next deployment.
        var pointerMoveSources = await CollectPointerMoveSourceArtifactIdsAsync(conn, artifactId, target, ct);
        var (configurationRowsCarried, configurationCarryMessage) = pointerMoveSources.Count == 0
            ? (0, null)
            : await CarryConfigurationRowsOnPointerMoveAsync(conn, artifactId, pointerMoveSources, ct);

        // The sink is the caller's collection: every committed move lands in it
        // as soon as its UPDATE commits, so a later row throwing cannot lose
        // the earlier moves. Without a sink the moves are returned in the batch.
        var moves = new List<ArtifactPointerMove>();
        ICollection<ArtifactPointerMove> sink = committedMoves ?? moves;
        var templateRowsUpdated = await ApplyArtifactToIntRowsAsync(
            conn,
            artifactId,
            target.Version,
            @"
SELECT tai.InstanceTemplateAppInstanceId,
       currentArtifact.ArtifactId,
       currentArtifact.Version
FROM omp.InstanceTemplateAppInstances tai
LEFT JOIN omp.Artifacts currentArtifact
    ON currentArtifact.ArtifactId = tai.DesiredArtifactId
WHERE tai.AppId = @appId
  AND tai.IsEnabled = 1
  AND ISNULL(tai.DesiredArtifactId, -1) <> @artifactId;",
            @"
DECLARE @moved TABLE (RowId int NOT NULL, OldArtifactId int NULL, NewArtifactId int NOT NULL);
UPDATE omp.InstanceTemplateAppInstances
SET DesiredArtifactId = @artifactId,
    UpdatedUtc = SYSUTCDATETIME()
OUTPUT INSERTED.InstanceTemplateAppInstanceId, DELETED.DesiredArtifactId, INSERTED.DesiredArtifactId INTO @moved (RowId, OldArtifactId, NewArtifactId)
WHERE InstanceTemplateAppInstanceId = @rowId
  AND ISNULL(DesiredArtifactId, -1) <> @artifactId;
SELECT RowId, OldArtifactId, NewArtifactId FROM @moved;",
            target.AppId,
            ct,
            "omp.InstanceTemplateAppInstances",
            sink);

        var appRowsUpdated = await ApplyArtifactToGuidRowsAsync(
            conn,
            artifactId,
            target.Version,
            @"
SELECT ai.AppInstanceId,
       currentArtifact.ArtifactId,
       currentArtifact.Version
FROM omp.AppInstances ai
LEFT JOIN omp.Artifacts currentArtifact
    ON currentArtifact.ArtifactId = ai.ArtifactId
WHERE ai.AppId = @appId
  AND ai.IsEnabled = 1
  AND ISNULL(ai.ArtifactId, -1) <> @artifactId;",
            @"
DECLARE @moved TABLE (RowId uniqueidentifier NOT NULL, OldArtifactId int NULL, NewArtifactId int NOT NULL);
UPDATE omp.AppInstances
SET ArtifactId = @artifactId,
    UpdatedUtc = SYSUTCDATETIME()
OUTPUT INSERTED.AppInstanceId, DELETED.ArtifactId, INSERTED.ArtifactId INTO @moved (RowId, OldArtifactId, NewArtifactId)
WHERE AppInstanceId = @rowId
  AND ISNULL(ArtifactId, -1) <> @artifactId;
SELECT RowId, OldArtifactId, NewArtifactId FROM @moved;",
            target.AppId,
            ct,
            "omp.AppInstances",
            sink);

        // A NULL worker pointer means "inherit the app instance artifact": desired-state
        // queries use COALESCE(wi.ArtifactId, ai.ArtifactId). Moving the app pointer above
        // therefore updates inheriting workers without creating a worker-specific override.
        // Only an existing worker override needs its own auto-apply update here.
        var workerRowsUpdated = await ApplyArtifactToGuidRowsAsync(
            conn,
            artifactId,
            target.Version,
            @"
SELECT wi.WorkerInstanceId,
       currentArtifact.ArtifactId,
       currentArtifact.Version
FROM omp.WorkerInstances wi
INNER JOIN omp.AppInstances ai
    ON ai.AppInstanceId = wi.AppInstanceId
LEFT JOIN omp.Artifacts currentArtifact
    ON currentArtifact.ArtifactId = wi.ArtifactId
WHERE ai.AppId = @appId
  AND wi.IsEnabled = 1
  AND wi.ArtifactId IS NOT NULL
  AND wi.ArtifactId <> @artifactId;",
            @"
DECLARE @moved TABLE (RowId uniqueidentifier NOT NULL, OldArtifactId int NULL, NewArtifactId int NOT NULL);
UPDATE omp.WorkerInstances
SET ArtifactId = @artifactId,
    UpdatedUtc = SYSUTCDATETIME()
OUTPUT INSERTED.WorkerInstanceId, DELETED.ArtifactId, INSERTED.ArtifactId INTO @moved (RowId, OldArtifactId, NewArtifactId)
WHERE WorkerInstanceId = @rowId
  AND ISNULL(ArtifactId, -1) <> @artifactId;
SELECT RowId, OldArtifactId, NewArtifactId FROM @moved;",
            target.AppId,
            ct,
            "omp.WorkerInstances",
            sink);

        // The new version is the imported artifact's; each move already carries
        // its old version from the preceding SELECT, so no second query can lose
        // a recorded move.
        return committedMoves is null
            ? new ArtifactPointerMoveBatch(templateRowsUpdated, appRowsUpdated, workerRowsUpdated, configurationRowsCarried, configurationCarryMessage, moves)
            : new ArtifactPointerMoveBatch(templateRowsUpdated, appRowsUpdated, workerRowsUpdated, configurationRowsCarried, configurationCarryMessage, []);
    }

    /// <summary>
    /// Collects the distinct artifact ids that enabled pointers of the target's
    /// app currently reference and that <em>will</em> move to the target
    /// artifact (same version gate as the apply itself). This is the pre-move
    /// reader twin of the three pointer selects in
    /// <see cref="ApplyImportedArtifactToMatchingApplicationsAsync"/>.
    /// </summary>
    private static async Task<IReadOnlyList<int>> CollectPointerMoveSourceArtifactIdsAsync(
        SqlConnection conn,
        int artifactId,
        ArtifactAutoApplyTarget target,
        CancellationToken ct)
    {
        const string sql = @"
SELECT DISTINCT currentArtifact.ArtifactId,
       currentArtifact.Version
FROM omp.AppInstances ai
INNER JOIN omp.Artifacts currentArtifact
    ON currentArtifact.ArtifactId = ai.ArtifactId
WHERE ai.AppId = @appId
  AND ai.IsEnabled = 1
  AND ai.ArtifactId IS NOT NULL
  AND ai.ArtifactId <> @artifactId

UNION

SELECT DISTINCT currentArtifact.ArtifactId,
       currentArtifact.Version
FROM omp.InstanceTemplateAppInstances tai
INNER JOIN omp.Artifacts currentArtifact
    ON currentArtifact.ArtifactId = tai.DesiredArtifactId
WHERE tai.AppId = @appId
  AND tai.IsEnabled = 1
  AND tai.DesiredArtifactId IS NOT NULL
  AND tai.DesiredArtifactId <> @artifactId

UNION

SELECT DISTINCT currentArtifact.ArtifactId,
       currentArtifact.Version
FROM omp.WorkerInstances wi
INNER JOIN omp.AppInstances ai
    ON ai.AppInstanceId = wi.AppInstanceId
INNER JOIN omp.Artifacts currentArtifact
    ON currentArtifact.ArtifactId = wi.ArtifactId
WHERE ai.AppId = @appId
  AND wi.IsEnabled = 1
  AND wi.ArtifactId IS NOT NULL
  AND wi.ArtifactId <> @artifactId;";

        var sourceArtifactIds = new List<int>();
        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("@artifactId", artifactId);
        cmd.Parameters.AddWithValue("@appId", target.AppId);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var currentVersion = reader.IsDBNull(1) ? null : reader.GetString(1);
            if (ShouldAutoApplyImportedArtifact(target.Version, currentVersion))
            {
                sourceArtifactIds.Add(reader.GetInt32(0));
            }
        }

        return sourceArtifactIds;
    }

    /// <summary>
    /// Runs the shared pointer-move carry (ArtifactConfigurationFileImportSql.
    /// CarryConfigurationRowsOnPointerMove) and renders the outcome as an
    /// import-message fragment. The source id list is interpolated as int
    /// literals -- values came from the database, so this cannot inject SQL.
    /// </summary>
    private static async Task<(int RowsCarried, string? Message)> CarryConfigurationRowsOnPointerMoveAsync(
        SqlConnection conn,
        int artifactId,
        IReadOnlyList<int> sourceArtifactIds,
        CancellationToken ct)
    {
        var valuesList = string.Join(",", sourceArtifactIds.Distinct().Select(static id => "(" + id + ")"));
        var sql = ArtifactConfigurationFileImportSql.CarryConfigurationRowsOnPointerMove.Replace(
            ArtifactConfigurationFileImportSql.PointerMoveSourceIdsMarker,
            valuesList);

        var copied = new List<string>();
        var carriedEdits = new List<string>();
        var skipped = new List<string>();
        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("@ArtifactId", artifactId);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var relativePath = reader.GetString(0);
            var kind = reader.GetString(1);
            if (string.Equals(kind, "Copied", StringComparison.Ordinal))
            {
                copied.Add(relativePath);
            }
            else if (string.Equals(kind, "SkippedBaselineDiffers", StringComparison.Ordinal))
            {
                skipped.Add(relativePath);
            }
            else
            {
                carriedEdits.Add(relativePath);
            }
        }

        var total = copied.Count + carriedEdits.Count;
        if (total == 0 && skipped.Count == 0)
        {
            return (0, null);
        }

        var parts = new List<string>();
        if (copied.Count > 0)
        {
            parts.Add($"copied {string.Join(", ", copied)}");
        }

        if (carriedEdits.Count > 0)
        {
            parts.Add($"carried operator edit(s) for {string.Join(", ", carriedEdits)}");
        }

        if (skipped.Count > 0)
        {
            // Not carried: the new version ships a different package baseline for the
            // file, so the old edit cannot be applied whole without losing what the
            // package changed. Said out loud so the operator re-applies the edit
            // deliberately (SkippedBaselineDiffers).
            parts.Add($"SkippedBaselineDiffers: operator edit(s) for {string.Join(", ", skipped)} NOT carried because the new version's package baseline differs -- re-apply them on the new version");
        }

        return (total, $"Configuration continuity: {string.Join("; ", parts)} onto the new artifact before moving application pointers.");
    }

    public async Task<int> ApplyImportedHostAgentArtifactToCurrentHostAsync(
        int artifactId,
        string hostKey,
        string? serviceNamePrefix,
        string? installRoot,
        CancellationToken ct)
    {
        var batch = await ApplyImportedHostAgentArtifactToCurrentHostWithMovesAsync(
            artifactId, hostKey, serviceNamePrefix, installRoot, ct);
        return batch.TemplateAppRowsUpdated;
    }

    /// <summary>
    /// Same desired-state move, reporting the committed move with the old artifact id
    /// read atomically by the MERGE itself (OUTPUT DELETED...). An INSERT (the host
    /// had no desired row) reports a null old id; a no-op reports no move.
    /// </summary>
    public Task<ArtifactPointerMoveBatch> ApplyImportedHostAgentArtifactToCurrentHostWithMovesAsync(
        int artifactId,
        string hostKey,
        string? serviceNamePrefix,
        string? installRoot,
        CancellationToken ct)
        => ApplyImportedHostAgentArtifactToCurrentHostWithMovesAsync(
            artifactId, hostKey, serviceNamePrefix, installRoot, ct, committedMoves: null);

    /// <summary>
    /// Same desired-state move, but the committed move is appended to
    /// <paramref name="committedMoves" /> as soon as its MERGE has committed. The
    /// MERGE runs on a connection without MARS, so the OUTPUT reader is closed
    /// before anything else runs on the connection. A MERGE that only changes the
    /// prefix, install root or IsEnabled counts its row but records no pointer
    /// move (old id equals new id). The old version comes from the context read
    /// above (artifact rows are immutable per identity); when the MERGE saw a
    /// different old id, the version falls back to null.
    /// </summary>
    public async Task<ArtifactPointerMoveBatch> ApplyImportedHostAgentArtifactToCurrentHostWithMovesAsync(
        int artifactId,
        string hostKey,
        string? serviceNamePrefix,
        string? installRoot,
        CancellationToken ct,
        ICollection<ArtifactPointerMove>? committedMoves)
    {
        const string contextSql = @"
SELECT h.HostId,
       targetArtifact.Version,
       desired.ArtifactId,
       currentArtifact.Version
FROM omp.Hosts h
CROSS JOIN omp.Artifacts targetArtifact
LEFT JOIN omp.HostAgentDesiredStates desired
    ON desired.HostId = h.HostId
LEFT JOIN omp.Artifacts currentArtifact
    ON currentArtifact.ArtifactId = desired.ArtifactId
WHERE h.HostKey = @hostKey
  AND h.IsEnabled = 1
  AND targetArtifact.ArtifactId = @artifactId
  AND targetArtifact.PackageType = N'host-agent'
  AND targetArtifact.IsEnabled = 1;";

        const string sql = @"
DECLARE @hostId uniqueidentifier;

SELECT @hostId = HostId
FROM omp.Hosts
WHERE HostKey = @hostKey
  AND IsEnabled = 1;

-- No row to report: the caller already returned for the same cases from its
-- context read, so these guards only produce an empty result set. They must not
-- SELECT a one-column row: the reader expects the four MERGE OUTPUT columns.
IF @hostId IS NULL
BEGIN
    RETURN;
END;

IF NOT EXISTS
(
    SELECT 1
    FROM omp.Artifacts
    WHERE ArtifactId = @artifactId
      AND PackageType = N'host-agent'
      AND IsEnabled = 1
)
BEGIN
    RETURN;
END;

MERGE omp.HostAgentDesiredStates AS target
USING
(
    SELECT
        @hostId AS HostId,
        @artifactId AS ArtifactId,
        NULLIF(@serviceNamePrefix, N'') AS ServiceNamePrefix,
        NULLIF(@installRoot, N'') AS InstallRoot
) AS source
ON target.HostId = source.HostId
WHEN MATCHED AND
(
       target.ArtifactId <> source.ArtifactId
    OR (source.ServiceNamePrefix IS NOT NULL AND ISNULL(target.ServiceNamePrefix, N'') <> source.ServiceNamePrefix)
    OR (source.InstallRoot IS NOT NULL AND ISNULL(target.InstallRoot, N'') <> source.InstallRoot)
    OR target.IsEnabled = 0
)
    THEN UPDATE SET
        ArtifactId = source.ArtifactId,
        ServiceNamePrefix = COALESCE(source.ServiceNamePrefix, target.ServiceNamePrefix),
        InstallRoot = COALESCE(source.InstallRoot, target.InstallRoot),
        IsEnabled = 1,
        UpdatedUtc = SYSUTCDATETIME()
WHEN NOT MATCHED THEN
    INSERT(HostId, ArtifactId, ServiceNamePrefix, InstallRoot, IsEnabled)
    VALUES(source.HostId, source.ArtifactId, source.ServiceNamePrefix, source.InstallRoot, 1)
OUTPUT $action, INSERTED.HostId, DELETED.ArtifactId, INSERTED.ArtifactId;";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);

        string targetVersion;
        int? currentArtifactId;
        string? currentVersion;
        await using (var context = new SqlCommand(contextSql, conn))
        {
            context.Parameters.AddWithValue("@artifactId", artifactId);
            context.Parameters.AddWithValue("@hostKey", hostKey);
            await using var rdr = await context.ExecuteReaderAsync(ct);
            if (!await rdr.ReadAsync(ct))
            {
                return new ArtifactPointerMoveBatch(0, 0, 0, 0, null, []);
            }

            targetVersion = rdr.GetString(1);
            currentArtifactId = rdr.IsDBNull(2) ? null : rdr.GetInt32(2);
            currentVersion = rdr.IsDBNull(3) ? null : rdr.GetString(3);
        }

        if (currentArtifactId.HasValue
            && currentArtifactId.Value != artifactId
            && !ShouldAutoApplyImportedArtifact(targetVersion, currentVersion))
        {
            return new ArtifactPointerMoveBatch(0, 0, 0, 0, null, []);
        }

        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("@artifactId", artifactId);
        cmd.Parameters.AddWithValue("@hostKey", hostKey);
        cmd.Parameters.AddWithValue("@serviceNamePrefix", string.IsNullOrWhiteSpace(serviceNamePrefix) ? string.Empty : serviceNamePrefix.Trim());
        cmd.Parameters.AddWithValue("@installRoot", string.IsNullOrWhiteSpace(installRoot) ? string.Empty : installRoot.Trim());

        var moves = new List<ArtifactPointerMove>();
        var updated = 0;
        // The OUTPUT reader is closed (end of this block) before anything else
        // runs on the connection: without MARS a second command on the same
        // connection while the reader is open throws "There is already an open
        // DataReader". The old version needs no second query at all: it comes
        // from the context read above, matched by old id with a null fallback.
        await using (var changed = await cmd.ExecuteReaderAsync(ct))
        {
            while (await changed.ReadAsync(ct))
            {
                updated++;
                var oldId = changed.IsDBNull(2) ? (int?)null : changed.GetInt32(2);
                var newId = changed.GetInt32(3);
                if (oldId == newId)
                {
                    // Prefix, install root or IsEnabled changed, but the pointer
                    // did not move: count the row, record no move.
                    continue;
                }

                var move = new ArtifactPointerMove(
                    "omp.HostAgentDesiredStates",
                    changed.GetGuid(1).ToString("D", System.Globalization.CultureInfo.InvariantCulture),
                    oldId,
                    oldId == currentArtifactId ? currentVersion : null,
                    newId,
                    targetVersion);
                moves.Add(move);
                committedMoves?.Add(move);
            }
        }

        return committedMoves is null
            ? new ArtifactPointerMoveBatch(updated, 0, 0, 0, null, moves)
            : new ArtifactPointerMoveBatch(updated, 0, 0, 0, null, []);
    }

    public async Task TouchHostHeartbeatAsync(string hostKey, CancellationToken ct)
    {
        const string sql = @"
UPDATE omp.Hosts
SET LastSeenUtc = SYSUTCDATETIME(),
    UpdatedUtc = SYSUTCDATETIME()
WHERE HostKey = @hostKey;";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("@hostKey", hostKey);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<int> GetEnabledHostCountAsync(CancellationToken ct)
    {
        const string sql = @"
SELECT COUNT(1)
FROM omp.Hosts
WHERE IsEnabled = 1;";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        var result = await cmd.ExecuteScalarAsync(ct);
        return Convert.ToInt32(result);
    }

    public async Task<TemplateMaterializationResult> MaterializeTemplatesForHostAsync(
        string hostKey,
        int? hostTemplateId,
        CancellationToken ct)
    {
        const string sql = @"
IF OBJECT_ID(N'omp.MaterializeInstanceTemplate', N'P') IS NULL
BEGIN
    SELECT CAST(0 AS int) AS ModuleInstanceChanges,
           CAST(0 AS int) AS AppInstanceChanges;
    RETURN;
END;

IF NOT EXISTS
(
    SELECT 1
    FROM omp.Hosts
    WHERE HostKey = @hostKey
      AND IsEnabled = 1
)
BEGIN
    SELECT CAST(0 AS int) AS ModuleInstanceChanges,
           CAST(0 AS int) AS AppInstanceChanges;
    RETURN;
END;

EXEC omp.MaterializeInstanceTemplate
    @HostKey = @hostKey,
    @HostTemplateId = @hostTemplateId,
    @RequestedBy = N'HostAgent';";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("@hostKey", hostKey);
        cmd.Parameters.AddWithValue("@hostTemplateId", hostTemplateId.HasValue ? hostTemplateId.Value : DBNull.Value);

        await using var rdr = await cmd.ExecuteReaderAsync(ct);
        if (!await rdr.ReadAsync(ct))
        {
            return new TemplateMaterializationResult(0, 0);
        }

        return new TemplateMaterializationResult(
            rdr.GetInt32(0),
            rdr.GetInt32(1));
    }

    public async Task<HostDeploymentWorkItem?> TryClaimNextHostDeploymentAsync(
        string hostKey,
        string serviceName,
        int leaseSeconds,
        int maxAttempts,
        CancellationToken ct)
    {
        const string sql = @"
DECLARE @nowUtc datetime2(3) = SYSUTCDATETIME();
DECLARE @hostId uniqueidentifier;

SELECT @hostId = HostId
FROM omp.Hosts
WHERE HostKey = @hostKey
  AND IsEnabled = 1;

IF @hostId IS NULL
BEGIN
    SELECT TOP (0)
        CAST(NULL AS bigint) AS HostDeploymentId,
        CAST(NULL AS int) AS HostTemplateId,
        CAST(NULL AS nvarchar(100)) AS HostTemplateKey,
        CAST(NULL AS uniqueidentifier) AS LeaseToken;
    RETURN;
END;

UPDATE omp.HostDeployments
SET Status = @failedStatus,
    CompletedUtc = @nowUtc,
    LeaseUntilUtc = NULL,
    LeaseToken = NULL,
    MaxAttempts = @maxAttempts,
    OutcomeMessage = COALESCE(NULLIF(OutcomeMessage, N''), N'HostDeployment lease expired after the maximum number of attempts.'),
    UpdatedUtc = @nowUtc
WHERE HostId = @hostId
  AND Status = @runningStatus
  AND LeaseUntilUtc IS NOT NULL
  AND LeaseUntilUtc < @nowUtc
  AND AttemptCount >= @maxAttempts;

DECLARE @claimed TABLE
(
    HostDeploymentId bigint NOT NULL,
    HostTemplateId int NULL,
    LeaseToken uniqueidentifier NOT NULL
);

;WITH NextDeployment AS
(
    SELECT TOP (1) HostDeploymentId
    FROM omp.HostDeployments WITH (UPDLOCK, READPAST, ROWLOCK)
    WHERE HostId = @hostId
      AND AttemptCount < @maxAttempts
      AND
      (
          Status = @pendingStatus
          OR
          (
              Status = @runningStatus
              AND LeaseUntilUtc IS NOT NULL
              AND LeaseUntilUtc < @nowUtc
          )
      )
    ORDER BY RequestedUtc, HostDeploymentId
)
UPDATE d
SET Status = @runningStatus,
    ClaimedByServiceName = @serviceName,
    ClaimedUtc = @nowUtc,
    LeaseUntilUtc = DATEADD(second, @leaseSeconds, @nowUtc),
    LeaseToken = NEWID(),
    StartedUtc = COALESCE(d.StartedUtc, @nowUtc),
    CompletedUtc = NULL,
    OutcomeMessage = NULL,
    AttemptCount = d.AttemptCount + 1,
    MaxAttempts = @maxAttempts,
    UpdatedUtc = @nowUtc
OUTPUT inserted.HostDeploymentId,
       inserted.HostTemplateId,
       inserted.LeaseToken
INTO @claimed(HostDeploymentId, HostTemplateId, LeaseToken)
FROM omp.HostDeployments d
INNER JOIN NextDeployment n ON n.HostDeploymentId = d.HostDeploymentId;

SELECT c.HostDeploymentId,
       c.HostTemplateId,
       ht.TemplateKey,
       c.LeaseToken
FROM @claimed c
LEFT JOIN omp.HostTemplates ht ON ht.HostTemplateId = c.HostTemplateId;";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("@hostKey", hostKey);
        cmd.Parameters.AddWithValue("@serviceName", serviceName);
        cmd.Parameters.AddWithValue("@leaseSeconds", Math.Max(MinimumLeaseSeconds, leaseSeconds));
        cmd.Parameters.AddWithValue("@maxAttempts", Math.Max(1, maxAttempts));
        cmd.Parameters.AddWithValue("@pendingStatus", HostDeploymentStatuses.Pending);
        cmd.Parameters.AddWithValue("@runningStatus", HostDeploymentStatuses.Running);
        cmd.Parameters.AddWithValue("@failedStatus", HostDeploymentStatuses.Failed);

        await using var rdr = await cmd.ExecuteReaderAsync(ct);
        if (!await rdr.ReadAsync(ct))
        {
            return null;
        }

        return new HostDeploymentWorkItem(
            rdr.GetInt64(0),
            rdr.IsDBNull(1) ? null : rdr.GetInt32(1),
            rdr.IsDBNull(2) ? null : rdr.GetString(2),
            rdr.GetGuid(3));
    }

    public async Task<bool> RenewHostDeploymentLeaseAsync(
        long hostDeploymentId,
        Guid leaseToken,
        int leaseSeconds,
        CancellationToken ct)
    {
        const string sql = @"
DECLARE @nowUtc datetime2(3) = SYSUTCDATETIME();

UPDATE omp.HostDeployments
SET LeaseUntilUtc = DATEADD(second, @leaseSeconds, @nowUtc),
    UpdatedUtc = @nowUtc
WHERE HostDeploymentId = @hostDeploymentId
  AND Status = @runningStatus
  AND LeaseToken = @leaseToken;

SELECT @@ROWCOUNT;";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("@hostDeploymentId", hostDeploymentId);
        cmd.Parameters.AddWithValue("@leaseToken", leaseToken);
        cmd.Parameters.AddWithValue("@leaseSeconds", Math.Max(MinimumLeaseSeconds, leaseSeconds));
        cmd.Parameters.AddWithValue("@runningStatus", HostDeploymentStatuses.Running);
        var affected = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture);
        return affected > 0;
    }

    /// <summary>
    /// Marks a host deployment complete. Returns false when the row was not updated
    /// because the lease was lost and the deployment re-claimed under a new token.
    /// </summary>
    /// <remarks>
    /// The rowcount used to be discarded, so a caller whose lease had been taken over
    /// still logged a successful completion for work it no longer owned (R6-D8). The
    /// host-jobs path already returns its rowcount for the same reason.
    /// </remarks>
    public async Task<bool> CompleteHostDeploymentAsync(
        long hostDeploymentId,
        Guid leaseToken,
        bool succeeded,
        string outcomeMessage,
        CancellationToken ct)
    {
        const string sql = @"
UPDATE omp.HostDeployments
SET Status = @status,
    CompletedUtc = SYSUTCDATETIME(),
    LeaseUntilUtc = NULL,
    LeaseToken = NULL,
    OutcomeMessage = @outcomeMessage,
    UpdatedUtc = SYSUTCDATETIME()
WHERE HostDeploymentId = @hostDeploymentId
  AND Status = @runningStatus
  AND LeaseToken = @leaseToken;";

        var safeMessage = SanitizeOutcomeMessage(outcomeMessage);

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("@hostDeploymentId", hostDeploymentId);
        cmd.Parameters.AddWithValue("@leaseToken", leaseToken);
        cmd.Parameters.AddWithValue("@status", succeeded ? HostDeploymentStatuses.Succeeded : HostDeploymentStatuses.Failed);
        cmd.Parameters.AddWithValue("@runningStatus", HostDeploymentStatuses.Running);
        cmd.Parameters.AddWithValue("@outcomeMessage", string.IsNullOrWhiteSpace(safeMessage) ? DBNull.Value : safeMessage);
        return await cmd.ExecuteNonQueryAsync(ct) > 0;
    }

    private static string? SanitizeOutcomeMessage(string? outcomeMessage)
    {
        var safeMessage = string.IsNullOrWhiteSpace(outcomeMessage)
            ? null
            : outcomeMessage.Trim();
        if (safeMessage?.Length > StoredDiagnosticMessageMaxLength)
        {
            safeMessage = safeMessage[..StoredDiagnosticMessageMaxLength];
        }

        return safeMessage;
    }

    public async Task<ArtifactRetentionCleanupExecutionResult> ExecuteArtifactRetentionCleanupAsync(
        int maxVersionsToKeep,
        string? requestedBy,
        CancellationToken ct)
    {
        // The marker is replaced with protection clauses for module-owned foreign keys that
        // reference omp.Artifacts, so pinned artifacts are excluded instead of failing the DELETE.
        const string sqlTemplate = @"
DECLARE @DeleteArtifacts TABLE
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
    ProtectedReferenceCount int NOT NULL
);

-- Every ranked artifact, not just the deletion candidates: the operator-delta
-- guard below must know which NEWER versions survive (inside the keep limit,
-- referenced, or spared by the guard itself) before a candidate may be deleted.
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
    ProtectedReferenceCount int NOT NULL
);

DECLARE @CacheEntries TABLE
(
    HostId uniqueidentifier NOT NULL,
    ArtifactId int NOT NULL,
    Version nvarchar(50) NOT NULL,
    PackageType nvarchar(50) NOT NULL,
    TargetName nvarchar(100) NULL,
    LocalPath nvarchar(500) NULL,
    ContentSha256 nvarchar(128) NULL
);

DECLARE @StoreEntries TABLE
(
    ArtifactId int NOT NULL,
    Version nvarchar(50) NOT NULL,
    PackageType nvarchar(50) NOT NULL,
    TargetName nvarchar(100) NULL,
    RelativePath nvarchar(400) NOT NULL
);

DECLARE @CreatedJobs TABLE
(
    HostAgentJobId bigint NOT NULL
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
           pr.ProtectedReferenceCount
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
        -- Grouped by source name; keep this shape identical to the preview twin
        -- in OmpAdminRepository.Maintenance.cs so both sides agree on what is
        -- protected. The generated external clauses select source-name literals.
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
    ProtectedReferenceCount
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
       ProtectedReferenceCount
FROM RankedArtifacts;

INSERT INTO @DeleteArtifacts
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
    ProtectedReferenceCount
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
       ProtectedReferenceCount
FROM @RankedArtifacts
WHERE TotalVersions > @MaxVersionsToKeep
  AND RetentionRank > @MaxVersionsToKeep
  AND ProtectedReferenceCount = 0;

/*OPERATOR_DELTA_PROTECTION*/

INSERT INTO @CacheEntries
(
    HostId,
    ArtifactId,
    Version,
    PackageType,
    TargetName,
    LocalPath,
    ContentSha256
)
SELECT has.HostId,
       d.ArtifactId,
       d.Version,
       d.PackageType,
       d.TargetName,
       has.LocalPath,
       has.ContentSha256
FROM omp.HostArtifactStates has
INNER JOIN @DeleteArtifacts d ON d.ArtifactId = has.ArtifactId
WHERE has.LocalPath IS NOT NULL
  AND LTRIM(RTRIM(has.LocalPath)) <> N'';

INSERT INTO @StoreEntries
(
    ArtifactId,
    Version,
    PackageType,
    TargetName,
    RelativePath
)
SELECT ArtifactId,
       Version,
       PackageType,
       TargetName,
       LTRIM(RTRIM(RelativePath))
FROM @DeleteArtifacts
WHERE RelativePath IS NOT NULL
  AND LTRIM(RTRIM(RelativePath)) <> N'';

DELETE s
FROM omp.HostAppDeploymentStates s
INNER JOIN @DeleteArtifacts d ON d.ArtifactId = s.ArtifactId;

DELETE s
FROM omp.HostAgentRuntimeStates s
INNER JOIN @DeleteArtifacts d ON d.ArtifactId = s.ArtifactId;

DELETE s
FROM omp.HostArtifactStates s
INNER JOIN @DeleteArtifacts d ON d.ArtifactId = s.ArtifactId;

DELETE har
FROM omp.HostArtifactRequirements har
INNER JOIN @DeleteArtifacts d ON d.ArtifactId = har.ArtifactId
WHERE har.IsEnabled = 0;

DELETE c
FROM omp.ArtifactConfigurationFiles c
INNER JOIN @DeleteArtifacts d ON d.ArtifactId = c.ArtifactId;

DELETE ar
FROM omp.Artifacts ar
INNER JOIN @DeleteArtifacts d ON d.ArtifactId = ar.ArtifactId;

INSERT INTO omp.HostAgentJobs
(
    HostId,
    JobType,
    PayloadJson,
    Status,
    RequestedBy,
    MaxAttempts
)
OUTPUT inserted.HostAgentJobId INTO @CreatedJobs(HostAgentJobId)
SELECT CAST(NULL AS uniqueidentifier),
       N'ArtifactStoreCleanup',
       (
           SELECT 1 AS schemaVersion,
                  JSON_QUERY
                  (
                      (
                          SELECT entry.ArtifactId AS artifactId,
                                 entry.Version AS version,
                                 entry.PackageType AS packageType,
                                 entry.TargetName AS targetName,
                                 entry.RelativePath AS relativePath
                          FROM @StoreEntries entry
                          ORDER BY entry.PackageType,
                                   entry.TargetName,
                                   entry.Version,
                                   entry.ArtifactId
                          FOR JSON PATH
                      )
                  ) AS artifactStoreEntries
           FOR JSON PATH, WITHOUT_ARRAY_WRAPPER
       ),
       CAST(0 AS tinyint),
       @RequestedBy,
       3
WHERE EXISTS
(
    SELECT 1
    FROM @StoreEntries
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
OUTPUT inserted.HostAgentJobId INTO @CreatedJobs(HostAgentJobId)
SELECT hostEntries.HostId,
       N'ArtifactCacheCleanup',
       (
           SELECT 1 AS schemaVersion,
                  JSON_QUERY
                  (
                      (
                          SELECT entry.ArtifactId AS artifactId,
                                 entry.Version AS version,
                                 entry.PackageType AS packageType,
                                 entry.TargetName AS targetName,
                                 entry.LocalPath AS localPath,
                                 CAST(NULL AS nvarchar(500)) AS cacheRelativePath,
                                 entry.ContentSha256 AS contentSha256
                          FROM @CacheEntries entry
                          WHERE entry.HostId = hostEntries.HostId
                          ORDER BY entry.PackageType,
                                   entry.TargetName,
                                   entry.Version,
                                   entry.ArtifactId
                          FOR JSON PATH
                      )
                  ) AS artifactCacheEntries
           FOR JSON PATH, WITHOUT_ARRAY_WRAPPER
       ),
       CAST(0 AS tinyint),
       @RequestedBy,
       3
FROM
(
    SELECT DISTINCT HostId
    FROM @CacheEntries
) hostEntries;

SELECT ArtifactId,
       ModuleKey,
       AppKey,
       Version,
       PackageType,
       TargetName,
       RelativePath,
       CreatedUtc,
       RetentionRank,
       TotalVersions
FROM @DeleteArtifacts
ORDER BY ModuleKey,
         AppKey,
         PackageType,
         TargetName,
         RetentionRank DESC,
         CreatedUtc,
         ArtifactId;

SELECT ArtifactId,
       Version,
       PackageType,
       TargetName,
       RelativePath
FROM @StoreEntries
ORDER BY PackageType,
         TargetName,
         Version,
         ArtifactId;

SELECT COUNT(1) AS HostCacheEntryCount
FROM @CacheEntries;

SELECT COUNT(1) AS ArtifactStoreEntryCount
FROM @StoreEntries;

SELECT COUNT(1) AS CreatedHostAgentJobCount
FROM @CreatedJobs;";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);

        var externalReferences = await DiscoverExternalArtifactReferencesAsync(conn, ct);
        var sql = sqlTemplate
            .Replace(
                ArtifactRetentionProtectedReferences.SqlMarker,
                ArtifactRetentionProtectedReferences.BuildProtectionClauses(externalReferences))
            .Replace(
                "/*OPERATOR_DELTA_PROTECTION*/",
                ArtifactConfigurationFileImportSql.ProtectUniqueOperatorDeltaArtifacts);

        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);

        try
        {
            await using var cmd = new SqlCommand(sql, conn, tx);
            cmd.CommandTimeout = 3600;
            cmd.Parameters.AddWithValue("@MaxVersionsToKeep", Math.Clamp(maxVersionsToKeep, 1, 100));
            cmd.Parameters.AddWithValue("@RequestedBy", string.IsNullOrWhiteSpace(requestedBy) ? DBNull.Value : Truncate(requestedBy, 256));

            var deletedArtifacts = new List<ArtifactRetentionCleanupDeletedArtifact>();
            var storeEntries = new List<ArtifactStoreCleanupJobEntry>();
            var hostCacheEntryCount = 0;
            var artifactStoreEntryCount = 0;
            var createdHostAgentJobCount = 0;

            await using (var rdr = await cmd.ExecuteReaderAsync(ct))
            {
                while (await rdr.ReadAsync(ct))
                {
                    deletedArtifacts.Add(new ArtifactRetentionCleanupDeletedArtifact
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
                        TotalVersions = rdr.GetInt32(9)
                    });
                }

                if (await rdr.NextResultAsync(ct))
                {
                    while (await rdr.ReadAsync(ct))
                    {
                        storeEntries.Add(new ArtifactStoreCleanupJobEntry
                        {
                            ArtifactId = rdr.GetInt32(0),
                            Version = rdr.GetString(1),
                            PackageType = rdr.GetString(2),
                            TargetName = rdr.IsDBNull(3) ? null : rdr.GetString(3),
                            RelativePath = rdr.GetString(4)
                        });
                    }
                }

                if (await rdr.NextResultAsync(ct) && await rdr.ReadAsync(ct))
                {
                    hostCacheEntryCount = rdr.GetInt32(0);
                }

                if (await rdr.NextResultAsync(ct) && await rdr.ReadAsync(ct))
                {
                    artifactStoreEntryCount = rdr.GetInt32(0);
                }

                if (await rdr.NextResultAsync(ct) && await rdr.ReadAsync(ct))
                {
                    createdHostAgentJobCount = rdr.GetInt32(0);
                }
            }

            await tx.CommitAsync(ct);

            return new ArtifactRetentionCleanupExecutionResult
            {
                DeletedArtifacts = deletedArtifacts,
                ArtifactStoreEntries = storeEntries,
                ArtifactStoreEntryCount = artifactStoreEntryCount,
                HostCacheEntryCount = hostCacheEntryCount,
                CreatedHostAgentJobCount = createdHostAgentJobCount
            };
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }
    }

    private static async Task<IReadOnlyList<(string SchemaName, string TableName, string ColumnName)>> DiscoverExternalArtifactReferencesAsync(
        SqlConnection conn,
        CancellationToken ct)
    {
        var references = new List<(string SchemaName, string TableName, string ColumnName)>();

        await using var cmd = new SqlCommand(ArtifactRetentionProtectedReferences.DiscoverySql, conn);
        await using var rdr = await cmd.ExecuteReaderAsync(ct);
        while (await rdr.ReadAsync(ct))
        {
            references.Add((rdr.GetString(0), rdr.GetString(1), rdr.GetString(2)));
        }

        return references;
    }

    public async Task<HostAgentJobWorkItem?> TryClaimNextHostAgentJobAsync(
        string hostKey,
        string serviceName,
        int leaseSeconds,
        CancellationToken ct)
    {
        const string sql = @"
DECLARE @nowUtc datetime2(3) = SYSUTCDATETIME();
DECLARE @hostId uniqueidentifier;

IF OBJECT_ID(N'omp.HostAgentJobs', N'U') IS NULL
BEGIN
    SELECT TOP (0)
        CAST(NULL AS bigint) AS HostAgentJobId,
        CAST(NULL AS uniqueidentifier) AS HostId,
        CAST(NULL AS nvarchar(100)) AS JobType,
        CAST(NULL AS nvarchar(max)) AS PayloadJson,
        CAST(NULL AS nvarchar(256)) AS RequestedBy,
        CAST(NULL AS int) AS AttemptCount,
        CAST(NULL AS uniqueidentifier) AS LeaseToken;
    RETURN;
END;

SELECT @hostId = HostId
FROM omp.Hosts
WHERE HostKey = @hostKey
  AND IsEnabled = 1;

IF @hostId IS NULL
BEGIN
    SELECT TOP (0)
        CAST(NULL AS bigint) AS HostAgentJobId,
        CAST(NULL AS uniqueidentifier) AS HostId,
        CAST(NULL AS nvarchar(100)) AS JobType,
        CAST(NULL AS nvarchar(max)) AS PayloadJson,
        CAST(NULL AS nvarchar(256)) AS RequestedBy,
        CAST(NULL AS int) AS AttemptCount,
        CAST(NULL AS uniqueidentifier) AS LeaseToken;
    RETURN;
END;

DECLARE @expired TABLE(HostAgentJobId bigint NOT NULL PRIMARY KEY);

UPDATE omp.HostAgentJobs
SET Status = @failedStatus,
    CompletedUtc = @nowUtc,
    LeaseUntilUtc = NULL,
    LeaseToken = NULL,
    LastError = COALESCE(NULLIF(LastError, N''), N'HostAgent job lease expired after the maximum number of attempts.'),
    UpdatedUtc = @nowUtc
OUTPUT inserted.HostAgentJobId INTO @expired(HostAgentJobId)
WHERE (HostId = @hostId OR HostId IS NULL)
  AND Status = @runningStatus
  AND LeaseUntilUtc IS NOT NULL
  AND LeaseUntilUtc < @nowUtc
  AND AttemptCount >= MaxAttempts;

-- The process that ran an expired job is gone, so nothing else releases the findings that
-- are still queued for it. They must become selectable again.
IF EXISTS (SELECT 1 FROM @expired) AND OBJECT_ID(N'omp.MaintenanceFindings', N'U') IS NOT NULL
    UPDATE omp.MaintenanceFindings
    SET Status = @failedFindingStatus,
        ResultMessage = N'The cleanup job lease expired after the maximum number of attempts.',
        UpdatedUtc = @nowUtc
    WHERE Status = @cleanupQueuedFindingStatus
      AND CleanupHostAgentJobId IN (SELECT HostAgentJobId FROM @expired);

DECLARE @claimed TABLE
(
    HostAgentJobId bigint NOT NULL,
    HostId uniqueidentifier NULL,
    JobType nvarchar(100) NOT NULL,
    PayloadJson nvarchar(max) NULL,
    RequestedBy nvarchar(256) NULL,
    AttemptCount int NOT NULL,
    LeaseToken uniqueidentifier NOT NULL
);

;WITH NextJob AS
(
    SELECT TOP (1) HostAgentJobId
    FROM omp.HostAgentJobs WITH (UPDLOCK, READPAST, ROWLOCK)
    WHERE (HostId = @hostId OR HostId IS NULL)
      AND AttemptCount < MaxAttempts
      AND
      (
          Status = @pendingStatus
          OR
          (
              Status = @runningStatus
              AND LeaseUntilUtc IS NOT NULL
              AND LeaseUntilUtc < @nowUtc
          )
      )
    ORDER BY CASE WHEN HostId = @hostId THEN 0 ELSE 1 END,
             RequestedUtc,
             HostAgentJobId
)
UPDATE job
SET Status = @runningStatus,
    ClaimedByServiceName = @serviceName,
    ClaimedUtc = @nowUtc,
    LeaseUntilUtc = DATEADD(second, @leaseSeconds, @nowUtc),
    LeaseToken = NEWID(),
    StartedUtc = COALESCE(job.StartedUtc, @nowUtc),
    CompletedUtc = NULL,
    AttemptCount = job.AttemptCount + 1,
    LastError = NULL,
    UpdatedUtc = @nowUtc
OUTPUT inserted.HostAgentJobId,
       inserted.HostId,
       inserted.JobType,
       inserted.PayloadJson,
       inserted.RequestedBy,
       inserted.AttemptCount,
       inserted.LeaseToken
INTO @claimed(HostAgentJobId, HostId, JobType, PayloadJson, RequestedBy, AttemptCount, LeaseToken)
FROM omp.HostAgentJobs job
INNER JOIN NextJob nextJob ON nextJob.HostAgentJobId = job.HostAgentJobId;

SELECT HostAgentJobId,
       HostId,
       JobType,
       PayloadJson,
       RequestedBy,
       AttemptCount,
       LeaseToken
FROM @claimed;";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("@hostKey", hostKey);
        cmd.Parameters.AddWithValue("@serviceName", serviceName);
        cmd.Parameters.AddWithValue("@leaseSeconds", Math.Max(30, leaseSeconds));
        cmd.Parameters.AddWithValue("@pendingStatus", HostAgentJobStatuses.Pending);
        cmd.Parameters.AddWithValue("@runningStatus", HostAgentJobStatuses.Running);
        cmd.Parameters.AddWithValue("@failedStatus", HostAgentJobStatuses.Failed);
        cmd.Parameters.AddWithValue("@cleanupQueuedFindingStatus", MaintenanceFindingStatuses.CleanupQueued);
        cmd.Parameters.AddWithValue("@failedFindingStatus", MaintenanceFindingStatuses.Failed);

        await using var rdr = await cmd.ExecuteReaderAsync(ct);
        if (!await rdr.ReadAsync(ct))
        {
            return null;
        }

        return new HostAgentJobWorkItem(
            rdr.GetInt64(0),
            rdr.IsDBNull(1) ? null : rdr.GetGuid(1),
            rdr.GetString(2),
            rdr.IsDBNull(3) ? null : rdr.GetString(3),
            rdr.IsDBNull(4) ? null : rdr.GetString(4),
            rdr.GetInt32(5),
            rdr.GetGuid(6));
    }

    public async Task<bool> RenewHostAgentJobLeaseAsync(
        long hostAgentJobId,
        Guid leaseToken,
        int leaseSeconds,
        CancellationToken ct)
    {
        const string sql = @"
DECLARE @nowUtc datetime2(3) = SYSUTCDATETIME();

UPDATE omp.HostAgentJobs
SET LeaseUntilUtc = DATEADD(second, @leaseSeconds, @nowUtc),
    UpdatedUtc = @nowUtc
WHERE HostAgentJobId = @hostAgentJobId
  AND Status = @runningStatus
  AND LeaseToken = @leaseToken;

SELECT @@ROWCOUNT;";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("@hostAgentJobId", hostAgentJobId);
        cmd.Parameters.AddWithValue("@leaseToken", leaseToken);
        cmd.Parameters.AddWithValue("@leaseSeconds", Math.Max(30, leaseSeconds));
        cmd.Parameters.AddWithValue("@runningStatus", HostAgentJobStatuses.Running);
        var affected = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture);
        return affected > 0;
    }

    public async Task<bool> CompleteHostAgentJobAsync(
        long hostAgentJobId,
        Guid leaseToken,
        byte status,
        string? resultJson,
        string? lastError,
        CancellationToken ct)
    {
        const string sql = @"
UPDATE omp.HostAgentJobs
SET Status = @status,
    CompletedUtc = SYSUTCDATETIME(),
    LeaseUntilUtc = NULL,
    LeaseToken = NULL,
    ResultJson = @resultJson,
    LastError = @lastError,
    UpdatedUtc = SYSUTCDATETIME()
WHERE HostAgentJobId = @hostAgentJobId
  AND Status = @runningStatus
  AND LeaseToken = @leaseToken;";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("@hostAgentJobId", hostAgentJobId);
        cmd.Parameters.AddWithValue("@leaseToken", leaseToken);
        cmd.Parameters.AddWithValue("@status", status);
        cmd.Parameters.AddWithValue("@runningStatus", HostAgentJobStatuses.Running);
        cmd.Parameters.AddWithValue("@resultJson", string.IsNullOrWhiteSpace(resultJson) ? DBNull.Value : resultJson);
        cmd.Parameters.AddWithValue("@lastError", string.IsNullOrWhiteSpace(lastError) ? DBNull.Value : Truncate(lastError, StoredDiagnosticMessageMaxLength));
        return await cmd.ExecuteNonQueryAsync(ct) > 0;
    }

    public async Task<bool> IsHostArtifactCachePathInUseAsync(
        Guid hostId,
        int artifactId,
        string localPath,
        CancellationToken ct)
    {
        const string sql = @"
SELECT CASE
    WHEN EXISTS
    (
        SELECT 1
        FROM omp.HostArtifactStates
        WHERE HostId = @hostId
          AND LocalPath = @localPath
    )
    OR EXISTS
    (
        SELECT 1
        FROM omp.HostAppDeploymentStates
        WHERE HostId = @hostId
          AND
          (
              ArtifactId = @artifactId
              OR SourceLocalPath = @localPath
          )
    )
    OR EXISTS
    (
        SELECT 1
        FROM omp.HostAgentRuntimeStates
        WHERE HostId = @hostId
          AND
          (
              ArtifactId = @artifactId
              OR InstallPath = @localPath
          )
          AND IsActive = 1
    )
    THEN CAST(1 AS bit)
    ELSE CAST(0 AS bit)
END;";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("@hostId", hostId);
        cmd.Parameters.AddWithValue("@artifactId", artifactId);
        cmd.Parameters.AddWithValue("@localPath", localPath);

        var value = await cmd.ExecuteScalarAsync(ct);
        return value is bool isInUse && isInUse;
    }

    public async Task<bool> IsArtifactStoreRelativePathReferencedAsync(
        string relativePath,
        CancellationToken ct)
    {
        const string sql = @"
SELECT CASE
    WHEN EXISTS
    (
        SELECT 1
        FROM omp.Artifacts
        WHERE RelativePath = @relativePath
           OR REPLACE(RelativePath, N'\', N'/') = @relativePath
    )
    THEN CAST(1 AS bit)
    ELSE CAST(0 AS bit)
END;";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("@relativePath", relativePath.Trim().Replace('\\', '/').Trim('/'));

        var value = await cmd.ExecuteScalarAsync(ct);
        return value is bool isReferenced && isReferenced;
    }

    public async Task<ArtifactDescriptor?> GetArtifactByIdAsync(
        string hostKey,
        int artifactId,
        string? desiredLocalPath,
        CancellationToken ct)
    {
        const string sql = @"
DECLARE @hostId uniqueidentifier;

SELECT @hostId = HostId
FROM omp.Hosts
WHERE HostKey = @hostKey
  AND IsEnabled = 1;

IF @hostId IS NULL
BEGIN
    SELECT TOP (0)
        CAST(NULL AS uniqueidentifier) AS HostId,
        CAST(NULL AS int) AS ArtifactId,
        CAST(NULL AS nvarchar(50)) AS Version,
        CAST(NULL AS nvarchar(50)) AS PackageType,
        CAST(NULL AS nvarchar(100)) AS TargetName,
        CAST(NULL AS nvarchar(400)) AS RelativePath,
        CAST(NULL AS nvarchar(128)) AS Sha256;
    RETURN;
END;

-- The artifact must actually be assigned to THIS host: a requirement enabled
-- for the host that either points at this artifact directly or shares its
-- target/type. Without this an RPC caller could materialize any enabled
-- artifact from the central catalog into the host's cache (R3-D4).
SELECT TOP (1)
    @hostId AS HostId,
    ar.ArtifactId,
    ar.Version,
    ar.PackageType,
    ar.TargetName,
    ar.RelativePath,
    ar.Sha256
FROM omp.Artifacts ar
WHERE ar.ArtifactId = @artifactId
  AND ar.IsEnabled = 1
  AND ar.RelativePath IS NOT NULL
  AND LTRIM(RTRIM(ar.RelativePath)) <> N''
  AND EXISTS
  (
      SELECT 1
      FROM omp.HostArtifactRequirements req
      WHERE req.HostId = @hostId
        AND req.IsEnabled = 1
        AND req.ArtifactId = ar.ArtifactId
  );";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("@hostKey", hostKey);
        cmd.Parameters.AddWithValue("@artifactId", artifactId);

        await using var rdr = await cmd.ExecuteReaderAsync(ct);
        if (!await rdr.ReadAsync(ct))
        {
            return null;
        }

        return new ArtifactDescriptor
        {
            HostId = rdr.GetGuid(0),
            ArtifactId = rdr.GetInt32(1),
            Version = rdr.GetString(2),
            PackageType = rdr.GetString(3),
            TargetName = rdr.IsDBNull(4) ? null : rdr.GetString(4),
            RelativePath = rdr.IsDBNull(5) ? null : rdr.GetString(5),
            Sha256 = rdr.IsDBNull(6) ? null : rdr.GetString(6),
            RequirementKey = $"rpc:{artifactId}",
            DesiredLocalPath = string.IsNullOrWhiteSpace(desiredLocalPath) ? null : desiredLocalPath.Trim()
        };
    }

    /// <summary>
    /// SQL Server compiles a batch as a whole: a reference to a column that is missing from an
    /// EXISTING table fails at compile time even inside an IF branch that is never taken
    /// (deferred name resolution only covers missing tables). The overlay query therefore
    /// decides in C# whether MergeMode may be referenced. Customer incident 2026-09-07:
    /// HostAgent 0.3.263 failed every cycle on a pre-ADR-0006 overlay table.
    /// </summary>
    private const string ConfigurationFilesSqlTemplate = @"
IF OBJECT_ID(N'omp.ArtifactConfigurationFiles', N'U') IS NULL
BEGIN
    SELECT TOP (0)
        CAST(NULL AS int) AS ArtifactConfigurationFileId,
        CAST(NULL AS int) AS ArtifactId,
        CAST(NULL AS nvarchar(400)) AS RelativePath,
        CAST(NULL AS nvarchar(max)) AS FileContent,
        CAST(NULL AS int) AS SourcePriority,
        CAST(NULL AS datetime2(3)) AS SourceUpdatedUtc,
        CAST(NULL AS nvarchar(50)) AS SourceOverlayVersion,
        CAST(NULL AS nvarchar(20)) AS MergeMode,
        CAST(NULL AS nvarchar(50)) AS OverlayArtifactVersion;
    RETURN;
END;

DECLARE @ModuleKey nvarchar(100);
DECLARE @AppKey nvarchar(100);
DECLARE @PackageType nvarchar(50);
DECLARE @TargetName nvarchar(100);

SELECT @ModuleKey = m.ModuleKey,
       @AppKey = app.AppKey,
       @PackageType = ar.PackageType,
       @TargetName = ar.TargetName
FROM omp.Artifacts ar
INNER JOIN omp.Apps app ON app.AppId = ar.AppId
INNER JOIN omp.Modules m ON m.ModuleId = app.ModuleId
WHERE ar.ArtifactId = @artifactId;

IF OBJECT_ID(N'omp.ConfigOverlayDocuments', N'U') IS NULL
   OR OBJECT_ID(N'omp.ConfigOverlayConfigurationFiles', N'U') IS NULL
BEGIN
    SELECT ArtifactConfigurationFileId,
           ArtifactId,
           RelativePath,
           FileContent,
           CAST(0 AS int) AS SourcePriority,
           UpdatedUtc AS SourceUpdatedUtc,
           CAST(NULL AS nvarchar(50)) AS SourceOverlayVersion,
           CAST(NULL AS nvarchar(20)) AS MergeMode,
           CAST(NULL AS nvarchar(50)) AS OverlayArtifactVersion
    FROM omp.ArtifactConfigurationFiles
    WHERE ArtifactId = @artifactId
      AND IsEnabled = 1
    ORDER BY RelativePath, SourcePriority, SourceUpdatedUtc, ArtifactConfigurationFileId;
    RETURN;
END;

-- ADR 0006: overlay.ArtifactVersion is no longer compared here. It is a minimum
-- version evaluated in C# with ArtifactVersionComparer, because SQL string
-- ordering cannot express numeric version order. The pin is returned as
-- OverlayArtifactVersion and filtered by the caller.


SELECT ArtifactConfigurationFileId,
       ArtifactId,
       RelativePath,
       FileContent,
       CAST(0 AS int) AS SourcePriority,
       UpdatedUtc AS SourceUpdatedUtc,
       CAST(NULL AS nvarchar(50)) AS SourceOverlayVersion,
       CAST(NULL AS nvarchar(20)) AS MergeMode,
       CAST(NULL AS nvarchar(50)) AS OverlayArtifactVersion
FROM omp.ArtifactConfigurationFiles
WHERE ArtifactId = @artifactId
  AND IsEnabled = 1

UNION ALL

SELECT overlayFile.ConfigOverlayConfigurationFileId AS ArtifactConfigurationFileId,
       @artifactId AS ArtifactId,
       overlayFile.RelativePath,
       overlayFile.FileContent,
       __SOURCE_PRIORITY__ AS SourcePriority,
       overlay.UpdatedUtc AS SourceUpdatedUtc,
       overlay.OverlayVersion AS SourceOverlayVersion,
       __MERGE_MODE__ AS MergeMode,
       overlay.ArtifactVersion AS OverlayArtifactVersion
FROM omp.ConfigOverlayDocuments overlay
INNER JOIN omp.ConfigOverlayConfigurationFiles overlayFile
    ON overlayFile.ConfigOverlayDocumentId = overlay.ConfigOverlayDocumentId
WHERE overlay.IsEnabled = 1
  AND overlayFile.IsEnabled = 1
  AND __HOST_MATCH__
  AND (overlay.ModuleKey IS NULL OR overlay.ModuleKey = @ModuleKey)
  AND (overlay.AppKey IS NULL OR overlay.AppKey = @AppKey)
  AND (overlay.PackageType IS NULL OR overlay.PackageType = @PackageType)
  AND (overlay.TargetName IS NULL OR overlay.TargetName = @TargetName)
ORDER BY RelativePath, SourcePriority, SourceUpdatedUtc, ArtifactConfigurationFileId;";

    /// <summary>The configuration-files query for a database with or without the ADR 0006 MergeMode column.</summary>
    internal static string BuildConfigurationFilesSql(bool hasMergeModeColumn)
        => BuildConfigurationFilesSql(hasMergeModeColumn, hasHostScopeColumn: false);

    /// <summary>
    /// Configuration-files query for a database with or without the HostScope
    /// column. Without it only exact-host rows match (legacy rows never
    /// broadcast). With it, AllHosts rows get priority 1 and host rows 2, so a
    /// host-specific overlay wins over an installation-wide one regardless of
    /// overlayVersion ordering.
    /// </summary>
    internal static string BuildConfigurationFilesSql(bool hasMergeModeColumn, bool hasHostScopeColumn)
        => ConfigurationFilesSqlTemplate
            .Replace(
                "__MERGE_MODE__",
                hasMergeModeColumn ? "overlayFile.MergeMode" : "CAST(NULL AS nvarchar(20))",
                StringComparison.Ordinal)
            .Replace(
                "__SOURCE_PRIORITY__",
                hasHostScopeColumn
                    ? "CASE WHEN COALESCE(overlay.HostScope, N'Host') = N'AllHosts' THEN 1 ELSE 2 END"
                    : "CAST(1 AS int)",
                StringComparison.Ordinal)
            .Replace(
                "__HOST_MATCH__",
                hasHostScopeColumn
                    ? "(COALESCE(overlay.HostScope, N'Host') = N'AllHosts' OR (COALESCE(overlay.HostScope, N'Host') = N'Host' AND overlay.HostKey = @hostKey))"
                    : "overlay.HostKey = @hostKey",
                StringComparison.Ordinal);

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> s_mergeModeMigrationAttempted = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Adds the ADR 0006 MergeMode column to an overlay file table that predates it and
    /// reports whether the column exists afterwards. The platform owns these tables
    /// (OMP-MODULE-SQL-CONFIG-OWNERSHIP forbids ALTER TABLE on them in module SQL, so the
    /// core setup script cannot migrate existing installations); the HostAgent does it once
    /// per process. A login without ALTER rights keeps working on the delivered schema.
    /// </summary>
    internal static async Task<bool> EnsureConfigOverlayMergeModeColumnAsync(SqlConnection conn, CancellationToken ct)
    {
        if (await ColumnExistsAsync(conn, "omp", "ConfigOverlayConfigurationFiles", "MergeMode", ct))
        {
            return true;
        }

        // One migration attempt per database and process: a login without ALTER rights must
        // not retry the DDL for every artifact on every cycle.
        var databaseKey = conn.DataSource + "|" + conn.Database;
        if (!s_mergeModeMigrationAttempted.TryAdd(databaseKey, true))
        {
            return false;
        }

        try
        {
            await using var alter = new SqlCommand(
                @"
IF OBJECT_ID(N'omp.ConfigOverlayConfigurationFiles', N'U') IS NOT NULL
   AND COL_LENGTH(N'omp.ConfigOverlayConfigurationFiles', N'MergeMode') IS NULL
BEGIN
    ALTER TABLE omp.ConfigOverlayConfigurationFiles ADD MergeMode nvarchar(20) NULL;
END;",
                conn);
            await alter.ExecuteNonQueryAsync(ct);
        }
        catch (SqlException)
        {
            // No ALTER permission or a concurrent migration: the query below runs without
            // the column, exactly as before ADR 0006, and the next process start retries.
            return false;
        }

        return await ColumnExistsAsync(conn, "omp", "ConfigOverlayConfigurationFiles", "MergeMode", ct);
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> s_hostScopeMigrationAttempted = new(StringComparer.OrdinalIgnoreCase);

    internal const string ConfigOverlayHostScopeUpgradeSql = OpenModulePlatform.ModuleDefinitions.PlatformConfigurationMigration.HostScopeMigrationSql;

    internal static Task<bool> EnsureConfigOverlayHostScopeColumnAsync(SqlConnection conn, CancellationToken ct)
        => EnsureConfigOverlayHostScopeColumnAsync(conn, null, ct);

    internal static async Task<bool> EnsureConfigOverlayHostScopeColumnAsync(SqlConnection conn, SqlTransaction? tx, CancellationToken ct)
    {
        var hasHostScopeColumn = await ColumnExistsAsync(conn, tx, "omp", "ConfigOverlayDocuments", "HostScope", ct);
        // A column-only upgrade must also repair the CHECK. Avoid DDL on a
        // fully upgraded database, and retain read compatibility without ALTER.
        const string checkSql = @"
SELECT 1 FROM sys.check_constraints
WHERE parent_object_id = OBJECT_ID(N'omp.ConfigOverlayDocuments')
  AND name = N'CK_omp_ConfigOverlayDocuments_HostScope'
  AND is_disabled = 0 AND is_not_trusted = 0;";
        await using var check = new SqlCommand(checkSql, conn, tx);
        if (hasHostScopeColumn && await check.ExecuteScalarAsync(ct) is not null)
        {
            return true;
        }

        // Transactional attempts must not be cached: their DDL can roll back.
        var databaseKey = conn.DataSource + "|" + conn.Database;
        if (tx is null && !s_hostScopeMigrationAttempted.TryAdd(databaseKey, true))
        {
            return hasHostScopeColumn;
        }

        try
        {
            await using var alter = new SqlCommand(
                ConfigOverlayHostScopeUpgradeSql,
                conn, tx);
            await alter.ExecuteNonQueryAsync(ct);
        }
        catch (SqlException)
        {
            // Existing HostScope readers still work if only CHECK repair was
            // denied; pre-column databases continue using exact-host fallback.
            return hasHostScopeColumn;
        }

        return await ColumnExistsAsync(conn, tx, "omp", "ConfigOverlayDocuments", "HostScope", ct);
    }

    public async Task<IReadOnlyList<ArtifactConfigurationFileDescriptor>> GetArtifactConfigurationFilesAsync(
        int artifactId,
        string hostKey,
        CancellationToken ct)
    {

        var candidates = new List<ResolvedConfigurationFile>();
        await using var conn = _db.Create();
        await conn.OpenAsync(ct);

        var artifactVersion = await GetArtifactVersionAsync(conn, artifactId, ct);
        var hasMergeModeColumn = await EnsureConfigOverlayMergeModeColumnAsync(conn, ct);
        var hasHostScopeColumn = await EnsureConfigOverlayHostScopeColumnAsync(conn, ct);
        var sql = BuildConfigurationFilesSql(hasMergeModeColumn, hasHostScopeColumn);

        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("@artifactId", artifactId);
        cmd.Parameters.AddWithValue("@hostKey", hostKey);

        await using var rdr = await cmd.ExecuteReaderAsync(ct);
        while (await rdr.ReadAsync(ct))
        {
            candidates.Add(new ResolvedConfigurationFile(
                new ArtifactConfigurationFileDescriptor
                {
                    ArtifactConfigurationFileId = rdr.GetInt32(0),
                    ArtifactId = rdr.GetInt32(1),
                    RelativePath = rdr.GetString(2),
                    FileContent = rdr.GetString(3)
                },
                rdr.GetInt32(4),
                rdr.GetDateTime(5),
                rdr.IsDBNull(6) ? null : rdr.GetString(6),
                rdr.IsDBNull(7) ? null : rdr.GetString(7),
                rdr.IsDBNull(8) ? null : rdr.GetString(8)));
        }

        return ResolveConfigurationFiles(candidates, artifactVersion);
    }

    /// <summary>
    /// Pure resolution of configuration-file rows (grouping, winner, layered content and
    /// whole-file overlay-ownership classification), split out of the SQL reader so fixture
    /// rows can prove it without a live database.
    /// </summary>
    internal static IReadOnlyList<ArtifactConfigurationFileDescriptor> ResolveConfigurationFiles(
        IReadOnlyList<ResolvedConfigurationFile> candidates,
        string? artifactVersion)
    {
        var rows = new Dictionary<string, List<ResolvedConfigurationFile>>(StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in candidates)
        {
            // ADR 0006: the overlay pin is a minimum artifact version. An overlay
            // pinned to 0.3.183 applies to 0.3.229 but not to 0.3.100.
            if (candidate.SourcePriority > 0
                && candidate.OverlayArtifactVersion is not null
                && ArtifactVersionComparer.Compare(artifactVersion, candidate.OverlayArtifactVersion) < 0)
            {
                continue;
            }

            // Group by canonical identity: './x' and 'x//y' are the same file as 'x/y'
            // to the writer, so they must compete as one row group, not two winners.
            var groupKey = CanonicalRelativePath.TryCanonicalize(candidate.Descriptor.RelativePath)
                ?? candidate.Descriptor.RelativePath;
            if (!rows.TryGetValue(groupKey, out var group))
            {
                group = [];
                rows[groupKey] = group;
            }

            group.Add(candidate);
        }

        // A relative path is owned by the artifact when any row supplying it has
        // SourcePriority 0 (the artifact base). Overlay rows merged onto such a base still
        // count as artifact-owned: the merged file is not a standalone overlay file.
        var artifactOwnedPaths = rows
            .Where(static pair => pair.Value.Any(static candidate => candidate.SourcePriority == 0))
            .Select(static pair => pair.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var resolved = new List<ArtifactConfigurationFileDescriptor>(rows.Count);
        foreach (var group in rows.Values)
        {
            var winner = group[0];
            for (var i = 1; i < group.Count; i++)
            {
                if (ConfigurationFileCandidateWins(group[i], winner))
                {
                    winner = group[i];
                }
            }

            // Layered merge/replace: apply overlay rows in precedence order
            // (artifact base, then AllHosts, then host-specific; within a scope
            // the highest overlayVersion last). A merge row deep-merges onto
            // the current content, a replace row discards it. This preserves
            // the single-overlay behavior and lets a host merge build on an
            // installation-wide merge instead of dropping it.
            if (winner.SourcePriority > 0)
            {
                var effectiveContent = ResolveLayeredConfigurationContent(group, winner);
                if (!string.Equals(effectiveContent, winner.Descriptor.FileContent, StringComparison.Ordinal))
                {
                    winner = winner with
                    {
                        Descriptor = new ArtifactConfigurationFileDescriptor
                        {
                            ArtifactConfigurationFileId = winner.Descriptor.ArtifactConfigurationFileId,
                            ArtifactId = winner.Descriptor.ArtifactId,
                            RelativePath = winner.Descriptor.RelativePath,
                            FileContent = effectiveContent
                        }
                    };
                }
            }

            resolved.Add(new ArtifactConfigurationFileDescriptor
            {
                ArtifactConfigurationFileId = winner.Descriptor.ArtifactConfigurationFileId,
                ArtifactId = winner.Descriptor.ArtifactId,
                RelativePath = winner.Descriptor.RelativePath,
                FileContent = winner.Descriptor.FileContent,
                IsOverlayOwnedWholeFile = IsOverlayOwnedWholeFile(
                    winner.SourcePriority,
                    winner.Descriptor.RelativePath,
                    artifactOwnedPaths)
            });
        }

        return resolved
            .OrderBy(static item => item.RelativePath, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Enabled config overlays that match every selector for this artifact except
    /// their <c>artifactVersion</c> minimum (ADR 0006): the overlay did not apply.
    /// Deployment surfaces these as diagnostic warnings so a version-skipped
    /// overlay is visible instead of silently falling back to artifact defaults.
    /// </summary>
    public async Task<IReadOnlyList<ConfigOverlayVersionSkip>> GetVersionSkippedConfigOverlaysAsync(
        int artifactId,
        string hostKey,
        CancellationToken ct)
    {
        const string sqlTemplate = @"
IF OBJECT_ID(N'omp.ConfigOverlayDocuments', N'U') IS NULL
BEGIN
    SELECT TOP (0)
        CAST(NULL AS nvarchar(200)) AS OverlayKey,
        CAST(NULL AS nvarchar(50)) AS OverlayVersion,
        CAST(NULL AS nvarchar(50)) AS ArtifactVersion;
    RETURN;
END;

DECLARE @ModuleKey nvarchar(100);
DECLARE @AppKey nvarchar(100);
DECLARE @PackageType nvarchar(50);
DECLARE @TargetName nvarchar(100);

SELECT @ModuleKey = m.ModuleKey,
       @AppKey = app.AppKey,
       @PackageType = ar.PackageType,
       @TargetName = ar.TargetName
FROM omp.Artifacts ar
INNER JOIN omp.Apps app ON app.AppId = ar.AppId
INNER JOIN omp.Modules m ON m.ModuleId = app.ModuleId
WHERE ar.ArtifactId = @artifactId;

SELECT DISTINCT
       overlay.OverlayKey,
       overlay.OverlayVersion,
       overlay.ArtifactVersion
FROM omp.ConfigOverlayDocuments overlay
WHERE overlay.IsEnabled = 1
  AND __HOST_MATCH__
  AND (overlay.ModuleKey IS NULL OR overlay.ModuleKey = @ModuleKey)
  AND (overlay.AppKey IS NULL OR overlay.AppKey = @AppKey)
  AND (overlay.PackageType IS NULL OR overlay.PackageType = @PackageType)
  AND (overlay.TargetName IS NULL OR overlay.TargetName = @TargetName)
  AND overlay.ArtifactVersion IS NOT NULL
ORDER BY overlay.OverlayKey, overlay.OverlayVersion;";

        var skips = new List<ConfigOverlayVersionSkip>();
        await using var conn = _db.Create();
        await conn.OpenAsync(ct);

        var artifactVersion = await GetArtifactVersionAsync(conn, artifactId, ct);
        var hasHostScopeColumn = await EnsureConfigOverlayHostScopeColumnAsync(conn, ct);
        var sql = sqlTemplate.Replace(
            "__HOST_MATCH__",
            hasHostScopeColumn
                ? "(COALESCE(overlay.HostScope, N'Host') = N'AllHosts' OR (COALESCE(overlay.HostScope, N'Host') = N'Host' AND overlay.HostKey = @hostKey))"
                : "overlay.HostKey = @hostKey",
            StringComparison.Ordinal);

        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("@artifactId", artifactId);
        cmd.Parameters.AddWithValue("@hostKey", hostKey);

        await using var rdr = await cmd.ExecuteReaderAsync(ct);
        while (await rdr.ReadAsync(ct))
        {
            var minimumArtifactVersion = rdr.GetString(2);
            if (ArtifactVersionComparer.Compare(artifactVersion, minimumArtifactVersion) >= 0)
            {
                continue;
            }

            skips.Add(new ConfigOverlayVersionSkip(
                rdr.GetString(0),
                rdr.GetString(1),
                minimumArtifactVersion));
        }

        return skips;
    }

    private async Task<string?> GetArtifactVersionAsync(SqlConnection conn, int artifactId, CancellationToken ct)
    {
        const string sql = @"
SELECT ar.Version
FROM omp.Artifacts ar
WHERE ar.ArtifactId = @artifactId;";

        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("@artifactId", artifactId);
        return (await cmd.ExecuteScalarAsync(ct)) as string;
    }

    /// <summary>
    /// A resolved configuration file is overlay-owned as a whole when an overlay row supplied it
    /// and the artifact owns no file at the same relative path. Such a file stands alone on disk,
    /// so when the overlay stops supplying it the already-applied fast path must reconcile
    /// (remove) it instead of leaving it behind. A path the artifact owns -- including one an
    /// overlay merged into -- is never overlay-owned; the built-in appsettings.json is likewise
    /// excluded because it is constructed later without this flag.
    /// </summary>
    internal static bool IsOverlayOwnedWholeFile(
        int sourcePriority,
        string relativePath,
        IReadOnlySet<string> artifactOwnedPaths)
        => sourcePriority > 0
            && !artifactOwnedPaths.Any(owned => CanonicalRelativePath.AreEqual(owned, relativePath));

    /// <summary>
    /// Deterministic winner selection when several rows supply the same relative path:
    /// source priority first (overlays beat artifact defaults), then OverlayVersion
    /// (highest version wins, compared with <see cref="ArtifactVersionComparer"/>),
    /// then UpdatedUtc, and finally the row id so the outcome never depends on read order.
    /// </summary>
    internal static bool ConfigurationFileCandidateWins(
        ResolvedConfigurationFile candidate,
        ResolvedConfigurationFile existing)
    {
        if (candidate.SourcePriority != existing.SourcePriority)
        {
            return candidate.SourcePriority > existing.SourcePriority;
        }

        var versionCompare = ArtifactVersionComparer.Compare(candidate.OverlayVersion, existing.OverlayVersion);
        if (versionCompare != 0)
        {
            return versionCompare > 0;
        }

        if (candidate.SourceUpdatedUtc != existing.SourceUpdatedUtc)
        {
            return candidate.SourceUpdatedUtc > existing.SourceUpdatedUtc;
        }

        return candidate.Descriptor.ArtifactConfigurationFileId > existing.Descriptor.ArtifactConfigurationFileId;
    }

    internal static string ResolveLayeredConfigurationContent(
        List<ResolvedConfigurationFile> group,
        ResolvedConfigurationFile winner)
    {
        // One winner per scope level: competing versions of the same overlay
        // are versions, not layers, so only the scope winner is applied.
        var ordered = group
            .GroupBy(static row => row.SourcePriority)
            .Select(static scopeGroup =>
            {
                var scopeWinner = scopeGroup.First();
                foreach (var candidate in scopeGroup.Skip(1))
                {
                    if (ConfigurationFileCandidateWins(candidate, scopeWinner))
                    {
                        scopeWinner = candidate;
                    }
                }

                return scopeWinner;
            })
            .OrderBy(static row => row.SourcePriority)
            .ToList();

        string? current = null;
        foreach (var row in ordered)
        {
            if (row.SourcePriority == 0)
            {
                current = row.Descriptor.FileContent;
                continue;
            }

            if (current is not null
                && ArtifactConfigurationFileWriter.ShouldMergeOverlayConfiguration(row.MergeMode, row.Descriptor.RelativePath))
            {
                current = ArtifactConfigurationFileWriter.MergeOverlayJsonConfiguration(
                    current,
                    row.Descriptor.FileContent,
                    row.Descriptor.RelativePath);
            }
            else
            {
                current = row.Descriptor.FileContent;
            }
        }

        return current ?? winner.Descriptor.FileContent;
    }

    internal sealed record ResolvedConfigurationFile(
        ArtifactConfigurationFileDescriptor Descriptor,
        int SourcePriority,
        DateTime SourceUpdatedUtc,
        string? OverlayVersion,
        string? MergeMode,
        string? OverlayArtifactVersion);

    public async Task<IReadOnlyList<string>> GetRequiredConfigRootSectionsAsync(
        int artifactId,
        CancellationToken ct)
    {
        const string sql = @"
SELECT app.AppKey,
       ar.PackageType,
       ar.TargetName,
       m.ModuleKey,
       (SELECT TOP 1 d.DefinitionJson
        FROM omp.ModuleDefinitionDocuments d
        WHERE d.ModuleKey = m.ModuleKey
          AND d.IsApplied = 1
        ORDER BY d.AppliedUtc DESC, d.UpdatedUtc DESC, d.ModuleDefinitionDocumentId DESC) AS DefinitionJson
FROM omp.Artifacts ar
INNER JOIN omp.Apps app ON app.AppId = ar.AppId
INNER JOIN omp.Modules m ON m.ModuleId = app.ModuleId
WHERE ar.ArtifactId = @artifactId;";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        Add(cmd, "@artifactId", artifactId);
        await using var rdr = await cmd.ExecuteReaderAsync(ct);
        if (!await rdr.ReadAsync(ct))
        {
            return [];
        }

        var appKey = rdr.GetString(0);
        var packageType = rdr.GetString(1);
        var targetName = rdr.IsDBNull(2) ? null : rdr.GetString(2);
        var definitionJson = rdr.IsDBNull(4) ? null : rdr.GetString(4);

        if (string.IsNullOrWhiteSpace(definitionJson))
        {
            return [];
        }

        return ReadRequiredRootSections(definitionJson, appKey, packageType, targetName);
    }

    public async Task<IReadOnlyList<ArtifactDescriptor>> GetDesiredArtifactsAsync(
        string hostKey,
        bool includeAppInstanceArtifacts,
        bool includeExplicitRequirements,
        int maxArtifacts,
        CancellationToken ct)
    {
        const string sql = @"
DECLARE @hostId uniqueidentifier;

SELECT @hostId = HostId
FROM omp.Hosts
WHERE HostKey = @hostKey
  AND IsEnabled = 1;

IF @hostId IS NULL
BEGIN
    SELECT TOP (0)
        CAST(NULL AS uniqueidentifier) AS HostId,
        CAST(NULL AS int) AS ArtifactId,
        CAST(NULL AS nvarchar(50)) AS Version,
        CAST(NULL AS nvarchar(50)) AS PackageType,
        CAST(NULL AS nvarchar(100)) AS TargetName,
        CAST(NULL AS nvarchar(400)) AS RelativePath,
        CAST(NULL AS nvarchar(128)) AS Sha256,
        CAST(NULL AS nvarchar(200)) AS RequirementKey,
        CAST(NULL AS nvarchar(500)) AS DesiredLocalPath;
    RETURN;
END;

WITH Desired AS
(
    SELECT
        @hostId AS HostId,
        ar.ArtifactId,
        ar.Version,
        ar.PackageType,
        ar.TargetName,
        ar.RelativePath,
        ar.Sha256,
        CONCAT(N'appinstance:', CONVERT(nvarchar(36), ai.AppInstanceId)) AS RequirementKey,
        CAST(NULL AS nvarchar(500)) AS DesiredLocalPath
    FROM omp.AppInstances ai
    INNER JOIN omp.Artifacts ar ON ar.ArtifactId = ai.ArtifactId
    WHERE @includeAppInstanceArtifacts = 1
      -- Host-neutral app instances are provisioned on every enabled host while
      -- host-role app instances are provisioned only on hosts with that role.
      -- Both remain one logical app entry in Portal.
      AND
      (
          ai.HostId = @hostId
          OR (ai.HostId IS NULL AND ai.TargetHostTemplateId IS NULL)
          OR
          (
              ai.HostId IS NULL
              AND ai.TargetHostTemplateId IS NOT NULL
              AND EXISTS
              (
                  SELECT 1
                  FROM omp.HostDeploymentAssignments hda
                  WHERE hda.HostId = @hostId
                    AND hda.HostTemplateId = ai.TargetHostTemplateId
                    AND hda.IsActive = 1
              )
          )
      )
      AND ai.IsEnabled = 1
      AND ai.IsAllowed = 1
      AND ar.IsEnabled = 1
      AND ar.RelativePath IS NOT NULL
      AND LTRIM(RTRIM(ar.RelativePath)) <> N''

    UNION ALL

    SELECT
        CASE
            WHEN wi.HostId IS NOT NULL THEN wi.HostId
            WHEN ai.HostId IS NOT NULL THEN ai.HostId
            ELSE @hostId
        END AS HostId,
        ar.ArtifactId,
        ar.Version,
        ar.PackageType,
        ar.TargetName,
        ar.RelativePath,
        ar.Sha256,
        CONCAT(N'workerinstance:', CONVERT(nvarchar(36), wi.WorkerInstanceId)) AS RequirementKey,
        CAST(NULL AS nvarchar(500)) AS DesiredLocalPath
    FROM omp.WorkerInstances wi
    INNER JOIN omp.AppInstances ai ON ai.AppInstanceId = wi.AppInstanceId
    INNER JOIN omp.Artifacts ar ON ar.ArtifactId = COALESCE(wi.ArtifactId, ai.ArtifactId)
    WHERE @includeAppInstanceArtifacts = 1
      AND
      (
          wi.HostId = @hostId
          OR (wi.HostId IS NULL AND ai.HostId = @hostId)
          OR
          (
              wi.HostId IS NULL
              AND ai.HostId IS NULL
              AND ai.TargetHostTemplateId IS NOT NULL
              AND EXISTS
              (
                  SELECT 1
                  FROM omp.HostDeploymentAssignments hda
                  WHERE hda.HostId = @hostId
                    AND hda.HostTemplateId = ai.TargetHostTemplateId
                    AND hda.IsActive = 1
              )
          )
      )
      AND ai.IsEnabled = 1
      AND ai.IsAllowed = 1
      AND wi.IsEnabled = 1
      AND wi.IsAllowed = 1
      AND ar.IsEnabled = 1
      AND ar.RelativePath IS NOT NULL
      AND LTRIM(RTRIM(ar.RelativePath)) <> N''

    UNION ALL

    SELECT
        har.HostId,
        ar.ArtifactId,
        ar.Version,
        ar.PackageType,
        ar.TargetName,
        ar.RelativePath,
        ar.Sha256,
        har.RequirementKey,
        har.DesiredLocalPath
    FROM omp.HostArtifactRequirements har
    INNER JOIN omp.Artifacts ar ON ar.ArtifactId = har.ArtifactId
    WHERE @includeExplicitRequirements = 1
      AND har.HostId = @hostId
      AND har.IsEnabled = 1
      AND ar.IsEnabled = 1
      AND ar.RelativePath IS NOT NULL
      AND LTRIM(RTRIM(ar.RelativePath)) <> N''
)
-- Group by DesiredLocalPath too: two requirements for the same artifact with
-- DIFFERENT desired local paths are two distinct provisioning targets, so
-- MIN(DesiredLocalPath) silently dropped the second and it never converged
-- (R3-D9). Each distinct target now gets its own row.
, Grouped AS
(
    SELECT
        HostId,
        ArtifactId,
        Version,
        PackageType,
        TargetName,
        RelativePath,
        Sha256,
        MIN(RequirementKey) AS RequirementKey,
        DesiredLocalPath
    FROM Desired
    GROUP BY HostId, ArtifactId, Version, PackageType, TargetName, RelativePath, Sha256, DesiredLocalPath
)
-- The page is chosen in rotation order: rows after the previous page's last
-- (ArtifactId, DesiredLocalPath) first, then the wrapped head. A fixed order
-- with TOP excluded the same tail every cycle, so it never provisioned.
, Ranked AS
(
    SELECT
        *,
        ROW_NUMBER() OVER
        (
            ORDER BY
                CASE
                    WHEN @hasRotationCursor = 1
                         AND (ArtifactId < @rotationArtifactId
                              OR (ArtifactId = @rotationArtifactId
                                  AND ISNULL(DesiredLocalPath, N'') <= @rotationDesiredLocalPath))
                        THEN 1
                    ELSE 0
                END,
                ArtifactId,
                ISNULL(DesiredLocalPath, N'')
        ) AS RotationRank
    FROM Grouped
)
SELECT
    HostId,
    ArtifactId,
    Version,
    PackageType,
    TargetName,
    RelativePath,
    Sha256,
    RequirementKey,
    DesiredLocalPath,
    RotationRank
FROM
(
    SELECT TOP (@maxArtifacts) *
    FROM Ranked
    ORDER BY RotationRank
) page
ORDER BY PackageType, TargetName, Version, ArtifactId;";

        var result = new List<ArtifactDescriptor>();

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("@hostKey", hostKey);
        cmd.Parameters.AddWithValue("@includeAppInstanceArtifacts", includeAppInstanceArtifacts);
        cmd.Parameters.AddWithValue("@includeExplicitRequirements", includeExplicitRequirements);
        cmd.Parameters.AddWithValue("@maxArtifacts", maxArtifacts);
        var rotationKey = $"{hostKey}|{includeAppInstanceArtifacts}|{includeExplicitRequirements}";
        _desiredArtifactRotation.TryGetValue(rotationKey, out var rotationCursor);
        cmd.Parameters.AddWithValue("@hasRotationCursor", rotationCursor is not null);
        cmd.Parameters.AddWithValue("@rotationArtifactId", rotationCursor?.ArtifactId ?? 0);
        cmd.Parameters.Add("@rotationDesiredLocalPath", SqlDbType.NVarChar, 500).Value =
            rotationCursor?.DesiredLocalPath ?? string.Empty;

        DesiredArtifactRotationCursor? lastInPage = null;
        long lastRank = 0;
        await using var rdr = await cmd.ExecuteReaderAsync(ct);
        while (await rdr.ReadAsync(ct))
        {
            var descriptor = new ArtifactDescriptor
            {
                HostId = rdr.GetGuid(0),
                ArtifactId = rdr.GetInt32(1),
                Version = rdr.GetString(2),
                PackageType = rdr.GetString(3),
                TargetName = rdr.IsDBNull(4) ? null : rdr.GetString(4),
                RelativePath = rdr.IsDBNull(5) ? null : rdr.GetString(5),
                Sha256 = rdr.IsDBNull(6) ? null : rdr.GetString(6),
                RequirementKey = rdr.IsDBNull(7) ? string.Empty : rdr.GetString(7),
                DesiredLocalPath = rdr.IsDBNull(8) ? null : rdr.GetString(8)
            };
            result.Add(descriptor);

            var rank = rdr.GetInt64(9);
            if (rank > lastRank)
            {
                lastRank = rank;
                lastInPage = new DesiredArtifactRotationCursor(descriptor.ArtifactId, descriptor.DesiredLocalPath ?? string.Empty);
            }
        }

        // A full page may have left rows out: the next call starts after its last row. A
        // short page held everything, so the next call starts from the beginning again.
        if (maxArtifacts > 0 && result.Count >= maxArtifacts && lastInPage is not null)
        {
            _desiredArtifactRotation[rotationKey] = lastInPage;
        }
        else
        {
            _desiredArtifactRotation.TryRemove(rotationKey, out _);
        }

        return result;
    }

    /// <summary>
    /// Where the previous capped <see cref="GetDesiredArtifactsAsync" /> page ended, per host
    /// and query shape. In memory on purpose: a restart starts from the beginning, which
    /// costs one cycle of rotation and nothing else. The repository is a singleton in the
    /// HostAgent container, so the cursor lives as long as the engine loop that reads it.
    /// </summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DesiredArtifactRotationCursor> _desiredArtifactRotation =
        new(StringComparer.OrdinalIgnoreCase);

    private sealed record DesiredArtifactRotationCursor(int ArtifactId, string DesiredLocalPath);

    public async Task<IReadOnlyList<DeploySetConsistencyCheckResult>> GetDeploySetConsistencyResultsAsync(
        string hostKey,
        IReadOnlyList<int> artifactIds,
        CancellationToken ct)
    {
        if (artifactIds.Count == 0)
        {
            return [];
        }

        const string sql = @"
DECLARE @hostId uniqueidentifier;

SELECT @hostId = HostId
FROM omp.Hosts
WHERE HostKey = @hostKey
  AND IsEnabled = 1;

IF @hostId IS NULL
BEGIN
    SELECT TOP (0)
        CAST(NULL AS uniqueidentifier) AS ModuleInstanceId,
        CAST(NULL AS nvarchar(100)) AS ModuleInstanceKey,
        CAST(NULL AS nvarchar(100)) AS ModuleKey,
        CAST(NULL AS nvarchar(100)) AS SetKey,
        CAST(NULL AS nvarchar(100)) AS VersionMatchRule,
        CAST(NULL AS nvarchar(100)) AS AppKey,
        CAST(NULL AS nvarchar(50)) AS PackageType,
        CAST(NULL AS nvarchar(100)) AS TargetName,
        CAST(NULL AS nvarchar(50)) AS Version,
        CAST(NULL AS int) AS ArtifactId;
    RETURN;
END;

DECLARE @DesiredArtifactIds TABLE (ArtifactId int PRIMARY KEY);
INSERT INTO @DesiredArtifactIds (ArtifactId)
SELECT DISTINCT TRY_CONVERT(int, value)
FROM STRING_SPLIT(@artifactIds, ',')
WHERE TRY_CONVERT(int, value) IS NOT NULL;

WITH DesiredAppInstances AS
(
    SELECT
        ai.ModuleInstanceId,
        ai.AppInstanceId,
        ai.AppId,
        ar.ArtifactId,
        ar.Version,
        ar.PackageType,
        ar.TargetName,
        app.AppKey
    FROM omp.AppInstances ai
    INNER JOIN omp.Artifacts ar ON ar.ArtifactId = ai.ArtifactId
    INNER JOIN omp.Apps app ON app.AppId = ai.AppId
    WHERE ai.ArtifactId IN (SELECT ArtifactId FROM @DesiredArtifactIds)
      AND ai.IsEnabled = 1
      AND ai.IsAllowed = 1
      AND
      (
          ai.HostId = @hostId
          OR (ai.HostId IS NULL AND ai.TargetHostTemplateId IS NULL)
          OR
          (
              ai.HostId IS NULL
              AND ai.TargetHostTemplateId IS NOT NULL
              AND EXISTS
              (
                  SELECT 1
                  FROM omp.HostDeploymentAssignments hda
                  WHERE hda.HostId = @hostId
                    AND hda.HostTemplateId = ai.TargetHostTemplateId
                    AND hda.IsActive = 1
              )
          )
      )

    UNION ALL

    SELECT
        ai.ModuleInstanceId,
        ai.AppInstanceId,
        ai.AppId,
        ar.ArtifactId,
        ar.Version,
        ar.PackageType,
        ar.TargetName,
        app.AppKey
    FROM omp.WorkerInstances wi
    INNER JOIN omp.AppInstances ai ON ai.AppInstanceId = wi.AppInstanceId
    INNER JOIN omp.Artifacts ar ON ar.ArtifactId = COALESCE(wi.ArtifactId, ai.ArtifactId)
    INNER JOIN omp.Apps app ON app.AppId = ai.AppId
    WHERE COALESCE(wi.ArtifactId, ai.ArtifactId) IN (SELECT ArtifactId FROM @DesiredArtifactIds)
      AND ai.IsEnabled = 1
      AND ai.IsAllowed = 1
      AND wi.IsEnabled = 1
      AND wi.IsAllowed = 1
      AND
      (
          wi.HostId = @hostId
          OR (wi.HostId IS NULL AND ai.HostId = @hostId)
          OR
          (
              wi.HostId IS NULL
              AND ai.HostId IS NULL
              AND ai.TargetHostTemplateId IS NOT NULL
              AND EXISTS
              (
                  SELECT 1
                  FROM omp.HostDeploymentAssignments hda
                  WHERE hda.HostId = @hostId
                    AND hda.HostTemplateId = ai.TargetHostTemplateId
                    AND hda.IsActive = 1
              )
          )
      )
),
AppliedDefinitions AS
(
    SELECT
        m.ModuleKey,
        mi.ModuleInstanceId,
        mi.ModuleInstanceKey,
        (
            SELECT TOP 1 d.ModuleDefinitionDocumentId
            FROM omp.ModuleDefinitionDocuments d
            WHERE d.ModuleKey = m.ModuleKey
              AND d.IsApplied = 1
            ORDER BY d.AppliedUtc DESC, d.UpdatedUtc DESC, d.ModuleDefinitionDocumentId DESC
        ) AS ModuleDefinitionDocumentId
    FROM omp.ModuleInstances mi
    INNER JOIN omp.Modules m ON m.ModuleId = mi.ModuleId
    WHERE mi.ModuleInstanceId IN (SELECT DISTINCT ModuleInstanceId FROM DesiredAppInstances)
)
SELECT
    ad.ModuleInstanceId,
    ad.ModuleInstanceKey,
    ad.ModuleKey,
    sets.SetKey,
    sets.VersionMatchRule,
    members.AppKey,
    members.PackageType,
    members.TargetName,
    dai.Version,
    dai.ArtifactId
FROM AppliedDefinitions ad
INNER JOIN omp.ModuleDefinitionDocuments mdd ON mdd.ModuleDefinitionDocumentId = ad.ModuleDefinitionDocumentId
INNER JOIN omp.ModuleDefinitionConsistentArtifactSets sets ON sets.ModuleDefinitionDocumentId = mdd.ModuleDefinitionDocumentId
INNER JOIN omp.ModuleDefinitionConsistentArtifactSetMembers members ON members.ModuleDefinitionConsistentArtifactSetId = sets.ModuleDefinitionConsistentArtifactSetId
LEFT JOIN DesiredAppInstances dai
    ON dai.ModuleInstanceId = ad.ModuleInstanceId
    AND dai.AppKey = members.AppKey
    AND dai.PackageType = members.PackageType
    AND (members.TargetName IS NULL OR dai.TargetName = members.TargetName)
ORDER BY ad.ModuleInstanceId, sets.SetKey, members.AppKey, members.PackageType, members.TargetName;";

        var artifactIdList = string.Join(",", artifactIds);
        var rows = new List<DeploySetConsistencyRow>();

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("@hostKey", hostKey);
        cmd.Parameters.AddWithValue("@artifactIds", artifactIdList);

        await using var rdr = await cmd.ExecuteReaderAsync(ct);
        while (await rdr.ReadAsync(ct))
        {
            rows.Add(new DeploySetConsistencyRow
            {
                ModuleInstanceId = rdr.GetGuid(0),
                ModuleInstanceKey = rdr.GetString(1),
                ModuleKey = rdr.GetString(2),
                SetKey = rdr.GetString(3),
                VersionMatchRule = rdr.GetString(4),
                AppKey = rdr.GetString(5),
                PackageType = rdr.GetString(6),
                TargetName = rdr.IsDBNull(7) ? null : rdr.GetString(7),
                Version = rdr.IsDBNull(8) ? null : rdr.GetString(8),
                ArtifactId = rdr.IsDBNull(9) ? null : rdr.GetInt32(9)
            });
        }

        return BuildConsistencyResults(rows);
    }

    private static IReadOnlyList<DeploySetConsistencyCheckResult> BuildConsistencyResults(IReadOnlyList<DeploySetConsistencyRow> rows)
    {
        var results = new List<DeploySetConsistencyCheckResult>();
        foreach (var group in rows.GroupBy(r => new { r.ModuleInstanceId, r.SetKey }))
        {
            var first = group.First();
            var matched = group.Where(r => r.Version is not null).ToList();
            var total = group.Count();

            bool isConsistent;
            string? expectedVersion = null;
            string? actualVersions = null;

            if (matched.Count == 0)
            {
                isConsistent = true;
            }
            else
            {
                var versions = matched
                    .Select(r => r.Version!)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                isConsistent = versions.Count <= 1;
                expectedVersion = versions.FirstOrDefault();
                actualVersions = string.Join(", ", matched
                    .Select(r => $"{r.AppKey}/{r.PackageType}{(r.TargetName is null ? "" : $"/{r.TargetName}")}={r.Version}")
                    .Distinct()
                    .OrderBy(v => v, StringComparer.OrdinalIgnoreCase));
            }

            results.Add(new DeploySetConsistencyCheckResult(
                first.ModuleInstanceId,
                first.ModuleInstanceKey,
                first.ModuleKey,
                first.SetKey,
                isConsistent,
                expectedVersion,
                actualVersions,
                matched.Count,
                total));
        }

        return results;
    }

    private sealed class DeploySetConsistencyRow
    {
        public Guid ModuleInstanceId { get; init; }

        public string ModuleInstanceKey { get; init; } = string.Empty;

        public string ModuleKey { get; init; } = string.Empty;

        public string SetKey { get; init; } = string.Empty;

        public string VersionMatchRule { get; init; } = string.Empty;

        public string AppKey { get; init; } = string.Empty;

        public string PackageType { get; init; } = string.Empty;

        public string? TargetName { get; init; }

        public string? Version { get; init; }

        public int? ArtifactId { get; init; }
    }

    public async Task<IReadOnlyList<WebAppDeploymentDescriptor>> GetDesiredWebAppDeploymentsAsync(
        string hostKey,
        int maxDeployments,
        CancellationToken ct)
    {
        const string sql = @"
DECLARE @hostId uniqueidentifier;

SELECT @hostId = HostId
FROM omp.Hosts
WHERE HostKey = @hostKey
  AND IsEnabled = 1;

IF @hostId IS NULL
BEGIN
    SELECT TOP (0)
        CAST(NULL AS uniqueidentifier) AS HostId,
        CAST(NULL AS nvarchar(128)) AS HostKey,
        CAST(NULL AS uniqueidentifier) AS AppInstanceId,
        CAST(NULL AS nvarchar(100)) AS AppInstanceKey,
        CAST(NULL AS nvarchar(200)) AS DisplayName,
        CAST(NULL AS nvarchar(256)) AS RoutePath,
        CAST(NULL AS nvarchar(500)) AS InstallPath,
        CAST(NULL AS nvarchar(150)) AS InstallationName,
        CAST(NULL AS int) AS ArtifactId,
        CAST(NULL AS nvarchar(50)) AS Version,
        CAST(NULL AS nvarchar(100)) AS TargetName,
        CAST(NULL AS nvarchar(500)) AS SourceLocalPath,
        CAST(NULL AS nvarchar(128)) AS ContentSha256,
        CAST(NULL AS int) AS DeployedArtifactId,
        CAST(NULL AS tinyint) AS DeploymentState,
        CAST(NULL AS nvarchar(500)) AS DeployedSourceLocalPath,
        CAST(NULL AS nvarchar(500)) AS DeployedTargetPath,
        CAST(NULL AS nvarchar(200)) AS DeployedRuntimeName,
        CAST(NULL AS nvarchar(100)) AS ModuleInstanceKey,
        CAST(NULL AS nvarchar(128)) AS DeployedContentSha256;
    RETURN;
END;

SELECT TOP (@maxDeployments)
    @hostId AS HostId,
    @hostKey AS HostKey,
    ai.AppInstanceId,
    ai.AppInstanceKey,
    ai.DisplayName,
    ai.RoutePath,
    ai.InstallPath,
    ai.InstallationName,
    ar.ArtifactId,
    ar.Version,
    ar.TargetName,
    has.LocalPath AS SourceLocalPath,
    has.ContentSha256,
    hds.ArtifactId AS DeployedArtifactId,
    hds.DeploymentState,
    hds.SourceLocalPath AS DeployedSourceLocalPath,
    hds.TargetPath AS DeployedTargetPath,
    hds.RuntimeName AS DeployedRuntimeName,
    mi.ModuleInstanceKey,
    hds.ContentSha256 AS DeployedContentSha256,
    (SELECT AppKey FROM omp.Apps WHERE AppId = ar.AppId) AS AppKey
FROM omp.AppInstances ai
INNER JOIN omp.ModuleInstances mi ON mi.ModuleInstanceId = ai.ModuleInstanceId
INNER JOIN omp.Artifacts ar ON ar.ArtifactId = ai.ArtifactId
INNER JOIN omp.HostArtifactStates has
    ON has.HostId = @hostId
   AND has.ArtifactId = ar.ArtifactId
LEFT JOIN omp.HostAppDeploymentStates hds
    ON hds.HostId = @hostId
   AND hds.AppInstanceId = ai.AppInstanceId
-- Host-neutral web apps are still applied per host through
-- HostAppDeploymentStates(HostId, AppInstanceId).
WHERE
  (
      ai.HostId = @hostId
      OR (ai.HostId IS NULL AND ai.TargetHostTemplateId IS NULL)
      OR
      (
          ai.HostId IS NULL
          AND ai.TargetHostTemplateId IS NOT NULL
          AND EXISTS
          (
              SELECT 1
              FROM omp.HostDeploymentAssignments hda
              WHERE hda.HostId = @hostId
                AND hda.HostTemplateId = ai.TargetHostTemplateId
                AND hda.IsActive = 1
          )
      )
  )
  AND ai.IsEnabled = 1
  AND ai.IsAllowed = 1
  AND ai.DesiredState = 1
  AND ar.IsEnabled = 1
  AND ar.PackageType = N'web-app'
  AND has.ProvisioningState = @succeededState
  AND has.LocalPath IS NOT NULL
  AND LTRIM(RTRIM(has.LocalPath)) <> N''
ORDER BY ai.SortOrder, ai.AppInstanceKey;";

        var result = new List<WebAppDeploymentDescriptor>();

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("@hostKey", hostKey);
        cmd.Parameters.AddWithValue("@maxDeployments", maxDeployments);
        cmd.Parameters.AddWithValue("@succeededState", ArtifactProvisioningState.Succeeded);

        await using var rdr = await cmd.ExecuteReaderAsync(ct);
        while (await rdr.ReadAsync(ct))
        {
            result.Add(new WebAppDeploymentDescriptor
            {
                HostId = rdr.GetGuid(0),
                HostKey = rdr.GetString(1),
                AppInstanceId = rdr.GetGuid(2),
                AppInstanceKey = rdr.GetString(3),
                DisplayName = rdr.GetString(4),
                RoutePath = rdr.IsDBNull(5) ? null : rdr.GetString(5),
                InstallPath = rdr.IsDBNull(6) ? null : rdr.GetString(6),
                InstallationName = rdr.IsDBNull(7) ? null : rdr.GetString(7),
                ArtifactId = rdr.GetInt32(8),
                Version = rdr.GetString(9),
                TargetName = rdr.IsDBNull(10) ? null : rdr.GetString(10),
                SourceLocalPath = rdr.GetString(11),
                ContentSha256 = rdr.IsDBNull(12) ? null : rdr.GetString(12),
                DeployedArtifactId = rdr.IsDBNull(13) ? null : rdr.GetInt32(13),
                DeploymentState = rdr.IsDBNull(14) ? null : rdr.GetByte(14),
                DeployedSourceLocalPath = rdr.IsDBNull(15) ? null : rdr.GetString(15),
                DeployedTargetPath = rdr.IsDBNull(16) ? null : rdr.GetString(16),
                DeployedRuntimeName = rdr.IsDBNull(17) ? null : rdr.GetString(17),
                ModuleInstanceKey = rdr.GetString(18),
                AppKey = rdr.GetString(20),
                DeployedContentSha256 = rdr.IsDBNull(19) ? null : rdr.GetString(19)
            });
        }

        return result;
    }

    public Task<IReadOnlyList<DeploymentRuntimeRecoveryCandidate>> GetWebAppDeploymentRecoveryCandidatesAsync(
        string hostKey,
        CancellationToken ct)
        => GetDeploymentRuntimeRecoveryCandidatesAsync(hostKey, "web-app", ct);

    public async Task<IReadOnlyList<ServiceAppDeploymentDescriptor>> GetDesiredServiceAppDeploymentsAsync(
        string hostKey,
        int maxDeployments,
        CancellationToken ct)
    {
        const string sql = @"
DECLARE @hostId uniqueidentifier;

SELECT @hostId = HostId
FROM omp.Hosts
WHERE HostKey = @hostKey
  AND IsEnabled = 1;

IF @hostId IS NULL
BEGIN
    SELECT TOP (0)
        CAST(NULL AS uniqueidentifier) AS HostId,
        CAST(NULL AS nvarchar(128)) AS HostKey,
        CAST(NULL AS uniqueidentifier) AS AppInstanceId,
        CAST(NULL AS nvarchar(100)) AS AppInstanceKey,
        CAST(NULL AS nvarchar(200)) AS DisplayName,
        CAST(NULL AS nvarchar(1000)) AS Description,
        CAST(NULL AS nvarchar(500)) AS InstallPath,
        CAST(NULL AS nvarchar(150)) AS InstallationName,
        CAST(NULL AS int) AS ArtifactId,
        CAST(NULL AS nvarchar(50)) AS Version,
        CAST(NULL AS nvarchar(100)) AS TargetName,
        CAST(NULL AS nvarchar(500)) AS SourceLocalPath,
        CAST(NULL AS nvarchar(128)) AS ContentSha256,
        CAST(NULL AS int) AS DeployedArtifactId,
        CAST(NULL AS tinyint) AS DeploymentState,
        CAST(NULL AS nvarchar(500)) AS DeployedSourceLocalPath,
        CAST(NULL AS nvarchar(500)) AS DeployedTargetPath,
        CAST(NULL AS nvarchar(200)) AS DeployedRuntimeName,
        CAST(NULL AS datetime2(3)) AS IdentityRepairRequestedUtc,
        CAST(NULL AS nvarchar(256)) AS IdentityRepairRequestedBy,
        CAST(NULL AS nvarchar(100)) AS ModuleInstanceKey,
        CAST(NULL AS nvarchar(128)) AS DeployedContentSha256;
    RETURN;
END;

SELECT TOP (@maxDeployments)
    @hostId AS HostId,
    @hostKey AS HostKey,
    ai.AppInstanceId,
    ai.AppInstanceKey,
    ai.DisplayName,
    ai.Description,
    ai.InstallPath,
    ai.InstallationName,
    ar.ArtifactId,
    ar.Version,
    ar.TargetName,
    has.LocalPath AS SourceLocalPath,
    has.ContentSha256,
    hds.ArtifactId AS DeployedArtifactId,
    hds.DeploymentState,
    hds.SourceLocalPath AS DeployedSourceLocalPath,
    hds.TargetPath AS DeployedTargetPath,
    hds.RuntimeName AS DeployedRuntimeName,
    hds.IdentityRepairRequestedUtc,
    hds.IdentityRepairRequestedBy,
    mi.ModuleInstanceKey,
    hds.ContentSha256 AS DeployedContentSha256,
    (SELECT AppKey FROM omp.Apps WHERE AppId = ar.AppId) AS AppKey
FROM omp.AppInstances ai
INNER JOIN omp.ModuleInstances mi ON mi.ModuleInstanceId = ai.ModuleInstanceId
INNER JOIN omp.Artifacts ar ON ar.ArtifactId = ai.ArtifactId
INNER JOIN omp.HostArtifactStates has
    ON has.HostId = @hostId
   AND has.ArtifactId = ar.ArtifactId
LEFT JOIN omp.HostAppDeploymentStates hds
    ON hds.HostId = @hostId
   AND hds.AppInstanceId = ai.AppInstanceId
WHERE
  (
      ai.HostId = @hostId
      OR
      (
          ai.HostId IS NULL
          AND ai.TargetHostTemplateId IS NOT NULL
          AND EXISTS
          (
              SELECT 1
              FROM omp.HostDeploymentAssignments hda
              WHERE hda.HostId = @hostId
                AND hda.HostTemplateId = ai.TargetHostTemplateId
                AND hda.IsActive = 1
          )
      )
  )
  AND ai.IsEnabled = 1
  AND ai.IsAllowed = 1
  AND ai.DesiredState = 1
  AND ar.IsEnabled = 1
  AND ar.PackageType = N'service-app'
  AND has.ProvisioningState = @succeededState
  AND has.LocalPath IS NOT NULL
  AND LTRIM(RTRIM(has.LocalPath)) <> N''
ORDER BY ai.SortOrder, ai.AppInstanceKey;";

        var result = new List<ServiceAppDeploymentDescriptor>();

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("@hostKey", hostKey);
        cmd.Parameters.AddWithValue("@maxDeployments", maxDeployments);
        cmd.Parameters.AddWithValue("@succeededState", ArtifactProvisioningState.Succeeded);

        await using var rdr = await cmd.ExecuteReaderAsync(ct);
        while (await rdr.ReadAsync(ct))
        {
            result.Add(new ServiceAppDeploymentDescriptor
            {
                HostId = rdr.GetGuid(0),
                HostKey = rdr.GetString(1),
                AppInstanceId = rdr.GetGuid(2),
                AppInstanceKey = rdr.GetString(3),
                DisplayName = rdr.GetString(4),
                Description = rdr.IsDBNull(5) ? null : rdr.GetString(5),
                InstallPath = rdr.IsDBNull(6) ? null : rdr.GetString(6),
                InstallationName = rdr.IsDBNull(7) ? null : rdr.GetString(7),
                ArtifactId = rdr.GetInt32(8),
                Version = rdr.GetString(9),
                TargetName = rdr.IsDBNull(10) ? null : rdr.GetString(10),
                SourceLocalPath = rdr.GetString(11),
                ContentSha256 = rdr.IsDBNull(12) ? null : rdr.GetString(12),
                DeployedArtifactId = rdr.IsDBNull(13) ? null : rdr.GetInt32(13),
                DeploymentState = rdr.IsDBNull(14) ? null : rdr.GetByte(14),
                DeployedSourceLocalPath = rdr.IsDBNull(15) ? null : rdr.GetString(15),
                DeployedTargetPath = rdr.IsDBNull(16) ? null : rdr.GetString(16),
                DeployedRuntimeName = rdr.IsDBNull(17) ? null : rdr.GetString(17),
                IdentityRepairRequestedUtc = rdr.IsDBNull(18) ? null : rdr.GetDateTime(18),
                IdentityRepairRequestedBy = rdr.IsDBNull(19) ? null : rdr.GetString(19),
                ModuleInstanceKey = rdr.GetString(20),
                AppKey = rdr.GetString(22),
                DeployedContentSha256 = rdr.IsDBNull(21) ? null : rdr.GetString(21)
            });
        }

        return result;
    }

    public Task<IReadOnlyList<DeploymentRuntimeRecoveryCandidate>> GetServiceAppDeploymentRecoveryCandidatesAsync(
        string hostKey,
        CancellationToken ct)
        => GetDeploymentRuntimeRecoveryCandidatesAsync(hostKey, "service-app", ct);

    /// <summary>
    /// Every service-app directory this host can show an owner for, whether or not the
    /// owner is active: the maintenance scan's ownership model.
    /// </summary>
    /// <remarks>
    /// <see cref="GetDesiredServiceAppDeploymentsAsync"/> answers a different question --
    /// what the HostAgent should deploy right now -- and deliberately leaves out instances
    /// that are disabled, not allowed, not desired or not yet provisioned. Judging
    /// orphans by that set made every paused instance's directory an orphan. This read
    /// returns two kinds of evidence instead, as deployment descriptors so the scan can
    /// resolve paths and service names exactly as it does for desired deployments:
    /// <list type="bullet">
    /// <item>Every app instance scoped to this host (directly or through an active host
    /// template assignment) whose artifact is a service app or that has no artifact yet,
    /// regardless of IsEnabled, IsAllowed and DesiredState: its install path or
    /// installation name names the directory it would own.</item>
    /// <item>For those instances, the <c>omp.HostAppDeploymentStates</c> row for this
    /// host when there is one: the target path and service name the HostAgent actually
    /// put on this disk. The row is keyed on (HostId, AppInstanceId) and survives the
    /// instance being disabled, so it is the evidence the desired-set query lacks.</item>
    /// </list>
    /// Ownership follows the instance's host scope on purpose: an instance moved to
    /// another host leaves its deployment-state row here, and that row alone must not
    /// keep the left-behind directory owned forever, or it could never be reclaimed.
    /// It never touches the desired-set query, which also drives what
    /// <c>ServiceAppDeploymentService</c> deploys; widening that one would deploy to
    /// disabled instances.
    /// </remarks>
    public async Task<IReadOnlyList<ServiceAppDeploymentDescriptor>> GetHostOwnedServiceAppDeploymentsAsync(
        string hostKey,
        CancellationToken ct)
    {
        const string sql = @"
DECLARE @hostId uniqueidentifier;

SELECT @hostId = HostId
FROM omp.Hosts
WHERE HostKey = @hostKey
  AND IsEnabled = 1;

IF @hostId IS NULL
BEGIN
    SELECT TOP (0)
        CAST(NULL AS uniqueidentifier) AS AppInstanceId,
        CAST(NULL AS nvarchar(100)) AS AppInstanceKey,
        CAST(NULL AS nvarchar(200)) AS DisplayName,
        CAST(NULL AS nvarchar(500)) AS InstallPath,
        CAST(NULL AS nvarchar(150)) AS InstallationName,
        CAST(NULL AS int) AS ArtifactId,
        CAST(NULL AS nvarchar(50)) AS Version,
        CAST(NULL AS nvarchar(100)) AS TargetName,
        CAST(NULL AS nvarchar(500)) AS DeployedTargetPath,
        CAST(NULL AS nvarchar(200)) AS DeployedRuntimeName,
        CAST(NULL AS tinyint) AS DeploymentState,
        CAST(NULL AS nvarchar(100)) AS ModuleInstanceKey,
        CAST(NULL AS nvarchar(100)) AS AppKey;
    RETURN;
END;

SELECT
    ai.AppInstanceId,
    ai.AppInstanceKey,
    ai.DisplayName,
    ai.InstallPath,
    ai.InstallationName,
    ISNULL(ar.ArtifactId, 0) AS ArtifactId,
    ISNULL(ar.Version, N'') AS Version,
    ar.TargetName,
    hds.TargetPath AS DeployedTargetPath,
    hds.RuntimeName AS DeployedRuntimeName,
    hds.DeploymentState,
    ISNULL(mi.ModuleInstanceKey, N'') AS ModuleInstanceKey,
    ISNULL((SELECT AppKey FROM omp.Apps WHERE AppId = ar.AppId), N'') AS AppKey
FROM omp.AppInstances ai
INNER JOIN omp.ModuleInstances mi ON mi.ModuleInstanceId = ai.ModuleInstanceId
LEFT JOIN omp.Artifacts ar ON ar.ArtifactId = ai.ArtifactId
LEFT JOIN omp.HostAppDeploymentStates hds
    ON hds.HostId = @hostId
   AND hds.AppInstanceId = ai.AppInstanceId
WHERE
  (
      ai.HostId = @hostId
      OR
      (
          ai.HostId IS NULL
          AND ai.TargetHostTemplateId IS NOT NULL
          AND EXISTS
          (
              SELECT 1
              FROM omp.HostDeploymentAssignments hda
              WHERE hda.HostId = @hostId
                AND hda.HostTemplateId = ai.TargetHostTemplateId
                AND hda.IsActive = 1
          )
      )
  )
  AND (ar.ArtifactId IS NULL OR ar.PackageType = N'service-app')
ORDER BY ai.AppInstanceKey;";

        var result = new List<ServiceAppDeploymentDescriptor>();

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("@hostKey", hostKey);

        await using var rdr = await cmd.ExecuteReaderAsync(ct);
        while (await rdr.ReadAsync(ct))
        {
            result.Add(new ServiceAppDeploymentDescriptor
            {
                HostKey = hostKey,
                AppInstanceId = rdr.GetGuid(0),
                AppInstanceKey = rdr.GetString(1),
                DisplayName = rdr.GetString(2),
                InstallPath = rdr.IsDBNull(3) ? null : rdr.GetString(3),
                InstallationName = rdr.IsDBNull(4) ? null : rdr.GetString(4),
                ArtifactId = rdr.GetInt32(5),
                Version = rdr.GetString(6),
                TargetName = rdr.IsDBNull(7) ? null : rdr.GetString(7),
                DeployedTargetPath = rdr.IsDBNull(8) ? null : rdr.GetString(8),
                DeployedRuntimeName = rdr.IsDBNull(9) ? null : rdr.GetString(9),
                DeploymentState = rdr.IsDBNull(10) ? null : rdr.GetByte(10),
                ModuleInstanceKey = rdr.GetString(11),
                AppKey = rdr.GetString(12)
            });
        }

        return result;
    }

    // 1 when the instance is placed on the host of the deployment state row, otherwise 0. A
    // CASE instead of a bare predicate, because ai.HostId is NULL for template placement and
    // the negation of an unknown comparison would never match.
    private const string ServiceAppPlacedOnStateHostSql = @"CASE
        WHEN ai.HostId = hds.HostId THEN 1
        WHEN ai.HostId IS NULL
             AND ai.TargetHostTemplateId IS NOT NULL
             AND EXISTS
             (
                 SELECT 1
                 FROM omp.HostDeploymentAssignments hda
                 WHERE hda.HostId = hds.HostId
                   AND hda.HostTemplateId = ai.TargetHostTemplateId
                   AND hda.IsActive = 1
             ) THEN 1
        ELSE 0
    END";

    // Read and acknowledged with the same expression, so an acknowledgement matches only the
    // state that was acted on. An instance placed elsewhere reports 0 (remove), whatever its
    // own desired state is: stopping and retaining only makes sense on its current host.
    private const string InactiveServiceAppStateSql =
        "CAST(CASE WHEN " + ServiceAppPlacedOnStateHostSql + @" = 0 THEN 0
        WHEN ai.IsEnabled = 1 AND ai.IsAllowed = 0 AND ai.DesiredState NOT IN (0, 2) THEN 2 ELSE ai.DesiredState END AS tinyint)";

    private const string InactiveServiceAppPredicateSql =
        "(" + ServiceAppPlacedOnStateHostSql + " = 0 OR ai.IsEnabled = 0 OR ai.IsAllowed = 0 OR ai.DesiredState IN (0, 2))";

    public async Task<IReadOnlyList<DisabledServiceAppServiceDescriptor>> GetDisabledServiceAppServicesAsync(
        string hostKey,
        int maxDeployments,
        CancellationToken ct)
    {
        // The mirror image of the desired-set query above: instances that still carry a
        // recorded runtime deployment on this host, but are switched off (IsEnabled = 0,
        // IsAllowed = 0 or DesiredState in (0, 2)) or are no longer placed here. A moved
        // instance is wanted on its new host only; without its old host in this set the
        // service would keep running on both. Artifact
        // enabled/provisioning state is deliberately NOT required -- a disabled instance's
        // artifact may be retired, and the removal decision only needs the platform's own
        // deployment record, never the artifact payload.
        // A blocked instance that is otherwise wanted reports the stop-and-retain state (2):
        // blocking must stop the service, but it is reversible and must not uninstall it.
        const string sql = @"
DECLARE @hostId uniqueidentifier;

SELECT @hostId = HostId
FROM omp.Hosts
WHERE HostKey = @hostKey
  AND IsEnabled = 1;

IF @hostId IS NULL
BEGIN
    SELECT TOP (0)
        CAST(NULL AS uniqueidentifier) AS AppInstanceId,
        CAST(NULL AS nvarchar(100)) AS AppInstanceKey,
        CAST(NULL AS bit) AS IsEnabled,
        CAST(NULL AS tinyint) AS DesiredState,
        CAST(NULL AS nvarchar(500)) AS InstallPath,
        CAST(NULL AS nvarchar(150)) AS InstallationName,
        CAST(NULL AS nvarchar(200)) AS RuntimeName,
        CAST(NULL AS nvarchar(500)) AS TargetPath;
    RETURN;
END;

SELECT TOP (@maxDeployments)
    ai.AppInstanceId,
    ai.AppInstanceKey,
    ai.IsEnabled,
    " + InactiveServiceAppStateSql + @" AS DesiredState,
    ai.InstallPath,
    ai.InstallationName,
    hds.RuntimeName,
    hds.TargetPath
FROM omp.AppInstances ai
INNER JOIN omp.Artifacts ar ON ar.ArtifactId = ai.ArtifactId
INNER JOIN omp.HostAppDeploymentStates hds
    ON hds.HostId = @hostId
   AND hds.AppInstanceId = ai.AppInstanceId
WHERE " + InactiveServiceAppPredicateSql + @"
  AND ar.PackageType = N'service-app'
  AND hds.RuntimeName IS NOT NULL
  AND LTRIM(RTRIM(hds.RuntimeName)) <> N''
  AND hds.TargetPath IS NOT NULL
  AND LTRIM(RTRIM(hds.TargetPath)) <> N''
ORDER BY hds.LastCheckedUtc, ai.SortOrder, ai.AppInstanceKey;";

        var result = new List<DisabledServiceAppServiceDescriptor>();

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("@hostKey", hostKey);
        cmd.Parameters.AddWithValue("@maxDeployments", maxDeployments);

        await using var rdr = await cmd.ExecuteReaderAsync(ct);
        while (await rdr.ReadAsync(ct))
        {
            result.Add(new DisabledServiceAppServiceDescriptor
            {
                AppInstanceId = rdr.GetGuid(0),
                AppInstanceKey = rdr.GetString(1),
                IsEnabled = rdr.GetBoolean(2),
                DesiredState = rdr.GetByte(3),
                InstallPath = rdr.IsDBNull(4) ? null : rdr.GetString(4),
                InstallationName = rdr.IsDBNull(5) ? null : rdr.GetString(5),
                RuntimeName = rdr.GetString(6),
                TargetPath = rdr.GetString(7)
            });
        }

        return result;
    }

    public async Task PublishInactiveServiceAppResultAsync(
        string hostKey,
        DisabledServiceAppServiceDescriptor candidate,
        bool removed,
        CancellationToken ct)
    {
        // Only acknowledge the exact inactive deployment we inspected. Re-enabling or
        // redeploying during service control must not erase a newer deployment record.
        const string predicate = @"
FROM omp.HostAppDeploymentStates hds
INNER JOIN omp.Hosts h ON h.HostId = hds.HostId
INNER JOIN omp.AppInstances ai ON ai.AppInstanceId = hds.AppInstanceId
WHERE h.HostKey = @hostKey
  AND hds.AppInstanceId = @appInstanceId
  AND hds.RuntimeName = @runtimeName
  AND hds.TargetPath = @targetPath
  AND ai.IsEnabled = @isEnabled
  AND " + InactiveServiceAppStateSql + @" = @desiredState
  AND " + InactiveServiceAppPredicateSql + ";";
        var sql = removed
            ? "DELETE hds " + predicate
            : @"UPDATE hds SET DeploymentState = 0, LastAppliedUtc = NULL,
    LastCheckedUtc = SYSUTCDATETIME(), UpdatedUtc = SYSUTCDATETIME(),
    LastError = NULL, LastWarning = CASE WHEN ai.IsAllowed = 0
        THEN N'Stopped because the app instance is not allowed; service installation retained.'
        ELSE N'Stopped by desired state; service installation retained.' END " + predicate;

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("@hostKey", hostKey);
        cmd.Parameters.AddWithValue("@appInstanceId", candidate.AppInstanceId);
        cmd.Parameters.AddWithValue("@runtimeName", candidate.RuntimeName);
        cmd.Parameters.AddWithValue("@targetPath", candidate.TargetPath);
        cmd.Parameters.AddWithValue("@isEnabled", candidate.IsEnabled);
        cmd.Parameters.AddWithValue("@desiredState", candidate.DesiredState);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<IReadOnlyList<HostRuntimeFootprint>> GetHostRuntimeFootprintsAsync(
        string hostKey,
        CancellationToken ct)
    {
        // Deliberately unfiltered and uncapped: this is the set rename cleanup must not
        // collide with, and an app instance left out of the answer is one whose live
        // directory could be deleted (R7-D4). Both web and service deployments record
        // their footprint here, and both matter -- an IIS application's content root is
        // just as deletable as a service's.
        const string sql = @"
SELECT hds.AppInstanceId, hds.RuntimeName, hds.TargetPath
FROM omp.HostAppDeploymentStates hds
INNER JOIN omp.Hosts h ON h.HostId = hds.HostId
WHERE h.HostKey = @hostKey
  AND (hds.RuntimeName IS NOT NULL OR hds.TargetPath IS NOT NULL);";

        var result = new List<HostRuntimeFootprint>();
        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.Add("@hostKey", SqlDbType.NVarChar, 128).Value = hostKey;

        await using var rdr = await cmd.ExecuteReaderAsync(ct);
        while (await rdr.ReadAsync(ct))
        {
            result.Add(new HostRuntimeFootprint(
                rdr.GetGuid(0),
                rdr.IsDBNull(1) ? null : rdr.GetString(1),
                rdr.IsDBNull(2) ? null : rdr.GetString(2)));
        }

        return result;
    }

    public async Task PublishResultAsync(
        ArtifactDescriptor artifact,
        ArtifactProvisioningResult result,
        CancellationToken ct)
    {
        const string sql = @"
DECLARE @nowUtc datetime2(3) = SYSUTCDATETIME();

MERGE omp.HostArtifactStates AS target
USING (SELECT @hostId AS HostId, @artifactId AS ArtifactId) AS source
ON target.HostId = source.HostId
AND target.ArtifactId = source.ArtifactId
WHEN MATCHED THEN
    UPDATE SET
        ProvisioningState = @state,
        LocalPath = @localPath,
        ContentSha256 = @contentSha256,
        LastCheckedUtc = @nowUtc,
        LastProvisionedUtc = CASE WHEN @state = 2 THEN @nowUtc ELSE target.LastProvisionedUtc END,
        LastError = @lastError,
        UpdatedUtc = @nowUtc
WHEN NOT MATCHED THEN
    INSERT
    (
        HostId,
        ArtifactId,
        ProvisioningState,
        LocalPath,
        ContentSha256,
        LastCheckedUtc,
        LastProvisionedUtc,
        LastError,
        CreatedUtc,
        UpdatedUtc
    )
    VALUES
    (
        @hostId,
        @artifactId,
        @state,
        @localPath,
        @contentSha256,
        @nowUtc,
        CASE WHEN @state = 2 THEN @nowUtc ELSE NULL END,
        @lastError,
        @nowUtc,
        @nowUtc
    );";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("@hostId", artifact.HostId);
        cmd.Parameters.AddWithValue("@artifactId", artifact.ArtifactId);
        cmd.Parameters.AddWithValue("@state", result.State);
        cmd.Parameters.AddWithValue("@localPath", string.IsNullOrWhiteSpace(result.LocalPath) ? (object)DBNull.Value : result.LocalPath);
        cmd.Parameters.AddWithValue("@contentSha256", string.IsNullOrWhiteSpace(result.ContentHash) ? (object)DBNull.Value : result.ContentHash);
        cmd.Parameters.AddWithValue("@lastError", string.IsNullOrWhiteSpace(result.ErrorMessage) ? (object)DBNull.Value : result.ErrorMessage);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task PublishAppDeploymentResultAsync(
        WebAppDeploymentDescriptor deployment,
        AppDeploymentResult result,
        CancellationToken ct)
        => await PublishAppDeploymentResultCoreAsync(
            deployment.HostId,
            deployment.AppInstanceId,
            deployment.ArtifactId,
            deployment.SourceLocalPath,
            deployment.ContentSha256,
            result,
            ct);

    public async Task PublishAppDeploymentResultAsync(
        ServiceAppDeploymentDescriptor deployment,
        AppDeploymentResult result,
        CancellationToken ct)
        => await PublishAppDeploymentResultCoreAsync(
            deployment.HostId,
            deployment.AppInstanceId,
            deployment.ArtifactId,
            deployment.SourceLocalPath,
            deployment.ContentSha256,
            result,
            ct);

    private async Task PublishAppDeploymentResultCoreAsync(
        Guid hostId,
        Guid appInstanceId,
        int artifactId,
        string sourceLocalPath,
        string? contentSha256,
        AppDeploymentResult result,
        CancellationToken ct)
    {
        const string sql = @"
DECLARE @nowUtc datetime2(3) = SYSUTCDATETIME();

MERGE omp.HostAppDeploymentStates AS target
USING (SELECT @hostId AS HostId, @appInstanceId AS AppInstanceId) AS source
ON target.HostId = source.HostId
AND target.AppInstanceId = source.AppInstanceId
WHEN MATCHED THEN
    UPDATE SET
        ArtifactId = @artifactId,
        DeploymentState = @state,
        SourceLocalPath = @sourceLocalPath,
        TargetPath = @targetPath,
        RuntimeName = @runtimeName,
        ContentSha256 = @contentSha256,
        CredentialAutomationMode = @credentialAutomationMode,
        DesiredRuntimeIdentity = @desiredRuntimeIdentity,
        ActualRuntimeIdentity = @actualRuntimeIdentity,
        IdentityCheckStatus = @identityCheckStatus,
        IdentityRepairRequestedUtc = CASE WHEN @clearIdentityRepairRequest = 1 THEN NULL ELSE target.IdentityRepairRequestedUtc END,
        IdentityRepairRequestedBy = CASE WHEN @clearIdentityRepairRequest = 1 THEN NULL ELSE target.IdentityRepairRequestedBy END,
        LastCheckedUtc = @nowUtc,
        LastAppliedUtc = CASE WHEN @applied = 1 THEN @nowUtc ELSE target.LastAppliedUtc END,
        LastError = @lastError,
        LastWarning = @lastWarning,
        EffectiveOmpAuthCookieName = @effectiveOmpAuthCookieName,
        EffectiveOmpAuthApplicationName = @effectiveOmpAuthApplicationName,
        EffectiveOmpAuthDataProtectionKeyPath = @effectiveOmpAuthDataProtectionKeyPath,
        UpdatedUtc = @nowUtc
WHEN NOT MATCHED THEN
    INSERT
    (
        HostId,
        AppInstanceId,
        ArtifactId,
        DeploymentState,
        SourceLocalPath,
        TargetPath,
        RuntimeName,
        ContentSha256,
        CredentialAutomationMode,
        DesiredRuntimeIdentity,
        ActualRuntimeIdentity,
        IdentityCheckStatus,
        IdentityRepairRequestedUtc,
        IdentityRepairRequestedBy,
        LastCheckedUtc,
        LastAppliedUtc,
        LastError,
        LastWarning,
        EffectiveOmpAuthCookieName,
        EffectiveOmpAuthApplicationName,
        EffectiveOmpAuthDataProtectionKeyPath,
        CreatedUtc,
        UpdatedUtc
    )
    VALUES
    (
        @hostId,
        @appInstanceId,
        @artifactId,
        @state,
        @sourceLocalPath,
        @targetPath,
        @runtimeName,
        @contentSha256,
        @credentialAutomationMode,
        @desiredRuntimeIdentity,
        @actualRuntimeIdentity,
        @identityCheckStatus,
        NULL,
        NULL,
        @nowUtc,
        CASE WHEN @applied = 1 THEN @nowUtc ELSE NULL END,
        @lastError,
        @lastWarning,
        @effectiveOmpAuthCookieName,
        @effectiveOmpAuthApplicationName,
        @effectiveOmpAuthDataProtectionKeyPath,
        @nowUtc,
        @nowUtc
    );";

        var safeMessage = string.IsNullOrWhiteSpace(result.ErrorMessage)
            ? null
            : result.ErrorMessage.Trim();
        if (safeMessage?.Length > StoredDiagnosticMessageMaxLength)
        {
            safeMessage = safeMessage[..StoredDiagnosticMessageMaxLength];
        }

        var safeWarning = string.IsNullOrWhiteSpace(result.DiagnosticWarningMessage)
            ? null
            : result.DiagnosticWarningMessage.Trim();
        if (safeWarning?.Length > StoredDiagnosticMessageMaxLength)
        {
            safeWarning = safeWarning[..StoredDiagnosticMessageMaxLength];
        }

        var safeEffectiveOmpAuthCookieName = string.IsNullOrWhiteSpace(result.EffectiveOmpAuthCookieName)
            ? null
            : result.EffectiveOmpAuthCookieName.Trim();
        if (safeEffectiveOmpAuthCookieName?.Length > EffectiveOmpAuthCookieNameMaxLength)
        {
            safeEffectiveOmpAuthCookieName = safeEffectiveOmpAuthCookieName[..EffectiveOmpAuthCookieNameMaxLength];
        }

        var safeEffectiveOmpAuthApplicationName = string.IsNullOrWhiteSpace(result.EffectiveOmpAuthApplicationName)
            ? null
            : result.EffectiveOmpAuthApplicationName.Trim();
        if (safeEffectiveOmpAuthApplicationName?.Length > EffectiveOmpAuthApplicationNameMaxLength)
        {
            safeEffectiveOmpAuthApplicationName = safeEffectiveOmpAuthApplicationName[..EffectiveOmpAuthApplicationNameMaxLength];
        }

        var safeEffectiveOmpAuthDataProtectionKeyPath = string.IsNullOrWhiteSpace(result.EffectiveOmpAuthDataProtectionKeyPath)
            ? null
            : result.EffectiveOmpAuthDataProtectionKeyPath.Trim();
        if (safeEffectiveOmpAuthDataProtectionKeyPath?.Length > EffectiveOmpAuthDataProtectionKeyPathMaxLength)
        {
            safeEffectiveOmpAuthDataProtectionKeyPath = safeEffectiveOmpAuthDataProtectionKeyPath[..EffectiveOmpAuthDataProtectionKeyPathMaxLength];
        }

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("@hostId", hostId);
        cmd.Parameters.AddWithValue("@appInstanceId", appInstanceId);
        cmd.Parameters.AddWithValue("@artifactId", artifactId);
        cmd.Parameters.AddWithValue("@state", result.State);
        cmd.Parameters.AddWithValue("@sourceLocalPath", sourceLocalPath);
        cmd.Parameters.AddWithValue("@targetPath", string.IsNullOrWhiteSpace(result.TargetPath) ? (object)DBNull.Value : result.TargetPath);
        cmd.Parameters.AddWithValue("@runtimeName", string.IsNullOrWhiteSpace(result.RuntimeName) ? (object)DBNull.Value : result.RuntimeName);
        cmd.Parameters.AddWithValue("@contentSha256", string.IsNullOrWhiteSpace(contentSha256) ? (object)DBNull.Value : contentSha256);
        cmd.Parameters.AddWithValue("@credentialAutomationMode", string.IsNullOrWhiteSpace(result.CredentialAutomationMode) ? (object)DBNull.Value : result.CredentialAutomationMode);
        cmd.Parameters.AddWithValue("@desiredRuntimeIdentity", string.IsNullOrWhiteSpace(result.DesiredRuntimeIdentity) ? (object)DBNull.Value : result.DesiredRuntimeIdentity);
        cmd.Parameters.AddWithValue("@actualRuntimeIdentity", string.IsNullOrWhiteSpace(result.ActualRuntimeIdentity) ? (object)DBNull.Value : result.ActualRuntimeIdentity);
        cmd.Parameters.AddWithValue("@identityCheckStatus", string.IsNullOrWhiteSpace(result.IdentityCheckStatus) ? (object)DBNull.Value : result.IdentityCheckStatus);
        cmd.Parameters.AddWithValue("@clearIdentityRepairRequest", result.ClearIdentityRepairRequest);
        cmd.Parameters.AddWithValue("@applied", result.Applied);
        cmd.Parameters.AddWithValue("@lastError", string.IsNullOrWhiteSpace(safeMessage) ? DBNull.Value : safeMessage);
        cmd.Parameters.AddWithValue("@lastWarning", string.IsNullOrWhiteSpace(safeWarning) ? DBNull.Value : safeWarning);
        cmd.Parameters.AddWithValue("@effectiveOmpAuthCookieName", string.IsNullOrWhiteSpace(safeEffectiveOmpAuthCookieName) ? DBNull.Value : safeEffectiveOmpAuthCookieName);
        cmd.Parameters.AddWithValue("@effectiveOmpAuthApplicationName", string.IsNullOrWhiteSpace(safeEffectiveOmpAuthApplicationName) ? DBNull.Value : safeEffectiveOmpAuthApplicationName);
        cmd.Parameters.AddWithValue("@effectiveOmpAuthDataProtectionKeyPath", string.IsNullOrWhiteSpace(safeEffectiveOmpAuthDataProtectionKeyPath) ? DBNull.Value : safeEffectiveOmpAuthDataProtectionKeyPath);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private async Task<IReadOnlyList<DeploymentRuntimeRecoveryCandidate>> GetDeploymentRuntimeRecoveryCandidatesAsync(
        string hostKey,
        string packageType,
        CancellationToken ct)
    {
        const string sql = @"
DECLARE @hostId uniqueidentifier;

SELECT @hostId = HostId
FROM omp.Hosts
WHERE HostKey = @hostKey
  AND IsEnabled = 1;

IF @hostId IS NULL
BEGIN
    SELECT TOP (0)
        CAST(NULL AS uniqueidentifier) AS AppInstanceId,
        CAST(NULL AS nvarchar(100)) AS AppInstanceKey,
        CAST(NULL AS nvarchar(500)) AS TargetPath,
        CAST(NULL AS nvarchar(200)) AS RuntimeName;
    RETURN;
END;

SELECT hds.AppInstanceId,
       ai.AppInstanceKey,
       hds.TargetPath,
       hds.RuntimeName
FROM omp.HostAppDeploymentStates hds
INNER JOIN omp.AppInstances ai ON ai.AppInstanceId = hds.AppInstanceId
WHERE hds.HostId = @hostId
  AND hds.TargetPath IS NOT NULL
  AND LTRIM(RTRIM(hds.TargetPath)) <> N''
  AND hds.RuntimeName IS NOT NULL
  AND LTRIM(RTRIM(hds.RuntimeName)) <> N''
  AND EXISTS
  (
      SELECT 1
      FROM omp.Artifacts ar
      WHERE ar.ArtifactId = COALESCE(ai.ArtifactId, hds.ArtifactId)
        AND ar.PackageType = @packageType
  )
ORDER BY ai.AppInstanceKey;";

        var result = new List<DeploymentRuntimeRecoveryCandidate>();

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("@hostKey", hostKey);
        cmd.Parameters.AddWithValue("@packageType", packageType);

        await using var rdr = await cmd.ExecuteReaderAsync(ct);
        while (await rdr.ReadAsync(ct))
        {
            result.Add(new DeploymentRuntimeRecoveryCandidate
            {
                AppInstanceId = rdr.GetGuid(0),
                AppInstanceKey = rdr.GetString(1),
                TargetPath = rdr.GetString(2),
                RuntimeName = rdr.GetString(3)
            });
        }

        return result;
    }

    private static async Task<int> InsertModuleDefinitionDocumentAsync(
        SqlConnection conn,
        SqlTransaction tx,
        ModuleDefinitionImportDocument input,
        CancellationToken ct)
    {
        const string sql = @"
INSERT INTO omp.ModuleDefinitionDocuments
(
    ModuleKey,
    DefinitionVersion,
    FormatVersion,
    DefinitionJson,
    DefinitionSha256,
    SourceName,
    IsApplied
)
VALUES
(
    @moduleKey,
    @definitionVersion,
    @formatVersion,
    @definitionJson,
    @definitionSha256,
    @sourceName,
    0
);

SELECT CAST(SCOPE_IDENTITY() AS int);";

        await using var cmd = new SqlCommand(sql, conn, tx);
        BindModuleDefinitionDocument(cmd, input);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct));
    }

    private static async Task UpdateModuleDefinitionDocumentAsync(
        SqlConnection conn,
        SqlTransaction tx,
        int documentId,
        ModuleDefinitionImportDocument input,
        CancellationToken ct)
    {
        const string sql = @"
UPDATE omp.ModuleDefinitionDocuments
SET FormatVersion = @formatVersion,
    DefinitionJson = @definitionJson,
    DefinitionSha256 = @definitionSha256,
    SourceName = @sourceName,
    UpdatedUtc = SYSUTCDATETIME()
WHERE ModuleDefinitionDocumentId = @moduleDefinitionDocumentId;";

        await using var cmd = new SqlCommand(sql, conn, tx);
        Add(cmd, "@moduleDefinitionDocumentId", documentId);
        BindModuleDefinitionDocument(cmd, input);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task ReplaceModuleDefinitionCompatibilityAsync(
        SqlConnection conn,
        SqlTransaction tx,
        int documentId,
        IReadOnlyList<ModuleDefinitionArtifactCompatibilityEntry> entries,
        CancellationToken ct)
    {
        const string deleteSql = @"
DELETE FROM omp.ModuleDefinitionArtifactCompatibility
WHERE ModuleDefinitionDocumentId = @moduleDefinitionDocumentId;";

        await using (var delete = new SqlCommand(deleteSql, conn, tx))
        {
            Add(delete, "@moduleDefinitionDocumentId", documentId);
            await delete.ExecuteNonQueryAsync(ct);
        }

        const string insertSql = @"
INSERT INTO omp.ModuleDefinitionArtifactCompatibility
(
    ModuleDefinitionDocumentId,
    AppKey,
    PackageType,
    TargetName,
    RelativePathTemplate,
    MinArtifactVersion,
    MaxArtifactVersion
)
VALUES
(
    @moduleDefinitionDocumentId,
    @appKey,
    @packageType,
    @targetName,
    @relativePathTemplate,
    @minArtifactVersion,
    @maxArtifactVersion
);";

        foreach (var entry in entries)
        {
            await using var insert = new SqlCommand(insertSql, conn, tx);
            Add(insert, "@moduleDefinitionDocumentId", documentId);
            Add(insert, "@appKey", entry.AppKey);
            Add(insert, "@packageType", entry.PackageType);
            Add(insert, "@targetName", entry.TargetName);
            Add(insert, "@relativePathTemplate", entry.RelativePathTemplate);
            Add(insert, "@minArtifactVersion", entry.MinArtifactVersion);
            Add(insert, "@maxArtifactVersion", entry.MaxArtifactVersion);
            await insert.ExecuteNonQueryAsync(ct);
        }
    }

    private static async Task ReplaceModuleDefinitionConsistentArtifactSetsAsync(
        SqlConnection conn,
        SqlTransaction tx,
        int documentId,
        IReadOnlyList<ModuleDefinitionConsistentArtifactSetEntry> sets,
        CancellationToken ct)
    {
        const string deleteMembersSql = @"
DELETE FROM omp.ModuleDefinitionConsistentArtifactSetMembers
WHERE ModuleDefinitionConsistentArtifactSetId IN
(
    SELECT ModuleDefinitionConsistentArtifactSetId
    FROM omp.ModuleDefinitionConsistentArtifactSets
    WHERE ModuleDefinitionDocumentId = @moduleDefinitionDocumentId
);";

        await using (var deleteMembers = new SqlCommand(deleteMembersSql, conn, tx))
        {
            Add(deleteMembers, "@moduleDefinitionDocumentId", documentId);
            await deleteMembers.ExecuteNonQueryAsync(ct);
        }

        const string deleteSetsSql = @"
DELETE FROM omp.ModuleDefinitionConsistentArtifactSets
WHERE ModuleDefinitionDocumentId = @moduleDefinitionDocumentId;";

        await using (var deleteSets = new SqlCommand(deleteSetsSql, conn, tx))
        {
            Add(deleteSets, "@moduleDefinitionDocumentId", documentId);
            await deleteSets.ExecuteNonQueryAsync(ct);
        }

        const string insertSetSql = @"
INSERT INTO omp.ModuleDefinitionConsistentArtifactSets
(
    ModuleDefinitionDocumentId,
    SetKey,
    Description,
    VersionMatchRule
)
VALUES
(
    @moduleDefinitionDocumentId,
    @setKey,
    @description,
    @versionMatchRule
);

SELECT CAST(SCOPE_IDENTITY() AS int);";

        const string insertMemberSql = @"
INSERT INTO omp.ModuleDefinitionConsistentArtifactSetMembers
(
    ModuleDefinitionConsistentArtifactSetId,
    AppKey,
    PackageType,
    TargetName
)
VALUES
(
    @setId,
    @appKey,
    @packageType,
    @targetName
);";

        foreach (var set in sets)
        {
            int setId;
            await using (var insertSet = new SqlCommand(insertSetSql, conn, tx))
            {
                Add(insertSet, "@moduleDefinitionDocumentId", documentId);
                Add(insertSet, "@setKey", set.SetKey);
                Add(insertSet, "@description", set.Description);
                Add(insertSet, "@versionMatchRule", set.VersionMatchRule);
                var value = await insertSet.ExecuteScalarAsync(ct);
                setId = value is int intValue ? intValue : Convert.ToInt32(value);
            }

            foreach (var member in set.Members)
            {
                await using var insertMember = new SqlCommand(insertMemberSql, conn, tx);
                Add(insertMember, "@setId", setId);
                Add(insertMember, "@appKey", member.AppKey);
                Add(insertMember, "@packageType", member.PackageType);
                Add(insertMember, "@targetName", member.TargetName);
                await insertMember.ExecuteNonQueryAsync(ct);
            }
        }
    }

    private static void BindModuleDefinitionDocument(
        SqlCommand cmd,
        ModuleDefinitionImportDocument input)
    {
        Add(cmd, "@moduleKey", input.ModuleKey);
        Add(cmd, "@definitionVersion", input.DefinitionVersion);
        Add(cmd, "@formatVersion", input.FormatVersion);
        Add(cmd, "@definitionJson", input.DefinitionJson);
        Add(cmd, "@definitionSha256", input.DefinitionSha256);
        Add(cmd, "@sourceName", input.SourceName);
    }

    private static async Task<int> InsertHostConfigurationDocumentAsync(
        SqlConnection conn,
        SqlTransaction tx,
        PortableHostConfigurationDocument input,
        CancellationToken ct)
    {
        const string sql = @"
INSERT INTO omp.HostConfigurationDocuments
(
    HostKey,
    ConfigurationVersion,
    FormatVersion,
    ConfigurationJson,
    ConfigurationSha256,
    DisplayName,
    Description,
    SourceName,
    IsActive
)
VALUES
(
    @hostKey,
    @configurationVersion,
    @formatVersion,
    @configurationJson,
    @configurationSha256,
    @displayName,
    @description,
    @sourceName,
    1
);

SELECT CAST(SCOPE_IDENTITY() AS int);";

        await using var cmd = new SqlCommand(sql, conn, tx);
        BindHostConfigurationDocument(cmd, input);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct));
    }

    private static async Task UpdateHostConfigurationDocumentAsync(
        SqlConnection conn,
        SqlTransaction tx,
        int documentId,
        PortableHostConfigurationDocument input,
        CancellationToken ct)
    {
        const string sql = @"
UPDATE omp.HostConfigurationDocuments
SET FormatVersion = @formatVersion,
    ConfigurationJson = @configurationJson,
    ConfigurationSha256 = @configurationSha256,
    DisplayName = @displayName,
    Description = @description,
    SourceName = @sourceName,
    IsActive = 1,
    UpdatedUtc = SYSUTCDATETIME()
WHERE HostConfigurationDocumentId = @hostConfigurationDocumentId;";

        await using var cmd = new SqlCommand(sql, conn, tx);
        Add(cmd, "@hostConfigurationDocumentId", documentId);
        BindHostConfigurationDocument(cmd, input);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static void BindHostConfigurationDocument(SqlCommand cmd, PortableHostConfigurationDocument input)
    {
        Add(cmd, "@hostKey", input.HostKey);
        Add(cmd, "@configurationVersion", input.ConfigurationVersion);
        Add(cmd, "@formatVersion", input.FormatVersion);
        Add(cmd, "@configurationJson", input.ConfigurationJson);
        Add(cmd, "@configurationSha256", input.ConfigurationSha256);
        Add(cmd, "@displayName", input.DisplayName);
        Add(cmd, "@description", input.Description);
        Add(cmd, "@sourceName", input.SourceName);
    }

    /// <summary>
    /// Decides whether a newly imported overlay version should become the single enabled
    /// document for its (OverlayKey, HostKey): true when no row is currently enabled or the
    /// incoming version is strictly newer than every currently enabled row's version.
    /// </summary>
    private static async Task<bool> ShouldEnableImportedConfigOverlayAsync(
        SqlConnection conn,
        SqlTransaction tx,
        PortableConfigOverlayDocument input,
        CancellationToken ct)
    {
        const string sql = @"
SELECT OverlayVersion
FROM omp.ConfigOverlayDocuments
WHERE OverlayKey = @overlayKey
  AND HostKey = @hostKey
  AND IsEnabled = 1;";

        await using var cmd = new SqlCommand(sql, conn, tx);
        Add(cmd, "@overlayKey", input.OverlayKey);
        Add(cmd, "@hostKey", input.HostKey);
        await using var rdr = await cmd.ExecuteReaderAsync(ct);
        while (await rdr.ReadAsync(ct))
        {
            if (ArtifactVersionComparer.Compare(input.OverlayVersion, rdr.GetString(0)) <= 0)
            {
                return false;
            }
        }

        return true;
    }

    private static async Task DisableOtherEnabledConfigOverlayDocumentsAsync(
        SqlConnection conn,
        SqlTransaction tx,
        PortableConfigOverlayDocument input,
        int documentId,
        CancellationToken ct)
    {
        const string sql = @"
UPDATE omp.ConfigOverlayDocuments
SET IsEnabled = 0,
    UpdatedUtc = SYSUTCDATETIME()
WHERE OverlayKey = @overlayKey
  AND HostKey = @hostKey
  AND IsEnabled = 1
  AND ConfigOverlayDocumentId <> @configOverlayDocumentId;";

        await using var cmd = new SqlCommand(sql, conn, tx);
        Add(cmd, "@overlayKey", input.OverlayKey);
        Add(cmd, "@hostKey", input.HostKey);
        Add(cmd, "@configOverlayDocumentId", documentId);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task<int> InsertConfigOverlayDocumentAsync(
        SqlConnection conn,
        SqlTransaction tx,
        PortableConfigOverlayDocument input,
        bool isEnabled,
        bool hasHostScopeColumn,
        CancellationToken ct)
    {
        var sql = hasHostScopeColumn ? @"
INSERT INTO omp.ConfigOverlayDocuments
(
    OverlayKey,
    OverlayVersion,
    HostKey,
    HostScope,
    ModuleKey,
    ModuleDefinitionVersion,
    AppKey,
    PackageType,
    TargetName,
    ArtifactVersion,
    FormatVersion,
    OverlayJson,
    OverlaySha256,
    SourceName,
    IsEnabled
)
VALUES
(
    @overlayKey,
    @overlayVersion,
    @hostKey,
    @hostScope,
    @moduleKey,
    @moduleDefinitionVersion,
    @appKey,
    @packageType,
    @targetName,
    @artifactVersion,
    @formatVersion,
    @overlayJson,
    @overlaySha256,
    @sourceName,
    @isEnabled
);

SELECT CAST(SCOPE_IDENTITY() AS int);" : @"
INSERT INTO omp.ConfigOverlayDocuments
(
    OverlayKey,
    OverlayVersion,
    HostKey,
    ModuleKey,
    ModuleDefinitionVersion,
    AppKey,
    PackageType,
    TargetName,
    ArtifactVersion,
    FormatVersion,
    OverlayJson,
    OverlaySha256,
    SourceName,
    IsEnabled
)
VALUES
(
    @overlayKey,
    @overlayVersion,
    @hostKey,
    @moduleKey,
    @moduleDefinitionVersion,
    @appKey,
    @packageType,
    @targetName,
    @artifactVersion,
    @formatVersion,
    @overlayJson,
    @overlaySha256,
    @sourceName,
    @isEnabled
);

SELECT CAST(SCOPE_IDENTITY() AS int);";

        await using var cmd = new SqlCommand(sql, conn, tx);
        BindConfigOverlayDocument(cmd, input);
        if (hasHostScopeColumn)
        {
            Add(cmd, "@hostScope", ConfigOverlayHostScopeNames.ToName(input.HostScope));
        }

        Add(cmd, "@isEnabled", isEnabled);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct));
    }

    private static async Task UpdateConfigOverlayDocumentAsync(
        SqlConnection conn,
        SqlTransaction tx,
        int documentId,
        PortableConfigOverlayDocument input,
        bool hasHostScopeColumn,
        CancellationToken ct)
    {
        var sql = (hasHostScopeColumn ? @"
UPDATE omp.ConfigOverlayDocuments
SET HostScope = @hostScope,
    ModuleKey = @moduleKey," : @"
UPDATE omp.ConfigOverlayDocuments
SET ModuleKey = @moduleKey,") + @"
    ModuleDefinitionVersion = @moduleDefinitionVersion,
    AppKey = @appKey,
    PackageType = @packageType,
    TargetName = @targetName,
    ArtifactVersion = @artifactVersion,
    FormatVersion = @formatVersion,
    OverlayJson = @overlayJson,
    OverlaySha256 = @overlaySha256,
    SourceName = @sourceName,
    IsEnabled = 1,
    UpdatedUtc = SYSUTCDATETIME()
WHERE ConfigOverlayDocumentId = @configOverlayDocumentId;";

        await using var cmd = new SqlCommand(sql, conn, tx);
        Add(cmd, "@configOverlayDocumentId", documentId);
        BindConfigOverlayDocument(cmd, input);
        if (hasHostScopeColumn)
        {
            Add(cmd, "@hostScope", ConfigOverlayHostScopeNames.ToName(input.HostScope));
        }

        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task ReplaceConfigOverlayConfigurationFilesAsync(
        SqlConnection conn,
        SqlTransaction tx,
        int documentId,
        IReadOnlyList<PortableConfigOverlayConfigurationFile> configurationFiles,
        CancellationToken ct)
    {
        await using (var delete = new SqlCommand(
            "DELETE FROM omp.ConfigOverlayConfigurationFiles WHERE ConfigOverlayDocumentId = @configOverlayDocumentId;",
            conn,
            tx))
        {
            Add(delete, "@configOverlayDocumentId", documentId);
            await delete.ExecuteNonQueryAsync(ct);
        }

        // The MergeMode column arrives with the 1-setup migration for ADR 0006;
        // a database not yet migrated keeps the implicit default (merge for
        // .json paths, replace otherwise) by storing no mode at all.
        var hasMergeModeColumn = await ColumnExistsAsync(conn, tx, "omp", "ConfigOverlayConfigurationFiles", "MergeMode", ct);

        const string insertSql = @"
INSERT INTO omp.ConfigOverlayConfigurationFiles
(
    ConfigOverlayDocumentId,
    RelativePath,
    FileContent,
    MergeMode,
    IsEnabled
)
VALUES
(
    @configOverlayDocumentId,
    @relativePath,
    @fileContent,
    @mergeMode,
    1
);";

        const string insertSqlWithoutMergeMode = @"
INSERT INTO omp.ConfigOverlayConfigurationFiles
(
    ConfigOverlayDocumentId,
    RelativePath,
    FileContent,
    IsEnabled
)
VALUES
(
    @configOverlayDocumentId,
    @relativePath,
    @fileContent,
    1
);";

        foreach (var configurationFile in configurationFiles)
        {
            await using var insert = new SqlCommand(
                hasMergeModeColumn ? insertSql : insertSqlWithoutMergeMode,
                conn,
                tx);
            Add(insert, "@configOverlayDocumentId", documentId);
            Add(insert, "@relativePath", configurationFile.RelativePath);
            Add(insert, "@fileContent", configurationFile.FileContent);
            if (hasMergeModeColumn)
            {
                Add(insert, "@mergeMode", configurationFile.MergeMode);
            }

            await insert.ExecuteNonQueryAsync(ct);
        }
    }

    private static void BindConfigOverlayDocument(SqlCommand cmd, PortableConfigOverlayDocument input)
    {
        Add(cmd, "@overlayKey", input.OverlayKey);
        Add(cmd, "@overlayVersion", input.OverlayVersion);
        Add(cmd, "@hostKey", input.HostKey);
        Add(cmd, "@moduleKey", input.ModuleKey);
        Add(cmd, "@moduleDefinitionVersion", input.ModuleDefinitionVersion);
        Add(cmd, "@appKey", input.AppKey);
        Add(cmd, "@packageType", input.PackageType);
        Add(cmd, "@targetName", input.TargetName);
        Add(cmd, "@artifactVersion", input.ArtifactVersion);
        Add(cmd, "@formatVersion", input.FormatVersion);
        Add(cmd, "@overlayJson", input.OverlayJson);
        Add(cmd, "@overlaySha256", input.OverlaySha256);
        Add(cmd, "@sourceName", input.SourceName);
    }

    private async Task<string?> GetModuleDefinitionJsonAsync(int moduleDefinitionDocumentId, CancellationToken ct)
    {
        const string sql = @"
SELECT DefinitionJson
FROM omp.ModuleDefinitionDocuments
WHERE ModuleDefinitionDocumentId = @moduleDefinitionDocumentId;";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        Add(cmd, "@moduleDefinitionDocumentId", moduleDefinitionDocumentId);
        var value = await cmd.ExecuteScalarAsync(ct);
        return value is null || value == DBNull.Value ? null : Convert.ToString(value);
    }

    private static IReadOnlyList<PortableModuleDefinitionSqlScript> ReadPortableSqlScripts(string definitionJson)
    {
        OpenModulePlatform.ModuleDefinitions.ModuleDefinitionSqlOwnership.ValidateDocument(definitionJson);
        var root = JsonNode.Parse(definitionJson);
        if (root?["sqlScripts"] is not JsonArray items)
        {
            return [];
        }

        var scripts = new List<PortableModuleDefinitionSqlScript>();
        foreach (var item in items.OfType<JsonObject>())
        {
            var key = GetJsonString(item, "key");
            if (string.IsNullOrWhiteSpace(key))
            {
                continue;
            }

            scripts.Add(new PortableModuleDefinitionSqlScript(
                key,
                GetJsonString(item, "phase", "setup"),
                GetJsonString(item, "scope", "module"),
                GetJsonInt(item, "order", 0),
                GetJsonString(item, "execution", "idempotent"),
                NullIfWhiteSpace(GetJsonString(item, "path")),
                NullIfWhiteSpace(GetJsonString(item, "source")),
                NullIfWhiteSpace(GetJsonString(item, "inlineSql")),
                NullIfWhiteSpace(GetJsonString(item, "contentEncoding")),
                NullIfWhiteSpace(GetJsonString(item, "content")),
                NullIfWhiteSpace(GetJsonString(item, "sha256"))));
        }

        return scripts;
    }

    /// <summary>
    /// Object kinds the schema witness knows how to probe. Anything else in the
    /// definition is reported as unverifiable instead of assumed present.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> RequiredDatabaseObjectArrayKinds =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["requiredSchemas"] = "schema",
            ["requiredTables"] = "table",
            ["requiredColumns"] = "column",
            ["requiredIndexes"] = "index",
            ["requiredConstraints"] = "constraint",
            ["requiredTriggers"] = "trigger"
        };

    /// <summary>
    /// Reads the <c>integrity</c> block into the object list the schema witness verifies.
    /// R12-G3: this used to read <c>requiredSchemas</c> and <c>requiredTables</c> only, so a
    /// migration that added a column, an index, a unique constraint or a trigger to an
    /// existing table was invisible to the witness. The import then compared versions alone,
    /// skipped the definition, and the missing object first surfaced as a raw SqlException on
    /// the next write. That is how R4-B1's unique index stood as fixed for four days without
    /// existing in any database. The kinds supported here are the ones a module's
    /// 0-validate script actually probes.
    /// Twin implementation: OmpAdminRepository.ReadRequiredDatabaseObjects (§4.1) -- Portal
    /// and HostAgent are two separate import paths and both must see the same objects.
    /// </summary>
    private static IReadOnlyList<RequiredDatabaseObject> ReadRequiredDatabaseObjects(string definitionJson)
    {
        var root = JsonNode.Parse(definitionJson);
        var integrity = root?["integrity"] as JsonObject;
        if (integrity is null)
        {
            return [];
        }

        var required = new List<RequiredDatabaseObject>();
        if (integrity["requiredSchemas"] is JsonArray schemas)
        {
            for (var index = 0; index < schemas.Count; index++)
            {
                var schema = ReadJsonText(schemas[index]);
                required.Add(schema is null
                    // A malformed entry used to be dropped silently, which is the same
                    // fail-open as the old default branch: the witness answered "present"
                    // about something it never looked at. It now forces an apply instead.
                    ? UnverifiableRequiredObject($"integrity.requiredSchemas[{index}] is not a schema name")
                    : new RequiredDatabaseObject("schema", schema, null, null));
            }
        }

        foreach (var (arrayKey, kind) in RequiredDatabaseObjectArrayKinds)
        {
            if (string.Equals(arrayKey, "requiredSchemas", StringComparison.OrdinalIgnoreCase)
                || integrity[arrayKey] is not JsonArray entries)
            {
                continue;
            }

            for (var index = 0; index < entries.Count; index++)
            {
                required.Add(ReadRequiredDatabaseObject(kind, entries[index], $"integrity.{arrayKey}[{index}]"));
            }
        }

        // A definition written by a newer packager can declare an object kind this build has
        // never heard of. Ignoring it is fail-open in the direction that already cost four
        // days; reporting it as unverifiable re-runs the idempotent scripts instead, which is
        // recoverable. Rejecting the definition outright was the alternative and was rejected:
        // module packages and HostAgent are deployed independently, so a forward-compatible
        // declaration must not turn into a hard import failure.
        foreach (var property in integrity)
        {
            if (property.Value is not JsonArray
                || !property.Key.StartsWith("required", StringComparison.OrdinalIgnoreCase)
                || RequiredDatabaseObjectArrayKinds.ContainsKey(property.Key))
            {
                continue;
            }

            required.Add(UnverifiableRequiredObject(
                $"integrity.{property.Key} declares an object kind this platform version cannot probe"));
        }

        return required;
    }

    private static RequiredDatabaseObject ReadRequiredDatabaseObject(string kind, JsonNode? node, string declaration)
    {
        if (node is not JsonObject item)
        {
            return UnverifiableRequiredObject($"{declaration} is not an object");
        }

        var schema = NullIfWhiteSpace(GetJsonString(item, "schema"));
        var name = NullIfWhiteSpace(GetJsonString(item, "name"));
        var table = NullIfWhiteSpace(GetJsonString(item, "table"));
        var source = NullIfWhiteSpace(GetJsonString(item, "source"));

        if (schema is null || name is null)
        {
            return UnverifiableRequiredObject($"{declaration} is missing 'schema' or 'name'");
        }

        // Only a trigger can be probed without knowing its table; every other child object
        // needs one, and guessing would put the witness back to answering "present".
        if (table is null && kind is not ("table" or "trigger"))
        {
            return UnverifiableRequiredObject($"{declaration} is missing 'table'");
        }

        return new RequiredDatabaseObject(kind, schema.Trim(), name.Trim(), source, table?.Trim());
    }

    private static RequiredDatabaseObject UnverifiableRequiredObject(string declaration)
        => new("unverifiable", string.Empty, declaration, null);

    private static string? ReadJsonText(JsonNode? node)
        => node is JsonValue value && value.TryGetValue<string>(out var text)
            ? NullIfWhiteSpace(text)?.Trim()
            : null;

    /// <summary>
    /// Reads the module definition JSON and returns the required database objects that are
    /// missing from the current database, grouped by the script key that owns them. Two
    /// witnesses are consulted: the declared objects under <c>integrity</c> (schemas,
    /// tables, columns, indexes, constraints and triggers) and the definition's own
    /// read-only validation script. An empty result is what lets an import skip the
    /// definition, so anything this method cannot verify is reported as missing (R12-G3).
    /// </summary>
    public async Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> GetMissingRequiredObjectsByScriptKeyAsync(
        string definitionJson,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(definitionJson))
        {
            return new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        }

        var scripts = ReadPortableSqlScripts(definitionJson);
        var requiredObjects = ReadRequiredDatabaseObjects(definitionJson);

        // The validation script is a witness in its own right, so an empty integrity block
        // must no longer short-circuit the whole check (R12-G3).
        if (requiredObjects.Count == 0 && !scripts.Any(IsValidationScript))
        {
            return new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        }

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        return await GetMissingRequiredObjectsByScriptKeyAsync(conn, scripts, requiredObjects, ct);
    }

    private static async Task<Dictionary<string, IReadOnlyList<string>>> GetMissingRequiredObjectsByScriptKeyAsync(
        SqlConnection conn,
        IReadOnlyList<PortableModuleDefinitionSqlScript> scripts,
        IReadOnlyList<RequiredDatabaseObject> requiredObjects,
        CancellationToken ct)
    {
        var result = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var repairScripts = scripts
            .Where(static item => !IsValidationScript(item))
            .ToList();
        var fallbackScript = repairScripts
            .OrderBy(static item => string.Equals(item.Phase, "setup", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(static item => item.Order)
            .FirstOrDefault();

        foreach (var required in requiredObjects)
        {
            // The default branch used to answer "exists" (fail-open): an object kind the
            // witness could not probe was reported as present, and the import was skipped.
            // It now answers "cannot verify" and forces the owning idempotent script to run
            // again -- re-running an idempotent repair is cheap, a silently skipped
            // migration is not (R12-G3).
            var exists = required.Kind switch
            {
                "schema" => await SchemaExistsAsync(conn, required.Schema, ct),
                "table" when required.Name is not null => await TableExistsAsync(conn, required.Schema, required.Name, ct),
                "column" when required.Name is not null && required.Table is not null
                    => await ColumnExistsAsync(conn, required.Schema, required.Table, required.Name, ct),
                "index" when required.Name is not null && required.Table is not null
                    => await IndexExistsAsync(conn, required.Schema, required.Table, required.Name, ct),
                "constraint" when required.Name is not null && required.Table is not null
                    => await ConstraintExistsAsync(conn, required.Schema, required.Table, required.Name, ct),
                "trigger" when required.Name is not null
                    => await TriggerExistsAsync(conn, required.Schema, required.Table, required.Name, ct),
                _ => false
            };
            if (exists)
            {
                continue;
            }

            var owningScript = repairScripts.FirstOrDefault(script => RequiredObjectMatchesScriptSource(required, script))
                ?? fallbackScript;
            if (owningScript is null)
            {
                continue;
            }

            AddMissingRequiredObject(result, owningScript.Key, DescribeRequiredObject(required));
        }

        // Second witness: the module's own validation script. It is embedded in the same
        // definition, it is read-only by contract, and it probes what the author actually
        // cared about -- a module's 0-validate script checks columns, indexes,
        // constraints and triggers, none of which the declared-object list carried before
        // R12-G3. Consulting it here is what makes the version-based skip notice a migration
        // that only adds an index to an existing table.
        var validationSignal = await GetValidationScriptRepairSignalAsync(conn, scripts, ct);
        if (validationSignal is not null)
        {
            // The probe reports that something is missing but not which script owns it, so
            // every idempotent repair script is re-run -- the same answer the unfiltered
            // folder-import repair path already gives when validation reports unhealthy.
            // Scripts that are not idempotent are left out on purpose: the filtered repair
            // path throws on them, which would turn a heal into a failed import.
            foreach (var script in repairScripts.Where(IsIdempotentScript))
            {
                AddMissingRequiredObject(result, script.Key, validationSignal);
            }
        }

        return result.ToDictionary(
            static item => item.Key,
            static item => (IReadOnlyList<string>)item.Value,
            StringComparer.OrdinalIgnoreCase);
    }

    private static void AddMissingRequiredObject(
        Dictionary<string, List<string>> result,
        string scriptKey,
        string description)
    {
        var list = result.GetValueOrDefault(scriptKey);
        if (list is null)
        {
            list = [];
            result[scriptKey] = list;
        }

        list.Add(description);
    }

    private static string DescribeRequiredObject(RequiredDatabaseObject required)
        => required.Kind switch
        {
            "schema" => $"schema {required.Schema}",
            "table" => $"table {required.Schema}.{required.Name}",
            "column" => $"column {required.Schema}.{required.Table}.{required.Name}",
            "index" => $"index {required.Name} on {required.Schema}.{required.Table}",
            "constraint" => $"constraint {required.Name} on {required.Schema}.{required.Table}",
            "trigger" => $"trigger {required.Schema}.{required.Name}",
            "unverifiable" => $"unverifiable declaration: {required.Name}",
            _ => $"unverifiable {required.Kind} {required.Schema}.{required.Name}"
        };

    private static bool IsIdempotentScript(PortableModuleDefinitionSqlScript script)
        => string.Equals(script.Execution, "idempotent", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Runs the definition's own read-only validation script and returns a description when
    /// it reports (or is itself evidence of) a schema that needs repair; null when it reports
    /// healthy or when there is nothing runnable to consult.
    /// </summary>
    private static async Task<string?> GetValidationScriptRepairSignalAsync(
        SqlConnection conn,
        IReadOnlyList<PortableModuleDefinitionSqlScript> scripts,
        CancellationToken ct)
    {
        foreach (var script in scripts.Where(IsValidationScript))
        {
            var sqlText = ResolvePortableSqlText(script);
            if (string.IsNullOrWhiteSpace(sqlText))
            {
                continue;
            }

            var suppliedSha256 = NullIfWhiteSpace(script.Sha256);
            if (suppliedSha256 is not null
                && !string.Equals(suppliedSha256, ComputeTextSha256(sqlText), StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (ValidateReadOnlyModuleDefinitionSql(sqlText) is not null)
            {
                continue;
            }

            // A probe that cannot be run at all (no embedded SQL, wrong hash, not read-only)
            // is a defect in the definition, not a statement about the database. Re-running
            // the repair scripts would not fix it and would do so on every single import, so
            // those cases fall through above; the unfiltered repair path already rejects the
            // definition loudly for exactly those reasons.
            try
            {
                var validation = await ExecuteModuleDefinitionValidationSqlAsync(conn, sqlText, ct);
                if (!validation.IsHealthy)
                {
                    return $"validation script '{script.Key}' reports repair is needed: "
                        + Truncate(validation.Message ?? "no message", 300);
                }
            }
            catch (Exception ex) when (ex is SqlException or InvalidOperationException)
            {
                // A probe that throws hit a missing object with its own SELECT, which is the
                // schema drift we are looking for.
                return $"validation script '{script.Key}' failed: " + Truncate(ex.Message, 300);
            }
        }

        return null;
    }

    private static async Task<bool> SchemaExistsAsync(SqlConnection conn, string schema, CancellationToken ct)
    {
        const string sql = "SELECT 1 FROM sys.schemas WHERE name = @schema;";
        await using var cmd = new SqlCommand(sql, conn);
        Add(cmd, "@schema", schema);
        return await cmd.ExecuteScalarAsync(ct) is not null;
    }

    private static async Task<bool> TableExistsAsync(SqlConnection conn, string schema, string table, CancellationToken ct)
    {
        const string sql = @"
SELECT 1
FROM sys.tables t
INNER JOIN sys.schemas s ON s.schema_id = t.schema_id
WHERE s.name = @schema
  AND t.name = @table;";

        await using var cmd = new SqlCommand(sql, conn);
        Add(cmd, "@schema", schema);
        Add(cmd, "@table", table);
        return await cmd.ExecuteScalarAsync(ct) is not null;
    }

    private static async Task<bool> ColumnExistsAsync(
        SqlConnection conn,
        string schema,
        string table,
        string column,
        CancellationToken ct)
        => await ColumnExistsAsync(conn, null, schema, table, column, ct);

    private static async Task<bool> ColumnExistsAsync(
        SqlConnection conn,
        SqlTransaction? tx,
        string schema,
        string table,
        string column,
        CancellationToken ct)
    {
        const string sql = @"
SELECT 1
FROM sys.columns c
INNER JOIN sys.tables t ON t.object_id = c.object_id
INNER JOIN sys.schemas s ON s.schema_id = t.schema_id
WHERE s.name = @schema
  AND t.name = @table
  AND c.name = @column;";

        await using var cmd = new SqlCommand(sql, conn, tx);
        Add(cmd, "@schema", schema);
        Add(cmd, "@table", table);
        Add(cmd, "@column", column);
        return await cmd.ExecuteScalarAsync(ct) is not null;
    }

    private static async Task<bool> IndexExistsAsync(
        SqlConnection conn,
        string schema,
        string table,
        string index,
        CancellationToken ct)
    {
        const string sql = @"
SELECT 1
FROM sys.indexes i
INNER JOIN sys.tables t ON t.object_id = i.object_id
INNER JOIN sys.schemas s ON s.schema_id = t.schema_id
WHERE s.name = @schema
  AND t.name = @table
  AND i.name = @index;";

        await using var cmd = new SqlCommand(sql, conn);
        Add(cmd, "@schema", schema);
        Add(cmd, "@table", table);
        Add(cmd, "@index", index);
        return await cmd.ExecuteScalarAsync(ct) is not null;
    }

    private static async Task<bool> ConstraintExistsAsync(
        SqlConnection conn,
        string schema,
        string table,
        string constraint,
        CancellationToken ct)
    {
        // sys.objects covers PK/UQ/FK/CHECK/DEFAULT alike, which is what the module
        // validation scripts probe; a UNIQUE constraint also shows up in sys.indexes, so
        // both spellings of "unique" answer here.
        const string sql = @"
SELECT 1
FROM sys.objects o
INNER JOIN sys.tables t ON t.object_id = o.parent_object_id
INNER JOIN sys.schemas s ON s.schema_id = t.schema_id
WHERE s.name = @schema
  AND t.name = @table
  AND o.name = @constraint
UNION ALL
SELECT 1
FROM sys.indexes i
INNER JOIN sys.tables t2 ON t2.object_id = i.object_id
INNER JOIN sys.schemas s2 ON s2.schema_id = t2.schema_id
WHERE s2.name = @schema
  AND t2.name = @table
  AND i.name = @constraint
  AND i.is_unique_constraint = 1;";

        await using var cmd = new SqlCommand(sql, conn);
        Add(cmd, "@schema", schema);
        Add(cmd, "@table", table);
        Add(cmd, "@constraint", constraint);
        return await cmd.ExecuteScalarAsync(ct) is not null;
    }

    private static async Task<bool> TriggerExistsAsync(
        SqlConnection conn,
        string schema,
        string? table,
        string trigger,
        CancellationToken ct)
    {
        // A trigger lives in the schema of the table it is attached to, so the schema is
        // matched through the parent table. The table itself is optional in the declaration
        // because module validation scripts name triggers as schema.name.
        const string sql = @"
SELECT 1
FROM sys.triggers tr
INNER JOIN sys.tables t ON t.object_id = tr.parent_id
INNER JOIN sys.schemas s ON s.schema_id = t.schema_id
WHERE s.name = @schema
  AND tr.name = @trigger
  AND (@table IS NULL OR t.name = @table);";

        await using var cmd = new SqlCommand(sql, conn);
        Add(cmd, "@schema", schema);
        Add(cmd, "@table", table);
        Add(cmd, "@trigger", trigger);
        return await cmd.ExecuteScalarAsync(ct) is not null;
    }

    private static bool RequiredObjectMatchesScriptSource(
        RequiredDatabaseObject required,
        PortableModuleDefinitionSqlScript script)
    {
        if (string.IsNullOrWhiteSpace(required.Source))
        {
            return false;
        }

        return string.Equals(required.Source, script.Path, StringComparison.OrdinalIgnoreCase)
            || string.Equals(required.Source, script.Source, StringComparison.OrdinalIgnoreCase)
            || string.Equals(required.Source, script.Key, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsValidationScript(PortableModuleDefinitionSqlScript script)
        => string.Equals(script.Phase, "validate", StringComparison.OrdinalIgnoreCase)
            || string.Equals(script.Phase, "validation", StringComparison.OrdinalIgnoreCase)
            || string.Equals(script.Execution, "validate", StringComparison.OrdinalIgnoreCase)
            || string.Equals(script.Execution, "validation", StringComparison.OrdinalIgnoreCase);

    private static string? ResolvePortableSqlText(PortableModuleDefinitionSqlScript script)
        => OpenModulePlatform.ModuleDefinitions.ModuleDefinitionSqlOwnership.Decode(
            script.InlineSql, script.Content, script.ContentEncoding);

    private static async Task<string> PatchBootstrapPortalAdminPrincipalAsync(
        SqlConnection conn,
        string sqlText,
        CancellationToken ct)
    {
        if (!sqlText.Contains(BootstrapPortalAdminPrincipalPlaceholder, StringComparison.Ordinal))
        {
            return sqlText;
        }

        var principal = await ResolveExistingBootstrapPortalAdminPrincipalAsync(conn, ct)
            ?? throw new InvalidOperationException(
                "The module definition SQL contains a bootstrap PortalAdmin placeholder, but no existing PortalAdmins principal was found to reuse.");

        return ApplyBootstrapPortalAdminPrincipal(sqlText, principal.Principal, principal.PrincipalType);
    }

    internal static string ApplyBootstrapPortalAdminPrincipal(string sqlText, string principal, string principalType)
    {
        var principalLiteral = ToSqlUnicodeLiteral(principal);
        var principalTypeLiteral = ToSqlUnicodeLiteral(principalType);

        // MatchEvaluator, not the string overload: ToSqlUnicodeLiteral appends a closing
        // quote, so any principal ending in $ produces the Regex substitution token $'
        // ("text after the match") and splices the rest of the script into the literal.
        // A machine account or gMSA (CONTOSO\OMPHOST01$) is an ordinary operator entry.
        // The Bootstrapper fixed exactly this in R5S-G6; both runtime copies were missed
        // (R7-S7).
        var patched = Regex.Replace(
            sqlText,
            @"DECLARE\s+@BootstrapPortalAdminPrincipal\s+nvarchar\(\d+\)\s*=\s*N'(?:''|[^'])*';",
            _ => $"DECLARE @BootstrapPortalAdminPrincipal nvarchar(256) = {principalLiteral};",
            RegexOptions.IgnoreCase);
        patched = Regex.Replace(
            patched,
            @"DECLARE\s+@BootstrapPortalAdminPrincipalType\s+nvarchar\(\d+\)\s*=\s*N'(?:''|[^'])*';",
            _ => $"DECLARE @BootstrapPortalAdminPrincipalType nvarchar(50) = {principalTypeLiteral};",
            RegexOptions.IgnoreCase);

        // Folder import can execute the same portable SQL as Portal repair. Preserve
        // the active bootstrap principal type instead of assuming all installs use ADUser.
        // Only the lookup of the bootstrap principal: the core setup script also migrates
        // stored legacy User rows to ADUser, and those statements must keep their literal.
        patched = Regex.Replace(
            patched,
            @"PrincipalType\s*=\s*N'ADUser'(?=\s+AND\s+(?:\w+\.)?Principal\s*=\s*@BootstrapPortalAdminPrincipal\b)",
            _ => $"PrincipalType = {principalTypeLiteral}",
            RegexOptions.IgnoreCase);
        patched = Regex.Replace(
            patched,
            @"VALUES\s*\(\s*@PortalAdminsRoleId\s*,\s*N'ADUser'\s*,\s*@BootstrapPortalAdminPrincipal\s*\)",
            _ => $"VALUES(@PortalAdminsRoleId, {principalTypeLiteral}, @BootstrapPortalAdminPrincipal)",
            RegexOptions.IgnoreCase);

        return patched;
    }

    private static async Task<BootstrapPortalAdminPrincipal?> ResolveExistingBootstrapPortalAdminPrincipalAsync(
        SqlConnection conn,
        CancellationToken ct)
    {
        const string sql = @"
SELECT TOP (1)
       rp.PrincipalType,
       rp.Principal
FROM omp.RolePrincipals rp
INNER JOIN omp.Roles r ON r.RoleId = rp.RoleId
WHERE r.Name = N'PortalAdmins'
  AND NULLIF(LTRIM(RTRIM(rp.PrincipalType)), N'') IS NOT NULL
  AND NULLIF(LTRIM(RTRIM(rp.Principal)), N'') IS NOT NULL
  AND rp.Principal NOT IN (N'__BOOTSTRAP_PORTAL_ADMIN_PRINCIPAL__', N'REPLACE_ME\UserOrGroup')
ORDER BY CASE rp.PrincipalType WHEN N'ADUser' THEN 0 WHEN N'ADGroup' THEN 1 ELSE 2 END,
         rp.Principal;";

        await using var cmd = new SqlCommand(sql, conn);
        await using var rdr = await cmd.ExecuteReaderAsync(ct);
        if (!await rdr.ReadAsync(ct))
        {
            return null;
        }

        return new BootstrapPortalAdminPrincipal(rdr.GetString(0), rdr.GetString(1));
    }

    private static string ToSqlUnicodeLiteral(string value)
        => "N'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";

    private static async Task<long> InsertModuleDefinitionSqlExecutionAsync(
        SqlConnection conn,
        int moduleDefinitionDocumentId,
        PortableModuleDefinitionSqlScript script,
        string scriptSha256,
        CancellationToken ct)
    {
        const string sql = @"
INSERT INTO omp.ModuleDefinitionSqlExecutions
(
    ModuleDefinitionDocumentId,
    ScriptKey,
    ScriptPhase,
    ScriptOrder,
    ScriptSha256,
    ExecutionStatus
)
VALUES
(
    @moduleDefinitionDocumentId,
    @scriptKey,
    @scriptPhase,
    @scriptOrder,
    @scriptSha256,
    N'Running'
);

SELECT CAST(SCOPE_IDENTITY() AS bigint);";

        await using var cmd = new SqlCommand(sql, conn);
        Add(cmd, "@moduleDefinitionDocumentId", moduleDefinitionDocumentId);
        Add(cmd, "@scriptKey", script.Key);
        Add(cmd, "@scriptPhase", script.Phase);
        Add(cmd, "@scriptOrder", script.Order);
        Add(cmd, "@scriptSha256", scriptSha256);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct));
    }

    private static async Task CompleteModuleDefinitionSqlExecutionAsync(
        SqlConnection conn,
        long executionId,
        string status,
        string? errorMessage,
        CancellationToken ct)
    {
        const string sql = @"
UPDATE omp.ModuleDefinitionSqlExecutions
SET ExecutionStatus = @executionStatus,
    CompletedUtc = SYSUTCDATETIME(),
    ErrorMessage = @errorMessage
WHERE ModuleDefinitionSqlExecutionId = @moduleDefinitionSqlExecutionId;";

        await using var cmd = new SqlCommand(sql, conn);
        Add(cmd, "@moduleDefinitionSqlExecutionId", executionId);
        Add(cmd, "@executionStatus", status);
        Add(cmd, "@errorMessage", Truncate(errorMessage ?? string.Empty, StoredDiagnosticMessageMaxLength));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task<ModuleDefinitionValidationResult> ExecuteModuleDefinitionValidationSqlAsync(
        SqlConnection conn,
        string sqlText,
        CancellationToken ct)
    {
        ModuleDefinitionValidationResult? result = null;
        foreach (var batch in SplitSqlBatches(sqlText))
        {
            if (string.IsNullOrWhiteSpace(batch))
            {
                continue;
            }

            await using var cmd = new SqlCommand(batch, conn)
            {
                CommandTimeout = 3600
            };
            await using var rdr = await cmd.ExecuteReaderAsync(ct);
            do
            {
                if (await rdr.ReadAsync(ct))
                {
                    result = ReadModuleDefinitionValidationResult(rdr);
                }
            }
            while (await rdr.NextResultAsync(ct));
        }

        return result ?? new ModuleDefinitionValidationResult(
            false,
            "The validation script did not return a result row.");
    }

    private static ModuleDefinitionValidationResult ReadModuleDefinitionValidationResult(SqlDataReader rdr)
    {
        var healthyOrdinal = TryGetOrdinal(rdr, "IsHealthy") ?? 0;
        if (healthyOrdinal >= rdr.FieldCount)
        {
            throw new InvalidOperationException("The validation result must contain an IsHealthy column or at least one column.");
        }

        var messageOrdinal = TryGetOrdinal(rdr, "Message");
        var isHealthy = ConvertValidationBoolean(rdr.GetValue(healthyOrdinal))
            ?? throw new InvalidOperationException("The validation result IsHealthy value must be true/false or 1/0.");
        var message = messageOrdinal.HasValue && !rdr.IsDBNull(messageOrdinal.Value)
            ? Convert.ToString(rdr.GetValue(messageOrdinal.Value))
            : null;

        return new ModuleDefinitionValidationResult(isHealthy, message);
    }

    private static int? TryGetOrdinal(SqlDataReader rdr, string name)
    {
        for (var index = 0; index < rdr.FieldCount; index++)
        {
            if (string.Equals(rdr.GetName(index), name, StringComparison.OrdinalIgnoreCase))
            {
                return index;
            }
        }

        return null;
    }

    private static bool? ConvertValidationBoolean(object? value)
    {
        if (value is null or DBNull)
        {
            return null;
        }

        if (value is bool boolean)
        {
            return boolean;
        }

        if (value is byte or short or int or long or decimal)
        {
            return Convert.ToDecimal(value) != 0m;
        }

        var text = Convert.ToString(value)?.Trim();
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        return text.ToLowerInvariant() switch
        {
            "1" or "true" or "ok" or "healthy" or "pass" or "passed" => true,
            "0" or "false" or "error" or "unhealthy" or "fail" or "failed" => false,
            _ => null
        };
    }

    private static async Task ExecuteSqlBatchesAsync(SqlConnection conn, string sqlText, CancellationToken ct)
    {
        foreach (var batch in SplitSqlBatches(sqlText))
        {
            if (string.IsNullOrWhiteSpace(batch))
            {
                continue;
            }

            await using var cmd = new SqlCommand(batch, conn)
            {
                CommandTimeout = 3600
            };
            await cmd.ExecuteNonQueryAsync(ct);
        }
    }

    private static IEnumerable<string> SplitSqlBatches(string sqlText)
    {
        var batch = new StringBuilder();
        using var reader = new StringReader(sqlText);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (Regex.IsMatch(line, @"^\s*GO(?:\s+[0-9]+)?\s*(?:--.*)?$", RegexOptions.IgnoreCase))
            {
                yield return batch.ToString();
                batch.Clear();
                continue;
            }

            batch.AppendLine(line);
        }

        yield return batch.ToString();
    }

    /// <summary>
    /// Replaces comments and string literals with equal-length blanks so the safety scans below
    /// match real statements only.
    /// </summary>
    /// <remarks>
    /// Without this the scans read prose. A comment reading "DELETE: channels with job or review
    /// history are hidden" was flagged as an unsafe DELETE, which blocked two module definitions
    /// at import. The failure stayed invisible until R7-G1 stopped routing packages with failed
    /// items to processed, so items had been dropping silently for some time. Blanking rather
    /// than removing keeps offsets stable for the ON DELETE lookbehind (R8-P3-14).
    /// </remarks>
    private static string BlankSqlCommentsAndLiterals(string sqlText)
    {
        var buffer = new StringBuilder(sqlText.Length);
        var index = 0;
        while (index < sqlText.Length)
        {
            var current = sqlText[index];

            if (current == '-' && index + 1 < sqlText.Length && sqlText[index + 1] == '-')
            {
                while (index < sqlText.Length && sqlText[index] != '\n' && sqlText[index] != '\r')
                {
                    buffer.Append(' ');
                    index++;
                }

                continue;
            }

            if (current == '/' && index + 1 < sqlText.Length && sqlText[index + 1] == '*')
            {
                var depth = 0;
                while (index < sqlText.Length)
                {
                    if (sqlText[index] == '/' && index + 1 < sqlText.Length && sqlText[index + 1] == '*')
                    {
                        depth++;
                        buffer.Append("  ");
                        index += 2;
                        continue;
                    }

                    if (sqlText[index] == '*' && index + 1 < sqlText.Length && sqlText[index + 1] == '/')
                    {
                        depth--;
                        buffer.Append("  ");
                        index += 2;
                        if (depth <= 0)
                        {
                            break;
                        }

                        continue;
                    }

                    buffer.Append(sqlText[index] == '\n' || sqlText[index] == '\r' ? sqlText[index] : ' ');
                    index++;
                }

                continue;
            }

            if (current == '\'')
            {
                buffer.Append(' ');
                index++;
                while (index < sqlText.Length)
                {
                    if (sqlText[index] == '\'')
                    {
                        buffer.Append(' ');
                        index++;

                        // A doubled quote is an escaped quote inside the literal, not its end.
                        if (index < sqlText.Length && sqlText[index] == '\'')
                        {
                            buffer.Append(' ');
                            index++;
                            continue;
                        }

                        break;
                    }

                    buffer.Append(sqlText[index] == '\n' || sqlText[index] == '\r' ? sqlText[index] : ' ');
                    index++;
                }

                continue;
            }

            buffer.Append(current);
            index++;
        }

        return buffer.ToString();
    }

    // Configuration ownership is parsed by the source-linked guard first. The
    // guard includes table-targeted DBCC and global sp_updatestats/sp_createstats.
    // existing artifact/pointer rules below retain their stored-body exceptions.
    // See docs/MODULE_DEFINITIONS.md for the ownership model and analysis scope.
    internal static string? ValidateSafeModuleDefinitionSql(string sqlText)
    {
        // OMP-MODULE-SQL-CONFIG-OWNERSHIP: inspect parsed SQL before blanking literals.
        var configurationOwnership = OpenModulePlatform.ModuleDefinitions.ModuleDefinitionSqlOwnership.Validate(sqlText);
        if (configurationOwnership is not null) return configurationOwnership;

        sqlText = BlankSqlCommentsAndLiterals(sqlText);

        if (Regex.IsMatch(sqlText, @"(?im)^\s*USE\s+(?:\[[^\]]+\]|[A-Za-z0-9_]+)\s*;?\s*$"))
        {
            return "Module definition SQL must not contain USE database directives.";
        }

        // Module definition setup scripts are allowed to perform bounded schema maintenance,
        // such as dropping/recreating indexes or constraints. Keep this guard focused on
        // destructive operations that remove data-bearing roots.
        if (Regex.IsMatch(sqlText, @"(?is)\bDROP\s+(?:DATABASE|SCHEMA|TABLE)\b"))
        {
            return "The script contains DROP DATABASE, DROP SCHEMA, or DROP TABLE.";
        }

        if (Regex.IsMatch(sqlText, @"(?is)\bTRUNCATE\s+TABLE\b"))
        {
            return "The script contains TRUNCATE TABLE.";
        }

        var artifactOwnershipSql = ExcludeStoredModuleBodiesFromArtifactOwnershipScan(sqlText);
        if (ContainsDirectModuleDefinitionTableWrite(artifactOwnershipSql, "Artifacts")
            || ContainsDirectModuleDefinitionTableDelete(artifactOwnershipSql, "Artifacts"))
        {
            return "Module definition SQL must not register or mutate omp.Artifacts; artifact registration is owned by the artifact import path.";
        }

        if (ContainsModuleDefinitionColumnWrite(artifactOwnershipSql, "InstanceTemplateAppInstances", "DesiredArtifactId")
            || ContainsModuleDefinitionColumnWrite(artifactOwnershipSql, "AppInstances", "ArtifactId"))
        {
            return "Module definition SQL must not write omp.InstanceTemplateAppInstances.DesiredArtifactId or omp.AppInstances.ArtifactId; artifact selection is owned by artifact auto-apply.";
        }

        var unsafeDeleteStatement = ExtractDeleteStatements(sqlText)
            .FirstOrDefault(static statement => !Regex.IsMatch(statement, @"(?is)\bWHERE\b"));
        if (unsafeDeleteStatement is not null)
        {
            return "The script contains DELETE without a WHERE clause.";
        }

        return null;
    }

    private static string ExcludeStoredModuleBodiesFromArtifactOwnershipScan(string sqlText)
        => string.Join(
            ";" + Environment.NewLine,
            SplitSqlBatches(sqlText).Where(static batch => !Regex.IsMatch(
                batch,
                @"(?is)^\s*(?:CREATE(?:\s+OR\s+ALTER)?|ALTER)\s+(?:PROC(?:EDURE)?|TRIGGER|FUNCTION)\b")));

    private static bool ContainsDirectModuleDefinitionTableWrite(string sqlText, string tableName)
    {
        var qualifiedTable = BuildOmpQualifiedIdentifierPattern(tableName);
        const string top = @"(?:TOP\s*(?:\([^)]*\)|\d+)(?:\s+PERCENT)?\s+)?";
        if (Regex.IsMatch(
            sqlText,
            $@"(?is)\b(?:INSERT\s+{top}(?:INTO\s+)?|UPDATE\s+{top}|MERGE\s+{top}(?:INTO\s+)?){qualifiedTable}"))
        {
            return true;
        }

        if (Regex.IsMatch(
            sqlText,
            $@"(?is)\bUPDATE\s+{top}(?<alias>\[[^\]]+\]|""[^""]+""|[A-Za-z_][A-Za-z0-9_]*)\s+SET\b(?:(?!;|^\s*GO\b).)*?\bFROM\s+{qualifiedTable}(?:\s+WITH\s*\([^)]*\))?\s+(?:AS\s+)?\k<alias>"))
        {
            return true;
        }

        // OUTPUT ... INTO writes rows into the table without an INSERT/UPDATE/MERGE
        // keyword in front of the table name.
        if (Regex.IsMatch(
            sqlText,
            $@"(?ims)\bOUTPUT\b(?:(?!;|^\s*GO\b).)*?\bINTO\s+{qualifiedTable}"))
        {
            return true;
        }

        // A CTE over the table can be the DML target; SQL Server writes the base table.
        return ContainsModuleDefinitionCteWrite(sqlText, qualifiedTable, columnPattern: null);
    }

    private static bool ContainsDirectModuleDefinitionTableDelete(string sqlText, string tableName)
    {
        var qualifiedTable = BuildOmpQualifiedIdentifierPattern(tableName);
        const string top = @"(?:TOP\s*(?:\([^)]*\)|\d+)(?:\s+PERCENT)?\s+)?";
        if (Regex.IsMatch(sqlText, $@"(?is)\bDELETE\s+{top}(?:FROM\s+)?{qualifiedTable}"))
        {
            return true;
        }

        // DELETE <alias> FROM ... <table> [AS] <alias> — the alias form the UPDATE side already
        // guards. Without it `DELETE a FROM omp.Artifacts AS a WHERE a.ArtifactId = 1` passed:
        // the table never sits directly after DELETE or FROM, so the pattern above cannot see it.
        // Binding the deleted alias to the qualified table also covers the JOIN form
        // (`DELETE a FROM omp.Artifacts a JOIN ...`), which is why the table is matched anywhere
        // inside the FROM clause rather than only at its head.
        // Verified ALLOWED on all three mirrors before this change (independent review 2026-09-02).
        if (Regex.IsMatch(
            sqlText,
            $@"(?is)\bDELETE\s+{top}(?<alias>\[[^\]]+\]|""[^""]+""|[A-Za-z_][A-Za-z0-9_]*)\s+FROM\b"
            + $@"(?:(?!;|^\s*GO\b).)*?{qualifiedTable}(?:\s+WITH\s*\([^)]*\))?\s+(?:AS\s+)?"
            + @"\k<alias>(?![A-Za-z0-9_])"))
        {
            return true;
        }

        return ContainsModuleDefinitionCteWrite(sqlText, qualifiedTable, columnPattern: null);
    }

    // Matches a CTE whose body reads the given table and that is the target of a
    // following UPDATE or DELETE FROM. When columnPattern is supplied, only an UPDATE
    // whose top-level SET assignments write that column counts.
    private static bool ContainsModuleDefinitionCteWrite(string sqlText, string qualifiedTable, string? columnPattern)
    {
        const string alias = @"(?:\[[^\]]+\]|""[^""]+""|[A-Za-z_][A-Za-z0-9_]*)";
        foreach (Match cte in Regex.Matches(
            sqlText,
            $@"(?is)\b(?<name>{alias})\s+AS\s*\((?<body>[^()]*(?:\([^()]*\)[^()]*)*)\)\s*(?:UPDATE\s+\k<name>(?![A-Za-z0-9_])\s+SET\b|DELETE\s+(?:FROM\s+)?\k<name>(?![A-Za-z0-9_]))"))
        {
            if (!Regex.IsMatch(cte.Groups["body"].Value, qualifiedTable))
            {
                continue;
            }

            if (columnPattern is null)
            {
                return true;
            }

            var assignments = ExtractModuleDefinitionAssignments(sqlText, cte.Index + cte.Length, "WHERE");
            if (ContainsModuleDefinitionColumnAssignment(assignments, columnPattern, alias))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ContainsModuleDefinitionColumnWrite(
        string sqlText,
        string tableName,
        string columnName)
    {
        var qualifiedTable = BuildOmpQualifiedIdentifierPattern(tableName);
        var column = BuildSqlIdentifierPattern(columnName);
        const string top = @"(?:TOP\s*(?:\([^)]*\)|\d+)(?:\s+PERCENT)?\s+)?";
        const string alias = @"(?:\[[^\]]+\]|""[^""]+""|[A-Za-z_][A-Za-z0-9_]*)";
        const string tableHint = @"(?:\s+WITH\s*\([^)]*\))?";

        if (Regex.Matches(
                sqlText,
                $@"(?is)\bINSERT\s+{top}(?:INTO\s+)?{qualifiedTable}{tableHint}\s*\((?<columns>[^)]*)\)")
            .Cast<Match>()
            .Any(insert => Regex.IsMatch(insert.Groups["columns"].Value, column, RegexOptions.IgnoreCase)))
        {
            return true;
        }

        // A positional INSERT (VALUES/SELECT/DEFAULT VALUES without a column list) has no
        // list to scan and can target the owned column by ordinal position.
        if (Regex.IsMatch(
            sqlText,
            $@"(?is)\bINSERT\s+{top}(?:INTO\s+)?{qualifiedTable}{tableHint}(?!\s*\()"))
        {
            return true;
        }

        if (Regex.Matches(
                sqlText,
                $@"(?is)\bUPDATE\s+{top}{qualifiedTable}{tableHint}(?:\s+(?:AS\s+)?{alias})?\s+SET\b")
            .Cast<Match>()
            .Select(update => ExtractModuleDefinitionAssignments(
                sqlText,
                update.Index + update.Length,
                "WHERE"))
            .Any(assignments => ContainsModuleDefinitionColumnAssignment(assignments, column, alias)))
        {
            return true;
        }

        if (Regex.Matches(
                sqlText,
                $@"(?is)\bUPDATE\s+{top}(?<targetAlias>{alias})\s+SET\b(?<assignments>.*?)\bFROM\s+{qualifiedTable}{tableHint}\s+(?:AS\s+)?\k<targetAlias>")
            .Cast<Match>()
            .Any(update => ContainsModuleDefinitionColumnAssignment(update.Groups["assignments"].Value, column, alias)))
        {
            return true;
        }

        foreach (var body in Regex.Matches(
                sqlText,
                $@"(?is)\bMERGE\s+{top}(?:INTO\s+)?{qualifiedTable}{tableHint}(?<body>.*?)(?=;|^\s*GO\b|\z)")
            .Cast<Match>()
            .Select(merge => merge.Groups["body"].Value))
        {
            if (Regex.Matches(body, @"(?is)\bINSERT\s*\((?<columns>[^)]*)\)")
                .Cast<Match>()
                .Any(match => Regex.IsMatch(match.Groups["columns"].Value, column, RegexOptions.IgnoreCase)))
            {
                return true;
            }

            // WHEN NOT MATCHED THEN INSERT VALUES(...) has no column list to scan and can
            // target the owned column by ordinal position.
            if (Regex.IsMatch(body, @"(?is)\bINSERT\b(?!\s*\()"))
            {
                return true;
            }

            if (Regex.Matches(body, @"(?is)\bUPDATE\s+SET\b")
                .Cast<Match>()
                .Select(set => ExtractModuleDefinitionAssignments(
                    body,
                    set.Index + set.Length,
                    "WHEN"))
                .Any(assignments => ContainsModuleDefinitionColumnAssignment(assignments, column, alias)))
            {
                return true;
            }
        }

        // OUTPUT ... INTO with a column list naming the owned column, or without a column
        // list at all (positional), writes the column without INSERT/UPDATE/MERGE in
        // front of the table name.
        if (Regex.Matches(
                sqlText,
                $@"(?ims)\bOUTPUT\b(?:(?!;|^\s*GO\b).)*?\bINTO\s+{qualifiedTable}{tableHint}\s*\((?<columns>[^)]*)\)")
            .Cast<Match>()
            .Any(output => Regex.IsMatch(output.Groups["columns"].Value, column, RegexOptions.IgnoreCase)))
        {
            return true;
        }

        if (Regex.IsMatch(
            sqlText,
            $@"(?ims)\bOUTPUT\b(?:(?!;|^\s*GO\b).)*?\bINTO\s+{qualifiedTable}{tableHint}(?!\s*\()"))
        {
            return true;
        }

        // A CTE over the table can be the UPDATE target; SQL Server writes the base table.
        return ContainsModuleDefinitionCteWrite(sqlText, qualifiedTable, column);
    }

    private static bool ContainsModuleDefinitionColumnAssignment(
        string assignments,
        string columnPattern,
        string aliasPattern)
        => Regex.IsMatch(
            assignments,
            $@"(?is)(?:\A|,)\s*(?:{aliasPattern}\s*\.\s*)?{columnPattern}\s*[-+*/%&^|]?=");

    // Returns the SET assignments starting at startIndex, stopping at the first
    // terminator (';', a GO line, or one of the given keywords) found at parenthesis
    // depth zero and outside any CASE...END block. A regex lookahead cannot express
    // that, and stopping early was a confirmed bypass: a WHERE inside a subquery, a
    // WHEN inside a CASE expression, or a parameter named @Where all truncated the
    // scan before the real assignment.
    private static string ExtractModuleDefinitionAssignments(
        string sqlText,
        int startIndex,
        params string[] terminatorKeywords)
    {
        var depth = 0;
        var caseDepth = 0;
        for (var index = startIndex; index < sqlText.Length; index++)
        {
            var current = sqlText[index];
            if (current == '(')
            {
                depth++;
                continue;
            }

            if (current == ')')
            {
                if (depth > 0)
                {
                    depth--;
                }

                continue;
            }

            if (depth != 0)
            {
                continue;
            }

            if (caseDepth > 0)
            {
                if (IsSqlKeywordAt(sqlText, index, "CASE"))
                {
                    caseDepth++;
                }
                else if (IsSqlKeywordAt(sqlText, index, "END"))
                {
                    caseDepth--;
                }

                continue;
            }

            if (current == ';'
                || ((current == '\r' || current == '\n') && IsGoBatchSeparatorAt(sqlText, index))
                || terminatorKeywords.Any(keyword => IsSqlKeywordAt(sqlText, index, keyword)))
            {
                return sqlText[startIndex..index];
            }

            if (IsSqlKeywordAt(sqlText, index, "CASE"))
            {
                caseDepth++;
            }
        }

        return sqlText[startIndex..];
    }

    private static bool IsGoBatchSeparatorAt(string sqlText, int lineBreakIndex)
    {
        var index = lineBreakIndex + 1;
        if (sqlText[lineBreakIndex] == '\r' && index < sqlText.Length && sqlText[index] == '\n')
        {
            index++;
        }

        while (index < sqlText.Length && (sqlText[index] == ' ' || sqlText[index] == '\t'))
        {
            index++;
        }

        return IsSqlKeywordAt(sqlText, index, "GO");
    }

    private static bool IsSqlKeywordAt(string sqlText, int index, string keyword)
    {
        // A preceding '@' keeps parameters such as @Where from counting as keywords.
        if (index > 0 && (char.IsLetterOrDigit(sqlText[index - 1]) || sqlText[index - 1] is '_' or '@' or '#' or '$'))
        {
            return false;
        }

        if (index + keyword.Length > sqlText.Length)
        {
            return false;
        }

        if (!sqlText.AsSpan(index, keyword.Length).Equals(keyword, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var after = index + keyword.Length;
        return after >= sqlText.Length
            || !(char.IsLetterOrDigit(sqlText[after]) || sqlText[after] is '_' or '#' or '$');
    }

    private static string BuildOmpQualifiedIdentifierPattern(string tableName)
        => $@"(?:\[omp\]|""omp""|omp)\s*\.\s*{BuildSqlIdentifierPattern(tableName)}";

    private static string BuildSqlIdentifierPattern(string identifier)
    {
        var escaped = Regex.Escape(identifier);
        return $@"(?:\[{escaped}\]|""{escaped}""|{escaped})(?![A-Za-z0-9_])";
    }

    private static IEnumerable<string> ExtractDeleteStatements(string sqlText)
    {
        foreach (var batch in SplitSqlBatches(sqlText))
        {
            foreach (Match match in Regex.Matches(
                batch,
                @"(?ims)\bDELETE\b(?<statement>.*?)(?=;|^\s*(?:GO|INSERT|UPDATE|DELETE|MERGE|CREATE|ALTER|DROP|TRUNCATE|EXEC(?:UTE)?|GRANT|REVOKE|DENY|SELECT)\b|\z)"))
            {
                if (IsForeignKeyOnDeleteClause(batch, match.Index))
                {
                    continue;
                }

                var statement = ("DELETE" + match.Groups["statement"].Value).Trim();
                if (!string.IsNullOrWhiteSpace(statement))
                {
                    yield return statement;
                }
            }
        }
    }

    private static bool IsForeignKeyOnDeleteClause(string sqlText, int deleteIndex)
    {
        var beforeDelete = sqlText[..deleteIndex].TrimEnd();
        // THEN as well as ON: "WHEN NOT MATCHED BY SOURCE THEN DELETE" is a MERGE action whose
        // scope is the merge predicate, so requiring a WHERE on it is meaningless -- but the
        // scan read it as an unguarded delete and blocked a module definition at import. Same
        // false-positive class as the comment scanning (R8-P3-14).
        return Regex.IsMatch(beforeDelete, @"(?is)\b(?:ON|THEN)$");
    }

    private static string? ValidateReadOnlyModuleDefinitionSql(string sqlText)
    {
        var safety = ValidateSafeModuleDefinitionSql(sqlText);
        if (safety is not null)
        {
            return safety;
        }

        return Regex.IsMatch(
            sqlText,
            @"(?is)\b(?:INSERT|UPDATE|DELETE|MERGE|CREATE|ALTER|DROP|TRUNCATE|EXEC(?:UTE)?|GRANT|REVOKE|DENY)\b")
            ? "Validation SQL must be read-only and return an IsHealthy result."
            : null;
    }

    private static string ComputeTextSha256(string text)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    private static string GetJsonString(JsonObject obj, string propertyName, string defaultValue = "")
    {
        if (!obj.TryGetPropertyValue(propertyName, out var node) || node is null)
        {
            return defaultValue;
        }

        return node is JsonValue value && value.TryGetValue<string>(out var text)
            ? text.Trim()
            : defaultValue;
    }

    private static int GetJsonInt(JsonObject obj, string propertyName, int defaultValue)
    {
        if (!obj.TryGetPropertyValue(propertyName, out var node) || node is not JsonValue value)
        {
            return defaultValue;
        }

        if (value.TryGetValue<int>(out var number))
        {
            return number;
        }

        return value.TryGetValue<string>(out var text)
            && int.TryParse(text, out var parsed)
            ? parsed
            : defaultValue;
    }

    private static string? NullIfWhiteSpace(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static IReadOnlyList<string> ReadRequiredRootSections(
        string definitionJson,
        string appKey,
        string packageType,
        string? targetName)
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(definitionJson);
        }
        catch (JsonException)
        {
            return [];
        }

        if (root?["artifactConfigurationFiles"] is not JsonArray files)
        {
            return [];
        }

        foreach (var item in files.OfType<JsonObject>())
        {
            var itemAppKey = GetJsonString(item, "appKey");
            var itemPackageType = GetJsonString(item, "packageType");
            var itemTargetName = GetJsonString(item, "targetName");
            var itemRelativePath = GetJsonString(item, "relativePath");

            if (!string.Equals(itemAppKey, appKey, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(itemPackageType, packageType, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(itemTargetName, targetName, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(itemRelativePath, "appsettings.json", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            return ReadStringArray(item, "requiredRootSections");
        }

        return [];
    }

    private static IReadOnlyList<string> ReadStringArray(JsonObject obj, string propertyName)
    {
        if (obj[propertyName] is not JsonArray array)
        {
            return [];
        }

        return
        [
            .. array
                .OfType<JsonValue>()
                .Select(value => value.TryGetValue<string>(out var text) ? text : null)
                .Where(text => !string.IsNullOrWhiteSpace(text))
                .Select(text => text!)
        ];
    }

    private async Task<ArtifactAutoApplyTarget?> ReadArtifactAutoApplyTargetAsync(
        SqlConnection conn,
        int artifactId,
        CancellationToken ct)
    {
        const string sql = @"
SELECT artifact.ArtifactId,
       app.AppId,
       artifact.Version,
       artifact.PackageType,
       app.AppType
FROM omp.Artifacts artifact
INNER JOIN omp.Apps app
    ON app.AppId = artifact.AppId
WHERE artifact.ArtifactId = @artifactId
  AND artifact.IsEnabled = 1
  AND app.IsEnabled = 1;";

        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("@artifactId", artifactId);
        await using var rdr = await cmd.ExecuteReaderAsync(ct);
        if (!await rdr.ReadAsync(ct))
        {
            return null;
        }

        return new ArtifactAutoApplyTarget(
            rdr.GetInt32(0),
            rdr.GetInt32(1),
            rdr.GetString(2),
            rdr.GetString(3),
            rdr.GetString(4));
    }

    private static async Task<int> ApplyArtifactToIntRowsAsync(
        SqlConnection conn,
        int artifactId,
        string targetVersion,
        string selectSql,
        string updateSql,
        int appId,
        CancellationToken ct,
        string table,
        ICollection<ArtifactPointerMove> moves)
    {
        var pending = new List<(int RowId, int? OldArtifactId, string? OldVersion)>();
        await using (var select = new SqlCommand(selectSql, conn))
        {
            select.Parameters.AddWithValue("@artifactId", artifactId);
            select.Parameters.AddWithValue("@appId", appId);
            await using var rdr = await select.ExecuteReaderAsync(ct);
            while (await rdr.ReadAsync(ct))
            {
                var oldVersion = rdr.IsDBNull(2) ? null : rdr.GetString(2);
                if (ShouldAutoApplyImportedArtifact(targetVersion, oldVersion))
                {
                    pending.Add((rdr.GetInt32(0), rdr.IsDBNull(1) ? null : rdr.GetInt32(1), oldVersion));
                }
            }
        }

        var updated = 0;
        foreach (var (rowId, oldArtifactId, oldVersion) in pending)
        {
            // The UPDATE commits the move and reports it back in the same statement:
            // OUTPUT DELETED.* INTO a table variable carries the old pointer
            // atomically, so the recorded old id can never be stale. INTO (rather
            // than a bare OUTPUT) also works when the pointer table has enabled
            // triggers. The reader is closed (end of this block) before
            // the next row runs on the connection, which has no MARS. A row that no
            // longer differs (moved by a concurrent import after the SELECT) yields
            // no OUTPUT row and is not counted, instead of being overwritten blindly.
            // The old version comes from the SELECT above, matched by old id with a
            // null fallback, and the new version is the imported artifact's.
            await using (var update = new SqlCommand(updateSql, conn))
            {
                update.Parameters.AddWithValue("@artifactId", artifactId);
                update.Parameters.AddWithValue("@rowId", rowId);
                await using var changed = await update.ExecuteReaderAsync(ct);
                while (await changed.ReadAsync(ct))
                {
                    updated++;
                    var committedOldId = changed.IsDBNull(1) ? (int?)null : changed.GetInt32(1);
                    moves.Add(new ArtifactPointerMove(
                        table,
                        changed.GetInt32(0).ToString(System.Globalization.CultureInfo.InvariantCulture),
                        committedOldId,
                        committedOldId == oldArtifactId ? oldVersion : null,
                        changed.GetInt32(2),
                        targetVersion));
                }
            }
        }

        return updated;
    }

    private static async Task<int> ApplyArtifactToGuidRowsAsync(
        SqlConnection conn,
        int artifactId,
        string targetVersion,
        string selectSql,
        string updateSql,
        int appId,
        CancellationToken ct,
        string table,
        ICollection<ArtifactPointerMove> moves)
    {
        var pending = new List<(Guid RowId, int? OldArtifactId, string? OldVersion)>();
        await using (var select = new SqlCommand(selectSql, conn))
        {
            select.Parameters.AddWithValue("@artifactId", artifactId);
            select.Parameters.AddWithValue("@appId", appId);
            await using var rdr = await select.ExecuteReaderAsync(ct);
            while (await rdr.ReadAsync(ct))
            {
                var oldVersion = rdr.IsDBNull(2) ? null : rdr.GetString(2);
                if (ShouldAutoApplyImportedArtifact(targetVersion, oldVersion))
                {
                    pending.Add((rdr.GetGuid(0), rdr.IsDBNull(1) ? null : rdr.GetInt32(1), oldVersion));
                }
            }
        }

        var updated = 0;
        foreach (var (rowId, oldArtifactId, oldVersion) in pending)
        {
            // Same atomic OUTPUT contract as the int-keyed twin above.
            await using (var update = new SqlCommand(updateSql, conn))
            {
                update.Parameters.AddWithValue("@artifactId", artifactId);
                update.Parameters.AddWithValue("@rowId", rowId);
                await using var changed = await update.ExecuteReaderAsync(ct);
                while (await changed.ReadAsync(ct))
                {
                    updated++;
                    var committedOldId = changed.IsDBNull(1) ? (int?)null : changed.GetInt32(1);
                    moves.Add(new ArtifactPointerMove(
                        table,
                        changed.GetGuid(0).ToString("D", System.Globalization.CultureInfo.InvariantCulture),
                        committedOldId,
                        committedOldId == oldArtifactId ? oldVersion : null,
                        changed.GetInt32(2),
                        targetVersion));
                }
            }
        }

        return updated;
    }

    private static bool IsArtifactPackageCompatibleWithAppType(string packageType, string appType)
        => (packageType.Equals("web-app", StringComparison.OrdinalIgnoreCase)
                && (appType.Equals("Portal", StringComparison.OrdinalIgnoreCase)
                    || appType.Equals("WebApp", StringComparison.OrdinalIgnoreCase)
                    || appType.Equals("web", StringComparison.OrdinalIgnoreCase)))
            || (packageType.Equals("service-app", StringComparison.OrdinalIgnoreCase)
                && appType.Equals("ServiceApp", StringComparison.OrdinalIgnoreCase))
            || (packageType.Equals("worker", StringComparison.OrdinalIgnoreCase)
                && appType.Equals("Worker", StringComparison.OrdinalIgnoreCase))
            || (packageType.Equals("host-agent", StringComparison.OrdinalIgnoreCase)
                && appType.Equals("HostAgent", StringComparison.OrdinalIgnoreCase))
            || (packageType.Equals("worker-host", StringComparison.OrdinalIgnoreCase)
                && appType.Equals("WorkerHost", StringComparison.OrdinalIgnoreCase));

    private static bool ShouldAutoApplyImportedArtifact(string targetVersion, string? currentVersion)
        => string.IsNullOrWhiteSpace(currentVersion)
            || ArtifactVersionComparer.Compare(targetVersion, currentVersion) > 0;

    private static async Task EnsureDashboardWidgetTablesAsync(
        SqlConnection conn,
        SqlTransaction tx,
        CancellationToken ct)
    {
        const string sql = @"
SELECT CASE
    WHEN OBJECT_ID(N'omp_portal.widgets', N'U') IS NOT NULL
     AND OBJECT_ID(N'omp_portal.widget_permissions', N'U') IS NOT NULL
     AND OBJECT_ID(N'omp.Permissions', N'U') IS NOT NULL
     AND OBJECT_ID(N'omp.Roles', N'U') IS NOT NULL
     AND COL_LENGTH(N'omp_portal.widgets', N'widget_version') IS NOT NULL
    THEN CAST(1 AS bit)
    ELSE CAST(0 AS bit)
END;";

        await using var cmd = new SqlCommand(sql, conn, tx);
        var value = await cmd.ExecuteScalarAsync(ct);
        if (value is not bool isAvailable || !isAvailable)
        {
            throw new InvalidOperationException(
                "Portal dashboard widget tables are not available. Apply the Portal module definition before importing dashboard widgets through HostAgent.");
        }
    }

    private static async Task EnsureWidgetRuntimeDataTablesAsync(
        SqlConnection conn,
        SqlTransaction tx,
        CancellationToken ct)
    {
        const string sql = @"
SELECT CASE
    WHEN OBJECT_ID(N'omp_portal.widgets', N'U') IS NOT NULL
     AND OBJECT_ID(N'omp_portal.widget_data', N'U') IS NOT NULL
     AND OBJECT_ID(N'omp_portal.widget_binary_data', N'U') IS NOT NULL
    THEN CAST(1 AS bit)
    ELSE CAST(0 AS bit)
END;";

        await using var cmd = new SqlCommand(sql, conn, tx);
        var value = await cmd.ExecuteScalarAsync(ct);
        if (value is not bool isAvailable || !isAvailable)
        {
            throw new InvalidOperationException(
                "Portal widget runtime data tables are not available. Apply the Portal module definition before importing widget runtime data through HostAgent.");
        }
    }

    private static async Task<int?> GetWidgetRuntimeDataWidgetIdAsync(
        SqlConnection conn,
        SqlTransaction tx,
        string widgetKey,
        CancellationToken ct)
    {
        const string sql = @"
SELECT widget_id
FROM omp_portal.widgets
WHERE widget_key = @widget_key;";

        await using var cmd = new SqlCommand(sql, conn, tx);
        cmd.Parameters.Add("@widget_key", SqlDbType.NVarChar, 200).Value = widgetKey;
        var result = await cmd.ExecuteScalarAsync(ct);
        return result is null || result == DBNull.Value
            ? null
            : Convert.ToInt32(result);
    }

    private static async Task<long?> FindExistingWidgetRuntimeBinaryDataIdAsync(
        SqlConnection conn,
        SqlTransaction tx,
        PortableWidgetRuntimeBinaryData binary,
        CancellationToken ct)
    {
        const string sql = @"
SELECT TOP (1) binary_data_id
FROM omp_portal.widget_binary_data
WHERE owner_ref = @owner_ref
  AND content_hash = @content_hash
  AND content_length = @content_length
ORDER BY binary_data_id;";

        await using var cmd = new SqlCommand(sql, conn, tx);
        AddWidgetRuntimeBinaryIdentityParameters(cmd, binary);
        var result = await cmd.ExecuteScalarAsync(ct);
        return result is null || result == DBNull.Value
            ? null
            : Convert.ToInt64(result);
    }

    /// <summary>
    /// Returns the number of binary rows whose enabled state this call changed.
    /// The <c>is_enabled &lt;&gt; @is_enabled</c> guard keeps a reuse with an
    /// unchanged state a read, so the import receipt only counts real writes.
    /// </summary>
    private static async Task<int> UpdateWidgetRuntimeBinaryDataEnabledStateAsync(
        SqlConnection conn,
        SqlTransaction tx,
        long binaryDataId,
        bool isEnabled,
        CancellationToken ct)
    {
        const string sql = @"
UPDATE omp_portal.widget_binary_data
SET is_enabled = @is_enabled,
    updated_at = SYSUTCDATETIME()
WHERE binary_data_id = @binary_data_id
  AND is_enabled <> @is_enabled;";

        await using var cmd = new SqlCommand(sql, conn, tx);
        cmd.Parameters.Add("@binary_data_id", SqlDbType.BigInt).Value = binaryDataId;
        cmd.Parameters.Add("@is_enabled", SqlDbType.Bit).Value = isEnabled;
        return Math.Max(0, await cmd.ExecuteNonQueryAsync(ct));
    }

    private static async Task<long> InsertWidgetRuntimeBinaryDataAsync(
        SqlConnection conn,
        SqlTransaction tx,
        PortableWidgetRuntimeBinaryData binary,
        CancellationToken ct)
    {
        const string sql = @"
INSERT INTO omp_portal.widget_binary_data
(
    owner_ref,
    file_name,
    content_type,
    content_length,
    content_hash,
    data_value,
    is_enabled,
    created_by_user_id,
    created_at,
    updated_at
)
OUTPUT INSERTED.binary_data_id
VALUES
(
    @owner_ref,
    @file_name,
    @content_type,
    @content_length,
    @content_hash,
    @data_value,
    @is_enabled,
    NULL,
    SYSUTCDATETIME(),
    SYSUTCDATETIME()
);";

        await using var cmd = new SqlCommand(sql, conn, tx);
        AddWidgetRuntimeBinaryIdentityParameters(cmd, binary);
        cmd.Parameters.Add("@file_name", SqlDbType.NVarChar, 260).Value = binary.FileName;
        cmd.Parameters.Add("@content_type", SqlDbType.NVarChar, 128).Value = binary.ContentType;
        cmd.Parameters.Add("@data_value", SqlDbType.VarBinary, -1).Value = binary.Data;
        cmd.Parameters.Add("@is_enabled", SqlDbType.Bit).Value = binary.IsEnabled;
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct));
    }

    private static async Task UpsertWidgetRuntimeDataAsync(
        SqlConnection conn,
        SqlTransaction tx,
        int widgetId,
        string dataKey,
        string jsonData,
        CancellationToken ct)
    {
        const string sql = @"
MERGE omp_portal.widget_data AS target
USING (SELECT @widget_id AS widget_id, @data_key AS data_key) AS source
ON target.widget_id = source.widget_id
AND target.data_key = source.data_key
WHEN MATCHED THEN
    UPDATE SET json_data = @json_data,
               updated_at = SYSUTCDATETIME()
WHEN NOT MATCHED THEN
    INSERT(widget_id, data_key, json_data, updated_at)
    VALUES(@widget_id, @data_key, @json_data, SYSUTCDATETIME());";

        await using var cmd = new SqlCommand(sql, conn, tx);
        cmd.Parameters.Add("@widget_id", SqlDbType.Int).Value = widgetId;
        cmd.Parameters.Add("@data_key", SqlDbType.NVarChar, 128).Value = dataKey;
        cmd.Parameters.Add("@json_data", SqlDbType.NVarChar, -1).Value = jsonData;
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static void AddWidgetRuntimeBinaryIdentityParameters(
        SqlCommand cmd,
        PortableWidgetRuntimeBinaryData binary)
    {
        cmd.Parameters.Add("@owner_ref", SqlDbType.NVarChar, 128).Value = binary.OwnerRef;
        cmd.Parameters.Add("@content_hash", SqlDbType.VarBinary, 32).Value = binary.ContentHash;
        cmd.Parameters.Add("@content_length", SqlDbType.BigInt).Value = binary.ContentLength;
    }

    private static string RemapWidgetRuntimeBinaryDataReferences(
        JsonNode source,
        IReadOnlyDictionary<long, long> binaryIdMap,
        IReadOnlyDictionary<string, long> binaryHashMap)
    {
        var clone = JsonNode.Parse(source.ToJsonString(JsonOptions))
            ?? throw new InvalidOperationException("Widget runtime data jsonData must be valid JSON.");
        RemapWidgetRuntimeBinaryDataReferencesInPlace(clone, binaryIdMap, binaryHashMap);
        return clone.ToJsonString(JsonOptions);
    }

    private static void RemapWidgetRuntimeBinaryDataReferencesInPlace(
        JsonNode node,
        IReadOnlyDictionary<long, long> binaryIdMap,
        IReadOnlyDictionary<string, long> binaryHashMap)
    {
        if (node is JsonObject obj)
        {
            var binaryDataIdPropertyName = FindJsonPropertyName(obj, "binaryDataId");
            var hashTargetId = TryResolveWidgetRuntimeBinaryHash(obj, binaryHashMap, out var targetFromHash)
                ? targetFromHash
                : (long?)null;
            if (binaryDataIdPropertyName is not null
                && obj[binaryDataIdPropertyName] is JsonValue idValue
                && idValue.TryGetValue<long>(out var sourceId))
            {
                if (sourceId > 0 && binaryIdMap.TryGetValue(sourceId, out var targetId))
                {
                    obj[binaryDataIdPropertyName] = targetId;
                }
                else if (hashTargetId.HasValue)
                {
                    obj[binaryDataIdPropertyName] = hashTargetId.Value;
                }
                else
                {
                    throw new InvalidOperationException($"Widget runtime data references missing binaryDataId {sourceId}.");
                }
            }
            else if (hashTargetId.HasValue)
            {
                obj["binaryDataId"] = hashTargetId.Value;
            }

            foreach (var value in obj.Select(static property => property.Value).Where(static value => value is not null).ToArray())
            {
                RemapWidgetRuntimeBinaryDataReferencesInPlace(value!, binaryIdMap, binaryHashMap);
            }
        }
        else if (node is JsonArray array)
        {
            foreach (var child in array.Where(static child => child is not null))
            {
                RemapWidgetRuntimeBinaryDataReferencesInPlace(child!, binaryIdMap, binaryHashMap);
            }
        }
    }

    private static bool TryResolveWidgetRuntimeBinaryHash(
        JsonObject obj,
        IReadOnlyDictionary<string, long> binaryHashMap,
        out long targetId)
    {
        targetId = 0;
        var propertyName = FindJsonPropertyName(obj, "binaryDataHash");
        if (propertyName is null
            || obj[propertyName] is not JsonValue hashValue
            || !hashValue.TryGetValue<string>(out var hashText)
            || !TryNormalizeSha256Hex(hashText, out var normalizedHash))
        {
            return false;
        }

        return binaryHashMap.TryGetValue(normalizedHash, out targetId);
    }

    private static string? FindJsonPropertyName(JsonObject obj, string propertyName)
        => obj.Select(static property => property.Key)
            .FirstOrDefault(key => key.Equals(propertyName, StringComparison.OrdinalIgnoreCase));

    private static bool TryNormalizeSha256Hex(string? value, out string normalized)
    {
        normalized = string.Empty;
        var text = value?.Trim();
        if (text?.Length != 64)
        {
            return false;
        }

        try
        {
            var bytes = Convert.FromHexString(text);
            if (bytes.Length != 32)
            {
                return false;
            }

            normalized = Convert.ToHexString(bytes).ToLowerInvariant();
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static string ToSha256Hex(byte[] hash)
        => Convert.ToHexString(hash).ToLowerInvariant();

    private static async Task<DashboardWidgetSnapshot?> FindDashboardWidgetAsync(
        SqlConnection conn,
        SqlTransaction tx,
        PortableDashboardWidgetDefinition widget,
        CancellationToken ct)
    {
        const string sql = @"
SELECT TOP (1) widget_id
FROM
(
    SELECT widget_id,
           0 AS match_priority
    FROM omp_portal.widgets
    WHERE widget_key = @widget_key
    UNION ALL
    SELECT widget_id,
           1 AS match_priority
    FROM omp_portal.widgets
    WHERE ((@module_key IS NULL AND module_key IS NULL) OR module_key = @module_key)
      AND widget_key IS NULL
      AND title = @title
      AND widget_type = @widget_type
) AS matches
ORDER BY match_priority,
         widget_id;";

        await using var cmd = new SqlCommand(sql, conn, tx);
        AddDashboardWidgetIdentityParameters(cmd, widget);
        var value = await cmd.ExecuteScalarAsync(ct);
        if (value is null || value == DBNull.Value)
        {
            return null;
        }

        return await ReadDashboardWidgetSnapshotAsync(conn, tx, ToInt32Invariant(value), ct);
    }

    private static async Task<DashboardWidgetSnapshot> ReadDashboardWidgetSnapshotAsync(
        SqlConnection conn,
        SqlTransaction tx,
        int widgetId,
        CancellationToken ct)
    {
        const string sql = @"
SELECT w.widget_id,
       w.widget_key,
       w.title,
       w.description,
       w.widget_type,
       w.payload,
       w.module_key,
       w.author,
       w.widget_version,
       p.PermissionId AS permission_id,
       r.RoleId AS role_id
FROM omp_portal.widgets w
LEFT JOIN omp_portal.widget_permissions wp ON wp.widget_id = w.widget_id
LEFT JOIN omp.Permissions p ON p.PermissionId = wp.permission_id
LEFT JOIN omp.Roles r ON r.RoleId = wp.role_id
WHERE w.widget_id = @widget_id;";

        await using var cmd = new SqlCommand(sql, conn, tx);
        cmd.Parameters.Add("@widget_id", SqlDbType.Int).Value = widgetId;
        await using var rdr = await cmd.ExecuteReaderAsync(ct);

        DashboardWidgetSnapshot? snapshot = null;
        var permissionIds = new List<int>();
        var roleIds = new List<int>();
        while (await rdr.ReadAsync(ct))
        {
            snapshot ??= new DashboardWidgetSnapshot(
                rdr.GetInt32(0),
                rdr.IsDBNull(1) ? string.Empty : rdr.GetString(1),
                rdr.GetString(2),
                rdr.IsDBNull(3) ? null : rdr.GetString(3),
                rdr.GetString(4),
                rdr.IsDBNull(5) ? null : rdr.GetString(5),
                rdr.IsDBNull(6) ? null : rdr.GetString(6),
                rdr.IsDBNull(7) ? null : rdr.GetString(7),
                rdr.IsDBNull(8) ? "0.0.0" : rdr.GetString(8),
                permissionIds,
                roleIds);

            if (!rdr.IsDBNull(9))
            {
                AddDistinct(permissionIds, rdr.GetInt32(9));
            }

            if (!rdr.IsDBNull(10))
            {
                AddDistinct(roleIds, rdr.GetInt32(10));
            }
        }

        return snapshot
            ?? throw new InvalidOperationException($"Dashboard widget {widgetId} was not found.");
    }

    private static async Task<int> InsertDashboardWidgetAsync(
        SqlConnection conn,
        SqlTransaction tx,
        PortableDashboardWidgetDefinition widget,
        CancellationToken ct)
    {
        const string sql = @"
INSERT INTO omp_portal.widgets(widget_key, title, description, widget_type, payload, module_key, author, widget_version, modified_at)
OUTPUT INSERTED.widget_id
VALUES(@widget_key, @title, @description, @widget_type, @payload, @module_key, @author, @widget_version, SYSUTCDATETIME());";

        await using var cmd = new SqlCommand(sql, conn, tx);
        AddDashboardWidgetParameters(cmd, widget);
        var value = await cmd.ExecuteScalarAsync(ct);
        return ToInt32Invariant(value);
    }

    private static async Task UpdateDashboardWidgetAsync(
        SqlConnection conn,
        SqlTransaction tx,
        int widgetId,
        PortableDashboardWidgetDefinition widget,
        CancellationToken ct)
    {
        const string sql = @"
UPDATE omp_portal.widgets
SET widget_key = @widget_key,
    title = @title,
    description = @description,
    widget_type = @widget_type,
    payload = @payload,
    module_key = @module_key,
    author = @author,
    widget_version = @widget_version,
    modified_at = SYSUTCDATETIME()
WHERE widget_id = @widget_id;";

        await using var cmd = new SqlCommand(sql, conn, tx);
        cmd.Parameters.Add("@widget_id", SqlDbType.Int).Value = widgetId;
        AddDashboardWidgetParameters(cmd, widget);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task ReplaceDashboardWidgetPermissionRowsAsync(
        SqlConnection conn,
        SqlTransaction tx,
        int widgetId,
        IReadOnlyList<int> permissionIds,
        IReadOnlyList<int> roleIds,
        CancellationToken ct)
    {
        await using (var deleteCmd = new SqlCommand(
            "DELETE FROM omp_portal.widget_permissions WHERE widget_id = @widget_id;",
            conn,
            tx))
        {
            deleteCmd.Parameters.Add("@widget_id", SqlDbType.Int).Value = widgetId;
            await deleteCmd.ExecuteNonQueryAsync(ct);
        }

        const string insertSql = @"
INSERT INTO omp_portal.widget_permissions(widget_id, permission_id, role_id)
VALUES(@widget_id, @permission_id, @role_id);";

        foreach (var permissionId in permissionIds)
        {
            await using var cmd = new SqlCommand(insertSql, conn, tx);
            cmd.Parameters.Add("@widget_id", SqlDbType.Int).Value = widgetId;
            cmd.Parameters.Add("@permission_id", SqlDbType.Int).Value = permissionId;
            cmd.Parameters.Add("@role_id", SqlDbType.Int).Value = DBNull.Value;
            await cmd.ExecuteNonQueryAsync(ct);
        }

        foreach (var roleId in roleIds)
        {
            await using var cmd = new SqlCommand(insertSql, conn, tx);
            cmd.Parameters.Add("@widget_id", SqlDbType.Int).Value = widgetId;
            cmd.Parameters.Add("@permission_id", SqlDbType.Int).Value = DBNull.Value;
            cmd.Parameters.Add("@role_id", SqlDbType.Int).Value = roleId;
            await cmd.ExecuteNonQueryAsync(ct);
        }
    }

    private static async Task<IReadOnlyList<int>> ResolveDashboardWidgetPermissionIdsAsync(
        SqlConnection conn,
        SqlTransaction tx,
        IReadOnlyList<string> names,
        CancellationToken ct)
        => await ResolveDashboardWidgetIdsAsync(
            conn,
            tx,
            "omp.Permissions",
            "PermissionId",
            names,
            "permission",
            ct);

    private static async Task<IReadOnlyList<int>> ResolveDashboardWidgetRoleIdsAsync(
        SqlConnection conn,
        SqlTransaction tx,
        IReadOnlyList<string> names,
        CancellationToken ct)
        => await ResolveDashboardWidgetIdsAsync(
            conn,
            tx,
            "omp.Roles",
            "RoleId",
            names,
            "role",
            ct);

    private static async Task<IReadOnlyList<int>> ResolveDashboardWidgetIdsAsync(
        SqlConnection conn,
        SqlTransaction tx,
        string tableName,
        string idColumn,
        IReadOnlyList<string> names,
        string label,
        CancellationToken ct)
    {
        ValidateSqlIdentifierPath(tableName, nameof(tableName));
        ValidateSqlIdentifier(idColumn, nameof(idColumn));

        var ids = new List<int>(names.Count);
        foreach (var name in names)
        {
            var sql = $"SELECT {idColumn} FROM {tableName} WHERE Name = @name;";
            await using var cmd = new SqlCommand(sql, conn, tx);
            cmd.Parameters.Add("@name", SqlDbType.NVarChar, 200).Value = name;
            var value = await cmd.ExecuteScalarAsync(ct);
            if (value is null || value == DBNull.Value)
            {
                throw new InvalidOperationException($"The dashboard widget {label} '{name}' does not exist.");
            }

            ids.Add(ToInt32Invariant(value));
        }

        return ids;
    }

    private static void ValidateSqlIdentifierPath(string value, string parameterName)
    {
        var parts = value.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length > 0 && parts.All(IsSqlIdentifier))
        {
            return;
        }

        throw new ArgumentException($"Invalid SQL identifier path '{value}'.", parameterName);
    }

    private static void ValidateSqlIdentifier(string value, string parameterName)
    {
        if (IsSqlIdentifier(value))
        {
            return;
        }

        throw new ArgumentException($"Invalid SQL identifier '{value}'.", parameterName);
    }

    private static bool IsSqlIdentifier(string value)
        => Regex.IsMatch(value, @"^[A-Za-z_][A-Za-z0-9_]*$");

    private static int ToInt32Invariant(object value)
        => Convert.ToInt32(value, System.Globalization.CultureInfo.InvariantCulture);

    private static void AddDashboardWidgetIdentityParameters(
        SqlCommand cmd,
        PortableDashboardWidgetDefinition widget)
    {
        cmd.Parameters.Add("@module_key", SqlDbType.NVarChar, 100).Value =
            widget.ModuleKey is null ? DBNull.Value : widget.ModuleKey;
        cmd.Parameters.Add("@widget_key", SqlDbType.NVarChar, 200).Value = widget.WidgetKey;
        cmd.Parameters.Add("@title", SqlDbType.NVarChar, 200).Value = widget.Title;
        cmd.Parameters.Add("@widget_type", SqlDbType.NVarChar, 50).Value = widget.WidgetType;
    }

    private static void AddDashboardWidgetParameters(
        SqlCommand cmd,
        PortableDashboardWidgetDefinition widget)
    {
        AddDashboardWidgetIdentityParameters(cmd, widget);
        cmd.Parameters.Add("@description", SqlDbType.NVarChar, 1000).Value =
            widget.Description is null ? DBNull.Value : widget.Description;
        cmd.Parameters.Add("@payload", SqlDbType.NVarChar, -1).Value =
            widget.Payload is null ? DBNull.Value : widget.Payload;
        cmd.Parameters.Add("@author", SqlDbType.NVarChar, 200).Value =
            widget.Author is null ? DBNull.Value : widget.Author;
        cmd.Parameters.Add("@widget_version", SqlDbType.NVarChar, 50).Value =
            string.IsNullOrWhiteSpace(widget.WidgetVersion) ? "0.0.0" : widget.WidgetVersion;
    }

    internal async Task<WorkerHostVersionState> GetSelectedAndProvisionedWorkerHostVersionsAsync(
        string hostKey,
        string componentKey,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(
                componentKey,
                OpenModulePlatform.Worker.Abstractions.Models.WorkerPluginCompatibilityManifest.DefaultWorkerHostComponentKey,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Worker plugin requires unsupported worker host component '{componentKey}'. " +
                $"The supported component is '{OpenModulePlatform.Worker.Abstractions.Models.WorkerPluginCompatibilityManifest.DefaultWorkerHostComponentKey}'.");
        }

        const string sql = """
DECLARE @hostId uniqueidentifier;

SELECT @hostId = HostId
FROM omp.Hosts
WHERE HostKey = @hostKey
  AND IsEnabled = 1;

WITH HostRoles AS
(
    SELECT HostTemplateId
    FROM omp.HostDeploymentAssignments
    WHERE HostId = @hostId
      AND IsActive = 1
)
SELECT TOP (1)
    ar.Version AS SelectedVersion,
    CASE WHEN has.ArtifactId IS NULL THEN NULL ELSE ar.Version END AS ProvisionedVersion
FROM omp.AppInstances ai
INNER JOIN omp.Apps a ON a.AppId = ai.AppId
INNER JOIN omp.Artifacts ar ON ar.ArtifactId = ai.ArtifactId
LEFT JOIN omp.HostArtifactStates has
    ON has.HostId = @hostId
   AND has.ArtifactId = ar.ArtifactId
   AND has.ProvisioningState = @succeededState
WHERE @hostId IS NOT NULL
  AND
  (
      ai.HostId = @hostId
      OR (ai.HostId IS NULL AND ai.TargetHostTemplateId IS NULL)
      OR
      (
          ai.HostId IS NULL
          AND ai.TargetHostTemplateId IS NOT NULL
          AND EXISTS (SELECT 1 FROM HostRoles hr WHERE hr.HostTemplateId = ai.TargetHostTemplateId)
      )
  )
  AND a.AppKey = N'omp_workerprocesshost'
  AND a.IsEnabled = 1
  AND ai.IsEnabled = 1
  AND ai.IsAllowed = 1
  AND ai.DesiredState = 1
  AND ar.IsEnabled = 1
  AND ar.PackageType = N'worker-host'
  AND ar.TargetName = N'omp-workerprocesshost'
ORDER BY
    CASE
        WHEN ai.HostId = @hostId THEN 0
        WHEN ai.TargetHostTemplateId IS NOT NULL THEN 1
        ELSE 2
    END,
    ai.SortOrder,
    ai.AppInstanceKey;
""";

        await using var connection = _db.Create();
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.Add("@hostKey", SqlDbType.NVarChar, 100).Value = hostKey;
        command.Parameters.Add("@succeededState", SqlDbType.TinyInt).Value = ArtifactProvisioningState.Succeeded;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return new WorkerHostVersionState(null, null);
        }

        return new WorkerHostVersionState(
            reader.IsDBNull(0) ? null : reader.GetString(0).Trim(),
            reader.IsDBNull(1) ? null : reader.GetString(1).Trim());
    }

    private static void AddDistinct(List<int> values, int value)
    {
        if (!values.Contains(value))
        {
            values.Add(value);
        }
    }

    private static bool DashboardWidgetMatches(
        DashboardWidgetSnapshot existing,
        PortableDashboardWidgetDefinition imported,
        IReadOnlyList<int> permissionIds,
        IReadOnlyList<int> roleIds)
        => string.Equals(existing.WidgetKey, imported.WidgetKey, StringComparison.OrdinalIgnoreCase)
            && string.Equals(existing.Title, imported.Title, StringComparison.Ordinal)
            && string.Equals(existing.Description, imported.Description, StringComparison.Ordinal)
            && string.Equals(existing.WidgetType, imported.WidgetType, StringComparison.OrdinalIgnoreCase)
            && string.Equals(existing.Payload, imported.Payload, StringComparison.Ordinal)
            && string.Equals(existing.ModuleKey, imported.ModuleKey, StringComparison.OrdinalIgnoreCase)
            && string.Equals(existing.Author, imported.Author, StringComparison.Ordinal)
            && IdSetsMatch(existing.PermissionIds, permissionIds)
            && IdSetsMatch(existing.RoleIds, roleIds);

    /// <summary>
    /// True when a same-version re-import only supplies the payload of a
    /// <c>module-fragment</c> row that was stored without a usable one.
    /// </summary>
    /// <remarks>
    /// HostAgent imports before the shared <see cref="ModuleFragmentWidgetPayload"/>
    /// normalization stored module-fragment widgets with a NULL payload, which the Portal
    /// renders as a placeholder. Re-importing the unchanged package repairs such a row in
    /// place instead of failing as "different content"; every other field must match.
    /// </remarks>
    private static bool IsModuleFragmentPayloadRepair(
        DashboardWidgetSnapshot existing,
        PortableDashboardWidgetDefinition imported,
        IReadOnlyList<int> permissionIds,
        IReadOnlyList<int> roleIds)
        => ModuleFragmentWidgetPayload.IsModuleFragment(imported.WidgetType)
            && ModuleFragmentWidgetPayload.TryParse(existing.Payload) is null
            && ModuleFragmentWidgetPayload.TryParse(imported.Payload) is not null
            && DashboardWidgetMatches(existing with { Payload = imported.Payload }, imported, permissionIds, roleIds);

    private static bool IdSetsMatch(IReadOnlyList<int> left, IReadOnlyList<int> right)
        => left.Count == right.Count
            && left.Order().SequenceEqual(right.Order());

    private static void Add(SqlCommand cmd, string name, object? value)
        => cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);

    private static void Add(SqlCommand cmd, string name, SqlDbType sqlDbType, object? value)
        => cmd.Parameters.Add(name, sqlDbType).Value = value ?? DBNull.Value;

    private static void Add(SqlCommand cmd, string name, SqlDbType sqlDbType, int size, object? value)
        => cmd.Parameters.Add(name, sqlDbType, size).Value = value ?? DBNull.Value;

    private static string SanitizeStatusMessageFragment(string? value)
    {
        var rawValue = value?.Trim() ?? string.Empty;
        var builder = new StringBuilder(rawValue.Length);
        var previousWasWhitespace = false;
        // Normalize characters with Select; the remaining loop is stateful because it coalesces consecutive whitespace.
        foreach (var normalized in rawValue.Select(static character => char.IsControl(character) ? ' ' : character))
        {
            if (char.IsWhiteSpace(normalized))
            {
                if (!previousWasWhitespace)
                {
                    builder.Append(' ');
                    previousWasWhitespace = true;
                }

                continue;
            }

            builder.Append(normalized);
            previousWasWhitespace = false;
        }

        var sanitized = builder.ToString().Trim();
        return string.IsNullOrWhiteSpace(sanitized)
            ? "unknown HostAgent service"
            : Truncate(sanitized, HostAgentRuntimeServiceNameMaxLength);
    }

    private static string Truncate(string value, int maxLength)
    {
        var trimmed = value.Trim();
        return trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength];
    }

    private static bool IsVersionInRange(string version, string? minVersion, string? maxVersion)
    {
        if (!string.IsNullOrWhiteSpace(minVersion)
            && ArtifactVersionComparer.Compare(version, minVersion) < 0)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(maxVersion)
            && ArtifactVersionComparer.Compare(version, maxVersion) > 0)
        {
            return false;
        }

        return true;
    }

    private static string FormatArtifactVersionRanges(IEnumerable<ArtifactCompatibilitySlot> slots)
        => string.Join(
            ", ",
            slots.Select(slot =>
            {
                var min = string.IsNullOrWhiteSpace(slot.MinArtifactVersion) ? "*" : slot.MinArtifactVersion;
                var max = string.IsNullOrWhiteSpace(slot.MaxArtifactVersion) ? "*" : slot.MaxArtifactVersion;
                return $"{min}..{max}";
            }));

    // Table carries the parent table for columns, indexes, constraints and triggers; it is
    // null for schemas and tables themselves (R12-G3).
    private sealed record RequiredDatabaseObject(
        string Kind,
        string Schema,
        string? Name,
        string? Source,
        string? Table = null);

    private sealed record PortableModuleDefinitionSqlScript(
        string Key,
        string Phase,
        string Scope,
        int Order,
        string Execution,
        string? Path,
        string? Source,
        string? InlineSql,
        string? ContentEncoding,
        string? Content,
        string? Sha256);

    private sealed record ModuleDefinitionValidationResult(
        bool IsHealthy,
        string? Message);

    private sealed record BootstrapPortalAdminPrincipal(
        string PrincipalType,
        string Principal);

    private sealed record ArtifactAutoApplyTarget(
        int ArtifactId,
        int AppId,
        string Version,
        string PackageType,
        string AppType);

    private sealed record DashboardWidgetSnapshot(
        int WidgetId,
        string WidgetKey,
        string Title,
        string? Description,
        string WidgetType,
        string? Payload,
        string? ModuleKey,
        string? Author,
        string WidgetVersion,
        IReadOnlyList<int> PermissionIds,
        IReadOnlyList<int> RoleIds);

    // The import interface is internal, so these internal members are bridged explicitly.
    Task<ModuleDefinitionSqlRepairScope> IArtifactZipImportRepository.BeginModuleDefinitionSqlRepairAsync(CancellationToken ct)
        => BeginModuleDefinitionSqlRepairAsync(ct);

    Task<int> IArtifactZipImportRepository.ExecuteImportedModuleDefinitionSqlRepairsAsync(
        int moduleDefinitionDocumentId,
        IReadOnlySet<string>? scriptKeysToRepair,
        CancellationToken ct,
        SqlConnection conn)
        => ExecuteImportedModuleDefinitionSqlRepairsAsync(moduleDefinitionDocumentId, scriptKeysToRepair, ct, conn);

    Task<IReadOnlyList<string>> IArtifactZipImportRepository.GetPendingDefinitionScriptsAsync(int documentId, SqlConnection conn, CancellationToken ct)
        => GetPendingDefinitionScriptsAsync(documentId, conn, ct);

    Task<int> IArtifactZipImportRepository.InsertMissingPortalAppEntriesAsync(CancellationToken ct, Action<int>? onAttempt)
        => InsertMissingPortalAppEntriesAsync(ct, onAttempt);

    Task<WorkerHostVersionState> IArtifactZipImportRepository.GetSelectedAndProvisionedWorkerHostVersionsAsync(
        string hostKey,
        string componentKey,
        CancellationToken cancellationToken)
        => GetSelectedAndProvisionedWorkerHostVersionsAsync(hostKey, componentKey, cancellationToken);
}

internal sealed record WorkerHostVersionState(string? SelectedVersion, string? ProvisionedVersion);

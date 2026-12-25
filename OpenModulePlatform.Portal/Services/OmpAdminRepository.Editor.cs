// File: OpenModulePlatform.Portal/Services/OmpAdminRepository.Editor.cs
using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using OpenModulePlatform.Artifacts;
using OpenModulePlatform.ModuleDefinitions;
using OpenModulePlatform.Portal.Models;
using OpenModulePlatform.Web.Shared.Configuration;

namespace OpenModulePlatform.Portal.Services;

/// <summary>
/// CRUD and lookup methods that back the editable Portal admin pages.
/// This partial keeps write-oriented admin logic separate from the read-only list pages in <c>OmpAdminRepository.cs</c>.
/// </summary>
public sealed partial class OmpAdminRepository
{
    private const string BootstrapPortalAdminPrincipalPlaceholder = "__BOOTSTRAP_PORTAL_ADMIN_PRINCIPAL__";

    public async Task RequestServiceIdentityRepairAsync(
        Guid hostId,
        Guid appInstanceId,
        string requestedBy,
        CancellationToken ct)
    {
        const string sql = @"
IF COL_LENGTH(N'omp.HostAppDeploymentStates', N'IdentityRepairRequestedUtc') IS NULL
BEGIN
    THROW 53310, N'Host app deployment identity repair columns are not installed. Run module definition SQL repair first.', 1;
END;

UPDATE s
SET IdentityRepairRequestedUtc = SYSUTCDATETIME(),
    IdentityRepairRequestedBy = @requestedBy,
    IdentityCheckStatus = N'RepairRequested',
    UpdatedUtc = SYSUTCDATETIME()
FROM omp.HostAppDeploymentStates s
INNER JOIN omp.AppInstances ai ON ai.AppInstanceId = s.AppInstanceId
INNER JOIN omp.Apps a ON a.AppId = ai.AppId
WHERE s.HostId = @hostId
  AND s.AppInstanceId = @appInstanceId
  AND a.AppType = N'ServiceApp';

IF @@ROWCOUNT = 0
BEGIN
    THROW 53311, N'The selected service-app deployment state was not found.', 1;
END;";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        Add(cmd, "@hostId", hostId);
        Add(cmd, "@appInstanceId", appInstanceId);
        Add(cmd, "@requestedBy", string.IsNullOrWhiteSpace(requestedBy) ? null : requestedBy.Trim());
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task WriteAuditLogAsync(
        string actor,
        string action,
        string targetType,
        string targetId,
        string? beforeJson,
        string? afterJson,
        CancellationToken ct)
    {
        const string sql = @"
IF OBJECT_ID(N'omp.AuditLog', N'U') IS NULL
BEGIN
    RETURN;
END;

INSERT INTO omp.AuditLog
(
    Actor,
    Action,
    TargetType,
    TargetId,
    BeforeJson,
    AfterJson
)
VALUES
(
    @Actor,
    @Action,
    @TargetType,
    @TargetId,
    @BeforeJson,
    @AfterJson
);";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        Add(cmd, "@Actor", TruncateForAudit(actor, 256));
        Add(cmd, "@Action", TruncateForAudit(action, 200));
        Add(cmd, "@TargetType", TruncateForAudit(targetType, 100));
        Add(cmd, "@TargetId", TruncateForAudit(targetId, 200));
        Add(cmd, "@BeforeJson", string.IsNullOrWhiteSpace(beforeJson) ? DBNull.Value : beforeJson.Trim());
        Add(cmd, "@AfterJson", string.IsNullOrWhiteSpace(afterJson) ? DBNull.Value : afterJson.Trim());
        await cmd.ExecuteNonQueryAsync(ct);
    }

    // -------------------------------------------------------------------------
    // Lookup helpers used by edit forms
    // -------------------------------------------------------------------------

    public Task<IReadOnlyList<OptionItem>> GetInstanceTemplateOptionsAsync(CancellationToken ct)
        => GetOptionsAsync(
            @"
SELECT CAST(InstanceTemplateId AS nvarchar(50)),
       TemplateKey + N' - ' + DisplayName
FROM omp.InstanceTemplates
ORDER BY TemplateKey;",
            ct);

    public Task<IReadOnlyList<OptionItem>> GetInstanceOptionsAsync(CancellationToken ct)
        => GetOptionsAsync(
            @"
SELECT CAST(InstanceId AS nvarchar(50)),
       InstanceKey + N' - ' + DisplayName
FROM omp.Instances
ORDER BY InstanceKey;",
            ct);

    public Task<IReadOnlyList<OptionItem>> GetModuleOptionsAsync(CancellationToken ct)
        => GetOptionsAsync(
            @"
SELECT CAST(ModuleId AS nvarchar(50)),
       ModuleKey + N' - ' + DisplayName
FROM omp.Modules
ORDER BY SortOrder, ModuleKey;",
            ct);

    public Task<IReadOnlyList<OptionItem>> GetModuleInstanceOptionsAsync(CancellationToken ct)
        => GetOptionsAsync(
            @"
SELECT CAST(mi.ModuleInstanceId AS nvarchar(50)),
       i.InstanceKey + N' / ' + mi.ModuleInstanceKey + N' - ' + mi.DisplayName
FROM omp.ModuleInstances mi
INNER JOIN omp.Instances i ON i.InstanceId = mi.InstanceId
ORDER BY i.InstanceKey, mi.SortOrder, mi.ModuleInstanceKey;",
            ct);

    public Task<IReadOnlyList<OptionItem>> GetHostOptionsAsync(CancellationToken ct)
        => GetOptionsAsync(
            @"
SELECT CAST(h.HostId AS nvarchar(50)),
       i.InstanceKey + N' / ' + h.HostKey + COALESCE(N' - ' + h.DisplayName, N'')
FROM omp.Hosts h
INNER JOIN omp.Instances i ON i.InstanceId = h.InstanceId
ORDER BY i.InstanceKey, h.HostKey;",
            ct);

    public Task<IReadOnlyList<OptionItem>> GetHostTemplateOptionsAsync(CancellationToken ct)
        => GetOptionsAsync(
            @"
SELECT CAST(HostTemplateId AS nvarchar(50)),
       TemplateKey + N' - ' + COALESCE(NULLIF(DisplayName, N''), TemplateKey)
FROM omp.HostTemplates
ORDER BY TemplateKey;",
            ct);

    public Task<IReadOnlyList<OptionItem>> GetAppOptionsAsync(CancellationToken ct)
        => GetOptionsAsync(
            @"
SELECT CAST(a.AppId AS nvarchar(50)),
       m.ModuleKey + N' / ' + a.AppKey + N' - ' + a.DisplayName
FROM omp.Apps a
INNER JOIN omp.Modules m ON m.ModuleId = a.ModuleId
ORDER BY m.ModuleKey, a.SortOrder, a.AppKey;",
            ct);

    public async Task<IReadOnlyList<ArtifactAppOption>> GetArtifactAppOptionsAsync(CancellationToken ct)
    {
        const string sql = @"
SELECT a.AppId,
       m.ModuleKey,
       a.AppKey,
       m.ModuleKey + N' / ' + a.AppKey + N' - ' + a.DisplayName
FROM omp.Apps a
INNER JOIN omp.Modules m ON m.ModuleId = a.ModuleId
ORDER BY m.ModuleKey, a.SortOrder, a.AppKey;";

        var rows = new List<ArtifactAppOption>();

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        await using var rdr = await cmd.ExecuteReaderAsync(ct);

        while (await rdr.ReadAsync(ct))
        {
            rows.Add(
                new ArtifactAppOption
                {
                    AppId = rdr.GetInt32(0),
                    ModuleKey = rdr.GetString(1),
                    AppKey = rdr.GetString(2),
                    Label = rdr.GetString(3)
                });
        }

        return rows;
    }

    public async Task<ArtifactCompatibilitySlot> RequireCompatibleArtifactSlotAsync(
        int appId,
        string version,
        string packageType,
        string? targetName,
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
WHERE a.AppId = @AppId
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
            Add(context, "@AppId", appId);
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
WHERE ModuleDefinitionDocumentId = @ModuleDefinitionDocumentId
  AND AppKey = @AppKey
  AND PackageType = @PackageType
  AND ((TargetName = @TargetName) OR (TargetName IS NULL AND @TargetName IS NULL))
ORDER BY ModuleDefinitionArtifactCompatibilityId;";

        var slots = new List<ArtifactCompatibilitySlot>();
        await using (var slotCommand = new SqlCommand(slotSql, conn))
        {
            Add(slotCommand, "@ModuleDefinitionDocumentId", moduleDefinitionDocumentId.Value);
            Add(slotCommand, "@AppKey", appKey);
            Add(slotCommand, "@PackageType", packageType);
            Add(slotCommand, "@TargetName", string.IsNullOrWhiteSpace(targetName) ? null : targetName.Trim());

            await using var rdr = await slotCommand.ExecuteReaderAsync(ct);
            while (await rdr.ReadAsync(ct))
            {
                slots.Add(
                    new ArtifactCompatibilitySlot
                    {
                        ModuleKey = moduleKey,
                        DefinitionVersion = definitionVersion,
                        AppKey = rdr.GetString(0),
                        PackageType = rdr.GetString(1),
                        TargetName = rdr.IsDBNull(2) ? null : rdr.GetString(2),
                        RelativePathTemplate = rdr.IsDBNull(3) ? null : rdr.GetString(3),
                        MinArtifactVersion = rdr.IsDBNull(4) ? null : rdr.GetString(4),
                        MaxArtifactVersion = rdr.IsDBNull(5) ? null : rdr.GetString(5)
                    });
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

    // -------------------------------------------------------------------------
    // App worker-definition editing
    // -------------------------------------------------------------------------

    public async Task<AppWorkerDefinitionEditData?> GetAppWorkerDefinitionAsync(int appId, CancellationToken ct)
    {
        await using var conn = _db.Create();
        await conn.OpenAsync(ct);

        if (!await TableExistsAsync(conn, "omp.AppWorkerDefinitions", ct))
        {
            return null;
        }

        const string sql = @"
SELECT AppId,
       RuntimeKind,
       WorkerTypeKey,
       PluginRelativePath,
       IsEnabled
FROM omp.AppWorkerDefinitions
WHERE AppId = @AppId;";

        await using var cmd = new SqlCommand(sql, conn);
        Add(cmd, "@AppId", appId);
        await using var rdr = await cmd.ExecuteReaderAsync(ct);

        if (!await rdr.ReadAsync(ct))
        {
            return null;
        }

        return new AppWorkerDefinitionEditData
        {
            AppId = rdr.GetInt32(0),
            RuntimeKind = rdr.GetString(1),
            WorkerTypeKey = rdr.GetString(2),
            PluginRelativePath = rdr.GetString(3),
            IsEnabled = rdr.GetBoolean(4)
        };
    }

    public async Task<int> SaveAppWorkerDefinitionAsync(AppWorkerDefinitionEditData input, CancellationToken ct)
    {
        await using var conn = _db.Create();
        await conn.OpenAsync(ct);

        if (!await TableExistsAsync(conn, "omp.AppWorkerDefinitions", ct))
        {
            throw new InvalidOperationException("Database schema missing omp.AppWorkerDefinitions. Run sql/1-setup-openmoduleplatform.sql and sql/2-initialize-openmoduleplatform.sql.");
        }

        const string updateSql = @"
UPDATE omp.AppWorkerDefinitions
SET RuntimeKind = @RuntimeKind,
    WorkerTypeKey = @WorkerTypeKey,
    PluginRelativePath = @PluginRelativePath,
    IsEnabled = @IsEnabled,
    UpdatedUtc = SYSUTCDATETIME()
WHERE AppId = @AppId;";

        await using var update = new SqlCommand(updateSql, conn);
        BindAppWorkerDefinition(update, input);
        var affected = await update.ExecuteNonQueryAsync(ct);
        if (affected > 0)
        {
            return input.AppId;
        }

        const string insertSql = @"
INSERT INTO omp.AppWorkerDefinitions
(
    AppId,
    RuntimeKind,
    WorkerTypeKey,
    PluginRelativePath,
    IsEnabled
)
VALUES
(
    @AppId,
    @RuntimeKind,
    @WorkerTypeKey,
    @PluginRelativePath,
    @IsEnabled
);";

        await using var insert = new SqlCommand(insertSql, conn);
        BindAppWorkerDefinition(insert, input);
        await insert.ExecuteNonQueryAsync(ct);
        return input.AppId;
    }

    /// <remarks>R8-P3-9: reports whether a row was actually removed, so the caller can tell
    /// "deleted" from "already gone". The module-repository half of this landed in R7-C7.</remarks>
    public async Task<bool> DeleteAppWorkerDefinitionAsync(int appId, CancellationToken ct)
    {
        await using var conn = _db.Create();
        await conn.OpenAsync(ct);

        if (!await TableExistsAsync(conn, "omp.AppWorkerDefinitions", ct))
        {
            throw new InvalidOperationException("Database schema missing omp.AppWorkerDefinitions. Run sql/1-setup-openmoduleplatform.sql and sql/2-initialize-openmoduleplatform.sql.");
        }

        await using var cmd = new SqlCommand("DELETE FROM omp.AppWorkerDefinitions WHERE AppId = @Id;", conn);
        Add(cmd, "@Id", appId);
        return await cmd.ExecuteNonQueryAsync(ct) > 0;
    }

    /// <remarks>R8-P3-9: reports whether the row was actually removed.</remarks>
    public async Task<bool> DeleteManualWorkerRuntimeAppInstanceAsync(Guid appInstanceId, CancellationToken ct)
    {
        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);

        var templateAppInstanceId = await GetTemplateAppInstanceIdAsync(conn, tx, appInstanceId, ct);
        if (templateAppInstanceId.HasValue)
        {
            throw new InvalidOperationException(
                "This worker runtime row is managed by an instance template. Remove or disable the desired template app instead and let HostAgent materialize the change.");
        }

        var evidence = await GetWorkerRuntimeDeletionEvidenceAsync(conn, tx, appInstanceId, ct);
        if (evidence is null)
        {
            throw new InvalidOperationException("The worker runtime row was not found.");
        }

        // R12-D9. This guard used to refuse only Starting/Running/Stopping and let
        // everything else through, so UNKNOWN -- which is what both "no runtime state row
        // exists" and "a row exists that was never observed" collapse to -- read as
        // "safe to delete". Absence of a report is not a report of absence: the row was
        // removed under a process that was very probably still running, and the operator
        // got no signal at all.
        //
        // It also asked a table that cannot answer the question on its own.
        // omp.AppInstanceRuntimeStates holds ONE row per app instance while the
        // per-worker truth is written to omp.WorkerInstanceRuntimeStates (R12-D1), so a
        // group whose last reporter stopped shows Stopped there while siblings are still
        // Running. Both tables are consulted now, and a worker that has never been
        // observed counts as running rather than as stopped.
        //
        // Fail closed: deletion requires positive evidence that nothing is running.
        // The one case that legitimately has no evidence at all -- a manually created
        // runtime row that was never started, so neither table has ever seen it -- is
        // still allowed through, because "nothing has ever run under this row" IS
        // positive evidence and refusing it would leave the operator unable to remove a
        // row they just created by mistake.
        if (evidence.HasAppRuntimeState && evidence.AppObservedState is not (StoppedObservedState or FailedObservedState))
        {
            throw new InvalidOperationException("Stop the worker runtime before deleting the runtime row.");
        }

        if (evidence.UnprovenWorkerInstanceCount > 0)
        {
            // Same message on purpose: it is already the localized text for this refusal,
            // and it is the correct instruction in this case too.
            throw new InvalidOperationException("Stop the worker runtime before deleting the runtime row.");
        }

        var affected = await ClearChildrenAndDeleteAppInstanceAsync(conn, tx, appInstanceId, ct);

        await tx.CommitAsync(ct);
        return affected > 0;
    }

    public async Task<IReadOnlyList<ArtifactSelectionOption>> GetArtifactOptionsAsync(CancellationToken ct)
    {
        const string sql = @"
SELECT CAST(ar.ArtifactId AS nvarchar(50)),
       ar.AppId,
       ar.PackageType,
       CAST(omp.IsArtifactPackageCompatibleWithAppType(ar.PackageType, a.AppType) AS bit),
       a.AppKey + N' / ' + ar.Version + N' / ' + ar.PackageType
       + COALESCE(N' / ' + ar.TargetName, N'')
FROM omp.Artifacts ar
INNER JOIN omp.Apps a ON a.AppId = ar.AppId
ORDER BY a.AppKey, ar.CreatedUtc DESC, ar.ArtifactId DESC;";

        var rows = new List<ArtifactSelectionOption>();

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        await using var rdr = await cmd.ExecuteReaderAsync(ct);

        while (await rdr.ReadAsync(ct))
        {
            rows.Add(
                new ArtifactSelectionOption
                {
                    Value = rdr.GetString(0),
                    AppId = rdr.GetInt32(1),
                    PackageType = rdr.GetString(2),
                    IsCompatibleWithAppType = rdr.GetBoolean(3),
                    Label = rdr.GetString(4)
                });
        }

        return rows;
    }

    public Task<IReadOnlyList<OptionItem>> GetInstanceTemplateModuleOptionsAsync(
        int instanceTemplateId,
        CancellationToken ct)
        => GetOptionsAsync(
            @"
SELECT CAST(tmi.InstanceTemplateModuleInstanceId AS nvarchar(50)),
       m.ModuleKey + N' / ' + tmi.ModuleInstanceKey + N' - ' + tmi.DisplayName
FROM omp.InstanceTemplateModuleInstances tmi
INNER JOIN omp.Modules m ON m.ModuleId = tmi.ModuleId
WHERE tmi.InstanceTemplateId = @InstanceTemplateId
ORDER BY tmi.SortOrder, tmi.ModuleInstanceKey;",
            ct,
            cmd => Add(cmd, "@InstanceTemplateId", instanceTemplateId));

    public Task<IReadOnlyList<OptionItem>> GetInstanceTemplateHostOptionsAsync(
        int instanceTemplateId,
        CancellationToken ct)
        => GetOptionsAsync(
            @"
SELECT CAST(ith.InstanceTemplateHostId AS nvarchar(50)),
       ith.HostKey + N' - ' + ith.DisplayName
FROM omp.InstanceTemplateHosts ith
WHERE ith.InstanceTemplateId = @InstanceTemplateId
ORDER BY ith.SortOrder, ith.HostKey;",
            ct,
            cmd => Add(cmd, "@InstanceTemplateId", instanceTemplateId));

    public async Task<TemplateManagedAppInstanceInfo?> GetTemplateManagedAppInstanceInfoAsync(
        Guid appInstanceId,
        CancellationToken ct)
    {
        const string sql = @"
SELECT TOP (1)
       tai.InstanceTemplateAppInstanceId,
       it.InstanceTemplateId,
       it.TemplateKey,
       it.DisplayName
FROM omp.AppInstances ai
INNER JOIN omp.ModuleInstances mi ON mi.ModuleInstanceId = ai.ModuleInstanceId
INNER JOIN omp.Instances i ON i.InstanceId = mi.InstanceId
INNER JOIN omp.InstanceTemplates it ON it.InstanceTemplateId = i.InstanceTemplateId
INNER JOIN omp.InstanceTemplateModuleInstances tmi
    ON tmi.InstanceTemplateId = i.InstanceTemplateId
   AND tmi.ModuleId = mi.ModuleId
   AND tmi.ModuleInstanceKey = mi.ModuleInstanceKey
INNER JOIN omp.InstanceTemplateAppInstances tai
    ON tai.InstanceTemplateModuleInstanceId = tmi.InstanceTemplateModuleInstanceId
   AND tai.AppInstanceKey = ai.AppInstanceKey
WHERE ai.AppInstanceId = @AppInstanceId
ORDER BY tai.InstanceTemplateAppInstanceId;";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        Add(cmd, "@AppInstanceId", appInstanceId);
        await using var rdr = await cmd.ExecuteReaderAsync(ct);

        if (!await rdr.ReadAsync(ct))
        {
            return null;
        }

        return new TemplateManagedAppInstanceInfo
        {
            InstanceTemplateAppInstanceId = rdr.GetInt32(0),
            InstanceTemplateId = rdr.GetInt32(1),
            InstanceTemplateKey = rdr.GetString(2),
            InstanceTemplateDisplayName = rdr.GetString(3)
        };
    }

    public async Task<InstanceTemplateAppInstanceEditData?> GetInstanceTemplateAppInstanceAsync(
        int instanceTemplateAppInstanceId,
        CancellationToken ct)
    {
        const string sql = @"
SELECT tai.InstanceTemplateAppInstanceId,
       tmi.InstanceTemplateId,
       tai.InstanceTemplateModuleInstanceId,
       tai.InstanceTemplateHostId,
       tai.TargetHostTemplateId,
       tai.AppId,
       tai.AppInstanceKey,
       tai.DisplayName,
       tai.Description,
       tai.RoutePath,
       tai.PublicUrl,
       tai.InstallPath,
       tai.InstallationName,
       tai.DesiredArtifactId,
       tai.DesiredConfigId,
       tai.ExpectedLogin,
       tai.ExpectedClientHostName,
       tai.ExpectedClientIp,
       tai.IsEnabled,
       tai.IsAllowed,
       tai.DesiredState,
       tai.SortOrder
FROM omp.InstanceTemplateAppInstances tai
INNER JOIN omp.InstanceTemplateModuleInstances tmi
    ON tmi.InstanceTemplateModuleInstanceId = tai.InstanceTemplateModuleInstanceId
WHERE tai.InstanceTemplateAppInstanceId = @InstanceTemplateAppInstanceId;";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        Add(cmd, "@InstanceTemplateAppInstanceId", instanceTemplateAppInstanceId);
        await using var rdr = await cmd.ExecuteReaderAsync(ct);

        if (!await rdr.ReadAsync(ct))
        {
            return null;
        }

        return new InstanceTemplateAppInstanceEditData
        {
            InstanceTemplateAppInstanceId = rdr.GetInt32(0),
            InstanceTemplateId = rdr.GetInt32(1),
            InstanceTemplateModuleInstanceId = rdr.GetInt32(2),
            InstanceTemplateHostId = rdr.IsDBNull(3) ? null : rdr.GetInt32(3),
            TargetHostTemplateId = rdr.IsDBNull(4) ? null : rdr.GetInt32(4),
            AppId = rdr.GetInt32(5),
            AppInstanceKey = rdr.GetString(6),
            DisplayName = rdr.GetString(7),
            Description = rdr.IsDBNull(8) ? null : rdr.GetString(8),
            RoutePath = rdr.IsDBNull(9) ? null : rdr.GetString(9),
            PublicUrl = rdr.IsDBNull(10) ? null : rdr.GetString(10),
            InstallPath = rdr.IsDBNull(11) ? null : rdr.GetString(11),
            InstallationName = rdr.IsDBNull(12) ? null : rdr.GetString(12),
            DesiredArtifactId = rdr.IsDBNull(13) ? null : rdr.GetInt32(13),
            DesiredConfigId = ModuleConfigId.FromNullable(rdr.IsDBNull(14) ? null : rdr.GetInt32(14)),
            ExpectedLogin = rdr.IsDBNull(15) ? null : rdr.GetString(15),
            ExpectedClientHostName = rdr.IsDBNull(16) ? null : rdr.GetString(16),
            ExpectedClientIp = rdr.IsDBNull(17) ? null : rdr.GetString(17),
            IsEnabled = rdr.GetBoolean(18),
            IsAllowed = rdr.GetBoolean(19),
            DesiredState = rdr.GetByte(20),
            SortOrder = rdr.GetInt32(21)
        };
    }

    /// <summary>
    /// Saves a desired app row and returns its id with the outcome of the configuration carry.
    /// The outcome is empty when the save does not move the row to a newer artifact.
    /// </summary>
    public async Task<(int InstanceTemplateAppInstanceId, ArtifactConfigurationCarryForwardResult CarryForward, string? ConfigurationCarryMessage)> SaveInstanceTemplateAppInstanceAsync(
        InstanceTemplateAppInstanceEditData input,
        CancellationToken ct)
    {
        await using var conn = _db.Create();
        await conn.OpenAsync(ct);

        if (input.InstanceTemplateAppInstanceId == 0)
        {
            const string insertSql = @"
INSERT INTO omp.InstanceTemplateAppInstances
(
    InstanceTemplateModuleInstanceId,
    InstanceTemplateHostId,
    TargetHostTemplateId,
    AppId,
    AppInstanceKey,
    DisplayName,
    Description,
    RoutePath,
    PublicUrl,
    InstallPath,
    InstallationName,
    DesiredArtifactId,
    DesiredConfigId,
    ExpectedLogin,
    ExpectedClientHostName,
    ExpectedClientIp,
    DesiredState,
    SortOrder,
    IsEnabled,
    IsAllowed
)
VALUES
(
    @InstanceTemplateModuleInstanceId,
    @InstanceTemplateHostId,
    @TargetHostTemplateId,
    @AppId,
    @AppInstanceKey,
    @DisplayName,
    @Description,
    @RoutePath,
    @PublicUrl,
    @InstallPath,
    @InstallationName,
    @DesiredArtifactId,
    @DesiredConfigId,
    @ExpectedLogin,
    @ExpectedClientHostName,
    @ExpectedClientIp,
    @DesiredState,
    @SortOrder,
    @IsEnabled,
    @IsAllowed
);
SELECT CAST(SCOPE_IDENTITY() AS int);";

            await using var insert = new SqlCommand(insertSql, conn);
            BindInstanceTemplateAppInstance(insert, input, includePrimaryKey: false);
            input.InstanceTemplateAppInstanceId = Convert.ToInt32(await insert.ExecuteScalarAsync(ct));
            return (input.InstanceTemplateAppInstanceId, ArtifactConfigurationCarryForwardResult.Empty, null);
        }

        const string updateSql = @"
UPDATE omp.InstanceTemplateAppInstances
SET InstanceTemplateModuleInstanceId = @InstanceTemplateModuleInstanceId,
    InstanceTemplateHostId = @InstanceTemplateHostId,
    TargetHostTemplateId = @TargetHostTemplateId,
    AppId = @AppId,
    AppInstanceKey = @AppInstanceKey,
    DisplayName = @DisplayName,
    Description = @Description,
    RoutePath = @RoutePath,
    PublicUrl = @PublicUrl,
    InstallPath = @InstallPath,
    InstallationName = @InstallationName,
    DesiredArtifactId = @DesiredArtifactId,
    DesiredConfigId = @DesiredConfigId,
    ExpectedLogin = @ExpectedLogin,
    ExpectedClientHostName = @ExpectedClientHostName,
    ExpectedClientIp = @ExpectedClientIp,
    DesiredState = @DesiredState,
    SortOrder = @SortOrder,
    IsEnabled = @IsEnabled,
    IsAllowed = @IsAllowed,
    UpdatedUtc = SYSUTCDATETIME()
WHERE InstanceTemplateAppInstanceId = @InstanceTemplateAppInstanceId;";

        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);

        // Same configuration continuity as UpgradeInstanceTemplateAppArtifactAsync: the rows
        // are carried before the pointer moves, the operator edits after it.
        var artifactMove = await GetInstanceTemplateAppArtifactMoveAsync(conn, tx, input, ct);
        var carryForward = ArtifactConfigurationCarryForwardResult.Empty;
        string? configurationCarryMessage = null;
        if (artifactMove is not null)
        {
            var carry = await CarryConfigurationRowsOnPointerMoveAsync(
                conn,
                artifactMove.Value.ToArtifactId,
                [artifactMove.Value.FromArtifactId],
                ct,
                tx);
            configurationCarryMessage = carry.Message;
        }

        await using (var update = new SqlCommand(updateSql, conn, tx))
        {
            BindInstanceTemplateAppInstance(update, input, includePrimaryKey: true);
            await update.ExecuteNonQueryAsync(ct);
        }

        if (artifactMove is not null)
        {
            carryForward = await CarryForwardArtifactConfigurationFilesCoreAsync(conn, tx, artifactMove.Value.ToArtifactId, ct);
        }

        await tx.CommitAsync(ct);
        return (input.InstanceTemplateAppInstanceId, carryForward, configurationCarryMessage);
    }

    /// <summary>
    /// Returns the artifact change a save makes to an existing desired app row, or null when the
    /// save does not move the pointer to a newer artifact of the same app, package type and
    /// target. Configuration files only have a meaning within one such slot, and an older
    /// artifact keeps the configuration it was last used with.
    /// </summary>
    private static async Task<(int FromArtifactId, int ToArtifactId)?> GetInstanceTemplateAppArtifactMoveAsync(
        SqlConnection conn,
        SqlTransaction tx,
        InstanceTemplateAppInstanceEditData input,
        CancellationToken ct)
    {
        if (input.DesiredArtifactId is not int desiredArtifactId)
        {
            return null;
        }

        const string sql = @"
SELECT currentArtifact.ArtifactId,
       currentArtifact.Version,
       desiredArtifact.Version
FROM omp.InstanceTemplateAppInstances tai WITH (UPDLOCK)
INNER JOIN omp.Artifacts currentArtifact
    ON currentArtifact.ArtifactId = tai.DesiredArtifactId
INNER JOIN omp.Artifacts desiredArtifact
    ON desiredArtifact.ArtifactId = @DesiredArtifactId
   AND desiredArtifact.AppId = currentArtifact.AppId
   AND desiredArtifact.PackageType = currentArtifact.PackageType
   AND ISNULL(desiredArtifact.TargetName, N'') = ISNULL(currentArtifact.TargetName, N'')
WHERE tai.InstanceTemplateAppInstanceId = @InstanceTemplateAppInstanceId
  AND currentArtifact.ArtifactId <> desiredArtifact.ArtifactId;";

        await using var cmd = new SqlCommand(sql, conn, tx);
        cmd.Parameters.Add("@InstanceTemplateAppInstanceId", SqlDbType.Int).Value = input.InstanceTemplateAppInstanceId;
        cmd.Parameters.Add("@DesiredArtifactId", SqlDbType.Int).Value = desiredArtifactId;
        await using var rdr = await cmd.ExecuteReaderAsync(ct);
        if (!await rdr.ReadAsync(ct)
            || ArtifactVersionComparer.Compare(rdr.GetString(2), rdr.GetString(1)) <= 0)
        {
            return null;
        }

        return (rdr.GetInt32(0), desiredArtifactId);
    }

    public Task DeleteInstanceTemplateAppInstanceAsync(int instanceTemplateAppInstanceId, CancellationToken ct)
        => DeleteAsync(
            "DELETE FROM omp.InstanceTemplateAppInstances WHERE InstanceTemplateAppInstanceId = @Id;",
            instanceTemplateAppInstanceId,
            ct);

    public async Task<(string TargetVersion, ArtifactConfigurationCarryForwardResult CarryForward, string? ConfigurationCarryMessage)> UpgradeInstanceTemplateAppArtifactAsync(
        int instanceTemplateAppInstanceId,
        int artifactId,
        CancellationToken ct)
    {
        const string contextSql = @"
SELECT currentArtifact.Version,
       targetArtifact.Version,
       targetArtifact.AppId,
       targetArtifact.PackageType,
       targetArtifact.TargetName,
       tai.DesiredArtifactId
FROM omp.InstanceTemplateAppInstances tai
INNER JOIN omp.Artifacts currentArtifact
    ON currentArtifact.ArtifactId = tai.DesiredArtifactId
INNER JOIN omp.Artifacts targetArtifact
    ON targetArtifact.ArtifactId = @ArtifactId
   AND targetArtifact.AppId = currentArtifact.AppId
   AND targetArtifact.PackageType = currentArtifact.PackageType
   AND ISNULL(targetArtifact.TargetName, N'') = ISNULL(currentArtifact.TargetName, N'')
   AND targetArtifact.IsEnabled = 1
WHERE tai.InstanceTemplateAppInstanceId = @InstanceTemplateAppInstanceId;";

        string currentVersion;
        string targetVersion;
        int targetAppId;
        string packageType;
        string? targetName;
        int currentArtifactId;

        await using (var conn = _db.Create())
        {
            await conn.OpenAsync(ct);
            await using var context = new SqlCommand(contextSql, conn);
            Add(context, "@InstanceTemplateAppInstanceId", instanceTemplateAppInstanceId);
            Add(context, "@ArtifactId", artifactId);
            await using var rdr = await context.ExecuteReaderAsync(ct);
            if (!await rdr.ReadAsync(ct))
            {
                throw new InvalidOperationException("The selected artifact is not a valid upgrade for this desired app row.");
            }

            currentVersion = rdr.GetString(0);
            targetVersion = rdr.GetString(1);
            targetAppId = rdr.GetInt32(2);
            packageType = rdr.GetString(3);
            targetName = rdr.IsDBNull(4) ? null : rdr.GetString(4);
            currentArtifactId = rdr.GetInt32(5);
        }

        if (ArtifactVersionComparer.Compare(targetVersion, currentVersion) <= 0)
        {
            throw new InvalidOperationException("The selected artifact is not newer than the current desired artifact.");
        }

        await RequireCompatibleArtifactSlotAsync(targetAppId, targetVersion, packageType, targetName, ct);

        // Carry configuration continuity onto the new artifact BEFORE the
        // pointer moves: rows the target lacks entirely, and operator edits on
        // the current artifact where the target row is still a pristine package
        // baseline. Same rule as the import-time auto-apply paths, which also move
        // enabled worker overrides that point at the replaced artifact; otherwise
        // those workers would stay on the old version.
        const string updateSql = @"
UPDATE omp.InstanceTemplateAppInstances
SET DesiredArtifactId = @ArtifactId,
    UpdatedUtc = SYSUTCDATETIME()
WHERE InstanceTemplateAppInstanceId = @InstanceTemplateAppInstanceId;

UPDATE wi
SET ArtifactId = @ArtifactId,
    UpdatedUtc = SYSUTCDATETIME()
FROM omp.WorkerInstances wi
INNER JOIN omp.AppInstances ai ON ai.AppInstanceId = wi.AppInstanceId
INNER JOIN omp.ModuleInstances mi ON mi.ModuleInstanceId = ai.ModuleInstanceId
INNER JOIN omp.Instances i ON i.InstanceId = mi.InstanceId
INNER JOIN omp.InstanceTemplateModuleInstances tmi
    ON tmi.InstanceTemplateId = i.InstanceTemplateId
   AND tmi.ModuleInstanceKey = mi.ModuleInstanceKey
INNER JOIN omp.InstanceTemplateAppInstances tai
    ON tai.InstanceTemplateModuleInstanceId = tmi.InstanceTemplateModuleInstanceId
   AND tai.AppInstanceKey = ai.AppInstanceKey
   AND tai.AppId = ai.AppId
WHERE tai.InstanceTemplateAppInstanceId = @InstanceTemplateAppInstanceId
  AND wi.IsEnabled = 1
  AND wi.ArtifactId = @CurrentArtifactId;";

        string? configurationCarryMessage;
        ArtifactConfigurationCarryForwardResult carryForward;
        await using (var conn = _db.Create())
        {
            await conn.OpenAsync(ct);
            await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);
            try
            {
                var carry = await CarryConfigurationRowsOnPointerMoveAsync(conn, artifactId, [currentArtifactId], ct, tx);
                configurationCarryMessage = carry.Message;

                await using var update = new SqlCommand(updateSql, conn, tx);
                Add(update, "@InstanceTemplateAppInstanceId", instanceTemplateAppInstanceId);
                Add(update, "@ArtifactId", artifactId);
                Add(update, "@CurrentArtifactId", currentArtifactId);
                await update.ExecuteNonQueryAsync(ct);

                // Carry operator edits from the superseded version forward to the new
                // desired version in the same transaction as the pointer move.
                carryForward = await CarryForwardArtifactConfigurationFilesCoreAsync(conn, tx, artifactId, ct);
                await tx.CommitAsync(ct);
            }
            catch
            {
                await tx.RollbackAsync(ct);
                throw;
            }
        }

        return (targetVersion, carryForward, configurationCarryMessage);
    }

    public async Task<InstanceTemplateHostEditData?> GetInstanceTemplateHostAsync(
        int instanceTemplateHostId,
        CancellationToken ct)
    {
        const string sql = @"
SELECT InstanceTemplateHostId,
       InstanceTemplateId,
       HostTemplateId,
       HostKey,
       DisplayName,
       Environment,
       SortOrder,
       IsEnabled
FROM omp.InstanceTemplateHosts
WHERE InstanceTemplateHostId = @InstanceTemplateHostId;";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        Add(cmd, "@InstanceTemplateHostId", instanceTemplateHostId);
        await using var rdr = await cmd.ExecuteReaderAsync(ct);

        if (!await rdr.ReadAsync(ct))
        {
            return null;
        }

        return new InstanceTemplateHostEditData
        {
            InstanceTemplateHostId = rdr.GetInt32(0),
            InstanceTemplateId = rdr.GetInt32(1),
            HostTemplateId = rdr.GetInt32(2),
            HostKey = rdr.GetString(3),
            DisplayName = rdr.IsDBNull(4) ? string.Empty : rdr.GetString(4),
            Environment = rdr.IsDBNull(5) ? null : rdr.GetString(5),
            SortOrder = rdr.GetInt32(6),
            IsEnabled = rdr.GetBoolean(7)
        };
    }

    public async Task<int> SaveInstanceTemplateHostAsync(
        InstanceTemplateHostEditData input,
        CancellationToken ct)
    {
        await using var conn = _db.Create();
        await conn.OpenAsync(ct);

        if (input.InstanceTemplateHostId == 0)
        {
            const string insertSql = @"
INSERT INTO omp.InstanceTemplateHosts
(
    InstanceTemplateId,
    HostTemplateId,
    HostKey,
    DisplayName,
    Environment,
    SortOrder,
    IsEnabled
)
VALUES
(
    @InstanceTemplateId,
    @HostTemplateId,
    @HostKey,
    @DisplayName,
    @Environment,
    @SortOrder,
    @IsEnabled
);
SELECT CAST(SCOPE_IDENTITY() AS int);";

            await using var insert = new SqlCommand(insertSql, conn);
            BindInstanceTemplateHost(insert, input, includePrimaryKey: false);
            input.InstanceTemplateHostId = Convert.ToInt32(await insert.ExecuteScalarAsync(ct));
            return input.InstanceTemplateHostId;
        }

        const string updateSql = @"
UPDATE omp.InstanceTemplateHosts
SET HostTemplateId = @HostTemplateId,
    HostKey = @HostKey,
    DisplayName = @DisplayName,
    Environment = @Environment,
    SortOrder = @SortOrder,
    IsEnabled = @IsEnabled,
    UpdatedUtc = SYSUTCDATETIME()
WHERE InstanceTemplateHostId = @InstanceTemplateHostId;";

        await using var update = new SqlCommand(updateSql, conn);
        BindInstanceTemplateHost(update, input, includePrimaryKey: true);
        await update.ExecuteNonQueryAsync(ct);
        return input.InstanceTemplateHostId;
    }

    /// <remarks>R8-P3-9: the row count is captured straight after the DELETE, because the batch
    /// also disables hosts and assignments and ExecuteNonQuery would sum all of it.</remarks>
    public async Task<bool> DeleteInstanceTemplateHostAsync(int instanceTemplateHostId, CancellationToken ct)
    {
        const string sql = @"
SET NOCOUNT ON;

DECLARE @InstanceTemplateId int;
DECLARE @affected int;
DECLARE @HostKey nvarchar(128);
DECLARE @InstanceId uniqueidentifier;

SELECT @InstanceTemplateId = InstanceTemplateId,
       @HostKey = HostKey
FROM omp.InstanceTemplateHosts
WHERE InstanceTemplateHostId = @Id;

DELETE FROM omp.InstanceTemplateHosts
WHERE InstanceTemplateHostId = @Id;
SET @affected = @@ROWCOUNT;

SELECT TOP (1) @InstanceId = InstanceId
FROM omp.Instances
WHERE InstanceTemplateId = @InstanceTemplateId
ORDER BY CreatedUtc, InstanceId;

IF @InstanceId IS NOT NULL
   AND @HostKey IS NOT NULL
   AND NOT EXISTS
   (
       SELECT 1
       FROM omp.InstanceTemplateHosts
       WHERE InstanceTemplateId = @InstanceTemplateId
         AND HostKey = @HostKey
         AND IsEnabled = 1
   )
BEGIN
    UPDATE omp.Hosts
    SET IsEnabled = 0,
        UpdatedUtc = SYSUTCDATETIME()
    WHERE InstanceId = @InstanceId
      AND HostKey = @HostKey;

    UPDATE assignment
    SET IsActive = 0
    FROM omp.HostDeploymentAssignments assignment
    INNER JOIN omp.Hosts host ON host.HostId = assignment.HostId
    WHERE host.InstanceId = @InstanceId
      AND host.HostKey = @HostKey;

    UPDATE desired
    SET IsEnabled = 0,
        UpdatedUtc = SYSUTCDATETIME()
    FROM omp.HostAgentDesiredStates desired
    INNER JOIN omp.Hosts host ON host.HostId = desired.HostId
    WHERE host.InstanceId = @InstanceId
      AND host.HostKey = @HostKey;
END

SELECT @affected;";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);
        try
        {
            await using var cmd = new SqlCommand(sql, conn, tx);
            Add(cmd, "@Id", instanceTemplateHostId);
            var affected = await cmd.ExecuteScalarAsync(ct);
            await tx.CommitAsync(ct);
            return affected is int rows && rows > 0;
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }
    }

    public async Task<InstanceTemplateModuleEditData?> GetInstanceTemplateModuleAsync(
        int instanceTemplateModuleInstanceId,
        CancellationToken ct)
    {
        const string sql = @"
SELECT InstanceTemplateModuleInstanceId,
       InstanceTemplateId,
       ModuleId,
       ModuleInstanceKey,
       DisplayName,
       Description,
       SortOrder,
       IsEnabled
FROM omp.InstanceTemplateModuleInstances
WHERE InstanceTemplateModuleInstanceId = @InstanceTemplateModuleInstanceId;";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        Add(cmd, "@InstanceTemplateModuleInstanceId", instanceTemplateModuleInstanceId);
        await using var rdr = await cmd.ExecuteReaderAsync(ct);

        if (!await rdr.ReadAsync(ct))
        {
            return null;
        }

        return new InstanceTemplateModuleEditData
        {
            InstanceTemplateModuleInstanceId = rdr.GetInt32(0),
            InstanceTemplateId = rdr.GetInt32(1),
            ModuleId = rdr.GetInt32(2),
            ModuleInstanceKey = rdr.GetString(3),
            DisplayName = rdr.GetString(4),
            Description = rdr.IsDBNull(5) ? null : rdr.GetString(5),
            SortOrder = rdr.GetInt32(6),
            IsEnabled = rdr.GetBoolean(7)
        };
    }

    public async Task<int> SaveInstanceTemplateModuleAsync(
        InstanceTemplateModuleEditData input,
        CancellationToken ct)
    {
        await using var conn = _db.Create();
        await conn.OpenAsync(ct);

        if (input.InstanceTemplateModuleInstanceId == 0)
        {
            const string insertSql = @"
INSERT INTO omp.InstanceTemplateModuleInstances
(
    InstanceTemplateId,
    ModuleId,
    ModuleInstanceKey,
    DisplayName,
    Description,
    SortOrder,
    IsEnabled
)
VALUES
(
    @InstanceTemplateId,
    @ModuleId,
    @ModuleInstanceKey,
    @DisplayName,
    @Description,
    @SortOrder,
    @IsEnabled
);
SELECT CAST(SCOPE_IDENTITY() AS int);";

            await using var insert = new SqlCommand(insertSql, conn);
            BindInstanceTemplateModule(insert, input, includePrimaryKey: false);
            input.InstanceTemplateModuleInstanceId = Convert.ToInt32(await insert.ExecuteScalarAsync(ct));
            return input.InstanceTemplateModuleInstanceId;
        }

        const string updateSql = @"
UPDATE omp.InstanceTemplateModuleInstances
SET ModuleId = @ModuleId,
    ModuleInstanceKey = @ModuleInstanceKey,
    DisplayName = @DisplayName,
    Description = @Description,
    SortOrder = @SortOrder,
    IsEnabled = @IsEnabled,
    UpdatedUtc = SYSUTCDATETIME()
WHERE InstanceTemplateModuleInstanceId = @InstanceTemplateModuleInstanceId;";

        await using var update = new SqlCommand(updateSql, conn);
        BindInstanceTemplateModule(update, input, includePrimaryKey: true);
        await update.ExecuteNonQueryAsync(ct);
        return input.InstanceTemplateModuleInstanceId;
    }

    public Task DeleteInstanceTemplateModuleAsync(
        int instanceTemplateModuleInstanceId,
        CancellationToken ct)
        => DeleteAsync(
            "DELETE FROM omp.InstanceTemplateModuleInstances WHERE InstanceTemplateModuleInstanceId = @Id;",
            instanceTemplateModuleInstanceId,
            ct);

    // -------------------------------------------------------------------------
    // Instance editing
    // -------------------------------------------------------------------------

    public async Task<InstanceEditData?> GetInstanceAsync(Guid instanceId, CancellationToken ct)
    {
        const string sql = @"
SELECT InstanceId,
       InstanceKey,
       DisplayName,
       Description,
       InstanceTemplateId,
       IsEnabled
FROM omp.Instances
WHERE InstanceId = @InstanceId;";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        Add(cmd, "@InstanceId", instanceId);
        await using var rdr = await cmd.ExecuteReaderAsync(ct);

        if (!await rdr.ReadAsync(ct))
        {
            return null;
        }

        return new InstanceEditData
        {
            InstanceId = rdr.GetGuid(0),
            InstanceKey = rdr.GetString(1),
            DisplayName = rdr.GetString(2),
            Description = rdr.IsDBNull(3) ? null : rdr.GetString(3),
            InstanceTemplateId = rdr.IsDBNull(4) ? null : rdr.GetInt32(4),
            IsEnabled = rdr.GetBoolean(5)
        };
    }

    public async Task<Guid> SaveInstanceAsync(InstanceEditData input, CancellationToken ct)
    {
        await using var conn = _db.Create();
        await conn.OpenAsync(ct);

        if (input.InstanceId == Guid.Empty)
        {
            input.InstanceId = Guid.NewGuid();

            const string insertSql = @"
INSERT INTO omp.Instances
(
    InstanceId,
    InstanceKey,
    DisplayName,
    Description,
    InstanceTemplateId,
    IsEnabled
)
VALUES
(
    @InstanceId,
    @InstanceKey,
    @DisplayName,
    @Description,
    @InstanceTemplateId,
    @IsEnabled
);";

            await using var insert = new SqlCommand(insertSql, conn);
            BindInstance(insert, input);
            await insert.ExecuteNonQueryAsync(ct);
            return input.InstanceId;
        }

        const string updateSql = @"
UPDATE omp.Instances
SET InstanceKey = @InstanceKey,
    DisplayName = @DisplayName,
    Description = @Description,
    InstanceTemplateId = @InstanceTemplateId,
    IsEnabled = @IsEnabled,
    UpdatedUtc = SYSUTCDATETIME()
WHERE InstanceId = @InstanceId;";

        await using var update = new SqlCommand(updateSql, conn);
        BindInstance(update, input);
        await update.ExecuteNonQueryAsync(ct);
        return input.InstanceId;
    }

    public Task DeleteInstanceAsync(Guid instanceId, CancellationToken ct)
        => DeleteAsync("DELETE FROM omp.Instances WHERE InstanceId = @Id;", instanceId, ct);

    // -------------------------------------------------------------------------
    // Host editing
    // -------------------------------------------------------------------------

    public async Task<HostEditData?> GetHostAsync(Guid hostId, CancellationToken ct)
    {
        await using var conn = _db.Create();
        await conn.OpenAsync(ct);

        var hasHostBaseUrl = await HostBaseUrlColumnExistsAsync(conn, ct);
        var hostBaseUrlSelect = hasHostBaseUrl
            ? "BaseUrl"
            : "CAST(NULL AS nvarchar(300)) AS BaseUrl";

        var sql = $@"
SELECT HostId,
       InstanceId,
       HostKey,
       DisplayName,
       {hostBaseUrlSelect},
       Environment,
       OsFamily,
       OsVersion,
       Architecture,
       IsEnabled
FROM omp.Hosts
WHERE HostId = @HostId;";

        await using var cmd = new SqlCommand(sql, conn);
        Add(cmd, "@HostId", hostId);
        await using var rdr = await cmd.ExecuteReaderAsync(ct);

        if (!await rdr.ReadAsync(ct))
        {
            return null;
        }

        return new HostEditData
        {
            HostId = rdr.GetGuid(0),
            InstanceId = rdr.GetGuid(1),
            HostKey = rdr.GetString(2),
            DisplayName = rdr.IsDBNull(3) ? null : rdr.GetString(3),
            BaseUrl = rdr.IsDBNull(4) ? null : rdr.GetString(4),
            Environment = rdr.IsDBNull(5) ? null : rdr.GetString(5),
            OsFamily = rdr.IsDBNull(6) ? null : rdr.GetString(6),
            OsVersion = rdr.IsDBNull(7) ? null : rdr.GetString(7),
            Architecture = rdr.IsDBNull(8) ? null : rdr.GetString(8),
            IsEnabled = rdr.GetBoolean(9)
        };
    }

    public async Task<Guid> SaveHostAsync(HostEditData input, CancellationToken ct)
    {
        await using var conn = _db.Create();
        await conn.OpenAsync(ct);

        var hasHostBaseUrl = await HostBaseUrlColumnExistsAsync(conn, ct);
        if (!hasHostBaseUrl && !string.IsNullOrWhiteSpace(input.BaseUrl))
        {
            throw new InvalidOperationException("Database schema missing omp.Hosts.BaseUrl. Run sql/1-setup-openmoduleplatform.sql and sql/2-initialize-openmoduleplatform.sql.");
        }

        var hostBaseUrlInsertColumns = hasHostBaseUrl
            ? ",\n    BaseUrl"
            : string.Empty;
        var hostBaseUrlInsertValues = hasHostBaseUrl
            ? ",\n    @BaseUrl"
            : string.Empty;
        var hostBaseUrlUpdate = hasHostBaseUrl
            ? ",\n    BaseUrl = @BaseUrl"
            : string.Empty;

        if (input.HostId == Guid.Empty)
        {
            input.HostId = Guid.NewGuid();

            var insertSql = $@"
INSERT INTO omp.Hosts
(
    HostId,
    InstanceId,
    HostKey,
    DisplayName{hostBaseUrlInsertColumns},
    Environment,
    OsFamily,
    OsVersion,
    Architecture,
    IsEnabled
)
VALUES
(
    @HostId,
    @InstanceId,
    @HostKey,
    @DisplayName{hostBaseUrlInsertValues},
    @Environment,
    @OsFamily,
    @OsVersion,
    @Architecture,
    @IsEnabled
);";

            await using var insert = new SqlCommand(insertSql, conn);
            BindHost(insert, input, hasHostBaseUrl);
            await insert.ExecuteNonQueryAsync(ct);
            return input.HostId;
        }

        var updateSql = $@"
UPDATE omp.Hosts
SET InstanceId = @InstanceId,
    HostKey = @HostKey,
    DisplayName = @DisplayName{hostBaseUrlUpdate},
    Environment = @Environment,
    OsFamily = @OsFamily,
    OsVersion = @OsVersion,
    Architecture = @Architecture,
    IsEnabled = @IsEnabled,
    UpdatedUtc = SYSUTCDATETIME()
WHERE HostId = @HostId;";

        await using var update = new SqlCommand(updateSql, conn);
        BindHost(update, input, hasHostBaseUrl);
        await update.ExecuteNonQueryAsync(ct);
        return input.HostId;
    }

    /// <summary>
    /// Deletes a host and every row that references it. Returns false when the host row was
    /// already gone.
    /// </summary>
    /// <remarks>
    /// The statement list below clears or unlinks the core omp.Hosts FK children, except
    /// AppDeploymentLeases, which is removed by ON DELETE CASCADE. A missing child is a hard
    /// runtime error rather than a silent orphan. The previous version handled seven of them,
    /// which meant that any host that had ever run a HostAgent -- and therefore had lease,
    /// runtime-state and resource rows -- could not be deleted from the Portal at all; the
    /// transaction rolled back on the first FK and the operator saw a raw SQL error. The
    /// FK-ordered version already existed as OmpHostArtifactRepository.Maintenance
    /// DeleteOrphanHostAsync (R8-P3-1 / R7-F23).
    ///
    /// Module-owned rows that reference the host are released first, in the same transaction, by
    /// the host-removed runtime maintenance steps the applied module definitions declare -- the
    /// same steps the HostAgent orphan-host cleanup runs. Without them a module table with a
    /// foreign key to omp.Hosts would block a manual host delete even though the module declared
    /// how its rows let go of a removed host.
    /// </remarks>
    public async Task<bool> DeleteHostAsync(Guid hostId, CancellationToken ct)
    {
        const string sql = @"
SET NOCOUNT ON;

-- MaintenanceFindings and HostAgentJobs carry a nullable HostId, but existing rows hold the
-- value, so the FK blocks the delete unless they are unlinked or removed first.
UPDATE omp.MaintenanceFindings
SET HostId = NULL
WHERE HostId = @HostId;

-- A finding outlives the jobs that detected it or were queued to clean it, also when it belongs
-- to another host or to none. Both columns are foreign keys to the jobs removed below. A queued
-- finding without a job can be queued or ignored again.
UPDATE omp.MaintenanceFindings
SET DetectedByHostAgentJobId = NULL
WHERE DetectedByHostAgentJobId IN (SELECT HostAgentJobId FROM omp.HostAgentJobs WHERE HostId = @HostId);

UPDATE omp.MaintenanceFindings
SET CleanupHostAgentJobId = NULL
WHERE CleanupHostAgentJobId IN (SELECT HostAgentJobId FROM omp.HostAgentJobs WHERE HostId = @HostId);

DELETE FROM omp.HostAgentJobs
WHERE HostId = @HostId;

DELETE FROM omp.HostAgentLeases
WHERE HostId = @HostId;

DELETE FROM omp.HostAgentRuntimeStates
WHERE HostId = @HostId;

DELETE FROM omp.HostAgentDesiredStates
WHERE HostId = @HostId;

DELETE FROM omp.WebAppHealthStates
WHERE HostId = @HostId;

DELETE FROM omp.HostResourceSamples
WHERE HostId = @HostId;

-- R12-A5: the daily roll-up has the same FK to omp.Hosts as the hourly table it is rolled
-- up from, and was added without either delete path learning about it. Any host that had
-- been up long enough for one roll-up to run -- an hour -- could not be deleted from the
-- Portal at all: the FK failed, the transaction rolled back, and the operator saw a raw
-- SQL error. That is the very failure the rest of this statement list exists to prevent.
DELETE FROM omp.HostResourceSamplesDaily
WHERE HostId = @HostId;

DELETE FROM omp.HostResourceLatest
WHERE HostId = @HostId;

DELETE FROM omp.HostAppDeploymentStates
WHERE HostId = @HostId;

DELETE FROM omp.HostArtifactStates
WHERE HostId = @HostId;

DELETE FROM omp.HostArtifactRequirements
WHERE HostId = @HostId;

DELETE FROM omp.HostDeploymentAssignments
WHERE HostId = @HostId;

DELETE FROM omp.HostDeployments
WHERE HostId = @HostId;

-- An app row without a host and host role is host-neutral, and a worker row without a host
-- follows its app. Releasing an enabled pinned row would therefore move it to other hosts, so
-- the rows are disabled and kept until an operator places them again. A worker whose app is
-- released here needs no change of its own: it is already stopped by the disabled app.
UPDATE wi
SET HostId = NULL,
    IsEnabled = CASE WHEN ai.HostId = @HostId THEN wi.IsEnabled ELSE CONVERT(bit, 0) END,
    UpdatedUtc = SYSUTCDATETIME()
FROM omp.WorkerInstances wi
INNER JOIN omp.AppInstances ai ON ai.AppInstanceId = wi.AppInstanceId
WHERE wi.HostId = @HostId;

UPDATE omp.AppInstances
SET HostId = NULL,
    IsEnabled = 0,
    UpdatedUtc = SYSUTCDATETIME()
WHERE HostId = @HostId;

DELETE FROM omp.Hosts
WHERE HostId = @HostId;
DECLARE @affected int = @@ROWCOUNT;

SELECT @affected;";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);

        var affected = await WithModuleForeignKeyGuidanceAsync(
            conn,
            tx,
            OpenModulePlatform.ModuleDefinitions.ModuleRuntimeMaintenance.HostRemoved,
            async () =>
            {
                await OpenModulePlatform.ModuleDefinitions.ModuleRuntimeMaintenanceExecutor.RunAsync(
                    conn,
                    tx,
                    OpenModulePlatform.ModuleDefinitions.ModuleRuntimeMaintenance.HostRemoved,
                    hostId,
                    ct);

                await using var cmd = new SqlCommand(sql, conn, tx);
                Add(cmd, "@HostId", hostId);
                // @@ROWCOUNT captured directly after the target statement, not the ExecuteNonQuery
                // return value -- that is the SUM across the whole batch and would report success as
                // soon as the host had a single child row (R8-P3-9).
                return await cmd.ExecuteScalarAsync(ct);
            },
            ct);
        await tx.CommitAsync(ct);
        return affected is int rows && rows > 0;
    }

    /// <summary>
    /// Runs one platform delete and replaces a foreign key conflict raised by a module table
    /// (schema <c>omp_&lt;moduleKey&gt;</c>) with guidance naming the module and the runtime
    /// maintenance event it has to declare. Any other error propagates unchanged; the caller's
    /// transaction is rolled back either way.
    /// </summary>
    private static async Task<T> WithModuleForeignKeyGuidanceAsync<T>(
        SqlConnection conn,
        SqlTransaction tx,
        string eventName,
        Func<Task<T>> delete,
        CancellationToken ct)
    {
        try
        {
            return await delete();
        }
        catch (SqlException ex)
        {
            var guidance = await OpenModulePlatform.ModuleDefinitions.ModuleRuntimeMaintenanceExecutor
                .DescribeModuleForeignKeyConflictAsync(conn, tx, ex, eventName, ct);
            if (guidance is null)
            {
                throw;
            }

            throw guidance;
        }
    }

    // -------------------------------------------------------------------------
    // Module definition editing
    // -------------------------------------------------------------------------

    public async Task<ModuleEditData?> GetModuleAsync(int moduleId, CancellationToken ct)
    {
        const string sql = @"
SELECT ModuleId,
       ModuleKey,
       DisplayName,
       ModuleType,
       SchemaName,
       Description,
       IsEnabled,
       SortOrder
FROM omp.Modules
WHERE ModuleId = @ModuleId;";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        Add(cmd, "@ModuleId", moduleId);
        await using var rdr = await cmd.ExecuteReaderAsync(ct);

        if (!await rdr.ReadAsync(ct))
        {
            return null;
        }

        return new ModuleEditData
        {
            ModuleId = rdr.GetInt32(0),
            ModuleKey = rdr.GetString(1),
            DisplayName = rdr.GetString(2),
            ModuleType = rdr.GetString(3),
            SchemaName = rdr.GetString(4),
            Description = rdr.IsDBNull(5) ? null : rdr.GetString(5),
            IsEnabled = rdr.GetBoolean(6),
            SortOrder = rdr.GetInt32(7)
        };
    }

    public async Task<int> SaveModuleAsync(ModuleEditData input, CancellationToken ct)
    {
        var requiredSchemaName = await GetRequiredModuleSchemaAsync(input.ModuleKey, ct);

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);

        if (input.ModuleId == 0)
        {
            var insertSql = OpenModulePlatform.ModuleDefinitions.ModuleRuntimeMaintenance.ModuleKeyCaseGuardSql("@ModuleKey")
                + RequiredModuleSchemaGuardSql + @"
INSERT INTO omp.Modules
(
    ModuleKey,
    DisplayName,
    ModuleType,
    SchemaName,
    Description,
    IsEnabled,
    SortOrder
)
VALUES
(
    @ModuleKey,
    @DisplayName,
    @ModuleType,
    @SchemaName,
    @Description,
    @IsEnabled,
    @SortOrder
);
SELECT CAST(SCOPE_IDENTITY() AS int);";

            await using var insert = new SqlCommand(insertSql, conn);
            BindModule(insert, input, includePrimaryKey: false);
            Add(insert, "@RequiredSchemaName", requiredSchemaName);
            input.ModuleId = Convert.ToInt32(await insert.ExecuteScalarAsync(ct));
            return input.ModuleId;
        }

        var updateSql = OpenModulePlatform.ModuleDefinitions.ModuleRuntimeMaintenance.ModuleKeyCaseGuardSql("@ModuleKey", "@ModuleId")
            + RequiredModuleSchemaGuardSql + @"
UPDATE omp.Modules
SET ModuleKey = @ModuleKey,
    DisplayName = @DisplayName,
    ModuleType = @ModuleType,
    SchemaName = @SchemaName,
    Description = @Description,
    IsEnabled = @IsEnabled,
    SortOrder = @SortOrder,
    UpdatedUtc = SYSUTCDATETIME()
WHERE ModuleId = @ModuleId;";

        await using var update = new SqlCommand(updateSql, conn);
        BindModule(update, input, includePrimaryKey: true);
        Add(update, "@RequiredSchemaName", requiredSchemaName);
        await update.ExecuteNonQueryAsync(ct);
        return input.ModuleId;
    }

    public async Task DeleteModuleAsync(int moduleId, CancellationToken ct)
    {
        // A definition cannot be in force without its module row, so it is released with the
        // module. Left applied, its steps and artifact rules would return with a new row that
        // uses the same key.
        const string sql = @"
UPDATE omp.ModuleDefinitionDocuments
SET IsApplied = 0,
    UpdatedUtc = SYSUTCDATETIME()
WHERE IsApplied = 1
  AND ModuleKey = (SELECT ModuleKey FROM omp.Modules WHERE ModuleId = @Id);

DELETE FROM omp.Modules
WHERE ModuleId = @Id;";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);
        await using (var cmd = new SqlCommand(sql, conn, tx))
        {
            Add(cmd, "@Id", moduleId);
            await cmd.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);
    }

    /// <summary>
    /// T-SQL that throws when the module's applied definition declares runtime maintenance steps
    /// and the row would register another schema. The steps may only write the schema derived from
    /// the module key, so another value would block every host and artifact delete.
    /// </summary>
    private const string RequiredModuleSchemaGuardSql = @"
IF @RequiredSchemaName IS NOT NULL
   AND UPPER(@SchemaName) <> UPPER(@RequiredSchemaName)
BEGIN
    DECLARE @RequiredSchemaMessage nvarchar(2048) = CONCAT(
        N'Module ''', @ModuleKey,
        N''' declares runtime maintenance steps, so its schema must be ''', @RequiredSchemaName, N'''.');
    THROW 53241, @RequiredSchemaMessage, 1;
END;
";

    private async Task<string?> GetRequiredModuleSchemaAsync(string moduleKey, CancellationToken ct)
    {
        var applied = await GetAppliedModuleDefinitionDocumentAsync(moduleKey, ct);
        if (applied?.DefinitionJson is not { Length: > 0 } definitionJson)
        {
            return null;
        }

        try
        {
            var steps = OpenModulePlatform.ModuleDefinitions.ModuleRuntimeMaintenance.ReadSteps(definitionJson);
            return steps.Count == 0 ? null : steps[0].SchemaName;
        }
        catch (InvalidOperationException)
        {
            // An invalid section is reported where the steps run; it must not block editing the row.
            return null;
        }
    }

    // -------------------------------------------------------------------------
    // Module-instance editing
    // -------------------------------------------------------------------------

    public async Task<ModuleInstanceEditData?> GetModuleInstanceAsync(Guid moduleInstanceId, CancellationToken ct)
    {
        const string sql = @"
SELECT ModuleInstanceId,
       InstanceId,
       ModuleId,
       ModuleInstanceKey,
       DisplayName,
       Description,
       IsEnabled,
       SortOrder
FROM omp.ModuleInstances
WHERE ModuleInstanceId = @ModuleInstanceId;";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        Add(cmd, "@ModuleInstanceId", moduleInstanceId);
        await using var rdr = await cmd.ExecuteReaderAsync(ct);

        if (!await rdr.ReadAsync(ct))
        {
            return null;
        }

        return new ModuleInstanceEditData
        {
            ModuleInstanceId = rdr.GetGuid(0),
            InstanceId = rdr.GetGuid(1),
            ModuleId = rdr.GetInt32(2),
            ModuleInstanceKey = rdr.GetString(3),
            DisplayName = rdr.GetString(4),
            Description = rdr.IsDBNull(5) ? null : rdr.GetString(5),
            IsEnabled = rdr.GetBoolean(6),
            SortOrder = rdr.GetInt32(7)
        };
    }

    public async Task<Guid> SaveModuleInstanceAsync(ModuleInstanceEditData input, CancellationToken ct)
    {
        await using var conn = _db.Create();
        await conn.OpenAsync(ct);

        if (input.ModuleInstanceId == Guid.Empty)
        {
            input.ModuleInstanceId = Guid.NewGuid();

            const string insertSql = @"
INSERT INTO omp.ModuleInstances
(
    ModuleInstanceId,
    InstanceId,
    ModuleId,
    ModuleInstanceKey,
    DisplayName,
    Description,
    IsEnabled,
    SortOrder
)
VALUES
(
    @ModuleInstanceId,
    @InstanceId,
    @ModuleId,
    @ModuleInstanceKey,
    @DisplayName,
    @Description,
    @IsEnabled,
    @SortOrder
);";

            await using var insert = new SqlCommand(insertSql, conn);
            BindModuleInstance(insert, input);
            await insert.ExecuteNonQueryAsync(ct);
            return input.ModuleInstanceId;
        }

        const string updateSql = @"
UPDATE omp.ModuleInstances
SET InstanceId = @InstanceId,
    ModuleId = @ModuleId,
    ModuleInstanceKey = @ModuleInstanceKey,
    DisplayName = @DisplayName,
    Description = @Description,
    IsEnabled = @IsEnabled,
    SortOrder = @SortOrder,
    UpdatedUtc = SYSUTCDATETIME()
WHERE ModuleInstanceId = @ModuleInstanceId;";

        await using var update = new SqlCommand(updateSql, conn);
        BindModuleInstance(update, input);
        await update.ExecuteNonQueryAsync(ct);
        return input.ModuleInstanceId;
    }

    public Task DeleteModuleInstanceAsync(Guid moduleInstanceId, CancellationToken ct)
        => DeleteAsync(
            "DELETE FROM omp.ModuleInstances WHERE ModuleInstanceId = @Id;",
            moduleInstanceId,
            ct);

    // -------------------------------------------------------------------------
    // App-definition editing
    // -------------------------------------------------------------------------

    public async Task<AppEditData?> GetAppAsync(int appId, CancellationToken ct)
    {
        const string sql = @"
SELECT AppId,
       ModuleId,
       AppKey,
       DisplayName,
       AppType,
       AllowMultipleActiveInstances,
       Description,
       IsEnabled,
       SortOrder
FROM omp.Apps
WHERE AppId = @AppId;";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        Add(cmd, "@AppId", appId);
        await using var rdr = await cmd.ExecuteReaderAsync(ct);

        if (!await rdr.ReadAsync(ct))
        {
            return null;
        }

        return new AppEditData
        {
            AppId = rdr.GetInt32(0),
            ModuleId = rdr.GetInt32(1),
            AppKey = rdr.GetString(2),
            DisplayName = rdr.GetString(3),
            AppType = rdr.GetString(4),
            AllowMultipleActiveInstances = rdr.GetBoolean(5),
            Description = rdr.IsDBNull(6) ? null : rdr.GetString(6),
            IsEnabled = rdr.GetBoolean(7),
            SortOrder = rdr.GetInt32(8)
        };
    }

    public async Task<int> SaveAppAsync(AppEditData input, CancellationToken ct)
    {
        await using var conn = _db.Create();
        await conn.OpenAsync(ct);

        if (input.AppId == 0)
        {
            const string insertSql = @"
INSERT INTO omp.Apps
(
    ModuleId,
    AppKey,
    DisplayName,
    AppType,
    AllowMultipleActiveInstances,
    Description,
    IsEnabled,
    SortOrder
)
VALUES
(
    @ModuleId,
    @AppKey,
    @DisplayName,
    @AppType,
    @AllowMultipleActiveInstances,
    @Description,
    @IsEnabled,
    @SortOrder
);
SELECT CAST(SCOPE_IDENTITY() AS int);";

            await using var insert = new SqlCommand(insertSql, conn);
            BindApp(insert, input, includePrimaryKey: false);
            input.AppId = Convert.ToInt32(await insert.ExecuteScalarAsync(ct));
            return input.AppId;
        }

        const string updateSql = @"
UPDATE omp.Apps
SET ModuleId = @ModuleId,
    AppKey = @AppKey,
    DisplayName = @DisplayName,
    AppType = @AppType,
    AllowMultipleActiveInstances = @AllowMultipleActiveInstances,
    Description = @Description,
    IsEnabled = @IsEnabled,
    SortOrder = @SortOrder,
    UpdatedUtc = SYSUTCDATETIME()
WHERE AppId = @AppId;";

        await using var update = new SqlCommand(updateSql, conn);
        BindApp(update, input, includePrimaryKey: true);
        await update.ExecuteNonQueryAsync(ct);
        return input.AppId;
    }

    public Task DeleteAppAsync(int appId, CancellationToken ct)
        => DeleteAsync("DELETE FROM omp.Apps WHERE AppId = @Id;", appId, ct);

    // -------------------------------------------------------------------------
    // Artifact editing
    // -------------------------------------------------------------------------

    public async Task<ArtifactEditData?> GetArtifactAsync(int artifactId, CancellationToken ct)
    {
        const string sql = @"
SELECT ar.ArtifactId,
       ar.AppId,
       m.ModuleKey,
       a.AppKey,
       ar.Version,
       ar.PackageType,
       ar.TargetName,
       ar.RelativePath,
       ar.Sha256,
       ar.IsEnabled
FROM omp.Artifacts ar
INNER JOIN omp.Apps a ON a.AppId = ar.AppId
INNER JOIN omp.Modules m ON m.ModuleId = a.ModuleId
WHERE ar.ArtifactId = @ArtifactId;";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        Add(cmd, "@ArtifactId", artifactId);
        await using var rdr = await cmd.ExecuteReaderAsync(ct);

        if (!await rdr.ReadAsync(ct))
        {
            return null;
        }

        return new ArtifactEditData
        {
            ArtifactId = rdr.GetInt32(0),
            AppId = rdr.GetInt32(1),
            ModuleKey = rdr.GetString(2),
            AppKey = rdr.GetString(3),
            Version = rdr.GetString(4),
            PackageType = rdr.GetString(5),
            TargetName = rdr.IsDBNull(6) ? null : rdr.GetString(6),
            RelativePath = rdr.IsDBNull(7) ? null : rdr.GetString(7),
            Sha256 = rdr.IsDBNull(8) ? null : rdr.GetString(8),
            IsEnabled = rdr.GetBoolean(9)
        };
    }

    public async Task<int> SaveArtifactAsync(ArtifactEditData input, CancellationToken ct)
    {
        await using var conn = _db.Create();
        await conn.OpenAsync(ct);

        if (input.ArtifactId == 0)
        {
            const string insertSql = @"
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
VALUES
(
    @AppId,
    @Version,
    @PackageType,
    @TargetName,
    @RelativePath,
    @Sha256,
    @IsEnabled
);
SELECT CAST(SCOPE_IDENTITY() AS int);";

            await using var insert = new SqlCommand(insertSql, conn);
            BindArtifact(insert, input, includePrimaryKey: false);
            input.ArtifactId = Convert.ToInt32(await insert.ExecuteScalarAsync(ct));
            return input.ArtifactId;
        }

        const string updateSql = @"
UPDATE omp.Artifacts
SET AppId = @AppId,
    Version = @Version,
    PackageType = @PackageType,
    TargetName = @TargetName,
    RelativePath = @RelativePath,
    Sha256 = @Sha256,
    IsEnabled = @IsEnabled,
    UpdatedUtc = SYSUTCDATETIME()
WHERE ArtifactId = @ArtifactId;";

        await using var update = new SqlCommand(updateSql, conn);
        BindArtifact(update, input, includePrimaryKey: true);
        await update.ExecuteNonQueryAsync(ct);
        return input.ArtifactId;
    }

    /// <remarks>
    /// R8-P3-9: reports whether the artifact row itself was removed. ExecuteNonQuery would have
    /// returned the sum across the whole batch and reported success as soon as the artifact had a
    /// single referencing row -- the trap a naive conversion walks straight into.
    /// </remarks>
    public async Task<bool> DeleteArtifactAsync(int artifactId, CancellationToken ct)
    {
        const string sql = @"
SET NOCOUNT ON;

DELETE FROM omp.HostAppDeploymentStates
WHERE ArtifactId = @ArtifactId;

DELETE FROM omp.HostAgentRuntimeStates
WHERE ArtifactId = @ArtifactId;

DELETE FROM omp.HostArtifactStates
WHERE ArtifactId = @ArtifactId;

DELETE FROM omp.HostArtifactRequirements
WHERE ArtifactId = @ArtifactId;

DELETE FROM omp.ArtifactConfigurationFiles
WHERE ArtifactId = @ArtifactId;

-- HostAgentDesiredStates.ArtifactId is NOT NULL, so the row has to go rather than be
-- unlinked; the three nullable references below are cleared instead (R8-P3-2 / R7-F26).
DELETE FROM omp.HostAgentDesiredStates
WHERE ArtifactId = @ArtifactId;

UPDATE omp.AppInstances
SET ArtifactId = NULL,
    UpdatedUtc = SYSUTCDATETIME()
WHERE ArtifactId = @ArtifactId;

UPDATE omp.WorkerInstances
SET ArtifactId = NULL,
    UpdatedUtc = SYSUTCDATETIME()
WHERE ArtifactId = @ArtifactId;

UPDATE omp.InstanceTemplateAppInstances
SET DesiredArtifactId = NULL
WHERE DesiredArtifactId = @ArtifactId;

DELETE FROM omp.Artifacts
WHERE ArtifactId = @ArtifactId;
DECLARE @affected int = @@ROWCOUNT;

SELECT @affected;";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);

        try
        {
            var affected = await WithModuleForeignKeyGuidanceAsync(
                conn,
                tx,
                OpenModulePlatform.ModuleDefinitions.ModuleRuntimeMaintenance.ArtifactRemoved,
                async () =>
                {
                    await OpenModulePlatform.ModuleDefinitions.ModuleRuntimeMaintenanceExecutor.RunAsync(
                        conn,
                        tx,
                        OpenModulePlatform.ModuleDefinitions.ModuleRuntimeMaintenance.ArtifactRemoved,
                        artifactId,
                        ct);

                    await using var cmd = new SqlCommand(sql, conn, tx);
                    Add(cmd, "@ArtifactId", artifactId);
                    return await cmd.ExecuteScalarAsync(ct);
                },
                ct);
            await tx.CommitAsync(ct);
            return affected is int rows && rows > 0;
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }
    }

    // -------------------------------------------------------------------------
    // Module definition document editing
    // -------------------------------------------------------------------------

    public async Task<ModuleDefinitionSaveResult> SaveModuleDefinitionDocumentAsync(
        ModuleDefinitionDocumentEditData input,
        bool replaceExisting,
        CancellationToken ct)
    {
        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);

        try
        {
            var result = await SaveModuleDefinitionDocumentAsync(input, replaceExisting, conn, tx, ct);
            await tx.CommitAsync(ct);
            return result;
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }
    }

    /// <summary>
    /// Saves a module definition in the caller's transaction. The caller commits or rolls back.
    /// </summary>
    internal static async Task<ModuleDefinitionSaveResult> SaveModuleDefinitionDocumentAsync(
        ModuleDefinitionDocumentEditData input,
        bool replaceExisting,
        SqlConnection conn,
        SqlTransaction tx,
        CancellationToken ct)
    {
        var findSql = OpenModulePlatform.ModuleDefinitions.ModuleRuntimeMaintenance.ModuleKeyCaseGuardSql("@ModuleKey") + @"
SELECT ModuleDefinitionDocumentId,
       DefinitionSha256
FROM omp.ModuleDefinitionDocuments
WHERE ModuleKey = @ModuleKey
  AND DefinitionVersion = @DefinitionVersion;";

        int? existingId = null;
        string? existingSha256 = null;
        await using (var find = new SqlCommand(findSql, conn, tx))
        {
            Add(find, "@ModuleKey", input.ModuleKey);
            Add(find, "@DefinitionVersion", input.DefinitionVersion);
            await using var rdr = await find.ExecuteReaderAsync(ct);
            if (await rdr.ReadAsync(ct))
            {
                existingId = rdr.GetInt32(0);
                existingSha256 = rdr.GetString(1);
            }
        }

        var isIdentical = existingId.HasValue
            && string.Equals(existingSha256, input.DefinitionSha256, StringComparison.OrdinalIgnoreCase);

        if (existingId.HasValue && !replaceExisting && !isIdentical)
        {
            throw new InvalidOperationException(
                "A module definition with the same module key and version already exists, but the uploaded JSON is different. Confirm replacement or use a new definition version.");
        }

        var documentId = existingId ?? await InsertModuleDefinitionDocumentAsync(conn, tx, input, ct);
        if (existingId.HasValue && (replaceExisting || !isIdentical))
        {
            await UpdateModuleDefinitionDocumentAsync(conn, tx, documentId, input, ct);
        }

        await ReplaceModuleDefinitionCompatibilityAsync(conn, tx, documentId, input.CompatibleArtifacts, ct);

        return new ModuleDefinitionSaveResult
        {
            ModuleDefinitionDocumentId = documentId,
            Created = !existingId.HasValue,
            Replaced = existingId.HasValue && replaceExisting && !isIdentical,
            WasIdentical = existingId.HasValue && isIdentical
        };
    }

    public async Task<ModuleDefinitionApplyResult> ApplyModuleDefinitionDocumentAsync(
        int moduleDefinitionDocumentId,
        bool allowTemporaryIncompatibleArtifacts,
        CancellationToken ct)
    {
        var incompatibleReferences = await GetIncompatibleArtifactReferencesForModuleDefinitionAsync(
            moduleDefinitionDocumentId,
            ct);

        if (incompatibleReferences.Count > 0 && !allowTemporaryIncompatibleArtifacts)
        {
            return new ModuleDefinitionApplyResult
            {
                Applied = false,
                IncompatibleReferences = incompatibleReferences
            };
        }

        var definition = await GetModuleDefinitionDocumentAsync(moduleDefinitionDocumentId, ct)
            ?? throw new InvalidOperationException("Module definition document was not found.");
        var slots = await GetModuleDefinitionCompatibilityAsync(moduleDefinitionDocumentId, ct);
        var eligibleArtifactsJson = await GetEligibleArtifactsJsonForModuleDefinitionAsync(
            definition.ModuleKey,
            slots,
            ct);

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);

        try
        {
            await ApplyModuleDefinitionDocumentAsync(moduleDefinitionDocumentId, eligibleArtifactsJson, conn, tx, ct);
            await tx.CommitAsync(ct);
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }

        return new ModuleDefinitionApplyResult
        {
            Applied = true,
            IncompatibleReferences = incompatibleReferences
        };
    }

    /// <summary>
    /// Saves and applies a module definition in one transaction, so a failed apply leaves the
    /// stored definition unchanged.
    /// </summary>
    /// <remarks>
    /// When current artifact references do not fit the definition and that is not allowed, the
    /// definition is stored for review without being applied, as in separate calls. The one
    /// exception is a replacement of the applied definition: storing it would change the rules in
    /// force without applying them, so nothing is stored and <c>Save</c> is null.
    /// </remarks>
    internal async Task<(ModuleDefinitionSaveResult? Save, ModuleDefinitionApplyResult Apply)> SaveAndApplyModuleDefinitionDocumentAsync(
        ModuleDefinitionDocumentEditData input,
        bool replaceExisting,
        bool allowTemporaryIncompatibleArtifacts,
        CancellationToken ct)
    {
        // These reads open their own connections, so they run before the transaction takes locks.
        var slots = input.CompatibleArtifacts
            .Select(static entry => new ModuleDefinitionCompatibilityRow
            {
                AppKey = entry.AppKey,
                PackageType = entry.PackageType,
                TargetName = entry.TargetName,
                RelativePathTemplate = entry.RelativePathTemplate,
                MinArtifactVersion = entry.MinArtifactVersion,
                MaxArtifactVersion = entry.MaxArtifactVersion
            })
            .ToList();
        var references = await GetCurrentArtifactReferencesForModuleAsync(input.ModuleKey, ct);
        var incompatibleReferences = references
            .Where(reference => !slots.Any(slot => IsCompatibleArtifactReference(reference, slot)))
            .ToList();
        var canApply = incompatibleReferences.Count == 0 || allowTemporaryIncompatibleArtifacts;
        var eligibleArtifactsJson = await GetEligibleArtifactsJsonForModuleDefinitionAsync(input.ModuleKey, slots, ct);
        var applyResult = new ModuleDefinitionApplyResult
        {
            Applied = canApply,
            IncompatibleReferences = incompatibleReferences
        };

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);

        try
        {
            var saveResult = await SaveModuleDefinitionDocumentAsync(input, replaceExisting, conn, tx, ct);
            if (canApply)
            {
                await ApplyModuleDefinitionDocumentAsync(
                    saveResult.ModuleDefinitionDocumentId,
                    eligibleArtifactsJson,
                    conn,
                    tx,
                    ct);
            }
            else if (saveResult.Replaced)
            {
                await using var isApplied = new SqlCommand(
                    "SELECT IsApplied FROM omp.ModuleDefinitionDocuments WHERE ModuleDefinitionDocumentId = @ModuleDefinitionDocumentId;",
                    conn,
                    tx);
                Add(isApplied, "@ModuleDefinitionDocumentId", saveResult.ModuleDefinitionDocumentId);
                if (await isApplied.ExecuteScalarAsync(ct) is true)
                {
                    await tx.RollbackAsync(ct);
                    return (null, applyResult);
                }
            }

            await tx.CommitAsync(ct);
            return (saveResult, applyResult);
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }
    }

    /// <summary>
    /// Applies a stored module definition in the caller's transaction. The caller has checked the
    /// current artifact references and commits or rolls back.
    /// </summary>
    internal static async Task ApplyModuleDefinitionDocumentAsync(
        int moduleDefinitionDocumentId,
        string eligibleArtifactsJson,
        SqlConnection conn,
        SqlTransaction tx,
        CancellationToken ct)
    {
        var sql = @"
DECLARE @EligibleArtifacts TABLE
(
    ArtifactId int NOT NULL PRIMARY KEY,
    VersionRank int NOT NULL
);

INSERT INTO @EligibleArtifacts (ArtifactId, VersionRank)
SELECT ArtifactId, VersionRank
FROM OPENJSON(@EligibleArtifactsJson)
WITH
(
    ArtifactId int N'$.artifactId',
    VersionRank int N'$.versionRank'
);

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
WHERE ModuleDefinitionDocumentId = @ModuleDefinitionDocumentId;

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

IF @ModuleId IS NOT NULL
BEGIN
    ;WITH RequiredModuleInstances AS
    (
        SELECT COALESCE(NULLIF(InstanceKey, N''), N'default') AS InstanceKey,
               COALESCE(NULLIF(ModuleInstanceKey, N''), @ModuleKey) AS ModuleInstanceKey,
               COALESCE(NULLIF(DisplayName, N''), @ModuleDisplayName, @ModuleKey) AS DisplayName,
               NULLIF(Description, N'') AS Description,
               COALESCE(SortOrder, @SortOrder, 0) AS SortOrder,
               COALESCE(IsEnabled, CONVERT(bit, 1)) AS IsEnabled
        FROM OPENJSON(@DefinitionJson, N'$.integrity.requiredOmpRows.moduleInstances')
        WITH
        (
            InstanceKey nvarchar(100) N'$.instanceKey',
            ModuleInstanceKey nvarchar(100) N'$.moduleInstanceKey',
            DisplayName nvarchar(200) N'$.displayName',
            Description nvarchar(500) N'$.description',
            SortOrder int N'$.sortOrder',
            IsEnabled bit N'$.isEnabled'
        )
        WHERE ModuleInstanceKey IS NOT NULL
    ),
    ResolvedModuleInstances AS
    (
        SELECT instance.InstanceId,
               @ModuleId AS ModuleId,
               source.ModuleInstanceKey,
               source.DisplayName,
               source.Description,
               source.SortOrder,
               source.IsEnabled
        FROM RequiredModuleInstances source
        INNER JOIN omp.Instances instance ON instance.InstanceKey = source.InstanceKey
    )
    MERGE omp.ModuleInstances AS target
    USING ResolvedModuleInstances AS source
    ON target.InstanceId = source.InstanceId
    AND target.ModuleInstanceKey = source.ModuleInstanceKey
    WHEN MATCHED THEN
        UPDATE SET ModuleId = source.ModuleId,
                   DisplayName = source.DisplayName,
                   Description = source.Description,
                   SortOrder = source.SortOrder,
                   -- IsEnabled is only seeded on insert: the operator owns it afterwards.
                   UpdatedUtc = SYSUTCDATETIME()
    WHEN NOT MATCHED THEN
        INSERT(ModuleInstanceId, InstanceId, ModuleId, ModuleInstanceKey, DisplayName, Description, IsEnabled, SortOrder)
        VALUES(NEWID(), source.InstanceId, source.ModuleId, source.ModuleInstanceKey, source.DisplayName, source.Description, source.IsEnabled, source.SortOrder);

    ;WITH RequiredTemplateModuleInstances AS
    (
        SELECT COALESCE(NULLIF(InstanceTemplateKey, N''), N'default') AS InstanceTemplateKey,
               COALESCE(NULLIF(ModuleInstanceKey, N''), @ModuleKey) AS ModuleInstanceKey,
               COALESCE(NULLIF(DisplayName, N''), @ModuleDisplayName, @ModuleKey) AS DisplayName,
               NULLIF(Description, N'') AS Description,
               COALESCE(SortOrder, @SortOrder, 0) AS SortOrder,
               COALESCE(IsEnabled, CONVERT(bit, 1)) AS IsEnabled
        FROM OPENJSON(@DefinitionJson, N'$.integrity.requiredOmpRows.instanceTemplateModuleInstances')
        WITH
        (
            InstanceTemplateKey nvarchar(100) N'$.instanceTemplateKey',
            ModuleInstanceKey nvarchar(100) N'$.moduleInstanceKey',
            DisplayName nvarchar(200) N'$.displayName',
            Description nvarchar(500) N'$.description',
            SortOrder int N'$.sortOrder',
            IsEnabled bit N'$.isEnabled'
        )
        WHERE ModuleInstanceKey IS NOT NULL
    ),
    ResolvedTemplateModuleInstances AS
    (
        SELECT template.InstanceTemplateId,
               @ModuleId AS ModuleId,
               source.ModuleInstanceKey,
               source.DisplayName,
               source.Description,
               source.SortOrder,
               source.IsEnabled
        FROM RequiredTemplateModuleInstances source
        INNER JOIN omp.InstanceTemplates template ON template.TemplateKey = source.InstanceTemplateKey
    )
    MERGE omp.InstanceTemplateModuleInstances AS target
    USING ResolvedTemplateModuleInstances AS source
    ON target.InstanceTemplateId = source.InstanceTemplateId
    AND target.ModuleInstanceKey = source.ModuleInstanceKey
    WHEN MATCHED THEN
        UPDATE SET ModuleId = source.ModuleId,
                   DisplayName = source.DisplayName,
                   Description = source.Description,
                   SortOrder = source.SortOrder,
                   -- IsEnabled is only seeded on insert: the operator owns it afterwards.
                   UpdatedUtc = SYSUTCDATETIME()
    WHEN NOT MATCHED THEN
        INSERT(InstanceTemplateId, ModuleId, ModuleInstanceKey, DisplayName, Description, SortOrder, IsEnabled)
        VALUES(source.InstanceTemplateId, source.ModuleId, source.ModuleInstanceKey, source.DisplayName, source.Description, source.SortOrder, source.IsEnabled);

    ;WITH RequiredAppInstances AS
    (
        SELECT COALESCE(NULLIF(InstanceKey, N''), N'default') AS InstanceKey,
               COALESCE(NULLIF(ModuleInstanceKey, N''), @ModuleKey) AS ModuleInstanceKey,
               AppInstanceKey,
               COALESCE(NULLIF(AppKey, N''), AppInstanceKey) AS AppKey,
               COALESCE(NULLIF(DisplayName, N''), AppInstanceKey) AS DisplayName,
               NULLIF(Description, N'') AS Description,
               NULLIF(RoutePath, N'') AS RoutePath,
               NULLIF(PublicUrl, N'') AS PublicUrl,
               NULLIF(InstallPath, N'') AS InstallPath,
               NULLIF(InstallationName, N'') AS InstallationName,
               NULLIF(HostBinding, N'') AS HostBinding,
               NULLIF(HostKey, N'') AS HostKey,
               NULLIF(COALESCE(TargetHostTemplateKey, HostTemplateKey), N'') AS TargetHostTemplateKey,
               NULLIF(PackageType, N'') AS PackageType,
               NULLIF(TargetName, N'') AS TargetName,
               COALESCE(DesiredState, CONVERT(tinyint, 1)) AS DesiredState,
               COALESCE(SortOrder, 0) AS SortOrder,
               COALESCE(IsEnabled, CONVERT(bit, 1)) AS IsEnabled,
               COALESCE(IsAllowed, CONVERT(bit, 1)) AS IsAllowed
        FROM OPENJSON(@DefinitionJson, N'$.integrity.requiredOmpRows.appInstances')
        WITH
        (
            InstanceKey nvarchar(100) N'$.instanceKey',
            ModuleInstanceKey nvarchar(100) N'$.moduleInstanceKey',
            AppInstanceKey nvarchar(100) N'$.appInstanceKey',
            AppKey nvarchar(100) N'$.appKey',
            DisplayName nvarchar(200) N'$.displayName',
            Description nvarchar(500) N'$.description',
            RoutePath nvarchar(256) N'$.routePath',
            PublicUrl nvarchar(500) N'$.publicUrl',
            InstallPath nvarchar(500) N'$.installPath',
            InstallationName nvarchar(150) N'$.installationName',
            HostBinding nvarchar(100) N'$.hostBinding',
            HostKey nvarchar(128) N'$.hostKey',
            TargetHostTemplateKey nvarchar(100) N'$.targetHostTemplateKey',
            HostTemplateKey nvarchar(100) N'$.hostTemplateKey',
            PackageType nvarchar(50) N'$.packageType',
            TargetName nvarchar(100) N'$.targetName',
            DesiredState tinyint N'$.desiredState',
            SortOrder int N'$.sortOrder',
            IsEnabled bit N'$.isEnabled',
            IsAllowed bit N'$.isAllowed'
        )
        WHERE AppInstanceKey IS NOT NULL
    ),
    ResolvedAppInstances AS
    (
        SELECT moduleInstance.ModuleInstanceId,
               host.HostId,
               targetTemplate.HostTemplateId AS TargetHostTemplateId,
               app.AppId,
               source.AppInstanceKey,
               COALESCE(NULLIF(source.DisplayName, source.AppInstanceKey), app.DisplayName) AS DisplayName,
               source.Description,
               source.RoutePath,
               source.PublicUrl,
               source.InstallPath,
               source.InstallationName,
               source.PackageType,
               source.TargetName,
               source.DesiredState,
               source.SortOrder,
               source.IsEnabled,
               source.IsAllowed,
               CASE
                   WHEN app.AppType IN (N'Portal', N'WebApp', N'web') THEN N'web-app'
                   WHEN app.AppType = N'ServiceApp' THEN N'service-app'
                   WHEN app.AppType = N'Worker' THEN N'worker'
                   WHEN app.AppType = N'HostAgent' THEN N'host-agent'
                   WHEN app.AppType = N'WorkerHost' THEN N'worker-host'
                   ELSE NULL
               END AS DefaultPackageType
        FROM RequiredAppInstances source
        INNER JOIN omp.Instances instance ON instance.InstanceKey = source.InstanceKey
        INNER JOIN omp.ModuleInstances moduleInstance
            ON moduleInstance.InstanceId = instance.InstanceId
           AND moduleInstance.ModuleInstanceKey = source.ModuleInstanceKey
        INNER JOIN omp.Apps app ON app.ModuleId = @ModuleId AND app.AppKey = source.AppKey
        LEFT JOIN omp.Hosts host
            ON host.InstanceId = instance.InstanceId
           AND host.HostKey = source.HostKey
        LEFT JOIN omp.HostTemplates targetTemplate ON targetTemplate.TemplateKey = source.TargetHostTemplateKey
        WHERE (source.HostKey IS NULL OR host.HostId IS NOT NULL)
          AND (source.TargetHostTemplateKey IS NULL OR targetTemplate.HostTemplateId IS NOT NULL)
          AND (source.HostBinding IS NULL
               OR source.HostBinding = N'host-neutral'
               OR source.HostKey IS NOT NULL
               OR source.TargetHostTemplateKey IS NOT NULL)
    ),
    AppInstancesWithArtifact AS
    (
        SELECT source.*,
               artifact.ArtifactId
        FROM ResolvedAppInstances source
        OUTER APPLY
        (
            SELECT TOP (1) item.ArtifactId
            FROM omp.Artifacts item
            INNER JOIN @EligibleArtifacts eligible ON eligible.ArtifactId = item.ArtifactId
            WHERE item.AppId = source.AppId
              AND item.IsEnabled = 1
              AND item.PackageType = COALESCE(source.PackageType, source.DefaultPackageType)
              AND (source.TargetName IS NULL OR item.TargetName = source.TargetName)
            ORDER BY eligible.VersionRank
        ) artifact
    )
    MERGE omp.AppInstances AS target
    USING AppInstancesWithArtifact AS source
    ON target.ModuleInstanceId = source.ModuleInstanceId
    AND target.AppInstanceKey = source.AppInstanceKey
    WHEN MATCHED THEN
        -- Same ownership rules as the template rows below: DesiredState, IsEnabled
        -- and IsAllowed belong to the operator, placement and deployment values are
        -- only filled when the row has none, and an existing artifact pointer is
        -- moved by the artifact apply, which also carries configuration files. That
        -- apply skips disabled rows, so a disabled row whose artifact the definition
        -- does not allow is moved here.
        UPDATE SET HostId = CASE
                       WHEN target.HostId IS NOT NULL OR target.TargetHostTemplateId IS NOT NULL THEN target.HostId
                       ELSE source.HostId
                   END,
                   TargetHostTemplateId = CASE
                       WHEN target.HostId IS NOT NULL OR target.TargetHostTemplateId IS NOT NULL THEN target.TargetHostTemplateId
                       ELSE source.TargetHostTemplateId
                   END,
                   AppId = source.AppId,
                   DisplayName = source.DisplayName,
                   Description = source.Description,
                   RoutePath = COALESCE(target.RoutePath, source.RoutePath),
                   PublicUrl = COALESCE(target.PublicUrl, source.PublicUrl),
                   InstallPath = COALESCE(target.InstallPath, source.InstallPath),
                   InstallationName = COALESCE(target.InstallationName, source.InstallationName),
                   ArtifactId = CASE
                       WHEN target.ArtifactId IS NULL OR target.AppId <> source.AppId THEN source.ArtifactId
                       WHEN target.IsEnabled = 0
                            AND source.ArtifactId IS NOT NULL
                            AND NOT EXISTS (SELECT 1 FROM @EligibleArtifacts eligible WHERE eligible.ArtifactId = target.ArtifactId)
                           THEN source.ArtifactId
                       ELSE target.ArtifactId
                   END,
                   SortOrder = source.SortOrder,
                   UpdatedUtc = SYSUTCDATETIME()
    WHEN NOT MATCHED THEN
        INSERT(AppInstanceId, ModuleInstanceId, HostId, TargetHostTemplateId, AppId, AppInstanceKey, DisplayName, Description, RoutePath, PublicUrl, InstallPath, InstallationName, ArtifactId, IsEnabled, IsAllowed, DesiredState, SortOrder)
        VALUES(NEWID(), source.ModuleInstanceId, source.HostId, source.TargetHostTemplateId, source.AppId, source.AppInstanceKey, source.DisplayName, source.Description, source.RoutePath, source.PublicUrl, source.InstallPath, source.InstallationName, source.ArtifactId, source.IsEnabled, source.IsAllowed, source.DesiredState, source.SortOrder);

    ;WITH RequiredTemplateAppInstances AS
    (
        SELECT COALESCE(NULLIF(InstanceTemplateKey, N''), N'default') AS InstanceTemplateKey,
               COALESCE(NULLIF(ModuleInstanceKey, N''), @ModuleKey) AS ModuleInstanceKey,
               AppInstanceKey,
               COALESCE(NULLIF(AppKey, N''), AppInstanceKey) AS AppKey,
               COALESCE(NULLIF(DisplayName, N''), AppInstanceKey) AS DisplayName,
               NULLIF(Description, N'') AS Description,
               NULLIF(RoutePath, N'') AS RoutePath,
               NULLIF(PublicUrl, N'') AS PublicUrl,
               NULLIF(InstallPath, N'') AS InstallPath,
               NULLIF(InstallationName, N'') AS InstallationName,
               NULLIF(HostBinding, N'') AS HostBinding,
               NULLIF(HostKey, N'') AS HostKey,
               NULLIF(COALESCE(TargetHostTemplateKey, HostTemplateKey), N'') AS TargetHostTemplateKey,
               NULLIF(PackageType, N'') AS PackageType,
               NULLIF(TargetName, N'') AS TargetName,
               COALESCE(DesiredState, CONVERT(tinyint, 1)) AS DesiredState,
               COALESCE(SortOrder, 0) AS SortOrder,
               COALESCE(IsEnabled, CONVERT(bit, 1)) AS IsEnabled,
               COALESCE(IsAllowed, CONVERT(bit, 1)) AS IsAllowed
        FROM OPENJSON(@DefinitionJson, N'$.integrity.requiredOmpRows.instanceTemplateAppInstances')
        WITH
        (
            InstanceTemplateKey nvarchar(100) N'$.instanceTemplateKey',
            ModuleInstanceKey nvarchar(100) N'$.moduleInstanceKey',
            AppInstanceKey nvarchar(100) N'$.appInstanceKey',
            AppKey nvarchar(100) N'$.appKey',
            DisplayName nvarchar(200) N'$.displayName',
            Description nvarchar(500) N'$.description',
            RoutePath nvarchar(256) N'$.routePath',
            PublicUrl nvarchar(500) N'$.publicUrl',
            InstallPath nvarchar(500) N'$.installPath',
            InstallationName nvarchar(150) N'$.installationName',
            HostBinding nvarchar(100) N'$.hostBinding',
            HostKey nvarchar(128) N'$.hostKey',
            TargetHostTemplateKey nvarchar(100) N'$.targetHostTemplateKey',
            HostTemplateKey nvarchar(100) N'$.hostTemplateKey',
            PackageType nvarchar(50) N'$.packageType',
            TargetName nvarchar(100) N'$.targetName',
            DesiredState tinyint N'$.desiredState',
            SortOrder int N'$.sortOrder',
            IsEnabled bit N'$.isEnabled',
            IsAllowed bit N'$.isAllowed'
        )
        WHERE AppInstanceKey IS NOT NULL
    ),
    ResolvedTemplateAppInstances AS
    (
        SELECT templateModule.InstanceTemplateModuleInstanceId,
               templateHost.InstanceTemplateHostId,
               targetTemplate.HostTemplateId AS TargetHostTemplateId,
               app.AppId,
               source.AppInstanceKey,
               COALESCE(NULLIF(source.DisplayName, source.AppInstanceKey), app.DisplayName) AS DisplayName,
               source.Description,
               source.RoutePath,
               source.PublicUrl,
               source.InstallPath,
               source.InstallationName,
               source.PackageType,
               source.TargetName,
               source.DesiredState,
               source.SortOrder,
               source.IsEnabled,
               source.IsAllowed,
               CASE
                   WHEN app.AppType IN (N'Portal', N'WebApp', N'web') THEN N'web-app'
                   WHEN app.AppType = N'ServiceApp' THEN N'service-app'
                   WHEN app.AppType = N'Worker' THEN N'worker'
                   WHEN app.AppType = N'HostAgent' THEN N'host-agent'
                   WHEN app.AppType = N'WorkerHost' THEN N'worker-host'
                   ELSE NULL
               END AS DefaultPackageType
        FROM RequiredTemplateAppInstances source
        INNER JOIN omp.InstanceTemplates template ON template.TemplateKey = source.InstanceTemplateKey
        INNER JOIN omp.InstanceTemplateModuleInstances templateModule
            ON templateModule.InstanceTemplateId = template.InstanceTemplateId
           AND templateModule.ModuleInstanceKey = source.ModuleInstanceKey
        INNER JOIN omp.Apps app ON app.ModuleId = @ModuleId AND app.AppKey = source.AppKey
        LEFT JOIN omp.InstanceTemplateHosts templateHost
            ON templateHost.InstanceTemplateId = template.InstanceTemplateId
           AND templateHost.HostKey = source.HostKey
        LEFT JOIN omp.HostTemplates targetTemplate ON targetTemplate.TemplateKey = source.TargetHostTemplateKey
        WHERE (source.HostKey IS NULL OR templateHost.InstanceTemplateHostId IS NOT NULL)
          AND (source.TargetHostTemplateKey IS NULL OR targetTemplate.HostTemplateId IS NOT NULL)
          AND (source.HostBinding IS NULL
               OR source.HostBinding = N'host-neutral'
               OR source.HostKey IS NOT NULL
               OR source.TargetHostTemplateKey IS NOT NULL)
    ),
    TemplateAppInstancesWithArtifact AS
    (
        SELECT source.*,
               artifact.ArtifactId
        FROM ResolvedTemplateAppInstances source
        OUTER APPLY
        (
            SELECT TOP (1) item.ArtifactId
            FROM omp.Artifacts item
            INNER JOIN @EligibleArtifacts eligible ON eligible.ArtifactId = item.ArtifactId
            WHERE item.AppId = source.AppId
              AND item.IsEnabled = 1
              AND item.PackageType = COALESCE(source.PackageType, source.DefaultPackageType)
              AND (source.TargetName IS NULL OR item.TargetName = source.TargetName)
            ORDER BY eligible.VersionRank
        ) artifact
    )
    MERGE omp.InstanceTemplateAppInstances AS target
    USING TemplateAppInstancesWithArtifact AS source
    ON target.InstanceTemplateModuleInstanceId = source.InstanceTemplateModuleInstanceId
    AND target.AppInstanceKey = source.AppInstanceKey
    WHEN MATCHED THEN
        -- Operator-owned columns (DesiredState, IsEnabled, IsAllowed) are never
        -- overwritten by a re-import; RoutePath/PublicUrl/InstallPath/
        -- InstallationName are only filled when the existing row has no value yet
        -- (operators may set environment-specific deployment values). Placement is
        -- one value in two columns: it is only filled when the row has neither a
        -- host nor a host role, because clearing it would deploy the app on every
        -- host. An existing artifact pointer is moved by the artifact apply, which
        -- also carries configuration files. That apply skips disabled rows, so a
        -- disabled row whose artifact the definition does not allow is moved here.
        -- Descriptive columns still follow the module definition seed.
        UPDATE SET InstanceTemplateHostId = CASE
                       WHEN target.InstanceTemplateHostId IS NOT NULL OR target.TargetHostTemplateId IS NOT NULL THEN target.InstanceTemplateHostId
                       ELSE source.InstanceTemplateHostId
                   END,
                   TargetHostTemplateId = CASE
                       WHEN target.InstanceTemplateHostId IS NOT NULL OR target.TargetHostTemplateId IS NOT NULL THEN target.TargetHostTemplateId
                       ELSE source.TargetHostTemplateId
                   END,
                   AppId = source.AppId,
                   DisplayName = source.DisplayName,
                   Description = source.Description,
                   RoutePath = COALESCE(target.RoutePath, source.RoutePath),
                   PublicUrl = COALESCE(target.PublicUrl, source.PublicUrl),
                   InstallPath = COALESCE(target.InstallPath, source.InstallPath),
                   InstallationName = COALESCE(target.InstallationName, source.InstallationName),
                   DesiredArtifactId = CASE
                       WHEN target.DesiredArtifactId IS NULL OR target.AppId <> source.AppId THEN source.ArtifactId
                       WHEN target.IsEnabled = 0
                            AND source.ArtifactId IS NOT NULL
                            AND NOT EXISTS (SELECT 1 FROM @EligibleArtifacts eligible WHERE eligible.ArtifactId = target.DesiredArtifactId)
                           THEN source.ArtifactId
                       ELSE target.DesiredArtifactId
                   END,
                   SortOrder = source.SortOrder,
                   UpdatedUtc = SYSUTCDATETIME()
    WHEN NOT MATCHED THEN
        INSERT(InstanceTemplateModuleInstanceId, InstanceTemplateHostId, TargetHostTemplateId, AppId, AppInstanceKey, DisplayName, Description, RoutePath, PublicUrl, InstallPath, InstallationName, DesiredArtifactId, DesiredState, SortOrder, IsEnabled, IsAllowed)
        VALUES(source.InstanceTemplateModuleInstanceId, source.InstanceTemplateHostId, source.TargetHostTemplateId, source.AppId, source.AppInstanceKey, source.DisplayName, source.Description, source.RoutePath, source.PublicUrl, source.InstallPath, source.InstallationName, source.ArtifactId, source.DesiredState, source.SortOrder, source.IsEnabled, source.IsAllowed);
END;

UPDATE omp.ModuleDefinitionDocuments
SET IsApplied = CASE WHEN ModuleDefinitionDocumentId = @ModuleDefinitionDocumentId THEN 1 ELSE 0 END,
    AppliedUtc = CASE WHEN ModuleDefinitionDocumentId = @ModuleDefinitionDocumentId THEN SYSUTCDATETIME() ELSE AppliedUtc END,
    UpdatedUtc = SYSUTCDATETIME()
WHERE ModuleKey = @ModuleKey;";

        await using var cmd = new SqlCommand(sql, conn, tx);
        Add(cmd, "@ModuleDefinitionDocumentId", moduleDefinitionDocumentId);
        cmd.Parameters.Add("@EligibleArtifactsJson", SqlDbType.NVarChar, -1).Value = eligibleArtifactsJson;
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// Lists the module's enabled artifacts that match a compatibility slot of the definition,
    /// newest first, as a JSON array of <c>artifactId</c> and <c>versionRank</c>. A definition
    /// without slots states no restriction, so every enabled artifact is listed. The version
    /// range and order are evaluated here because T-SQL cannot compare versions the way
    /// <see cref="ArtifactVersionComparer"/> does.
    /// </summary>
    private async Task<string> GetEligibleArtifactsJsonForModuleDefinitionAsync(
        string moduleKey,
        IReadOnlyList<ModuleDefinitionCompatibilityRow> slots,
        CancellationToken ct)
    {
        const string sql = @"
SELECT ar.ArtifactId,
       a.AppKey,
       ar.Version,
       ar.PackageType,
       ar.TargetName
FROM omp.Modules m
INNER JOIN omp.Apps a ON a.ModuleId = m.ModuleId
INNER JOIN omp.Artifacts ar ON ar.AppId = a.AppId
WHERE m.ModuleKey = @ModuleKey
  AND ar.IsEnabled = 1;";

        var candidates = new List<ModuleDefinitionArtifactReferenceRow>();
        await using (var conn = _db.Create())
        {
            await conn.OpenAsync(ct);
            await using var cmd = new SqlCommand(sql, conn);
            Add(cmd, "@ModuleKey", moduleKey);
            await using var rdr = await cmd.ExecuteReaderAsync(ct);
            while (await rdr.ReadAsync(ct))
            {
                candidates.Add(new ModuleDefinitionArtifactReferenceRow
                {
                    ArtifactId = rdr.GetInt32(0),
                    AppKey = rdr.GetString(1),
                    Version = rdr.GetString(2),
                    PackageType = rdr.GetString(3),
                    TargetName = rdr.IsDBNull(4) ? null : rdr.GetString(4)
                });
            }
        }

        var eligible = candidates
            .Where(candidate => slots.Count == 0
                || slots.Any(slot => IsCompatibleArtifactReference(candidate, slot)))
            .OrderByDescending(static candidate => candidate.Version, ArtifactVersionComparer.Instance)
            .ThenByDescending(static candidate => candidate.ArtifactId)
            .Select(static (candidate, index) => new { artifactId = candidate.ArtifactId, versionRank = index });

        return JsonSerializer.Serialize(eligible);
    }

    public async Task<IReadOnlyList<ModuleDefinitionIntegritySummaryRow>> GetModuleDefinitionIntegritySummariesAsync(
        CancellationToken ct)
    {
        var rows = await GetModuleDefinitionDocumentsAsync(ct);
        var appliedRows = rows
            .Where(static row => row.IsApplied)
            .ToList();

        var summaries = new List<ModuleDefinitionIntegritySummaryRow>(rows.Count);
        foreach (var row in rows)
        {
            if (!row.IsApplied)
            {
                summaries.Add(new ModuleDefinitionIntegritySummaryRow
                {
                    ModuleDefinitionDocumentId = row.ModuleDefinitionDocumentId,
                    ModuleKey = row.ModuleKey,
                    DefinitionVersion = row.DefinitionVersion,
                    IsApplied = false,
                    OverallStatus = "neutral",
                    OverallStatusLabel = "Stored",
                    SummaryLabel = "Stored definition",
                    Messages = ["Stored definitions are kept for review and are not included in active integrity checks."]
                });
                continue;
            }

            var definition = await GetModuleDefinitionDocumentAsync(row.ModuleDefinitionDocumentId, ct)
                ?? throw new InvalidOperationException("Module definition document was not found.");
            var missingMetadata = await GetMissingModuleDefinitionMetadataAsync(definition, ct);
            var sqlChecks = await GetModuleDefinitionSqlChecksAsync(row.ModuleDefinitionDocumentId, ct);
            var dependencyChecks = GetModuleDefinitionDependencyChecks(definition, appliedRows);
            var incompatibleReferences = await GetIncompatibleArtifactReferencesForModuleDefinitionAsync(
                row.ModuleDefinitionDocumentId,
                ct);

            summaries.Add(BuildModuleDefinitionIntegritySummary(
                definition,
                missingMetadata,
                sqlChecks,
                dependencyChecks,
                incompatibleReferences));
        }

        return summaries;
    }

    public async Task<ModuleDefinitionSqlRepairResult> ExecuteAppliedModuleDefinitionSqlRepairsAsync(CancellationToken ct)
    {
        var rows = await GetModuleDefinitionDocumentsAsync(ct);
        var executed = 0;
        var remainingProblems = new List<ModuleDefinitionSqlCheckRow>();

        foreach (var row in rows.Where(static item => item.IsApplied))
        {
            var result = await ExecuteModuleDefinitionSqlRepairsAsync(row.ModuleDefinitionDocumentId, ct);
            executed += result.ExecutedCount;
            remainingProblems.AddRange(result.RemainingProblems);
        }

        return new ModuleDefinitionSqlRepairResult
        {
            ExecutedCount = executed,
            RemainingProblems = remainingProblems
        };
    }

    public async Task<IReadOnlyList<ModuleDefinitionArtifactReferenceRow>> GetIncompatibleArtifactReferencesForModuleDefinitionAsync(
        int moduleDefinitionDocumentId,
        CancellationToken ct)
    {
        var definition = await GetModuleDefinitionDocumentAsync(moduleDefinitionDocumentId, ct)
            ?? throw new InvalidOperationException("Module definition document was not found.");
        var slots = await GetModuleDefinitionCompatibilityAsync(moduleDefinitionDocumentId, ct);
        var references = await GetCurrentArtifactReferencesForModuleAsync(definition.ModuleKey, ct);

        return references
            .Where(reference => !slots.Any(slot => IsCompatibleArtifactReference(reference, slot)))
            .ToList();
    }

    public async Task<IReadOnlyList<ModuleDefinitionSqlCheckRow>> GetModuleDefinitionSqlChecksAsync(
        int moduleDefinitionDocumentId,
        CancellationToken ct)
    {
        var definition = await GetModuleDefinitionDocumentAsync(moduleDefinitionDocumentId, ct)
            ?? throw new InvalidOperationException("Module definition document was not found.");
        if (string.IsNullOrWhiteSpace(definition.DefinitionJson))
        {
            return [];
        }

        var scripts = ReadPortableSqlScripts(definition.DefinitionJson);
        if (scripts.Count == 0)
        {
            return [];
        }

        var requiredObjects = ReadRequiredDatabaseObjects(definition.DefinitionJson);

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);

        var missingByScriptKey = await GetMissingRequiredObjectsByScriptKeyAsync(
            conn,
            scripts,
            requiredObjects,
            ct);
        var latestExecutions = await GetLatestModuleDefinitionSqlExecutionsAsync(
            conn,
            moduleDefinitionDocumentId,
            ct);

        var orderedScripts = scripts
            .OrderBy(static item => item.Order)
            .ThenBy(static item => item.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var validationNeedsRepair = false;
        var validationBlocked = false;
        var rows = new List<ModuleDefinitionSqlCheckRow>(scripts.Count);
        foreach (var script in orderedScripts.Where(IsValidationScript))
        {
            var validationRow = await BuildModuleDefinitionValidationSqlCheckAsync(conn, script, ct);
            validationNeedsRepair = validationNeedsRepair || validationRow.NeedsExecution;
            validationBlocked = validationBlocked || ModuleDefinitionSqlNeedsReview(validationRow.Status);
            rows.Add(validationRow);
        }

        var validationCanDriveRepair = validationNeedsRepair && !validationBlocked;
        foreach (var script in orderedScripts.Where(static item => !IsValidationScript(item)))
        {
            var sqlText = ResolvePortableSqlText(script);
            var scriptSha256 = ComputeTextSha256(sqlText ?? string.Empty);
            var suppliedSha256 = NullIfWhiteSpace(script.Sha256);
            var hasInlineSql = !string.IsNullOrWhiteSpace(sqlText);
            var hashMatches = suppliedSha256 is null || string.Equals(suppliedSha256, scriptSha256, StringComparison.OrdinalIgnoreCase);
            var isIdempotent = string.Equals(script.Execution, "idempotent", StringComparison.OrdinalIgnoreCase);
            var safety = hasInlineSql ? ValidateSafeModuleDefinitionSql(sqlText!) : "The script has no embedded SQL content.";
            var isSafe = safety is null;
            var latest = latestExecutions.GetValueOrDefault((script.Key, scriptSha256));
            var missing = missingByScriptKey.GetValueOrDefault(script.Key) ?? [];
            var hasSuccessfulExecution = string.Equals(latest?.Status, "Succeeded", StringComparison.OrdinalIgnoreCase);

            string status;
            string message;
            var needsExecution = false;
            if (!hasInlineSql)
            {
                status = "Not executable";
                message = "The module definition only references an external SQL file. Embed SQL content before Portal can execute repairs.";
            }
            else if (!hashMatches)
            {
                status = "Invalid content hash";
                message = "The embedded SQL content does not match the declared SHA-256 hash.";
            }
            else if (!isIdempotent)
            {
                status = "Blocked";
                message = "Only idempotent module definition SQL scripts can be executed from Portal.";
            }
            else if (!isSafe)
            {
                status = "Blocked";
                message = safety!;
            }
            else if (validationCanDriveRepair)
            {
                status = "Needs repair";
                message = "A module-specific validation script reports that this module needs repair.";
                needsExecution = true;
            }
            else if (missing.Count > 0)
            {
                status = "Needs repair";
                message = "One or more required database objects for this script are missing.";
                needsExecution = true;
            }
            else if (string.Equals(latest?.Status, "Failed", StringComparison.OrdinalIgnoreCase))
            {
                status = "Failed";
                message = latest?.ErrorMessage ?? "The last execution failed.";
                needsExecution = true;
            }
            else if (!hasSuccessfulExecution)
            {
                // A healthy validation probe only proves the objects it was written to
                // check. It says nothing about whether THIS script content (document +
                // key + SHA-256) ever ran -- a new definition version always starts
                // with zero execution rows, so reading "probe healthy" as "nothing to
                // run" applied the document while its setup/seed data changes never
                // reached the database (a production module incident: five versions
                // applied, zero executions, import reported green). HostAgent and the
                // bootstrapper run the scripts in exactly this state
                // (OmpHostArtifactRepository.AnyModuleDefinitionScriptWithoutSucceededExecutionAsync);
                // Portal must apply the same rule.
                status = "Not recorded";
                message = "No successful execution has been recorded for this script content.";
                needsExecution = true;
            }
            else
            {
                status = "OK";
                message = "The script content has a successful execution record and declared objects are present.";
            }

            // Reaching a branch that sets needsExecution means the script has already passed the inline SQL,
            // hash, idempotency, and safety gates above. That also applies to platform-core definitions:
            // the bootstrapper owns first install, while Portal can apply embedded idempotent repair SQL.
            var canExecute = needsExecution;

            rows.Add(new ModuleDefinitionSqlCheckRow
            {
                Key = script.Key,
                Phase = script.Phase,
                Scope = script.Scope,
                Order = script.Order,
                Execution = script.Execution,
                Path = script.Path,
                Source = script.Source,
                ScriptSha256 = scriptSha256,
                IsValidation = false,
                HasInlineSql = hasInlineSql,
                IsSafe = isSafe && isIdempotent && hashMatches,
                HasSuccessfulExecution = hasSuccessfulExecution,
                NeedsExecution = needsExecution,
                CanExecute = canExecute,
                Status = status,
                StatusMessage = message,
                LastCompletedUtc = latest?.CompletedUtc,
                LastExecutionStatus = latest?.Status,
                LastErrorMessage = latest?.ErrorMessage,
                MissingRequiredObjects = missing
            });
        }

        return rows;
    }

    internal async Task<IReadOnlyList<string>> GetPendingDefinitionScriptsAsync(int documentId, SqlConnection conn, CancellationToken ct)
    {
        var definition = await GetModuleDefinitionDocumentAsync(documentId, ct)
            ?? throw new InvalidOperationException("Module definition document was not found.");
        if (string.IsNullOrWhiteSpace(definition.DefinitionJson))
            return [];
        return await ModuleDefinitionSqlCompletion.GetPendingAsync(conn, documentId,
            ReadPortableSqlScripts(definition.DefinitionJson)
                .Where(script => !IsValidationScript(script))
                .Select(script => (script.Key, ResolvePortableSqlText(script))), ct);
    }

    public async Task<ModuleDefinitionSqlRepairResult> ExecuteModuleDefinitionSqlRepairsAsync(
        int moduleDefinitionDocumentId,
        CancellationToken ct)
        => await ExecuteModuleDefinitionSqlRepairsAsync(moduleDefinitionDocumentId, scriptKeysToRepair: null, ct);

    /// <summary>
    /// Executes idempotent module-definition SQL repairs. When <paramref name="scriptKeysToRepair"/>
    /// is provided, only those script keys are considered; otherwise all repairable scripts run.
    /// </summary>
    public async Task<ModuleDefinitionSqlRepairResult> ExecuteModuleDefinitionSqlRepairsAsync(
        int moduleDefinitionDocumentId,
        IReadOnlySet<string>? scriptKeysToRepair,
        CancellationToken ct)
    {
        await using var scope = await BeginModuleDefinitionSqlRepairAsync(ct);
        return await ExecuteModuleDefinitionSqlRepairsAsync(moduleDefinitionDocumentId, scriptKeysToRepair, ct, scope.Connection);
    }

    internal Task<ModuleDefinitionSqlRepairScope> BeginModuleDefinitionSqlRepairAsync(CancellationToken ct)
        => ModuleDefinitionSqlRepairScope.AcquireAsync(_db.Create(), ct);

    internal async Task<ModuleDefinitionSqlRepairResult> ExecuteModuleDefinitionSqlRepairsAsync(
        int moduleDefinitionDocumentId,
        IReadOnlySet<string>? scriptKeysToRepair,
        CancellationToken ct,
        SqlConnection conn)
    {
        var definition = await GetModuleDefinitionDocumentAsync(moduleDefinitionDocumentId, ct)
            ?? throw new InvalidOperationException("Module definition document was not found.");
        if (string.IsNullOrWhiteSpace(definition.DefinitionJson))
        {
            return new ModuleDefinitionSqlRepairResult();
        }

        var scripts = ReadPortableSqlScripts(definition.DefinitionJson)
            .OrderBy(static item => item.Order)
            .ThenBy(static item => item.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var checks = await GetModuleDefinitionSqlChecksAsync(moduleDefinitionDocumentId, ct);
        var repairableKeys = checks
            .Where(static item => item.NeedsExecution && item.CanExecute)
            .Select(static item => item.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (scriptKeysToRepair is { Count: > 0 })
        {
            repairableKeys.IntersectWith(scriptKeysToRepair);
        }

        if (repairableKeys.Count == 0)
        {
            return new ModuleDefinitionSqlRepairResult
            {
                RemainingProblems = checks.Where(static item => item.NeedsExecution).ToList()
            };
        }
        var executed = 0;
        foreach (var script in scripts.Where(script => !IsValidationScript(script) && repairableKeys.Contains(script.Key)))
        {
            var originalSqlText = ResolvePortableSqlText(script);
            if (string.IsNullOrWhiteSpace(originalSqlText))
            {
                continue;
            }

            var scriptSha256 = ComputeTextSha256(originalSqlText);
            var sqlText = await PatchBootstrapPortalAdminPrincipalAsync(conn, originalSqlText, ct);
            var safety = ValidateSafeModuleDefinitionSql(sqlText);
            if (safety is not null)
            {
                throw new InvalidOperationException($"Script '{script.Key}' was blocked: {safety}");
            }

            var executionId = await InsertModuleDefinitionSqlExecutionAsync(
                conn,
                moduleDefinitionDocumentId,
                script,
                scriptSha256,
                ct);

            try
            {
                await OpenModulePlatform.ModuleDefinitions.PlatformConfigurationMigration.ApplyForDefinitionAsync(conn, definition.DefinitionJson, script.Key, ct);
                await ExecuteSqlBatchesAsync(conn, sqlText, ct);
                await CompleteModuleDefinitionSqlExecutionAsync(conn, executionId, "Succeeded", null, ct);
                executed++;
            }
            catch (Exception ex) when (ex is SqlException or InvalidOperationException)
            {
                await CompleteModuleDefinitionSqlExecutionAsync(conn, executionId, "Failed", ex.Message, ct);
                throw new InvalidOperationException($"Module definition SQL script '{script.Key}' failed: {ex.Message}", ex);
            }
        }

        var refreshed = await GetModuleDefinitionSqlChecksAsync(moduleDefinitionDocumentId, ct);
        return new ModuleDefinitionSqlRepairResult
        {
            ExecutedCount = executed,
            RemainingProblems = refreshed.Where(static item => item.NeedsExecution).ToList(),
            HealedScripts = scripts
                .Where(script => repairableKeys.Contains(script.Key))
                .Select(static script => script.Key)
                .ToList()
        };
    }

    public async Task<ArtifactConfigurationFileEditData?> GetArtifactConfigurationFileAsync(
        int artifactConfigurationFileId,
        CancellationToken ct)
    {
        // UpdatedUtc is carried as an optimistic concurrency token (R5-F13).
        const string sql = @"
SELECT ArtifactConfigurationFileId,
       ArtifactId,
       RelativePath,
       FileContent,
       IsEnabled,
       UpdatedUtc
FROM omp.ArtifactConfigurationFiles
WHERE ArtifactConfigurationFileId = @ArtifactConfigurationFileId;";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        Add(cmd, "@ArtifactConfigurationFileId", artifactConfigurationFileId);
        await using var rdr = await cmd.ExecuteReaderAsync(ct);

        if (!await rdr.ReadAsync(ct))
        {
            return null;
        }

        return new ArtifactConfigurationFileEditData
        {
            ArtifactConfigurationFileId = rdr.GetInt32(0),
            ArtifactId = rdr.GetInt32(1),
            RelativePath = rdr.GetString(2),
            FileContent = rdr.GetString(3),
            IsEnabled = rdr.GetBoolean(4),
            UpdatedUtc = rdr.GetDateTime(5)
        };
    }

    public async Task<IReadOnlyList<ArtifactConfigurationFileEditData>> GetArtifactConfigurationFileContentsAsync(
        int artifactId,
        CancellationToken ct)
    {
        const string sql = @"
SELECT ArtifactConfigurationFileId,
       ArtifactId,
       RelativePath,
       FileContent,
       IsEnabled
FROM omp.ArtifactConfigurationFiles
WHERE ArtifactId = @ArtifactId
  AND IsEnabled = 1
ORDER BY RelativePath, ArtifactConfigurationFileId;";

        var rows = new List<ArtifactConfigurationFileEditData>();
        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        Add(cmd, "@ArtifactId", artifactId);
        await using var rdr = await cmd.ExecuteReaderAsync(ct);

        while (await rdr.ReadAsync(ct))
        {
            rows.Add(new ArtifactConfigurationFileEditData
            {
                ArtifactConfigurationFileId = rdr.GetInt32(0),
                ArtifactId = rdr.GetInt32(1),
                RelativePath = rdr.GetString(2),
                FileContent = rdr.GetString(3),
                IsEnabled = rdr.GetBoolean(4)
            });
        }

        return rows;
    }

    public async Task<int> SaveArtifactConfigurationFileAsync(
        ArtifactConfigurationFileEditData input,
        CancellationToken ct)
        => await SaveArtifactConfigurationFileAsync(input, expectedUpdatedUtc: null, ct);

    /// <summary>
    /// Saves the configuration file row. When <paramref name="expectedUpdatedUtc"/>
    /// is supplied, the update is applied only if the row still carries that
    /// timestamp; otherwise an <see cref="ArtifactConfigurationConcurrencyException"/>
    /// is thrown so a stale editor cannot silently clobber a newer save (R5-F13).
    /// </summary>
    public async Task<int> SaveArtifactConfigurationFileAsync(
        ArtifactConfigurationFileEditData input,
        DateTime? expectedUpdatedUtc,
        CancellationToken ct)
    {
        await using var conn = _db.Create();
        await conn.OpenAsync(ct);

        if (input.ArtifactConfigurationFileId == 0)
        {
            const string insertSql = @"
INSERT INTO omp.ArtifactConfigurationFiles
(
    ArtifactId,
    RelativePath,
    FileContent,
    IsEnabled
)
VALUES
(
    @ArtifactId,
    @RelativePath,
    @FileContent,
    @IsEnabled
);
SELECT CAST(SCOPE_IDENTITY() AS int);";

            await using var insert = new SqlCommand(insertSql, conn);
            BindArtifactConfigurationFile(insert, input, includePrimaryKey: false);
            input.ArtifactConfigurationFileId = Convert.ToInt32(await insert.ExecuteScalarAsync(ct));
            return input.ArtifactConfigurationFileId;
        }

        // Optimistic concurrency: when a load-time token is supplied, only update
        // the row if it has not changed since it was loaded (R5-F13).
        var updateSql = expectedUpdatedUtc.HasValue
            ? @"
UPDATE omp.ArtifactConfigurationFiles
SET ArtifactId = @ArtifactId,
    RelativePath = @RelativePath,
    FileContent = @FileContent,
    IsEnabled = @IsEnabled,
    UpdatedUtc = SYSUTCDATETIME()
WHERE ArtifactConfigurationFileId = @ArtifactConfigurationFileId
  AND UpdatedUtc = @ExpectedUpdatedUtc;"
            : @"
UPDATE omp.ArtifactConfigurationFiles
SET ArtifactId = @ArtifactId,
    RelativePath = @RelativePath,
    FileContent = @FileContent,
    IsEnabled = @IsEnabled,
    UpdatedUtc = SYSUTCDATETIME()
WHERE ArtifactConfigurationFileId = @ArtifactConfigurationFileId;";

        await using var update = new SqlCommand(updateSql, conn);
        BindArtifactConfigurationFile(update, input, includePrimaryKey: true);
        if (expectedUpdatedUtc.HasValue)
        {
            // Type this one explicitly. AddWithValue infers SqlDbType.DateTime for a
            // DateTime, whose 1/300-second grid cannot represent most datetime2(3)
            // values, so the token came back rounded, WHERE UpdatedUtc = @Expected
            // matched no rows, and the operator was told someone else had changed the
            // file -- on most saves, with no concurrent editor at all (R7-F24).
            update.Parameters.Add("@ExpectedUpdatedUtc", SqlDbType.DateTime2, 3).Value = expectedUpdatedUtc.Value;
        }

        var affected = await update.ExecuteNonQueryAsync(ct);
        if (expectedUpdatedUtc.HasValue && affected == 0)
        {
            throw new ArtifactConfigurationConcurrencyException();
        }

        return input.ArtifactConfigurationFileId;
    }

    /// <summary>
    /// Determines whether the version of the artifact being edited is the desired
    /// version and whether a newer enabled version exists, so the config editor
    /// can warn before edits are saved to a soon-superseded version (R5-F10).
    /// </summary>
    public async Task<ArtifactConfigVersionStatus> GetArtifactConfigVersionStatusAsync(
        int artifactId,
        CancellationToken ct)
    {
        const string sql = @"
DECLARE @AppId int, @PackageType nvarchar(100), @TargetName nvarchar(200);
SELECT @AppId = AppId, @PackageType = PackageType, @TargetName = TargetName
FROM omp.Artifacts
WHERE ArtifactId = @ArtifactId;

SELECT ar.ArtifactId,
       ar.Version,
       CAST(CASE WHEN EXISTS (
           SELECT 1 FROM omp.InstanceTemplateAppInstances tai
           WHERE tai.DesiredArtifactId = ar.ArtifactId AND tai.IsEnabled = 1
       ) THEN 1 ELSE 0 END AS bit) AS IsDesired
FROM omp.Artifacts ar
WHERE ar.AppId = @AppId
  AND ar.PackageType = @PackageType
  AND ISNULL(ar.TargetName, N'') = ISNULL(@TargetName, N'')
  AND ar.IsEnabled = 1;";

        var status = new ArtifactConfigVersionStatus();
        string? editedVersion = null;
        string? latestVersion = null;
        string? desiredOtherVersion = null;

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        Add(cmd, "@ArtifactId", artifactId);
        await using var rdr = await cmd.ExecuteReaderAsync(ct);

        while (await rdr.ReadAsync(ct))
        {
            var candidateId = rdr.GetInt32(0);
            var candidateVersion = rdr.GetString(1);
            var isDesired = rdr.GetBoolean(2);

            if (candidateId == artifactId)
            {
                editedVersion = candidateVersion;
            }

            if (latestVersion is null
                || ArtifactVersionComparer.Compare(candidateVersion, latestVersion) > 0)
            {
                latestVersion = candidateVersion;
            }

            if (isDesired)
            {
                if (candidateId == artifactId)
                {
                    status.IsDesiredVersion = true;
                }
                else
                {
                    desiredOtherVersion = candidateVersion;
                }
            }
        }

        status.LatestVersion = latestVersion;
        status.HasNewerVersion = editedVersion is not null
            && latestVersion is not null
            && ArtifactVersionComparer.Compare(latestVersion, editedVersion) > 0;

        if (!status.IsDesiredVersion)
        {
            status.DesiredVersion = desiredOtherVersion;
        }

        return status;
    }

    public Task DeleteArtifactConfigurationFileAsync(
        int artifactConfigurationFileId,
        CancellationToken ct)
        => DeleteAsync(
            "DELETE FROM omp.ArtifactConfigurationFiles WHERE ArtifactConfigurationFileId = @Id;",
            artifactConfigurationFileId,
            ct);

    /// <summary>
    /// Copies configuration rows onto a newly registered artifact whose package
    /// shipped no configuration files. Shares its SQL with the HostAgent import
    /// and the Bootstrapper
    /// (ArtifactConfigurationFileImportSql.CopyConfigurationFilesFromContinuitySource):
    /// the source is the artifact the slot's pointers referenced before the
    /// upload, with a per-path operator-delta fallback when no pointer names a
    /// source. Returns NULL when nothing was copied.
    /// </summary>
    public async Task<ArtifactConfigurationFileCopyResult?> CopyConfigurationFilesFromContinuitySourceAsync(
        int artifactId,
        CancellationToken ct)
    {
        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(
            ArtifactConfigurationFileImportSql.CopyConfigurationFilesFromContinuitySource,
            conn);
        Add(cmd, "@ArtifactId", artifactId);

        await using var rdr = await cmd.ExecuteReaderAsync(ct);
        if (!await rdr.ReadAsync(ct))
        {
            return null;
        }

        var copiedCount = rdr.GetInt32(2);
        if (copiedCount == 0 && rdr.IsDBNull(0))
        {
            return null;
        }

        return new ArtifactConfigurationFileCopyResult
        {
            SourceArtifactId = rdr.IsDBNull(0) ? null : rdr.GetInt32(0),
            SourceVersion = rdr.IsDBNull(1) ? null : rdr.GetString(1),
            CopiedCount = copiedCount
        };
    }

    /// <summary>
    /// Resumes an interrupted zero-configuration import: when the artifact has no
    /// configuration rows yet (its row committed but the continuity copy never ran),
    /// copies from the continuity source in the same transaction. Returns NULL when
    /// rows already exist, so a deliberate state is never overwritten, and when no
    /// source supplied any rows (same rule as
    /// <see cref="CopyConfigurationFilesFromContinuitySourceAsync"/>). The probe takes
    /// UPDLOCK + HOLDLOCK so two concurrent resumes serialize and only one of them
    /// copies.
    /// </summary>
    public async Task<ArtifactConfigurationFileCopyResult?> CopyConfigurationFilesFromContinuitySourceIfEmptyAsync(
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
            Add(probe, "@ArtifactId", artifactId);
            isEmpty = Convert.ToInt32(await probe.ExecuteScalarAsync(ct)) == 1;
        }

        ArtifactConfigurationFileCopyResult? result = null;
        if (isEmpty)
        {
            await using var copy = new SqlCommand(
                ArtifactConfigurationFileImportSql.CopyConfigurationFilesFromContinuitySource,
                conn,
                tx);
            Add(copy, "@ArtifactId", artifactId);

            await using var rdr = await copy.ExecuteReaderAsync(ct);
            if (await rdr.ReadAsync(ct))
            {
                var copiedCount = rdr.GetInt32(2);
                if (copiedCount != 0 || !rdr.IsDBNull(0))
                {
                    result = new ArtifactConfigurationFileCopyResult
                    {
                        SourceArtifactId = rdr.IsDBNull(0) ? null : rdr.GetInt32(0),
                        SourceVersion = rdr.IsDBNull(1) ? null : rdr.GetString(1),
                        CopiedCount = copiedCount
                    };
                }
            }
        }

        await tx.CommitAsync(ct);
        return result;
    }

    public async Task<int> ReplaceArtifactConfigurationFilesAsync(
        int artifactId,
        IReadOnlyList<ArtifactPackageConfigurationFile> configurationFiles,
        CancellationToken ct)
    {
        var (replacedCount, _) = await ReplaceArtifactConfigurationFilesResumingCarryForwardAsync(
            artifactId,
            configurationFiles,
            ct);
        return replacedCount;
    }

    /// <summary>
    /// Replaces the package configuration rows of an artifact identity that is
    /// already registered. A new registration commits its omp.Artifacts row
    /// before the replace + carry-forward transaction, so a process death in
    /// between leaves the identity with no configuration rows at all, and the
    /// retry lands on this existing-identity path. When the artifact has no
    /// configuration rows yet, the interrupted carry-forward is resumed in the
    /// same transaction; otherwise this is a plain replace, so a deliberate
    /// operator revert on the existing rows is never overwritten again. A plain
    /// replace reports the operator-owned rows it kept without a baseline or
    /// overwrote, with no source version.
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
            Add(probe, "@ArtifactId", artifactId);
            resumeCarryForward = Convert.ToInt32(await probe.ExecuteScalarAsync(ct)) == 1;
        }

        var reimportItems = await ReplaceArtifactConfigurationFilesCoreAsync(conn, tx, artifactId, configurationFiles, ct);

        // Without a resumed carry-forward the result reports what the re-import itself did to
        // operator-owned rows. There is no source version then: both texts belong to this artifact.
        ArtifactConfigurationCarryForwardResult carryForwardResult;
        if (resumeCarryForward && configurationFiles.Count > 0)
        {
            carryForwardResult = await CarryForwardArtifactConfigurationFilesCoreAsync(conn, tx, artifactId, ct);
        }
        else
        {
            carryForwardResult = reimportItems.Count == 0
                ? ArtifactConfigurationCarryForwardResult.Empty
                : new ArtifactConfigurationCarryForwardResult(null, reimportItems);
        }

        await tx.CommitAsync(ct);
        return (configurationFiles.Count, carryForwardResult);
    }

    /// <summary>
    /// Replaces the package configuration rows AND carries operator edits forward
    /// in one transaction, so a crash between the two can no longer strand the new
    /// version with pristine rows and drop the previous version's operator edits
    /// (R4-D4). Mirrors OmpHostArtifactRepository.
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

    private async Task<ArtifactConfigurationCarryForwardResult> CarryForwardArtifactConfigurationFilesCoreAsync(
        SqlConnection conn,
        SqlTransaction tx,
        int artifactId,
        CancellationToken ct)
    {
        string? sourceVersion = null;
        var items = new List<ArtifactConfigurationCarryForwardItem>();
        await using var carryForward = new SqlCommand(
            ArtifactConfigurationFileImportSql.CarryForwardOperatorEdits,
            conn,
            tx);
        Add(carryForward, "@ArtifactId", artifactId);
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
    private async Task<IReadOnlyList<ArtifactConfigurationCarryForwardItem>> ReplaceArtifactConfigurationFilesCoreAsync(
        SqlConnection conn,
        SqlTransaction tx,
        int artifactId,
        IReadOnlyList<ArtifactPackageConfigurationFile> configurationFiles,
        CancellationToken ct)
    {
        // Only rows a package delivered (PackageFileContent set) are candidates for removal.
        // A row without a baseline was created by an operator in the Portal, or predates the
        // baseline column; deleting it on a same-identity re-import silently dropped
        // operator-owned configuration. Same rule as OmpHostArtifactRepository.
        var existingPaths = new List<string>();
        await using (var select = new SqlCommand(
            ArtifactConfigurationFileImportSql.SelectPackageDeliveredConfigurationFilePaths,
            conn,
            tx))
        {
            Add(select, "@ArtifactId", artifactId);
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
            Add(delete, "@ArtifactId", artifactId);
            Add(delete, "@RelativePath", stalePath);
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
            Add(upsert, "@ArtifactId", artifactId);
            Add(upsert, "@RelativePath", configurationFile.RelativePath);
            Add(upsert, "@FileContent", configurationFile.FileContent);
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
        Add(cmd, "@ArtifactId", artifactId);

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

    public async Task<ArtifactDuplicateInfo?> FindArtifactBySha256Async(string sha256, CancellationToken ct)
    {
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
WHERE ar.Sha256 = @Sha256
ORDER BY ar.ArtifactId;";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        Add(cmd, "@Sha256", sha256);
        await using var rdr = await cmd.ExecuteReaderAsync(ct);

        if (!await rdr.ReadAsync(ct))
        {
            return null;
        }

        return new ArtifactDuplicateInfo
        {
            ArtifactId = rdr.GetInt32(0),
            AppId = rdr.GetInt32(1),
            AppKey = rdr.GetString(2),
            Version = rdr.GetString(3),
            PackageType = rdr.GetString(4),
            TargetName = rdr.IsDBNull(5) ? null : rdr.GetString(5),
            RelativePath = rdr.IsDBNull(6) ? null : rdr.GetString(6),
            Sha256 = rdr.IsDBNull(7) ? null : rdr.GetString(7)
        };
    }

    public async Task<ArtifactDuplicateInfo?> FindArtifactByIdentityAsync(
        int appId,
        string version,
        string packageType,
        string? targetName,
        CancellationToken ct)
    {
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
WHERE ar.AppId = @AppId
  AND ar.Version = @Version
  AND ar.PackageType = @PackageType
  AND ((ar.TargetName = @TargetName) OR (ar.TargetName IS NULL AND @TargetName IS NULL))
ORDER BY ar.ArtifactId;";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        Add(cmd, "@AppId", appId);
        Add(cmd, "@Version", version);
        Add(cmd, "@PackageType", packageType);
        Add(cmd, "@TargetName", targetName);
        await using var rdr = await cmd.ExecuteReaderAsync(ct);

        if (!await rdr.ReadAsync(ct))
        {
            return null;
        }

        return new ArtifactDuplicateInfo
        {
            ArtifactId = rdr.GetInt32(0),
            AppId = rdr.GetInt32(1),
            AppKey = rdr.GetString(2),
            Version = rdr.GetString(3),
            PackageType = rdr.GetString(4),
            TargetName = rdr.IsDBNull(5) ? null : rdr.GetString(5),
            RelativePath = rdr.IsDBNull(6) ? null : rdr.GetString(6),
            Sha256 = rdr.IsDBNull(7) ? null : rdr.GetString(7)
        };
    }

    /// <summary>
    /// Re-applies the newest hash-bearing artifact of every app in the module to the rows
    /// the module's own SQL may just have created. Mirrors
    /// OmpHostArtifactRepository.ApplyLatestModuleArtifactsAsync: the portal package import
    /// orders artifacts-then-SQL exactly like the HostAgent folder import, so rows created by
    /// the SQL phase missed the per-artifact auto-apply in the same way.
    /// </summary>
    public async Task<ArtifactApplicationResult> ApplyLatestModuleArtifactsAsync(
        string moduleKey,
        CancellationToken ct)
    {
        var result = new ArtifactApplicationResult();
        if (string.IsNullOrWhiteSpace(moduleKey))
        {
            return result;
        }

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
            command.Parameters.Add("@moduleKey", SqlDbType.NVarChar, 100).Value = moduleKey;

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

        // Same winner rule as the HostAgent mirror: ArtifactVersionComparer, ties to the
        // higher ArtifactId. A PARSENAME ORDER BY would rank "1.2.3-beta" below "1.2.1".
        var newestPerApp = candidates
            .GroupBy(static candidate => candidate.AppId)
            .Select(static group => group
                .OrderByDescending(static candidate => candidate.Version, ArtifactVersionComparer.Instance)
                .ThenByDescending(static candidate => candidate.ArtifactId)
                .First()
                .ArtifactId)
            .ToList();

        foreach (var artifactId in newestPerApp)
        {
            var applied = await ApplyArtifactToMatchingApplicationsAsync(artifactId, ct);
            result.TemplateAppRowsUpdated += applied.TemplateAppRowsUpdated;
            result.AppInstanceRowsUpdated += applied.AppInstanceRowsUpdated;
            result.WorkerInstanceRowsUpdated += applied.WorkerInstanceRowsUpdated;
            result.HostAgentDesiredRowsUpdated += applied.HostAgentDesiredRowsUpdated;
            result.ConfigurationRowsCarried += applied.ConfigurationRowsCarried;
            if (!string.IsNullOrWhiteSpace(applied.ConfigurationCarryMessage))
            {
                result.ConfigurationCarryMessage = result.ConfigurationCarryMessage is null
                    ? applied.ConfigurationCarryMessage
                    : result.ConfigurationCarryMessage + " " + applied.ConfigurationCarryMessage;
            }
        }

        return result;
    }

    public async Task<ArtifactApplicationResult> ApplyArtifactToMatchingApplicationsAsync(
        int artifactId,
        CancellationToken ct)
    {
        await using var conn = _db.Create();
        await conn.OpenAsync(ct);

        var target = await ReadArtifactAutoApplyTargetAsync(conn, artifactId, ct);
        if (target is null)
        {
            return new ArtifactApplicationResult();
        }

        if (!IsArtifactPackageCompatibleWithAppType(target.PackageType, target.AppType))
        {
            return CreateIncompatibleAutoApplySkipResult(target.PackageType, target.AppType, target.AppKey);
        }

        // Carry configuration continuity onto the new artifact BEFORE any
        // pointer moves, exactly like the HostAgent twin
        // (OmpHostArtifactRepository.ApplyImportedArtifactToMatchingApplicationsAsync):
        // rows the target lacks entirely, and operator edits sitting on the
        // pointed-away-from artifact where the target row is still a pristine
        // package baseline.
        var pointerMoveSources = await CollectPointerMoveSourceArtifactIdsAsync(conn, artifactId, target.AppId, target.Version, ct);
        var configurationCarry = pointerMoveSources.Count == 0
            ? (RowsCarried: 0, Message: (string?)null)
            : await CarryConfigurationRowsOnPointerMoveAsync(conn, artifactId, pointerMoveSources, ct);

        var templateAppRowsUpdated = await ApplyArtifactToIntRowsAsync(
            conn,
            artifactId,
            target.Version,
            @"
SELECT tai.InstanceTemplateAppInstanceId,
       currentArtifact.Version
FROM omp.InstanceTemplateAppInstances tai
LEFT JOIN omp.Artifacts currentArtifact
    ON currentArtifact.ArtifactId = tai.DesiredArtifactId
WHERE tai.AppId = @AppId
  AND tai.IsEnabled = 1
  AND ISNULL(tai.DesiredArtifactId, -1) <> @ArtifactId;",
            @"
UPDATE omp.InstanceTemplateAppInstances
SET DesiredArtifactId = @ArtifactId,
    UpdatedUtc = SYSUTCDATETIME()
WHERE InstanceTemplateAppInstanceId = @RowId;",
            target.AppId,
            ct);

        var appInstanceRowsUpdated = await ApplyArtifactToGuidRowsAsync(
            conn,
            artifactId,
            target.Version,
            @"
SELECT ai.AppInstanceId,
       currentArtifact.Version
FROM omp.AppInstances ai
LEFT JOIN omp.Artifacts currentArtifact
    ON currentArtifact.ArtifactId = ai.ArtifactId
WHERE ai.AppId = @AppId
  AND ai.IsEnabled = 1
  AND ISNULL(ai.ArtifactId, -1) <> @ArtifactId;",
            @"
UPDATE omp.AppInstances
SET ArtifactId = @ArtifactId,
    UpdatedUtc = SYSUTCDATETIME()
WHERE AppInstanceId = @RowId;",
            target.AppId,
            ct);

        var workerInstanceRowsUpdated = await ApplyArtifactToGuidRowsAsync(
            conn,
            artifactId,
            target.Version,
            @"
SELECT wi.WorkerInstanceId,
       currentArtifact.Version
FROM omp.WorkerInstances wi
INNER JOIN omp.AppInstances ai
    ON ai.AppInstanceId = wi.AppInstanceId
LEFT JOIN omp.Artifacts currentArtifact
    ON currentArtifact.ArtifactId = wi.ArtifactId
WHERE ai.AppId = @AppId
  AND wi.IsEnabled = 1
  AND wi.ArtifactId IS NOT NULL
  AND wi.ArtifactId <> @ArtifactId;",
            @"
UPDATE omp.WorkerInstances
SET ArtifactId = @ArtifactId,
    UpdatedUtc = SYSUTCDATETIME()
WHERE WorkerInstanceId = @RowId;",
            target.AppId,
            ct);

        var hostAgentDesiredRowsUpdated = target.PackageType.Equals("host-agent", StringComparison.OrdinalIgnoreCase)
            ? await ApplyHostAgentArtifactToForwardRowsAsync(conn, artifactId, target.Version, ct)
            : 0;

        return new ArtifactApplicationResult
        {
            TemplateAppRowsUpdated = templateAppRowsUpdated,
            AppInstanceRowsUpdated = appInstanceRowsUpdated,
            WorkerInstanceRowsUpdated = workerInstanceRowsUpdated,
            HostAgentDesiredRowsUpdated = hostAgentDesiredRowsUpdated,
            ConfigurationRowsCarried = configurationCarry.RowsCarried,
            ConfigurationCarryMessage = configurationCarry.Message
        };
    }

    /// <summary>
    /// Collects the distinct artifact ids that enabled pointers of the target's
    /// app currently reference and that <em>will</em> move to the target
    /// artifact (same version gate as the apply itself). Twin of
    /// OmpHostArtifactRepository.CollectPointerMoveSourceArtifactIdsAsync.
    /// </summary>
    private static async Task<IReadOnlyList<int>> CollectPointerMoveSourceArtifactIdsAsync(
        SqlConnection conn,
        int artifactId,
        int appId,
        string targetVersion,
        CancellationToken ct)
    {
        const string sql = @"
SELECT DISTINCT currentArtifact.ArtifactId,
       currentArtifact.Version
FROM omp.AppInstances ai
INNER JOIN omp.Artifacts currentArtifact
    ON currentArtifact.ArtifactId = ai.ArtifactId
WHERE ai.AppId = @AppId
  AND ai.IsEnabled = 1
  AND ai.ArtifactId IS NOT NULL
  AND ai.ArtifactId <> @ArtifactId

UNION

SELECT DISTINCT currentArtifact.ArtifactId,
       currentArtifact.Version
FROM omp.InstanceTemplateAppInstances tai
INNER JOIN omp.Artifacts currentArtifact
    ON currentArtifact.ArtifactId = tai.DesiredArtifactId
WHERE tai.AppId = @AppId
  AND tai.IsEnabled = 1
  AND tai.DesiredArtifactId IS NOT NULL
  AND tai.DesiredArtifactId <> @ArtifactId

UNION

SELECT DISTINCT currentArtifact.ArtifactId,
       currentArtifact.Version
FROM omp.WorkerInstances wi
INNER JOIN omp.AppInstances ai
    ON ai.AppInstanceId = wi.AppInstanceId
INNER JOIN omp.Artifacts currentArtifact
    ON currentArtifact.ArtifactId = wi.ArtifactId
WHERE ai.AppId = @AppId
  AND wi.IsEnabled = 1
  AND wi.ArtifactId IS NOT NULL
  AND wi.ArtifactId <> @ArtifactId;";

        var sourceArtifactIds = new List<int>();
        await using var cmd = new SqlCommand(sql, conn);
        Add(cmd, "@ArtifactId", artifactId);
        Add(cmd, "@AppId", appId);
        await using var rdr = await cmd.ExecuteReaderAsync(ct);
        while (await rdr.ReadAsync(ct))
        {
            var currentVersion = rdr.IsDBNull(1) ? null : rdr.GetString(1);
            if (ShouldApplyImportedArtifact(targetVersion, currentVersion))
            {
                sourceArtifactIds.Add(rdr.GetInt32(0));
            }
        }

        return sourceArtifactIds;
    }

    /// <summary>
    /// Runs the shared pointer-move carry (ArtifactConfigurationFileImportSql.
    /// CarryConfigurationRowsOnPointerMove) and renders the outcome as a status
    /// message fragment. The source id list is interpolated as int literals --
    /// values came from the database, so this cannot inject SQL.
    /// </summary>
    private static async Task<(int RowsCarried, string? Message)> CarryConfigurationRowsOnPointerMoveAsync(
        SqlConnection conn,
        int artifactId,
        IReadOnlyList<int> sourceArtifactIds,
        CancellationToken ct,
        SqlTransaction? tx = null)
    {
        var valuesList = string.Join(",", sourceArtifactIds.Distinct().Select(static id => "(" + id + ")"));
        var sql = ArtifactConfigurationFileImportSql.CarryConfigurationRowsOnPointerMove.Replace(
            ArtifactConfigurationFileImportSql.PointerMoveSourceIdsMarker,
            valuesList);

        var copied = new List<string>();
        var carriedEdits = new List<string>();
        var skipped = new List<string>();
        await using var cmd = new SqlCommand(sql, conn, tx);
        Add(cmd, "@ArtifactId", artifactId);
        await using var rdr = await cmd.ExecuteReaderAsync(ct);
        while (await rdr.ReadAsync(ct))
        {
            var relativePath = rdr.GetString(0);
            var kind = rdr.GetString(1);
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
            // Same rule as the HostAgent reader: a differing package baseline means the
            // old edit is not applied whole; the operator re-applies it deliberately.
            parts.Add($"SkippedBaselineDiffers: operator edit(s) for {string.Join(", ", skipped)} NOT carried because the new version's package baseline differs -- re-apply them on the new version");
        }

        return (total, $"Configuration continuity: {string.Join("; ", parts)} onto the new artifact before moving application pointers.");
    }

    private async Task<ArtifactAutoApplyTarget?> ReadArtifactAutoApplyTargetAsync(
        SqlConnection conn,
        int artifactId,
        CancellationToken ct)
    {
        const string sql = @"
SELECT artifact.ArtifactId,
       artifact.AppId,
       app.AppKey,
       artifact.Version,
       artifact.PackageType,
       app.AppType
FROM omp.Artifacts artifact
INNER JOIN omp.Apps app
    ON app.AppId = artifact.AppId
WHERE artifact.ArtifactId = @ArtifactId
  AND artifact.IsEnabled = 1
  AND app.IsEnabled = 1;";

        await using var cmd = new SqlCommand(sql, conn);
        Add(cmd, "@ArtifactId", artifactId);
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
            rdr.GetString(4),
            rdr.GetString(5));
    }

    private static async Task<int> ApplyArtifactToIntRowsAsync(
        SqlConnection conn,
        int artifactId,
        string targetVersion,
        string selectSql,
        string updateSql,
        int appId,
        CancellationToken ct)
    {
        var rowIds = new List<int>();
        await using (var select = new SqlCommand(selectSql, conn))
        {
            Add(select, "@ArtifactId", artifactId);
            Add(select, "@AppId", appId);
            await using var rdr = await select.ExecuteReaderAsync(ct);
            while (await rdr.ReadAsync(ct))
            {
                var currentVersion = rdr.IsDBNull(1) ? null : rdr.GetString(1);
                if (ShouldApplyImportedArtifact(targetVersion, currentVersion))
                {
                    rowIds.Add(rdr.GetInt32(0));
                }
            }
        }

        var updated = 0;
        foreach (var rowId in rowIds)
        {
            await using var update = new SqlCommand(updateSql, conn);
            Add(update, "@ArtifactId", artifactId);
            Add(update, "@RowId", rowId);
            updated += await update.ExecuteNonQueryAsync(ct);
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
        CancellationToken ct)
    {
        var rowIds = new List<Guid>();
        await using (var select = new SqlCommand(selectSql, conn))
        {
            Add(select, "@ArtifactId", artifactId);
            Add(select, "@AppId", appId);
            await using var rdr = await select.ExecuteReaderAsync(ct);
            while (await rdr.ReadAsync(ct))
            {
                var currentVersion = rdr.IsDBNull(1) ? null : rdr.GetString(1);
                if (ShouldApplyImportedArtifact(targetVersion, currentVersion))
                {
                    rowIds.Add(rdr.GetGuid(0));
                }
            }
        }

        var updated = 0;
        foreach (var rowId in rowIds)
        {
            await using var update = new SqlCommand(updateSql, conn);
            Add(update, "@ArtifactId", artifactId);
            Add(update, "@RowId", rowId);
            updated += await update.ExecuteNonQueryAsync(ct);
        }

        return updated;
    }

    internal static bool IsArtifactPackageCompatibleWithAppType(string packageType, string appType)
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

    internal static ArtifactApplicationResult CreateIncompatibleAutoApplySkipResult(
        string packageType,
        string appType,
        string appKey)
    {
        var normalizedAppKey = string.IsNullOrWhiteSpace(appKey) ? "unknown-app" : appKey.Trim();
        var incompatibilityDescription = packageType.Equals("channel-type", StringComparison.OrdinalIgnoreCase)
            ? "is compatibility/channel metadata rather than a runtime artifact"
            : "is not a runtime-compatible artifact";

        return new ArtifactApplicationResult
        {
            AutoApplyInfoMessage =
                $"Auto-apply skipped for '{normalizedAppKey}': package type '{packageType}' {incompatibilityDescription} for app type '{appType}', so no AppInstances, WorkerInstances, or InstanceTemplateAppInstances rows were updated."
        };
    }

    private static async Task<int> ApplyHostAgentArtifactToForwardRowsAsync(
        SqlConnection conn,
        int artifactId,
        string targetVersion,
        CancellationToken ct)
    {
        const string selectSql = @"
SELECT h.HostId,
       desired.ArtifactId,
       desired.IsEnabled,
       currentArtifact.Version
FROM omp.Hosts h
LEFT JOIN omp.HostAgentDesiredStates desired
    ON desired.HostId = h.HostId
LEFT JOIN omp.Artifacts currentArtifact
    ON currentArtifact.ArtifactId = desired.ArtifactId
WHERE h.IsEnabled = 1
  AND
  (
      desired.HostId IS NOT NULL
      OR EXISTS
      (
          SELECT 1
          FROM omp.HostAgentRuntimeStates runtimeState
          WHERE runtimeState.HostId = h.HostId
            AND runtimeState.IsActive = 1
      )
  );";

        var rows = new List<(Guid HostId, int? CurrentArtifactId, bool IsEnabled, string? CurrentVersion)>();
        await using (var select = new SqlCommand(selectSql, conn))
        {
            await using var rdr = await select.ExecuteReaderAsync(ct);
            while (await rdr.ReadAsync(ct))
            {
                rows.Add((
                    rdr.GetGuid(0),
                    rdr.IsDBNull(1) ? null : rdr.GetInt32(1),
                    !rdr.IsDBNull(2) && rdr.GetBoolean(2),
                    rdr.IsDBNull(3) ? null : rdr.GetString(3)));
            }
        }

        const string updateSql = @"
UPDATE omp.HostAgentDesiredStates
SET ArtifactId = @ArtifactId,
    IsEnabled = 1,
    UpdatedUtc = SYSUTCDATETIME()
WHERE HostId = @HostId;";

        const string insertSql = @"
INSERT omp.HostAgentDesiredStates(HostId, ArtifactId, ServiceNamePrefix, InstallRoot, IsEnabled)
VALUES(@HostId, @ArtifactId, NULL, NULL, 1);";

        var updated = 0;
        foreach (var row in rows)
        {
            if (row.CurrentArtifactId.HasValue
                && row.CurrentArtifactId.Value != artifactId
                && !ShouldApplyImportedArtifact(targetVersion, row.CurrentVersion))
            {
                continue;
            }

            if (row.CurrentArtifactId.HasValue)
            {
                if (row.CurrentArtifactId.Value == artifactId && row.IsEnabled)
                {
                    continue;
                }

                await using var update = new SqlCommand(updateSql, conn);
                Add(update, "@ArtifactId", artifactId);
                Add(update, "@HostId", row.HostId);
                updated += await update.ExecuteNonQueryAsync(ct);
            }
            else
            {
                await using var insert = new SqlCommand(insertSql, conn);
                Add(insert, "@ArtifactId", artifactId);
                Add(insert, "@HostId", row.HostId);
                updated += await insert.ExecuteNonQueryAsync(ct);
            }
        }

        return updated;
    }

    private static bool ShouldApplyImportedArtifact(string targetVersion, string? currentVersion)
        => string.IsNullOrWhiteSpace(currentVersion)
            || ArtifactVersionComparer.Compare(targetVersion, currentVersion) > 0;

    public async Task<int> RequestHostAgentUpgradeAsync(
        Guid hostId,
        int artifactId,
        CancellationToken ct)
    {
        const string sql = @"
DECLARE @Changes table(ActionName nvarchar(10) NOT NULL);

MERGE omp.HostAgentDesiredStates AS target
USING
(
    SELECT h.HostId,
           ar.ArtifactId
    FROM omp.Hosts h
    CROSS JOIN omp.Artifacts ar
    INNER JOIN omp.Apps a ON a.AppId = ar.AppId
    INNER JOIN omp.Modules m ON m.ModuleId = a.ModuleId
    WHERE h.HostId = @HostId
      AND h.IsEnabled = 1
      AND ar.ArtifactId = @ArtifactId
      AND ar.IsEnabled = 1
      AND m.ModuleKey = N'omp_core'
      AND a.AppKey = N'omp_hostagent'
      AND ar.PackageType = N'host-agent'
      AND ar.TargetName = N'omp-hostagent'
) AS source
ON target.HostId = source.HostId
WHEN MATCHED AND
(
       target.ArtifactId <> source.ArtifactId
    OR target.IsEnabled = 0
)
    THEN UPDATE SET
        ArtifactId = source.ArtifactId,
        IsEnabled = 1,
        UpdatedUtc = SYSUTCDATETIME()
WHEN NOT MATCHED THEN
    INSERT(HostId, ArtifactId, ServiceNamePrefix, InstallRoot, IsEnabled)
    VALUES(source.HostId, source.ArtifactId, NULL, NULL, 1)
OUTPUT $action INTO @Changes;

SELECT COUNT(1)
FROM @Changes;";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        Add(cmd, "@HostId", hostId);
        Add(cmd, "@ArtifactId", artifactId);

        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct) ?? 0);
    }

    // -------------------------------------------------------------------------
    // App-instance editing
    // -------------------------------------------------------------------------

    public async Task<AppInstanceEditData?> GetAppInstanceAsync(Guid appInstanceId, CancellationToken ct)
    {
        const string sql = @"
SELECT AppInstanceId,
       ModuleInstanceId,
       HostId,
       AppId,
       AppInstanceKey,
       DisplayName,
       Description,
       RoutePath,
       PublicUrl,
       InstallPath,
       InstallationName,
       ArtifactId,
       ConfigId,
       ExpectedLogin,
       ExpectedClientHostName,
       ExpectedClientIp,
       IsEnabled,
       IsAllowed,
       DesiredState,
       SortOrder
FROM omp.AppInstances
WHERE AppInstanceId = @AppInstanceId;";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        Add(cmd, "@AppInstanceId", appInstanceId);
        await using var rdr = await cmd.ExecuteReaderAsync(ct);

        if (!await rdr.ReadAsync(ct))
        {
            return null;
        }

        return new AppInstanceEditData
        {
            AppInstanceId = rdr.GetGuid(0),
            ModuleInstanceId = rdr.GetGuid(1),
            HostId = rdr.IsDBNull(2) ? null : rdr.GetGuid(2),
            AppId = rdr.GetInt32(3),
            AppInstanceKey = rdr.GetString(4),
            DisplayName = rdr.GetString(5),
            Description = rdr.IsDBNull(6) ? null : rdr.GetString(6),
            RoutePath = rdr.IsDBNull(7) ? null : rdr.GetString(7),
            PublicUrl = rdr.IsDBNull(8) ? null : rdr.GetString(8),
            InstallPath = rdr.IsDBNull(9) ? null : rdr.GetString(9),
            InstallationName = rdr.IsDBNull(10) ? null : rdr.GetString(10),
            ArtifactId = rdr.IsDBNull(11) ? null : rdr.GetInt32(11),
            ConfigId = ModuleConfigId.FromNullable(rdr.IsDBNull(12) ? null : rdr.GetInt32(12)),
            ExpectedLogin = rdr.IsDBNull(13) ? null : rdr.GetString(13),
            ExpectedClientHostName = rdr.IsDBNull(14) ? null : rdr.GetString(14),
            ExpectedClientIp = rdr.IsDBNull(15) ? null : rdr.GetString(15),
            IsEnabled = rdr.GetBoolean(16),
            IsAllowed = rdr.GetBoolean(17),
            DesiredState = rdr.GetByte(18),
            SortOrder = rdr.GetInt32(19)
        };
    }

    public async Task<Guid> SaveAppInstanceAsync(AppInstanceEditData input, CancellationToken ct)
    {
        await using var conn = _db.Create();
        await conn.OpenAsync(ct);

        if (input.AppInstanceId == Guid.Empty)
        {
            input.AppInstanceId = Guid.NewGuid();

            const string insertSql = @"
INSERT INTO omp.AppInstances
(
    AppInstanceId,
    ModuleInstanceId,
    HostId,
    AppId,
    AppInstanceKey,
    DisplayName,
    Description,
    RoutePath,
    PublicUrl,
    InstallPath,
    InstallationName,
    ArtifactId,
    ConfigId,
    ExpectedLogin,
    ExpectedClientHostName,
    ExpectedClientIp,
    IsEnabled,
    IsAllowed,
    DesiredState,
    SortOrder
)
VALUES
(
    @AppInstanceId,
    @ModuleInstanceId,
    @HostId,
    @AppId,
    @AppInstanceKey,
    @DisplayName,
    @Description,
    @RoutePath,
    @PublicUrl,
    @InstallPath,
    @InstallationName,
    @ArtifactId,
    @ConfigId,
    @ExpectedLogin,
    @ExpectedClientHostName,
    @ExpectedClientIp,
    @IsEnabled,
    @IsAllowed,
    @DesiredState,
    @SortOrder
);";

            await using var insert = new SqlCommand(insertSql, conn);
            BindAppInstance(insert, input);
            await insert.ExecuteNonQueryAsync(ct);
            return input.AppInstanceId;
        }

        const string updateSql = @"
UPDATE omp.AppInstances
SET ModuleInstanceId = @ModuleInstanceId,
    HostId = @HostId,
    AppId = @AppId,
    AppInstanceKey = @AppInstanceKey,
    DisplayName = @DisplayName,
    Description = @Description,
    RoutePath = @RoutePath,
    PublicUrl = @PublicUrl,
    InstallPath = @InstallPath,
    InstallationName = @InstallationName,
    ArtifactId = @ArtifactId,
    ConfigId = @ConfigId,
    ExpectedLogin = @ExpectedLogin,
    ExpectedClientHostName = @ExpectedClientHostName,
    ExpectedClientIp = @ExpectedClientIp,
    IsEnabled = @IsEnabled,
    IsAllowed = @IsAllowed,
    DesiredState = @DesiredState,
    SortOrder = @SortOrder,
    UpdatedUtc = SYSUTCDATETIME()
WHERE AppInstanceId = @AppInstanceId;";

        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);
        var templateAppInstanceId = await GetTemplateAppInstanceIdAsync(conn, tx, input.AppInstanceId, ct);
        if (templateAppInstanceId.HasValue)
        {
            throw new InvalidOperationException(
                "This app instance is managed by an instance template. Change the desired template app instead and let HostAgent update the runtime row.");
        }

        await using var update = new SqlCommand(updateSql, conn, tx);
        BindAppInstance(update, input);
        var affected = await update.ExecuteNonQueryAsync(ct);
        if (affected == 0)
        {
            throw new InvalidOperationException(
                $"App instance '{input.AppInstanceId}' no longer exists and could not be updated.");
        }

        await tx.CommitAsync(ct);
        return input.AppInstanceId;
    }

    public Task<bool> DeleteAppInstanceAsync(Guid appInstanceId, CancellationToken ct)
        => DeleteAppInstanceCoreAsync(appInstanceId, blockTemplateManagedRows: true, ct);

    public Task<bool> DeleteRuntimeAppInstanceRowAsync(Guid appInstanceId, CancellationToken ct)
        => DeleteAppInstanceCoreAsync(appInstanceId, blockTemplateManagedRows: false, ct);

    private async Task<bool> DeleteAppInstanceCoreAsync(
        Guid appInstanceId,
        bool blockTemplateManagedRows,
        CancellationToken ct)
    {
        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);

        var templateAppInstanceId = await GetTemplateAppInstanceIdAsync(conn, tx, appInstanceId, ct);
        if (blockTemplateManagedRows && templateAppInstanceId.HasValue)
        {
            throw new PortalRefusalException(
                "This app instance is managed by an instance template. Remove or disable the desired template app instead and let HostAgent materialize the change.");
        }

        var affected = await ClearChildrenAndDeleteAppInstanceAsync(conn, tx, appInstanceId, ct);

        await tx.CommitAsync(ct);
        return affected > 0;
    }

    // -------------------------------------------------------------------------
    // Context lookups used by validation on edit pages
    // -------------------------------------------------------------------------

    public async Task<ModuleInstanceContext?> GetModuleInstanceContextAsync(Guid moduleInstanceId, CancellationToken ct)
    {
        const string sql = @"
SELECT mi.ModuleInstanceId,
       mi.InstanceId,
       mi.ModuleId,
       i.InstanceKey,
       mi.ModuleInstanceKey
FROM omp.ModuleInstances mi
INNER JOIN omp.Instances i ON i.InstanceId = mi.InstanceId
WHERE mi.ModuleInstanceId = @ModuleInstanceId;";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        Add(cmd, "@ModuleInstanceId", moduleInstanceId);
        await using var rdr = await cmd.ExecuteReaderAsync(ct);

        if (!await rdr.ReadAsync(ct))
        {
            return null;
        }

        return new ModuleInstanceContext
        {
            ModuleInstanceId = rdr.GetGuid(0),
            InstanceId = rdr.GetGuid(1),
            ModuleId = rdr.GetInt32(2),
            InstanceKey = rdr.GetString(3),
            ModuleInstanceKey = rdr.GetString(4)
        };
    }

    public async Task<HostContext?> GetHostContextAsync(Guid hostId, CancellationToken ct)
    {
        const string sql = @"
SELECT HostId,
       InstanceId,
       HostKey
FROM omp.Hosts
WHERE HostId = @HostId;";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        Add(cmd, "@HostId", hostId);
        await using var rdr = await cmd.ExecuteReaderAsync(ct);

        if (!await rdr.ReadAsync(ct))
        {
            return null;
        }

        return new HostContext
        {
            HostId = rdr.GetGuid(0),
            InstanceId = rdr.GetGuid(1),
            HostKey = rdr.GetString(2)
        };
    }

    public async Task<AppDefinitionContext?> GetAppContextAsync(int appId, CancellationToken ct)
    {
        const string sql = @"
SELECT AppId,
       ModuleId,
       AppKey,
       AppType,
       AllowMultipleActiveInstances
FROM omp.Apps
WHERE AppId = @AppId;";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        Add(cmd, "@AppId", appId);
        await using var rdr = await cmd.ExecuteReaderAsync(ct);

        if (!await rdr.ReadAsync(ct))
        {
            return null;
        }

        return new AppDefinitionContext
        {
            AppId = rdr.GetInt32(0),
            ModuleId = rdr.GetInt32(1),
            AppKey = rdr.GetString(2),
            AppType = rdr.GetString(3),
            AllowMultipleActiveInstances = rdr.GetBoolean(4)
        };
    }

    public async Task<InstanceTemplateModuleContext?> GetInstanceTemplateModuleContextAsync(
        int instanceTemplateModuleInstanceId,
        CancellationToken ct)
    {
        const string sql = @"
SELECT InstanceTemplateModuleInstanceId,
       InstanceTemplateId,
       ModuleId
FROM omp.InstanceTemplateModuleInstances
WHERE InstanceTemplateModuleInstanceId = @InstanceTemplateModuleInstanceId;";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        Add(cmd, "@InstanceTemplateModuleInstanceId", instanceTemplateModuleInstanceId);
        await using var rdr = await cmd.ExecuteReaderAsync(ct);

        if (!await rdr.ReadAsync(ct))
        {
            return null;
        }

        return new InstanceTemplateModuleContext
        {
            InstanceTemplateModuleInstanceId = rdr.GetInt32(0),
            InstanceTemplateId = rdr.GetInt32(1),
            ModuleId = rdr.GetInt32(2)
        };
    }

    public async Task<InstanceTemplateHostContext?> GetInstanceTemplateHostContextAsync(
        int instanceTemplateHostId,
        CancellationToken ct)
    {
        const string sql = @"
SELECT InstanceTemplateHostId,
       InstanceTemplateId
FROM omp.InstanceTemplateHosts
WHERE InstanceTemplateHostId = @InstanceTemplateHostId;";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        Add(cmd, "@InstanceTemplateHostId", instanceTemplateHostId);
        await using var rdr = await cmd.ExecuteReaderAsync(ct);

        if (!await rdr.ReadAsync(ct))
        {
            return null;
        }

        return new InstanceTemplateHostContext
        {
            InstanceTemplateHostId = rdr.GetInt32(0),
            InstanceTemplateId = rdr.GetInt32(1)
        };
    }

    public async Task<bool> ArtifactBelongsToAppAsync(int artifactId, int appId, CancellationToken ct)
    {
        const string sql = @"
SELECT COUNT(1)
FROM omp.Artifacts
WHERE ArtifactId = @ArtifactId
  AND AppId = @AppId;";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        Add(cmd, "@ArtifactId", artifactId);
        Add(cmd, "@AppId", appId);

        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) > 0;
    }

    public async Task<bool> ArtifactCanBindToAppAsync(int artifactId, int appId, CancellationToken ct)
    {
        const string sql = @"
SELECT COUNT(1)
FROM omp.Artifacts artifact
INNER JOIN omp.Apps app
    ON app.AppId = @AppId
WHERE artifact.ArtifactId = @ArtifactId
  AND artifact.AppId = @AppId
  AND omp.IsArtifactPackageCompatibleWithAppType(artifact.PackageType, app.AppType) = 1;";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        Add(cmd, "@ArtifactId", artifactId);
        Add(cmd, "@AppId", appId);

        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) > 0;
    }

    public async Task<bool> ActiveAppInstancePlacementConflictExistsAsync(
        Guid appInstanceId,
        Guid moduleInstanceId,
        Guid? hostId,
        int appId,
        CancellationToken ct)
    {
        const string sql = @"
SELECT COUNT(1)
FROM omp.AppInstances ai
INNER JOIN omp.Apps a
    ON a.AppId = ai.AppId
   AND a.AppType IN (N'Portal', N'WebApp')
   AND a.AllowMultipleActiveInstances = 0
WHERE ai.AppInstanceId <> @AppInstanceId
  AND ai.ModuleInstanceId = @ModuleInstanceId
  AND ai.AppId = @AppId
  AND ai.IsEnabled = 1
  AND ai.IsAllowed = 1
  AND ai.DesiredState = 1
  AND
  (
      (@HostId IS NULL)
      OR (ai.HostId IS NULL AND ai.TargetHostTemplateId IS NULL)
      OR ai.HostId = @HostId
      OR
      (
          ai.TargetHostTemplateId IS NOT NULL
          AND EXISTS
          (
              SELECT 1
              FROM omp.HostDeploymentAssignments hda
              WHERE hda.HostId = @HostId
                AND hda.HostTemplateId = ai.TargetHostTemplateId
                AND hda.IsActive = 1
          )
      )
  );";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        Add(cmd, "@AppInstanceId", appInstanceId);
        Add(cmd, "@ModuleInstanceId", moduleInstanceId);
        cmd.Parameters.Add("@HostId", SqlDbType.UniqueIdentifier).Value =
            hostId.HasValue ? hostId.Value : DBNull.Value;
        Add(cmd, "@AppId", appId);

        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) > 0;
    }

    public async Task<bool> ActiveTemplateAppPlacementConflictExistsAsync(
        int instanceTemplateAppInstanceId,
        int instanceTemplateModuleInstanceId,
        int? instanceTemplateHostId,
        int? targetHostTemplateId,
        int appId,
        CancellationToken ct)
    {
        const string sql = @"
SELECT COUNT(1)
FROM omp.InstanceTemplateAppInstances tai
INNER JOIN omp.Apps a
    ON a.AppId = tai.AppId
   AND a.AppType IN (N'Portal', N'WebApp')
   AND a.AllowMultipleActiveInstances = 0
WHERE tai.InstanceTemplateAppInstanceId <> @InstanceTemplateAppInstanceId
  AND tai.InstanceTemplateModuleInstanceId = @InstanceTemplateModuleInstanceId
  AND tai.AppId = @AppId
  AND tai.IsEnabled = 1
  AND tai.IsAllowed = 1
  AND tai.DesiredState = 1
  AND
  (
      (@InstanceTemplateHostId IS NULL AND @TargetHostTemplateId IS NULL)
      OR (tai.InstanceTemplateHostId IS NULL AND tai.TargetHostTemplateId IS NULL)
      OR (tai.InstanceTemplateHostId IS NOT NULL AND tai.InstanceTemplateHostId = @InstanceTemplateHostId)
      OR (tai.TargetHostTemplateId IS NOT NULL AND tai.TargetHostTemplateId = @TargetHostTemplateId)
      OR
      (
          @InstanceTemplateHostId IS NOT NULL
          AND tai.TargetHostTemplateId IS NOT NULL
          AND EXISTS
          (
              SELECT 1
              FROM omp.InstanceTemplateHosts ith
              WHERE ith.InstanceTemplateHostId = @InstanceTemplateHostId
                AND ith.HostTemplateId = tai.TargetHostTemplateId
          )
      )
      OR
      (
          @TargetHostTemplateId IS NOT NULL
          AND tai.InstanceTemplateHostId IS NOT NULL
          AND EXISTS
          (
              SELECT 1
              FROM omp.InstanceTemplateHosts ith
              WHERE ith.InstanceTemplateHostId = tai.InstanceTemplateHostId
                AND ith.HostTemplateId = @TargetHostTemplateId
          )
      )
  );";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        Add(cmd, "@InstanceTemplateAppInstanceId", instanceTemplateAppInstanceId);
        Add(cmd, "@InstanceTemplateModuleInstanceId", instanceTemplateModuleInstanceId);
        cmd.Parameters.Add("@InstanceTemplateHostId", SqlDbType.Int).Value =
            instanceTemplateHostId.HasValue ? instanceTemplateHostId.Value : DBNull.Value;
        cmd.Parameters.Add("@TargetHostTemplateId", SqlDbType.Int).Value =
            targetHostTemplateId.HasValue ? targetHostTemplateId.Value : DBNull.Value;
        Add(cmd, "@AppId", appId);

        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) > 0;
    }

    private static async Task<int?> GetTemplateAppInstanceIdAsync(
        SqlConnection conn,
        SqlTransaction tx,
        Guid appInstanceId,
        CancellationToken ct)
    {
        const string sql = @"
SELECT TOP (1) tai.InstanceTemplateAppInstanceId
FROM omp.AppInstances ai
INNER JOIN omp.ModuleInstances mi ON mi.ModuleInstanceId = ai.ModuleInstanceId
INNER JOIN omp.Instances i ON i.InstanceId = mi.InstanceId
INNER JOIN omp.InstanceTemplateModuleInstances tmi
    ON tmi.InstanceTemplateId = i.InstanceTemplateId
   AND tmi.ModuleId = mi.ModuleId
   AND tmi.ModuleInstanceKey = mi.ModuleInstanceKey
INNER JOIN omp.InstanceTemplateAppInstances tai
    ON tai.InstanceTemplateModuleInstanceId = tmi.InstanceTemplateModuleInstanceId
   AND tai.AppInstanceKey = ai.AppInstanceKey
WHERE ai.AppInstanceId = @AppInstanceId
ORDER BY tai.InstanceTemplateAppInstanceId;";

        await using var cmd = new SqlCommand(sql, conn, tx);
        Add(cmd, "@AppInstanceId", appInstanceId);

        var value = await cmd.ExecuteScalarAsync(ct);
        return value is null or DBNull ? null : Convert.ToInt32(value);
    }

    // omp.WorkerObservedStates values, mirrored here because the Portal does not
    // reference the worker manager assembly. 0 Unknown, 1 Starting, 2 Running,
    // 3 Stopping, 4 Stopped, 5 Failed.
    private const byte StoppedObservedState = 4;
    private const byte FailedObservedState = 5;

    /// <summary>
    /// Everything the manual worker-runtime delete needs in order to decide whether it
    /// can prove that nothing is running under an app instance (R12-D9).
    /// </summary>
    /// <param name="HasAppRuntimeState">
    /// False when omp.AppInstanceRuntimeStates has no row at all. Distinguished from
    /// ObservedState 0 on purpose: "never reported" and "reported as Unknown" both used
    /// to arrive here as the same 0 through an ISNULL, and both were treated as stopped.
    /// </param>
    /// <param name="AppObservedState">The app-level observation, meaningful only when
    /// <paramref name="HasAppRuntimeState"/> is true.</param>
    /// <param name="UnprovenWorkerInstanceCount">
    /// Worker instances under this app instance that are NOT known to be stopped or
    /// failed, counting those that have no observation row at all. Anything above zero
    /// means a sibling may still be running, which the app-level row cannot show.
    /// </param>
    private sealed record WorkerRuntimeDeletionEvidence(
        bool HasAppRuntimeState,
        byte AppObservedState,
        int UnprovenWorkerInstanceCount);

    private static async Task<WorkerRuntimeDeletionEvidence?> GetWorkerRuntimeDeletionEvidenceAsync(
        SqlConnection conn,
        SqlTransaction tx,
        Guid appInstanceId,
        CancellationToken ct)
    {
        const string sql = @"
SELECT TOP (1)
       CAST(CASE WHEN rs.AppInstanceId IS NULL THEN 0 ELSE 1 END AS bit),
       CAST(ISNULL(rs.ObservedState, CAST(0 AS tinyint)) AS tinyint),
       (
           SELECT COUNT(*)
           FROM omp.WorkerInstances wi
           LEFT JOIN omp.WorkerInstanceRuntimeStates wrs
               ON wrs.WorkerInstanceId = wi.WorkerInstanceId
           WHERE wi.AppInstanceId = ai.AppInstanceId
             AND (wrs.WorkerInstanceId IS NULL OR wrs.ObservedState NOT IN (4, 5))
       )
       +
       (
           SELECT COUNT(*)
           FROM omp.WorkerInstanceRuntimeStates wrs
           WHERE wrs.AppInstanceId = ai.AppInstanceId
             AND wrs.ObservedState NOT IN (4, 5)
             AND NOT EXISTS (
                 SELECT 1
                 FROM omp.WorkerInstances wi
                 WHERE wi.WorkerInstanceId = wrs.WorkerInstanceId
             )
       )
FROM omp.AppInstances ai
INNER JOIN omp.AppWorkerDefinitions awd ON awd.AppId = ai.AppId
LEFT JOIN omp.AppInstanceRuntimeStates rs ON rs.AppInstanceId = ai.AppInstanceId
WHERE ai.AppInstanceId = @AppInstanceId;";

        await using var cmd = new SqlCommand(sql, conn, tx);
        Add(cmd, "@AppInstanceId", appInstanceId);

        await using var rdr = await cmd.ExecuteReaderAsync(ct);
        if (!await rdr.ReadAsync(ct))
        {
            return null;
        }

        // Both ObservedState columns are NOT NULL, so the NOT IN lists above are plain
        // two-valued logic; the second subquery covers runtime-state rows whose
        // omp.WorkerInstances parent is already gone, which the first one cannot see.
        return new WorkerRuntimeDeletionEvidence(
            rdr.GetBoolean(0),
            rdr.GetByte(1),
            rdr.GetInt32(2));
    }

    // -------------------------------------------------------------------------
    // Parameter binders and low-level helpers
    // -------------------------------------------------------------------------

    private static void BindInstance(SqlCommand cmd, InstanceEditData input)
    {
        Add(cmd, "@InstanceId", input.InstanceId);
        Add(cmd, "@InstanceKey", input.InstanceKey);
        Add(cmd, "@DisplayName", input.DisplayName);
        Add(cmd, "@Description", input.Description);
        Add(cmd, "@InstanceTemplateId", input.InstanceTemplateId);
        Add(cmd, "@IsEnabled", input.IsEnabled);
    }

    private static void BindHost(SqlCommand cmd, HostEditData input, bool includeBaseUrl)
    {
        Add(cmd, "@HostId", input.HostId);
        Add(cmd, "@InstanceId", input.InstanceId);
        Add(cmd, "@HostKey", input.HostKey);
        Add(cmd, "@DisplayName", input.DisplayName);
        if (includeBaseUrl)
        {
            Add(cmd, "@BaseUrl", input.BaseUrl);
        }
        Add(cmd, "@Environment", input.Environment);
        Add(cmd, "@OsFamily", input.OsFamily);
        Add(cmd, "@OsVersion", input.OsVersion);
        Add(cmd, "@Architecture", input.Architecture);
        Add(cmd, "@IsEnabled", input.IsEnabled);
    }

    private static void BindModule(SqlCommand cmd, ModuleEditData input, bool includePrimaryKey)
    {
        if (includePrimaryKey)
        {
            Add(cmd, "@ModuleId", input.ModuleId);
        }

        Add(cmd, "@ModuleKey", input.ModuleKey);
        Add(cmd, "@DisplayName", input.DisplayName);
        Add(cmd, "@ModuleType", input.ModuleType);
        Add(cmd, "@SchemaName", input.SchemaName);
        Add(cmd, "@Description", input.Description);
        Add(cmd, "@IsEnabled", input.IsEnabled);
        Add(cmd, "@SortOrder", input.SortOrder);
    }

    private static void BindModuleInstance(SqlCommand cmd, ModuleInstanceEditData input)
    {
        Add(cmd, "@ModuleInstanceId", input.ModuleInstanceId);
        Add(cmd, "@InstanceId", input.InstanceId);
        Add(cmd, "@ModuleId", input.ModuleId);
        Add(cmd, "@ModuleInstanceKey", input.ModuleInstanceKey);
        Add(cmd, "@DisplayName", input.DisplayName);
        Add(cmd, "@Description", input.Description);
        Add(cmd, "@IsEnabled", input.IsEnabled);
        Add(cmd, "@SortOrder", input.SortOrder);
    }

    private static void BindApp(SqlCommand cmd, AppEditData input, bool includePrimaryKey)
    {
        if (includePrimaryKey)
        {
            Add(cmd, "@AppId", input.AppId);
        }

        Add(cmd, "@ModuleId", input.ModuleId);
        Add(cmd, "@AppKey", input.AppKey);
        Add(cmd, "@DisplayName", input.DisplayName);
        Add(cmd, "@AppType", input.AppType);
        Add(cmd, "@AllowMultipleActiveInstances", input.AllowMultipleActiveInstances);
        Add(cmd, "@Description", input.Description);
        Add(cmd, "@IsEnabled", input.IsEnabled);
        Add(cmd, "@SortOrder", input.SortOrder);
    }

    private static async Task<int> InsertModuleDefinitionDocumentAsync(
        SqlConnection conn,
        SqlTransaction tx,
        ModuleDefinitionDocumentEditData input,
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
    @ModuleKey,
    @DefinitionVersion,
    @FormatVersion,
    @DefinitionJson,
    @DefinitionSha256,
    @SourceName,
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
        ModuleDefinitionDocumentEditData input,
        CancellationToken ct)
    {
        const string sql = @"
UPDATE omp.ModuleDefinitionDocuments
SET FormatVersion = @FormatVersion,
    DefinitionJson = @DefinitionJson,
    DefinitionSha256 = @DefinitionSha256,
    SourceName = @SourceName,
    UpdatedUtc = SYSUTCDATETIME()
WHERE ModuleDefinitionDocumentId = @ModuleDefinitionDocumentId;";

        await using var cmd = new SqlCommand(sql, conn, tx);
        Add(cmd, "@ModuleDefinitionDocumentId", documentId);
        BindModuleDefinitionDocument(cmd, input);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task ReplaceModuleDefinitionCompatibilityAsync(
        SqlConnection conn,
        SqlTransaction tx,
        int documentId,
        IReadOnlyList<ModuleDefinitionCompatibilityEditData> entries,
        CancellationToken ct)
    {
        const string deleteSql = @"
DELETE FROM omp.ModuleDefinitionArtifactCompatibility
WHERE ModuleDefinitionDocumentId = @ModuleDefinitionDocumentId;";

        await using (var delete = new SqlCommand(deleteSql, conn, tx))
        {
            Add(delete, "@ModuleDefinitionDocumentId", documentId);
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
    @ModuleDefinitionDocumentId,
    @AppKey,
    @PackageType,
    @TargetName,
    @RelativePathTemplate,
    @MinArtifactVersion,
    @MaxArtifactVersion
);";

        foreach (var entry in entries)
        {
            await using var insert = new SqlCommand(insertSql, conn, tx);
            Add(insert, "@ModuleDefinitionDocumentId", documentId);
            Add(insert, "@AppKey", entry.AppKey);
            Add(insert, "@PackageType", entry.PackageType);
            Add(insert, "@TargetName", entry.TargetName);
            Add(insert, "@RelativePathTemplate", entry.RelativePathTemplate);
            Add(insert, "@MinArtifactVersion", entry.MinArtifactVersion);
            Add(insert, "@MaxArtifactVersion", entry.MaxArtifactVersion);
            await insert.ExecuteNonQueryAsync(ct);
        }
    }

    private static void BindModuleDefinitionDocument(
        SqlCommand cmd,
        ModuleDefinitionDocumentEditData input)
    {
        Add(cmd, "@ModuleKey", input.ModuleKey);
        Add(cmd, "@DefinitionVersion", input.DefinitionVersion);
        Add(cmd, "@FormatVersion", input.FormatVersion);
        Add(cmd, "@DefinitionJson", input.DefinitionJson);
        Add(cmd, "@DefinitionSha256", input.DefinitionSha256);
        Add(cmd, "@SourceName", input.SourceName);
    }

    private static bool IsCompatibleArtifactReference(
        ModuleDefinitionArtifactReferenceRow reference,
        ModuleDefinitionCompatibilityRow slot)
        => string.Equals(reference.AppKey, slot.AppKey, StringComparison.OrdinalIgnoreCase)
            && string.Equals(reference.PackageType, slot.PackageType, StringComparison.OrdinalIgnoreCase)
            && string.Equals(reference.TargetName ?? string.Empty, slot.TargetName ?? string.Empty, StringComparison.OrdinalIgnoreCase)
            && IsVersionInRange(reference.Version, slot.MinArtifactVersion, slot.MaxArtifactVersion);

    private async Task<IReadOnlyList<string>> GetMissingModuleDefinitionMetadataAsync(
        ModuleDefinitionDocumentRow definition,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(definition.DefinitionJson))
        {
            return [];
        }

        var expected = ReadExpectedModuleMetadata(definition.DefinitionJson, definition.ModuleKey);
        if (!expected.ExpectsModule && expected.AppKeys.Count == 0)
        {
            return [];
        }

        var missing = new List<string>();
        await using var conn = _db.Create();
        await conn.OpenAsync(ct);

        int? moduleId = null;
        await using (var moduleCmd = new SqlCommand("SELECT ModuleId FROM omp.Modules WHERE ModuleKey = @ModuleKey;", conn))
        {
            Add(moduleCmd, "@ModuleKey", expected.ModuleKey);
            var result = await moduleCmd.ExecuteScalarAsync(ct);
            if (result is not null && result is not DBNull)
            {
                moduleId = Convert.ToInt32(result);
            }
        }

        if (moduleId is null)
        {
            missing.Add($"module {expected.ModuleKey}");
            return missing;
        }

        foreach (var appKey in expected.AppKeys)
        {
            await using var appCmd = new SqlCommand(
                "SELECT 1 FROM omp.Apps WHERE ModuleId = @ModuleId AND AppKey = @AppKey;",
                conn);
            Add(appCmd, "@ModuleId", moduleId.Value);
            Add(appCmd, "@AppKey", appKey);
            if (await appCmd.ExecuteScalarAsync(ct) is null)
            {
                missing.Add($"app {expected.ModuleKey}.{appKey}");
            }
        }

        return missing;
    }

    private static ModuleDefinitionIntegritySummaryRow BuildModuleDefinitionIntegritySummary(
        ModuleDefinitionDocumentRow definition,
        IReadOnlyList<string> missingMetadata,
        IReadOnlyList<ModuleDefinitionSqlCheckRow> sqlChecks,
        IReadOnlyList<ModuleDefinitionDependencyCheckRow> dependencyChecks,
        IReadOnlyList<ModuleDefinitionArtifactReferenceRow> incompatibleReferences)
    {
        var missingRequiredObjects = sqlChecks.Sum(static row => row.MissingRequiredObjects.Count);
        var repairableSqlScripts = sqlChecks.Count(static row => row.CanExecute
            && !string.Equals(row.Status, "Not recorded", StringComparison.OrdinalIgnoreCase));
        var notRecordedSqlScripts = sqlChecks.Count(static row => string.Equals(row.Status, "Not recorded", StringComparison.OrdinalIgnoreCase));
        var sqlReviewCount = sqlChecks.Count(static row => ModuleDefinitionSqlNeedsReview(row.Status));
        var requiredDependencyIssues = dependencyChecks.Count(static row => row.IsRequired && !string.Equals(row.Status, "ok", StringComparison.OrdinalIgnoreCase));
        var optionalDependencyIssues = dependencyChecks.Count(static row => !row.IsRequired && !string.Equals(row.Status, "ok", StringComparison.OrdinalIgnoreCase));

        var hasError = missingMetadata.Count > 0
            || missingRequiredObjects > 0
            || sqlReviewCount > 0
            || requiredDependencyIssues > 0
            || incompatibleReferences.Count > 0;
        var hasWarning = repairableSqlScripts > 0
            || optionalDependencyIssues > 0;

        var messages = new List<string>();
        if (missingMetadata.Count > 0)
        {
            messages.Add("The module or app metadata declared by this definition is missing.");
        }

        if (missingRequiredObjects > 0)
        {
            messages.Add("Required database objects are missing.");
        }

        if (sqlReviewCount > 0)
        {
            messages.Add("Some SQL scripts need review before Portal can execute them.");
        }

        if (notRecordedSqlScripts > 0)
        {
            messages.Add("One or more SQL scripts have no successful execution record for their current content.");
        }

        if (requiredDependencyIssues > 0 || optionalDependencyIssues > 0)
        {
            messages.Add("Declared module dependencies are missing or incompatible.");
        }

        if (incompatibleReferences.Count > 0)
        {
            messages.Add("Current artifact selections are not compatible with this definition.");
        }

        if (messages.Count == 0)
        {
            messages.Add("Current database state satisfies the declared checks.");
        }

        return new ModuleDefinitionIntegritySummaryRow
        {
            ModuleDefinitionDocumentId = definition.ModuleDefinitionDocumentId,
            ModuleKey = definition.ModuleKey,
            DefinitionVersion = definition.DefinitionVersion,
            IsApplied = definition.IsApplied,
            OverallStatus = hasError ? "error" : hasWarning ? "warning" : "ok",
            OverallStatusLabel = hasError ? "Needs attention" : hasWarning ? "Review" : "OK",
            MetadataStatus = missingMetadata.Count > 0 ? "error" : "ok",
            MetadataStatusLabel = missingMetadata.Count > 0 ? "Missing" : "OK",
            DatabaseStatus = missingRequiredObjects > 0 ? "error" : "ok",
            DatabaseStatusLabel = missingRequiredObjects > 0 ? "Missing" : "OK",
            SqlStatus = GetSqlSummaryStatus(sqlChecks, sqlReviewCount, repairableSqlScripts, notRecordedSqlScripts),
            SqlStatusLabel = GetSqlSummaryStatusLabel(sqlChecks, sqlReviewCount, repairableSqlScripts, notRecordedSqlScripts),
            DependencyStatus = GetDependencySummaryStatus(dependencyChecks, requiredDependencyIssues, optionalDependencyIssues),
            DependencyStatusLabel = GetDependencySummaryStatusLabel(dependencyChecks, requiredDependencyIssues, optionalDependencyIssues),
            ArtifactStatus = incompatibleReferences.Count > 0 ? "error" : "ok",
            ArtifactStatusLabel = incompatibleReferences.Count > 0 ? "Incompatible" : "OK",
            SummaryLabel = hasError ? "Needs attention" : hasWarning ? "Review" : "Current",
            MissingMetadataCount = missingMetadata.Count,
            MissingRequiredObjectCount = missingRequiredObjects,
            RepairableSqlScriptCount = repairableSqlScripts,
            NotRecordedSqlScriptCount = notRecordedSqlScripts,
            SqlReviewCount = sqlReviewCount,
            RequiredDependencyIssueCount = requiredDependencyIssues,
            OptionalDependencyIssueCount = optionalDependencyIssues,
            IncompatibleArtifactReferenceCount = incompatibleReferences.Count,
            Messages = messages
        };
    }

    private static string GetSqlSummaryStatus(
        IReadOnlyList<ModuleDefinitionSqlCheckRow> sqlChecks,
        int sqlReviewCount,
        int repairableSqlScripts,
        int notRecordedSqlScripts)
    {
        if (sqlChecks.Count == 0)
        {
            return "ok";
        }

        if (sqlReviewCount > 0)
        {
            return "error";
        }

        if (repairableSqlScripts > 0)
        {
            return "warning";
        }

        return notRecordedSqlScripts > 0
            ? "neutral"
            : "ok";
    }

    private static string GetSqlSummaryStatusLabel(
        IReadOnlyList<ModuleDefinitionSqlCheckRow> sqlChecks,
        int sqlReviewCount,
        int repairableSqlScripts,
        int notRecordedSqlScripts)
    {
        if (sqlChecks.Count == 0)
        {
            return "No SQL";
        }

        if (sqlReviewCount > 0)
        {
            return "Needs attention";
        }

        if (repairableSqlScripts > 0)
        {
            return "Repair available";
        }

        return notRecordedSqlScripts > 0
            ? "Not recorded"
            : "OK";
    }

    private static string GetDependencySummaryStatus(
        IReadOnlyList<ModuleDefinitionDependencyCheckRow> dependencyChecks,
        int requiredDependencyIssues,
        int optionalDependencyIssues)
    {
        if (requiredDependencyIssues > 0)
        {
            return "error";
        }

        return optionalDependencyIssues > 0
            ? "warning"
            : "ok";
    }

    private static string GetDependencySummaryStatusLabel(
        IReadOnlyList<ModuleDefinitionDependencyCheckRow> dependencyChecks,
        int requiredDependencyIssues,
        int optionalDependencyIssues)
    {
        if (dependencyChecks.Count == 0)
        {
            return "No dependencies";
        }

        if (requiredDependencyIssues > 0)
        {
            return "Needs attention";
        }

        return optionalDependencyIssues > 0
            ? "Review"
            : "OK";
    }

    private static bool ModuleDefinitionSqlNeedsReview(string status)
        => string.Equals(status, "Invalid content hash", StringComparison.OrdinalIgnoreCase)
            || string.Equals(status, "Blocked", StringComparison.OrdinalIgnoreCase)
            || string.Equals(status, "Failed", StringComparison.OrdinalIgnoreCase)
            || string.Equals(status, "Not executable", StringComparison.OrdinalIgnoreCase);

    private static IReadOnlyList<ModuleDefinitionDependencyCheckRow> GetModuleDefinitionDependencyChecks(
        ModuleDefinitionDocumentRow definition,
        IReadOnlyList<ModuleDefinitionDocumentRow> appliedDefinitions)
    {
        if (string.IsNullOrWhiteSpace(definition.DefinitionJson))
        {
            return [];
        }

        var dependencies = ReadModuleDefinitionDependencies(definition.DefinitionJson);
        if (dependencies.Count == 0)
        {
            return [];
        }

        var checks = new List<ModuleDefinitionDependencyCheckRow>(dependencies.Count);
        foreach (var dependency in dependencies)
        {
            var applied = appliedDefinitions
                .Where(row => string.Equals(row.ModuleKey, dependency.ModuleKey, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(static row => row.AppliedUtc)
                .ThenByDescending(static row => row.UpdatedUtc)
                .FirstOrDefault();

            if (applied is null)
            {
                checks.Add(new ModuleDefinitionDependencyCheckRow
                {
                    ModuleKey = dependency.ModuleKey,
                    MinDefinitionVersion = dependency.MinDefinitionVersion,
                    MaxDefinitionVersion = dependency.MaxDefinitionVersion,
                    IsRequired = dependency.IsRequired,
                    Status = dependency.IsRequired ? "error" : "warning",
                    StatusLabel = dependency.IsRequired ? "Missing" : "Optional missing",
                    Reason = dependency.Reason
                });
                continue;
            }

            var isCompatible = IsVersionInRange(
                applied.DefinitionVersion,
                dependency.MinDefinitionVersion,
                dependency.MaxDefinitionVersion);

            checks.Add(new ModuleDefinitionDependencyCheckRow
            {
                ModuleKey = dependency.ModuleKey,
                MinDefinitionVersion = dependency.MinDefinitionVersion,
                MaxDefinitionVersion = dependency.MaxDefinitionVersion,
                IsRequired = dependency.IsRequired,
                AppliedDefinitionVersion = applied.DefinitionVersion,
                Status = isCompatible ? "ok" : dependency.IsRequired ? "error" : "warning",
                StatusLabel = isCompatible ? "OK" : "Incompatible",
                Reason = dependency.Reason
            });
        }

        return checks;
    }

    private static void BindArtifact(SqlCommand cmd, ArtifactEditData input, bool includePrimaryKey)
    {
        if (includePrimaryKey)
        {
            Add(cmd, "@ArtifactId", input.ArtifactId);
        }

        Add(cmd, "@AppId", input.AppId);
        Add(cmd, "@Version", input.Version);
        Add(cmd, "@PackageType", input.PackageType);
        Add(cmd, "@TargetName", input.TargetName);
        Add(cmd, "@RelativePath", input.RelativePath);
        Add(cmd, "@Sha256", input.Sha256);
        Add(cmd, "@IsEnabled", input.IsEnabled);
    }

    private static void BindArtifactConfigurationFile(
        SqlCommand cmd,
        ArtifactConfigurationFileEditData input,
        bool includePrimaryKey)
    {
        if (includePrimaryKey)
        {
            Add(cmd, "@ArtifactConfigurationFileId", input.ArtifactConfigurationFileId);
        }

        Add(cmd, "@ArtifactId", input.ArtifactId);
        Add(cmd, "@RelativePath", input.RelativePath);
        Add(cmd, "@FileContent", input.FileContent);
        Add(cmd, "@IsEnabled", input.IsEnabled);
    }

    private static void BindAppInstance(SqlCommand cmd, AppInstanceEditData input)
    {
        Add(cmd, "@AppInstanceId", input.AppInstanceId);
        Add(cmd, "@ModuleInstanceId", input.ModuleInstanceId);
        Add(cmd, "@HostId", input.HostId);
        Add(cmd, "@AppId", input.AppId);
        Add(cmd, "@AppInstanceKey", input.AppInstanceKey);
        Add(cmd, "@DisplayName", input.DisplayName);
        Add(cmd, "@Description", input.Description);
        Add(cmd, "@RoutePath", input.RoutePath);
        Add(cmd, "@PublicUrl", input.PublicUrl);
        Add(cmd, "@InstallPath", input.InstallPath);
        Add(cmd, "@InstallationName", input.InstallationName);
        Add(cmd, "@ArtifactId", input.ArtifactId);
        Add(cmd, "@ConfigId", input.ConfigId?.ToNullable());
        Add(cmd, "@ExpectedLogin", input.ExpectedLogin);
        Add(cmd, "@ExpectedClientHostName", input.ExpectedClientHostName);
        Add(cmd, "@ExpectedClientIp", input.ExpectedClientIp);
        Add(cmd, "@IsEnabled", input.IsEnabled);
        Add(cmd, "@IsAllowed", input.IsAllowed);
        Add(cmd, "@DesiredState", input.DesiredState);
        Add(cmd, "@SortOrder", input.SortOrder);
    }

    private static void BindInstanceTemplateAppInstance(
        SqlCommand cmd,
        InstanceTemplateAppInstanceEditData input,
        bool includePrimaryKey)
    {
        if (includePrimaryKey)
        {
            Add(cmd, "@InstanceTemplateAppInstanceId", input.InstanceTemplateAppInstanceId);
        }

        Add(cmd, "@InstanceTemplateModuleInstanceId", input.InstanceTemplateModuleInstanceId);
        Add(cmd, "@InstanceTemplateHostId", input.InstanceTemplateHostId);
        Add(cmd, "@TargetHostTemplateId", input.TargetHostTemplateId);
        Add(cmd, "@AppId", input.AppId);
        Add(cmd, "@AppInstanceKey", input.AppInstanceKey);
        Add(cmd, "@DisplayName", input.DisplayName);
        Add(cmd, "@Description", input.Description);
        Add(cmd, "@RoutePath", input.RoutePath);
        Add(cmd, "@PublicUrl", input.PublicUrl);
        Add(cmd, "@InstallPath", input.InstallPath);
        Add(cmd, "@InstallationName", input.InstallationName);
        Add(cmd, "@DesiredArtifactId", input.DesiredArtifactId);
        Add(cmd, "@DesiredConfigId", input.DesiredConfigId?.ToNullable());
        Add(cmd, "@ExpectedLogin", input.ExpectedLogin);
        Add(cmd, "@ExpectedClientHostName", input.ExpectedClientHostName);
        Add(cmd, "@ExpectedClientIp", input.ExpectedClientIp);
        Add(cmd, "@DesiredState", input.DesiredState);
        Add(cmd, "@SortOrder", input.SortOrder);
        Add(cmd, "@IsEnabled", input.IsEnabled);
        Add(cmd, "@IsAllowed", input.IsAllowed);
    }

    private static void BindInstanceTemplateHost(
        SqlCommand cmd,
        InstanceTemplateHostEditData input,
        bool includePrimaryKey)
    {
        if (includePrimaryKey)
        {
            Add(cmd, "@InstanceTemplateHostId", input.InstanceTemplateHostId);
        }

        Add(cmd, "@InstanceTemplateId", input.InstanceTemplateId);
        Add(cmd, "@HostTemplateId", input.HostTemplateId);
        Add(cmd, "@HostKey", input.HostKey);
        Add(cmd, "@DisplayName", input.DisplayName);
        Add(cmd, "@Environment", input.Environment);
        Add(cmd, "@SortOrder", input.SortOrder);
        Add(cmd, "@IsEnabled", input.IsEnabled);
    }

    private static void BindInstanceTemplateModule(
        SqlCommand cmd,
        InstanceTemplateModuleEditData input,
        bool includePrimaryKey)
    {
        if (includePrimaryKey)
        {
            Add(cmd, "@InstanceTemplateModuleInstanceId", input.InstanceTemplateModuleInstanceId);
        }

        Add(cmd, "@InstanceTemplateId", input.InstanceTemplateId);
        Add(cmd, "@ModuleId", input.ModuleId);
        Add(cmd, "@ModuleInstanceKey", input.ModuleInstanceKey);
        Add(cmd, "@DisplayName", input.DisplayName);
        Add(cmd, "@Description", input.Description);
        Add(cmd, "@SortOrder", input.SortOrder);
        Add(cmd, "@IsEnabled", input.IsEnabled);
    }

    private static void BindAppWorkerDefinition(SqlCommand cmd, AppWorkerDefinitionEditData input)
    {
        Add(cmd, "@AppId", input.AppId);
        Add(cmd, "@RuntimeKind", input.RuntimeKind);
        Add(cmd, "@WorkerTypeKey", input.WorkerTypeKey);
        Add(cmd, "@PluginRelativePath", input.PluginRelativePath);
        Add(cmd, "@IsEnabled", input.IsEnabled);
    }

    private async Task<IReadOnlyList<OptionItem>> GetOptionsAsync(string sql, CancellationToken ct)
        => await GetOptionsAsync(sql, ct, bind: null);

    private async Task<IReadOnlyList<OptionItem>> GetOptionsAsync(
        string sql,
        CancellationToken ct,
        Action<SqlCommand>? bind)
    {
        var rows = new List<OptionItem>();

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        bind?.Invoke(cmd);
        await using var rdr = await cmd.ExecuteReaderAsync(ct);

        while (await rdr.ReadAsync(ct))
        {
            rows.Add(
                new OptionItem
                {
                    Value = rdr.GetString(0),
                    Label = rdr.GetString(1)
                });
        }

        return rows;
    }

    private async Task DeleteAsync(string sql, object id, CancellationToken ct)
    {
        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        Add(cmd, "@Id", id);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// Clears every row that references an app instance and deletes the omp.AppInstances row;
    /// returns how many app instance rows were removed. A foreign key conflict raised by a module
    /// table becomes guidance naming the module.
    /// </summary>
    private static Task<int> ClearChildrenAndDeleteAppInstanceAsync(
        SqlConnection conn,
        SqlTransaction tx,
        Guid appInstanceId,
        CancellationToken ct)
        => WithModuleForeignKeyGuidanceAsync(
            conn,
            tx,
            OpenModulePlatform.ModuleDefinitions.ModuleRuntimeMaintenance.AppInstanceRemoved,
            async () =>
            {
                await ClearAppInstanceChildrenAsync(conn, tx, appInstanceId, ct);
                return await ExecuteNonQueryCountAsync(
                    conn,
                    tx,
                    "DELETE FROM omp.AppInstances WHERE AppInstanceId = @Id;",
                    appInstanceId,
                    ct);
            },
            ct);

    /// <summary>
    /// Clears every row that references an app instance, in FK order, so the caller can delete the
    /// omp.AppInstances row itself. Throws with an actionable message when a child that cannot be
    /// unlinked would block the delete.
    /// </summary>
    /// <remarks>
    /// R8-P3-4 and R8-P3-7. There is no ON DELETE CASCADE anywhere in the app-instance core, so a
    /// missed child is a hard SQL error in the operator's face rather than a silent orphan. Two
    /// delete paths had drifted apart and both were incomplete: DeleteAppInstanceCoreAsync missed
    /// WebAppHealthStates and every cross-schema child, and DeleteManualWorkerRuntimeAppInstance
    /// Async missed omp.WorkerInstances and omp.WorkerInstanceRuntimeStates -- the two tables it is
    /// named after -- so it could never succeed for a worker that had ever registered.
    ///
    /// Both now share this helper. Writing a third copy is what produced the drift in the first
    /// place, and it is the defect class R8 was convened to sweep for.
    ///
    /// NOT NULL cross-schema children cannot be unlinked, so they are reported instead of deleted:
    /// silently removing an operator's module rows or content pages as a side effect of deleting a
    /// runtime row would be worse than refusing. Other modules report and release their rows
    /// through their declared app-instance-blocking-count and app-instance-removed steps.
    /// </remarks>
    private static async Task ClearAppInstanceChildrenAsync(
        SqlConnection conn,
        SqlTransaction tx,
        Guid appInstanceId,
        CancellationToken ct)
    {
        await BlockWhenBlockingChildRowsExistAsync(conn, tx, appInstanceId, ct);

        // Modules declare how their own rows let go of a removed app instance; they run first so
        // module rows keyed by the instance's worker rows are cleared while those rows still exist.
        await OpenModulePlatform.ModuleDefinitions.ModuleRuntimeMaintenanceExecutor.RunAsync(
            conn,
            tx,
            OpenModulePlatform.ModuleDefinitions.ModuleRuntimeMaintenance.AppInstanceRemoved,
            appInstanceId,
            ct);

        await ExecuteOptionalTableStatementAsync(
            conn,
            tx,
            "omp.WorkerInstanceRuntimeStates",
            @"DELETE FROM omp.WorkerInstanceRuntimeStates
WHERE AppInstanceId = @Id
   OR WorkerInstanceId IN (SELECT WorkerInstanceId FROM omp.WorkerInstances WHERE AppInstanceId = @Id);",
            appInstanceId,
            ct);

        await ExecuteOptionalTableStatementAsync(
            conn,
            tx,
            "omp.WorkerInstances",
            "DELETE FROM omp.WorkerInstances WHERE AppInstanceId = @Id;",
            appInstanceId,
            ct);

        await ExecuteOptionalTableStatementAsync(
            conn,
            tx,
            "omp.AppInstanceRuntimeStates",
            "DELETE FROM omp.AppInstanceRuntimeStates WHERE AppInstanceId = @Id;",
            appInstanceId,
            ct);

        await ExecuteOptionalTableStatementAsync(
            conn,
            tx,
            "omp.HostAppDeploymentStates",
            "DELETE FROM omp.HostAppDeploymentStates WHERE AppInstanceId = @Id;",
            appInstanceId,
            ct);

        await ExecuteOptionalTableStatementAsync(
            conn,
            tx,
            "omp.WebAppHealthStates",
            "DELETE FROM omp.WebAppHealthStates WHERE AppInstanceId = @Id;",
            appInstanceId,
            ct);
    }

    /// <summary>
    /// Refuses the delete when a child with a NOT NULL reference to the app instance exists, naming
    /// what has to be removed first.
    /// </summary>
    private static async Task BlockWhenBlockingChildRowsExistAsync(
        SqlConnection conn,
        SqlTransaction tx,
        Guid appInstanceId,
        CancellationToken ct)
    {
        var blockers = new List<string>();

        // Rows a module cannot unlink are reported by its declared app-instance-blocking-count
        // runtime maintenance steps.
        foreach (var blocking in await OpenModulePlatform.ModuleDefinitions.ModuleRuntimeMaintenanceExecutor.CountBlockingRowsAsync(
            conn,
            tx,
            appInstanceId,
            ct))
        {
            blockers.Add($"{blocking.Count} {blocking.Description ?? $"row(s) owned by module '{blocking.ModuleKey}'"}");
        }

        var contentCount = await CountOptionalTableRowsAsync(
            conn,
            tx,
            "omp_content.contents",
            "SELECT COUNT(*) FROM omp_content.contents WHERE app_instance_id = @Id;",
            appInstanceId,
            ct);
        if (contentCount > 0)
        {
            blockers.Add($"{contentCount} content page(s)");
        }

        if (blockers.Count > 0)
        {
            throw new PortalRefusalException(
                "This app instance still owns "
                + string.Join(" and ", blockers)
                + ". Remove them in the owning module before deleting the app instance.");
        }
    }

    /// <summary>
    /// Runs a statement only when the table exists, so an installation without a given module is
    /// unaffected. The table name is a compile-time constant, never operator input.
    /// </summary>
    private static async Task ExecuteOptionalTableStatementAsync(
        SqlConnection conn,
        SqlTransaction tx,
        string qualifiedTable,
        string sql,
        Guid appInstanceId,
        CancellationToken ct)
    {
        if (!await OptionalTableExistsAsync(conn, tx, qualifiedTable, ct))
        {
            return;
        }

        await ExecuteNonQueryAsync(conn, tx, sql, appInstanceId, ct);
    }

    private static async Task<int> CountOptionalTableRowsAsync(
        SqlConnection conn,
        SqlTransaction tx,
        string qualifiedTable,
        string sql,
        Guid appInstanceId,
        CancellationToken ct)
    {
        if (!await OptionalTableExistsAsync(conn, tx, qualifiedTable, ct))
        {
            return 0;
        }

        await using var cmd = new SqlCommand(sql, conn, tx);
        Add(cmd, "@Id", appInstanceId);
        return await cmd.ExecuteScalarAsync(ct) is int count ? count : 0;
    }

    private static async Task<bool> OptionalTableExistsAsync(
        SqlConnection conn,
        SqlTransaction tx,
        string qualifiedTable,
        CancellationToken ct)
    {
        await using var cmd = new SqlCommand(
            "SELECT CASE WHEN OBJECT_ID(@table, N'U') IS NULL THEN 0 ELSE 1 END;",
            conn,
            tx);
        Add(cmd, "@table", qualifiedTable);
        return await cmd.ExecuteScalarAsync(ct) is int found && found == 1;
    }

    private static async Task ExecuteNonQueryAsync(
        SqlConnection conn,
        SqlTransaction tx,
        string sql,
        object id,
        CancellationToken ct)
    {
        await ExecuteNonQueryCountAsync(conn, tx, sql, id, ct);
    }

    /// <summary>
    /// Runs a single-statement command and returns its row count. Single-statement is the whole
    /// point: ExecuteNonQuery sums across a batch, so this is only trustworthy per statement
    /// (R8-P3-9).
    /// </summary>
    private static async Task<int> ExecuteNonQueryCountAsync(
        SqlConnection conn,
        SqlTransaction tx,
        string sql,
        object id,
        CancellationToken ct)
    {
        await using var cmd = new SqlCommand(sql, conn, tx);
        Add(cmd, "@Id", id);
        return await cmd.ExecuteNonQueryAsync(ct);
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

    private static IReadOnlyList<PortableModuleDefinitionSqlScript> ReadPortableSqlScripts(string definitionJson)
    {
        OpenModulePlatform.ModuleDefinitions.ModuleDefinitionSqlOwnership.ValidateDocument(definitionJson);
        var root = JsonNode.Parse(definitionJson);
        if (root?["sqlScripts"] is not JsonArray items)
        {
            return [];
        }

        var scripts = new List<PortableModuleDefinitionSqlScript>();
        foreach (var item in items)
        {
            if (item is not JsonObject obj)
            {
                continue;
            }

            var key = GetJsonString(obj, "key");
            if (string.IsNullOrWhiteSpace(key))
            {
                continue;
            }

            scripts.Add(new PortableModuleDefinitionSqlScript(
                key,
                GetJsonString(obj, "phase", "setup"),
                GetJsonString(obj, "scope", "module"),
                GetJsonInt(obj, "order", 0),
                GetJsonString(obj, "execution", "idempotent"),
                NullIfWhiteSpace(GetJsonString(obj, "path")),
                NullIfWhiteSpace(GetJsonString(obj, "source")),
                NullIfWhiteSpace(GetJsonString(obj, "inlineSql")),
                NullIfWhiteSpace(GetJsonString(obj, "contentEncoding")),
                NullIfWhiteSpace(GetJsonString(obj, "content")),
                NullIfWhiteSpace(GetJsonString(obj, "sha256"))));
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
    /// existing table was invisible to the witness. Quick import then compared versions
    /// alone and skipped the package with a green "package version X is not newer than
    /// installed version Y", and the missing object first surfaced as a raw SqlException on
    /// the next write. That is how R4-B1's unique index stood as fixed for four days without
    /// existing in any database. The kinds supported here are the ones a module's
    /// 0-validate script actually probes.
    /// Twin implementation: OmpHostArtifactRepository.ReadRequiredDatabaseObjects (§4.1) --
    /// Portal and HostAgent are two separate import paths and both must see the same objects.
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
        // module packages and Portal are deployed independently, so a forward-compatible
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

    private static bool IsValidationScript(PortableModuleDefinitionSqlScript script)
        => string.Equals(script.Phase, "validate", StringComparison.OrdinalIgnoreCase)
            || string.Equals(script.Phase, "validation", StringComparison.OrdinalIgnoreCase)
            || string.Equals(script.Execution, "validate", StringComparison.OrdinalIgnoreCase)
            || string.Equals(script.Execution, "validation", StringComparison.OrdinalIgnoreCase);

    private static async Task<ModuleDefinitionSqlCheckRow> BuildModuleDefinitionValidationSqlCheckAsync(
        SqlConnection conn,
        PortableModuleDefinitionSqlScript script,
        CancellationToken ct)
    {
        var sqlText = ResolvePortableSqlText(script);
        var scriptSha256 = ComputeTextSha256(sqlText ?? string.Empty);
        var suppliedSha256 = NullIfWhiteSpace(script.Sha256);
        var hasInlineSql = !string.IsNullOrWhiteSpace(sqlText);
        var hashMatches = suppliedSha256 is null
            || string.Equals(suppliedSha256, scriptSha256, StringComparison.OrdinalIgnoreCase);
        var safety = hasInlineSql
            ? ValidateReadOnlyModuleDefinitionSql(sqlText!)
            : "The validation script has no embedded SQL content.";
        var isSafe = safety is null;
        var status = "OK";
        var message = "The validation script reports that the module is healthy.";
        var needsRepair = false;

        if (!hasInlineSql)
        {
            status = "Not executable";
            message = "The validation script has no embedded SQL content.";
        }
        else if (!hashMatches)
        {
            status = "Invalid content hash";
            message = "The validation SQL content does not match the declared SHA-256 hash.";
        }
        else if (!isSafe)
        {
            status = "Blocked";
            message = safety!;
        }
        else
        {
            try
            {
                var result = await ExecuteModuleDefinitionValidationSqlAsync(conn, sqlText!, ct);
                if (!result.IsHealthy)
                {
                    status = "Needs repair";
                    message = string.IsNullOrWhiteSpace(result.Message)
                        ? "The validation script reports that the module needs repair."
                        : result.Message;
                    needsRepair = true;
                }
            }
            catch (Exception ex) when (ex is SqlException or InvalidOperationException)
            {
                status = "Needs repair";
                message = $"The validation script failed, so the module should be repaired: {ex.Message}";
                needsRepair = true;
            }
        }

        return new ModuleDefinitionSqlCheckRow
        {
            Key = script.Key,
            Phase = script.Phase,
            Scope = script.Scope,
            Order = script.Order,
            Execution = script.Execution,
            Path = script.Path,
            Source = script.Source,
            ScriptSha256 = scriptSha256,
            IsValidation = true,
            HasInlineSql = hasInlineSql,
            IsSafe = isSafe && hashMatches,
            HasSuccessfulExecution = string.Equals(status, "OK", StringComparison.OrdinalIgnoreCase),
            NeedsExecution = needsRepair,
            CanExecute = false,
            Status = status,
            StatusMessage = message,
            MissingRequiredObjects = []
        };
    }

    private static ExpectedModuleMetadata ReadExpectedModuleMetadata(string definitionJson, string fallbackModuleKey)
    {
        var root = JsonNode.Parse(definitionJson) as JsonObject;
        if (root is null)
        {
            return new ExpectedModuleMetadata(fallbackModuleKey, false, []);
        }

        var moduleKey = NullIfWhiteSpace(GetJsonString(root, "moduleKey")) ?? fallbackModuleKey;
        var appKeys = root["apps"] is JsonArray apps
            ? apps
                .OfType<JsonObject>()
                .Select(item => NullIfWhiteSpace(GetJsonString(item, "appKey")))
                .Where(appKey => appKey is not null)
                .Select(appKey => appKey!)
                .ToList()
            : [];

        var expectsModule = root["module"] is JsonObject || appKeys.Count > 0;
        return new ExpectedModuleMetadata(moduleKey, expectsModule, appKeys);
    }

    private static IReadOnlyList<ModuleDefinitionDependencySpec> ReadModuleDefinitionDependencies(string definitionJson)
    {
        var root = JsonNode.Parse(definitionJson) as JsonObject;
        if (root?["moduleDependencies"] is not JsonArray dependencies)
        {
            return [];
        }

        return dependencies
            .OfType<JsonObject>()
            .Select(item => new
            {
                ModuleKey = NullIfWhiteSpace(GetJsonString(item, "moduleKey")),
                MinDefinitionVersion = NullIfWhiteSpace(GetJsonString(item, "minDefinitionVersion")),
                MaxDefinitionVersion = NullIfWhiteSpace(GetJsonString(item, "maxDefinitionVersion")),
                Required = GetJsonBool(item, "required", true),
                Reason = NullIfWhiteSpace(GetJsonString(item, "reason"))
            })
            .Where(item => item.ModuleKey is not null)
            .Select(item => new ModuleDefinitionDependencySpec(
                item.ModuleKey!,
                item.MinDefinitionVersion,
                item.MaxDefinitionVersion,
                item.Required,
                item.Reason))
            .ToArray();
    }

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

        return PatchBootstrapPortalAdminPrincipal(sqlText, principal.PrincipalType, principal.Principal);
    }

    /// <summary>
    /// Replaces the bootstrap principal, and its type where the script states one, in module
    /// definition SQL.
    /// </summary>
    internal static string PatchBootstrapPortalAdminPrincipal(
        string sqlText,
        string principalType,
        string principal)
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

        // The historical Portal initialization script hardcodes ADUser because the
        // installer normally patches the script before execution. Portal repair runs
        // after bootstrap and must preserve whichever principal type is already active.
        // Only the check for the bootstrap principal itself is rewritten: stored core
        // scripts also migrate legacy User rows to ADUser, and that must stay ADUser.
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

    /// <summary>
    /// Reads the module definition JSON and returns the required database objects that are
    /// missing from the current database, grouped by the script key that owns them. Two
    /// witnesses are consulted: the declared objects under <c>integrity</c> (schemas,
    /// tables, columns, indexes, constraints and triggers) and the definition's own
    /// read-only validation script. An empty result is what lets quick import skip a
    /// package, so anything this method cannot verify is reported as missing (R12-G3).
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
        // R12-G3. Consulting it here is what makes the quick-import skip gate notice a
        // migration that only adds an index to an existing table.
        var validationSignal = await GetValidationScriptRepairSignalAsync(conn, scripts, ct);
        if (validationSignal is not null)
        {
            // The probe reports that something is missing but not which script owns it, so
            // every idempotent repair script is re-run -- the same answer the HostAgent
            // folder-import path already gives when validation reports unhealthy. Scripts
            // that are not idempotent are left out on purpose: the filtered repair path
            // throws on them, which would turn a heal into a failed import.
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
            // those cases fall through above; Portal's SQL check view reports them as
            // "Not executable"/"Invalid content hash"/"Blocked".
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
    {
        const string sql = @"
SELECT 1
FROM sys.columns c
INNER JOIN sys.tables t ON t.object_id = c.object_id
INNER JOIN sys.schemas s ON s.schema_id = t.schema_id
WHERE s.name = @schema
  AND t.name = @table
  AND c.name = @column;";
        await using var cmd = new SqlCommand(sql, conn);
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

    private static async Task<Dictionary<(string ScriptKey, string ScriptSha256), ModuleDefinitionSqlExecutionInfo>> GetLatestModuleDefinitionSqlExecutionsAsync(
        SqlConnection conn,
        int moduleDefinitionDocumentId,
        CancellationToken ct)
    {
        const string sql = @"
WITH Latest AS
(
    SELECT ScriptKey,
           ScriptSha256,
           ExecutionStatus,
           CompletedUtc,
           ErrorMessage,
           ROW_NUMBER() OVER
           (
               PARTITION BY ScriptKey, ScriptSha256
               ORDER BY StartedUtc DESC, ModuleDefinitionSqlExecutionId DESC
           ) AS RowNumber
    FROM omp.ModuleDefinitionSqlExecutions
    WHERE ModuleDefinitionDocumentId = @ModuleDefinitionDocumentId
)
SELECT ScriptKey,
       ScriptSha256,
       ExecutionStatus,
       CompletedUtc,
       ErrorMessage
FROM Latest
WHERE RowNumber = 1;";

        var executions = new Dictionary<(string ScriptKey, string ScriptSha256), ModuleDefinitionSqlExecutionInfo>();
        await using var cmd = new SqlCommand(sql, conn);
        Add(cmd, "@ModuleDefinitionDocumentId", moduleDefinitionDocumentId);
        await using var rdr = await cmd.ExecuteReaderAsync(ct);
        while (await rdr.ReadAsync(ct))
        {
            executions[(rdr.GetString(0), rdr.GetString(1))] = new ModuleDefinitionSqlExecutionInfo(
                rdr.GetString(2),
                rdr.IsDBNull(3) ? null : rdr.GetDateTime(3),
                rdr.IsDBNull(4) ? null : rdr.GetString(4));
        }

        return executions;
    }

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
    @ModuleDefinitionDocumentId,
    @ScriptKey,
    @ScriptPhase,
    @ScriptOrder,
    @ScriptSha256,
    N'Running'
);

SELECT CAST(SCOPE_IDENTITY() AS bigint);";

        await using var cmd = new SqlCommand(sql, conn);
        Add(cmd, "@ModuleDefinitionDocumentId", moduleDefinitionDocumentId);
        Add(cmd, "@ScriptKey", script.Key);
        Add(cmd, "@ScriptPhase", script.Phase);
        Add(cmd, "@ScriptOrder", script.Order);
        Add(cmd, "@ScriptSha256", scriptSha256);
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
SET ExecutionStatus = @ExecutionStatus,
    CompletedUtc = SYSUTCDATETIME(),
    ErrorMessage = @ErrorMessage
WHERE ModuleDefinitionSqlExecutionId = @ModuleDefinitionSqlExecutionId;";

        await using var cmd = new SqlCommand(sql, conn);
        Add(cmd, "@ModuleDefinitionSqlExecutionId", executionId);
        Add(cmd, "@ExecutionStatus", status);
        Add(cmd, "@ErrorMessage", Truncate(errorMessage, 4000));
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
            return "Module definition SQL must not contain USE database directives. Portal runs repairs on the configured OMP database.";
        }

        if (Regex.IsMatch(sqlText, @"(?is)\bDROP\s+(?:DATABASE|SCHEMA|TABLE)\b"))
        {
            return "The script contains DROP DATABASE, DROP SCHEMA, or DROP TABLE, which is not allowed for Portal repair.";
        }

        if (Regex.IsMatch(sqlText, @"(?is)\bTRUNCATE\s+TABLE\b"))
        {
            return "The script contains TRUNCATE TABLE, which is not allowed for Portal repair.";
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
            return "The script contains DELETE without a WHERE clause, which is not allowed for Portal repair.";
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

    private static string? Truncate(string? value, int maxLength)
        => value is not null && value.Length > maxLength ? value[..maxLength] : value;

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

    private static bool GetJsonBool(JsonObject obj, string propertyName, bool defaultValue)
    {
        if (!obj.TryGetPropertyValue(propertyName, out var node) || node is not JsonValue value)
        {
            return defaultValue;
        }

        if (value.TryGetValue<bool>(out var flag))
        {
            return flag;
        }

        return value.TryGetValue<string>(out var text)
            && bool.TryParse(text, out var parsed)
            ? parsed
            : defaultValue;
    }

    private static string? NullIfWhiteSpace(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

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

    // Table carries the parent table for columns, indexes, constraints and triggers; it is
    // null for schemas and tables themselves (R12-G3).
    private sealed record RequiredDatabaseObject(
        string Kind,
        string Schema,
        string? Name,
        string? Source,
        string? Table = null);

    private sealed record ModuleDefinitionValidationResult(
        bool IsHealthy,
        string? Message);

    private sealed record ExpectedModuleMetadata(
        string ModuleKey,
        bool ExpectsModule,
        IReadOnlyList<string> AppKeys);

    private sealed record ModuleDefinitionDependencySpec(
        string ModuleKey,
        string? MinDefinitionVersion,
        string? MaxDefinitionVersion,
        bool IsRequired,
        string? Reason);

    private sealed record ModuleDefinitionSqlExecutionInfo(
        string Status,
        DateTime? CompletedUtc,
        string? ErrorMessage);

    private sealed record BootstrapPortalAdminPrincipal(
        string PrincipalType,
        string Principal);

    private sealed record ArtifactAutoApplyTarget(
        int ArtifactId,
        int AppId,
        string AppKey,
        string Version,
        string PackageType,
        string AppType);

    /// <summary>
    /// Untyped parameter for the many editor commands that still bind through this
    /// helper. Prefer an explicit <c>cmd.Parameters.Add(name, SqlDbType, size)</c>
    /// for new code. A <see cref="DateTime"/> is always sent as datetime2: inferred
    /// typing would pick datetime, whose 1/300-second grid silently rounds values
    /// compared against the schema's datetime2 columns (R7-F24).
    /// </summary>
    private static void Add(SqlCommand cmd, string name, object? value)
    {
        if (value is DateTime dateTime)
        {
            cmd.Parameters.Add(name, SqlDbType.DateTime2).Value = dateTime;
            return;
        }

        cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
    }

    private static string TruncateForAudit(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var trimmed = value.Trim();
        return trimmed.Length <= maxLength
            ? trimmed
            : trimmed[..maxLength];
    }
}

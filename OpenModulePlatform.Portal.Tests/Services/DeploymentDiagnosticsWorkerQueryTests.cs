using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using OpenModulePlatform.TestSupport;

namespace OpenModulePlatform.Portal.Tests.Services;

/// <summary>
/// Separate database for the diagnostics query tests, so they never share (and drop)
/// the database of another test class.
/// </summary>
public sealed class DeploymentDiagnosticsWorkerQueryTestFixture : TemplateMaterializationTestFixture
{
    public DeploymentDiagnosticsWorkerQueryTestFixture()
        : base("DeploymentDiagnosticsWorkers")
    {
    }
}

/// <summary>
/// Runs the worker queries that scripts/diagnostics/Get-OmpDeploymentDrift.ps1 and
/// Get-OmpAppDeploymentDetail.ps1 send to the database. The SQL is read from the scripts
/// themselves, so the tests exercise the shipped text and not a copy of it.
///
/// The fixture database is shared by the whole test class, so every test uses its own
/// host and app keys and looks only at the rows of its own app.
/// </summary>
public sealed class DeploymentDiagnosticsWorkerQueryTests : IClassFixture<DeploymentDiagnosticsWorkerQueryTestFixture>
{
    private const string DriftScript = "Get-OmpDeploymentDrift.ps1";
    private const string DetailScript = "Get-OmpAppDeploymentDetail.ps1";
    private const int StateStarted = 2;
    private const int StateFailed = 5;

    private readonly DeploymentDiagnosticsWorkerQueryTestFixture _fixture;

    public DeploymentDiagnosticsWorkerQueryTests(DeploymentDiagnosticsWorkerQueryTestFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task WorkerPinnedToOneHost_IsListedOnThatHostOnly()
    {
        var topology = await SeedTopologyAsync("diag-pinned");
        await InsertHostRowAsync(topology.InstanceId, "diag-pinned-other");
        var appId = await InsertAppOfTypeAsync(topology.ModuleId, "diag-pinned-app", "Worker");
        var artifactId = await InsertArtifactAsync(appId, "worker", "1.0.0");
        await ProvisionAsync(topology.HostId, artifactId);
        var appInstanceId = await InsertAppInstanceAsync(topology.ModuleInstanceId, appId, "diag-pinned-app", null, artifactId);
        var workerId = await InsertWorkerInstanceAsync(appInstanceId, "diag-pinned-worker", topology.HostId, null);
        await SetWorkerStateAsync(workerId, StateStarted, artifactId, null);

        var drift = Assert.Single(await QueryDriftAsync("diag-pinned-app"));
        Assert.Equal(topology.HostKey, drift.HostKey);
        Assert.Null(drift.Problem);

        var detail = Assert.Single(await QueryDetailAsync("diag-pinned-app"));
        Assert.Equal(topology.HostKey, detail.HostKey);
        Assert.Equal("InSync", detail.Status);

        Assert.Empty(await QueryDriftAsync("diag-pinned-app", "diag-pinned-other"));
        Assert.Empty(await QueryDetailAsync("diag-pinned-app", "diag-pinned-other"));
    }

    [Fact]
    public async Task WorkerArtifactOverride_IsTheVersionTheWorkerIsJudgedAgainst()
    {
        var topology = await SeedTopologyAsync("diag-override");
        var appId = await InsertAppOfTypeAsync(topology.ModuleId, "diag-override-app", "Worker");
        var appArtifactId = await InsertArtifactAsync(appId, "worker", "1.0.0");
        var workerArtifactId = await InsertArtifactAsync(appId, "worker", "2.0.0");
        await ProvisionAsync(topology.HostId, appArtifactId);
        await ProvisionAsync(topology.HostId, workerArtifactId);
        var appInstanceId = await InsertAppInstanceAsync(topology.ModuleInstanceId, appId, "diag-override-app", topology.HostId, appArtifactId);
        var workerId = await InsertWorkerInstanceAsync(appInstanceId, "diag-override-worker", topology.HostId, workerArtifactId);

        await SetWorkerStateAsync(workerId, StateStarted, workerArtifactId, null);
        var healthyDrift = Assert.Single(await QueryDriftAsync("diag-override-app"));
        Assert.Equal("2.0.0", healthyDrift.DesiredVersion);
        Assert.Null(healthyDrift.Problem);
        Assert.Equal("InSync", Assert.Single(await QueryDetailAsync("diag-override-app")).Status);

        await SetWorkerStateAsync(workerId, StateStarted, appArtifactId, null);
        var laggingDrift = Assert.Single(await QueryDriftAsync("diag-override-app"));
        Assert.Equal("Worker runs artifact version 1.0.0 but 2.0.0 is desired.", laggingDrift.Problem);
        Assert.Equal("Pending", Assert.Single(await QueryDetailAsync("diag-override-app")).Status);
    }

    [Fact]
    public async Task ImplicitDefaultWorker_IsJudgedByItsAppInstanceRuntimeState()
    {
        var topology = await SeedTopologyAsync("diag-implicit");
        var appId = await InsertAppOfTypeAsync(topology.ModuleId, "diag-implicit-app", "Worker");
        var oldArtifactId = await InsertArtifactAsync(appId, "worker", "1.0.0");
        var artifactId = await InsertArtifactAsync(appId, "worker", "2.0.0");
        await ProvisionAsync(topology.HostId, artifactId);
        var appInstanceId = await InsertAppInstanceAsync(topology.ModuleInstanceId, appId, "diag-implicit-app", topology.HostId, artifactId);

        var unreported = Assert.Single(await QueryDriftAsync("diag-implicit-app"));
        Assert.NotNull(unreported.Problem);

        await SetAppInstanceStateAsync(appInstanceId, StateFailed, null);
        var failedDrift = Assert.Single(await QueryDriftAsync("diag-implicit-app"));
        Assert.Null(failedDrift.WorkerInstanceKey);
        Assert.Equal("Worker is not running (observed state 5).", failedDrift.Problem);
        Assert.Equal("Failed", Assert.Single(await QueryDetailAsync("diag-implicit-app")).Status);

        await SetAppInstanceStateAsync(appInstanceId, StateStarted, oldArtifactId);
        var outdatedDrift = Assert.Single(await QueryDriftAsync("diag-implicit-app"));
        Assert.Equal("Worker runs artifact version 1.0.0 but 2.0.0 is desired.", outdatedDrift.Problem);
        Assert.Equal("Pending", Assert.Single(await QueryDetailAsync("diag-implicit-app")).Status);

        await SetAppInstanceStateAsync(appInstanceId, StateStarted, artifactId);
        var healthyDrift = Assert.Single(await QueryDriftAsync("diag-implicit-app"));
        Assert.Equal("2.0.0", healthyDrift.RuntimeVersion);
        Assert.Null(healthyDrift.Problem);
        Assert.Equal("InSync", Assert.Single(await QueryDetailAsync("diag-implicit-app")).Status);
    }

    [Fact]
    public async Task WorkerAppWithNothingToStart_IsListedOnceWithoutAProblem()
    {
        var topology = await SeedTopologyAsync("diag-idle");

        var unplacedAppId = await InsertAppOfTypeAsync(topology.ModuleId, "diag-idle-unplaced", "Worker");
        var unplacedArtifactId = await InsertArtifactAsync(unplacedAppId, "worker", "1.0.0");
        await ProvisionAsync(topology.HostId, unplacedArtifactId);
        await InsertAppInstanceAsync(topology.ModuleInstanceId, unplacedAppId, "diag-idle-unplaced", null, unplacedArtifactId);

        var disabledAppId = await InsertAppOfTypeAsync(topology.ModuleId, "diag-idle-disabled", "Worker");
        var disabledArtifactId = await InsertArtifactAsync(disabledAppId, "worker", "1.0.0");
        await ProvisionAsync(topology.HostId, disabledArtifactId);
        var disabledAppInstanceId = await InsertAppInstanceAsync(topology.ModuleInstanceId, disabledAppId, "diag-idle-disabled", topology.HostId, disabledArtifactId);
        var disabledWorkerId = await InsertWorkerInstanceAsync(disabledAppInstanceId, "diag-idle-disabled-worker", topology.HostId, null);
        await ExecuteAsync(
            "UPDATE omp.WorkerInstances SET IsEnabled = 0 WHERE WorkerInstanceId = @workerInstanceId;",
            ("@workerInstanceId", disabledWorkerId));

        foreach (var appKey in new[] { "diag-idle-unplaced", "diag-idle-disabled" })
        {
            var drift = Assert.Single(await QueryDriftAsync(appKey, topology.HostKey));
            Assert.Null(drift.Problem);
            Assert.Equal("provisioned, not loaded", drift.RuntimeVersion);

            var detail = Assert.Single(await QueryDetailAsync(appKey, topology.HostKey));
            Assert.Equal("InSync", detail.Status);
        }
    }

    [Fact]
    public async Task TemplateUpgrade_IsPendingUntilItIsMaterializedAndRunning()
    {
        const string instanceKey = "diag-template-instance";
        const string workerKey = "diag-template-worker";
        const string workerHostKey = "diag-template-workerhost";
        const string hostKey = "diag-template-host";

        var templateId = await _fixture.InsertTemplateAsync("diag-template");
        var moduleId = await _fixture.InsertModuleAsync("diag-template-module");
        var workerAppId = await InsertAppOfTypeAsync(moduleId, workerKey, "Worker");
        var workerHostAppId = await InsertAppOfTypeAsync(moduleId, workerHostKey, "WorkerHost");
        var oldWorkerId = await InsertArtifactAsync(workerAppId, "worker", "1.0.0");
        var newWorkerId = await InsertArtifactAsync(workerAppId, "worker", "2.0.0");
        var oldWorkerHostId = await InsertArtifactAsync(workerHostAppId, "worker-host", "1.0.0");
        var newWorkerHostId = await InsertArtifactAsync(workerHostAppId, "worker-host", "2.0.0");

        var templateModuleId = await _fixture.InsertTemplateModuleInstanceAsync(templateId, moduleId, "mod");
        var templateWorkerId = await _fixture.InsertTemplateAppInstanceAsync(templateModuleId, workerAppId, workerKey);
        var templateWorkerHostId = await _fixture.InsertTemplateAppInstanceAsync(templateModuleId, workerHostAppId, workerHostKey);
        await SetTemplateArtifactAsync(templateWorkerId, oldWorkerId);
        await SetTemplateArtifactAsync(templateWorkerHostId, oldWorkerHostId);

        var instanceId = await _fixture.InsertInstanceAsync(instanceKey, templateId);
        var hostId = await InsertHostRowAsync(instanceId, hostKey);
        foreach (var artifactId in new[] { oldWorkerId, newWorkerId, oldWorkerHostId, newWorkerHostId })
        {
            await ProvisionAsync(hostId, artifactId);
        }

        await _fixture.MaterializeAsync(instanceKey: instanceKey);
        var appInstanceId = (Guid)(await ScalarAsync(
            "SELECT AppInstanceId FROM omp.AppInstances WHERE AppId = @appId;",
            ("@appId", workerAppId)))!;
        var workerInstanceId = await InsertWorkerInstanceAsync(appInstanceId, "diag-template-worker-1", hostId, null);
        await SetWorkerStateAsync(workerInstanceId, StateStarted, oldWorkerId, oldWorkerHostId);

        await AssertProblemAsync(workerKey, hostKey, null);
        await AssertProblemAsync(workerHostKey, hostKey, null);

        await SetTemplateArtifactAsync(templateWorkerId, newWorkerId);
        await SetTemplateArtifactAsync(templateWorkerHostId, newWorkerHostId);

        const string pending = "The instance template desires artifact version 2.0.0, which the HostAgent has not materialized to this app instance yet.";
        await AssertProblemAsync(workerKey, hostKey, pending);
        await AssertProblemAsync(workerHostKey, hostKey, pending);

        await _fixture.MaterializeAsync(instanceKey: instanceKey);
        await AssertProblemAsync(workerKey, hostKey, "Worker runs artifact version 1.0.0 but 2.0.0 is desired.");
        await AssertProblemAsync(workerHostKey, hostKey, "Worker processes run worker host build 1.0.0 but 2.0.0 is desired.");

        await SetWorkerStateAsync(workerInstanceId, StateStarted, newWorkerId, newWorkerHostId);
        await AssertProblemAsync(workerKey, hostKey, null);
        await AssertProblemAsync(workerHostKey, hostKey, null);
    }

    [Fact]
    public async Task WebAppState_IsWarningWhenItsLastCheckIsStaleOrMissing()
    {
        const string instanceKey = "diag-app-age-instance";
        const string appKey = "diag-app-age-app";
        const string hostKey = "diag-app-age-host";

        var templateId = await _fixture.InsertTemplateAsync("diag-app-age-template");
        var moduleId = await _fixture.InsertModuleAsync("diag-app-age-module");
        var appId = await InsertAppOfTypeAsync(moduleId, appKey, "Web");
        var artifactId = await InsertArtifactAsync(appId, "web-app", "1.0.0");
        var templateModuleId = await _fixture.InsertTemplateModuleInstanceAsync(templateId, moduleId, "mod");
        var templateAppId = await _fixture.InsertTemplateAppInstanceAsync(templateModuleId, appId, appKey);
        await SetTemplateArtifactAsync(templateAppId, artifactId);
        var instanceId = await _fixture.InsertInstanceAsync(instanceKey, templateId);
        var hostId = await InsertHostRowAsync(instanceId, hostKey);
        await _fixture.MaterializeAsync(instanceKey: instanceKey);
        var appInstanceId = (Guid)(await ScalarAsync(
            "SELECT AppInstanceId FROM omp.AppInstances WHERE AppId = @appId;",
            ("@appId", appId)))!;

        await ExecuteAsync(
            @"
INSERT INTO omp.HostAppDeploymentStates (HostId, AppInstanceId, ArtifactId, DeploymentState, LastCheckedUtc)
VALUES (@hostId, @appInstanceId, @artifactId, 2, SYSUTCDATETIME());",
            ("@hostId", hostId),
            ("@appInstanceId", appInstanceId),
            ("@artifactId", artifactId));

        var fresh = Assert.Single(await QueryAppDetailAsync(appKey, hostKey));
        Assert.Equal("InSync", fresh.Status);

        await ExecuteAsync(
            "UPDATE omp.HostAppDeploymentStates SET LastCheckedUtc = DATEADD(day, -2, SYSUTCDATETIME()) WHERE AppInstanceId = @appInstanceId;",
            ("@appInstanceId", appInstanceId));
        var stale = Assert.Single(await QueryAppDetailAsync(appKey, hostKey));
        Assert.Equal("Warning", stale.Status);
        Assert.Equal("App deployment state is stale; nothing has refreshed it within 300 s.", stale.Problem);

        await ExecuteAsync(
            "UPDATE omp.HostAppDeploymentStates SET LastCheckedUtc = NULL WHERE AppInstanceId = @appInstanceId;",
            ("@appInstanceId", appInstanceId));
        var missing = Assert.Single(await QueryAppDetailAsync(appKey, hostKey));
        Assert.Equal("Warning", missing.Status);
        Assert.Equal("App deployment state is stale; nothing has refreshed it within 300 s.", missing.Problem);
    }

    private async Task AssertProblemAsync(string appKey, string hostKey, string? expectedProblem)
    {
        var drift = Assert.Single(await QueryDriftAsync(appKey, hostKey));
        Assert.Equal(expectedProblem, drift.Problem);

        var detail = Assert.Single(await QueryDetailAsync(appKey, hostKey));
        Assert.Equal(expectedProblem, detail.Problem);
        Assert.Equal(expectedProblem is null ? "InSync" : "Pending", detail.Status);
    }

    private async Task<List<WorkerRow>> QueryAppDetailAsync(string appKey, string hostKey)
    {
        await using var conn = new SqlConnection(_fixture.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand(ReadAppSql(hostKey), conn);
        await using var rdr = await cmd.ExecuteReaderAsync();

        var rows = new List<WorkerRow>();
        while (await rdr.ReadAsync())
        {
            if (!string.Equals(ReadText(rdr, "AppKey"), appKey, StringComparison.Ordinal))
            {
                continue;
            }

            rows.Add(new WorkerRow(
                ReadText(rdr, "HostKey"),
                ReadText(rdr, "WorkerInstanceKey"),
                ReadText(rdr, "DesiredVersion"),
                ReadText(rdr, "RuntimeVersion"),
                ReadText(rdr, "Status"),
                ReadText(rdr, "LastError")));
        }

        return rows;
    }

    private Task<List<WorkerRow>> QueryDriftAsync(string appKey, string? hostKey = null)
        => QueryAsync(DriftScript, "Issue", statusColumn: null, appKey, hostKey);

    private Task<List<WorkerRow>> QueryDetailAsync(string appKey, string? hostKey = null)
        => QueryAsync(DetailScript, "LastError", "Status", appKey, hostKey);

    private async Task<List<WorkerRow>> QueryAsync(
        string scriptName,
        string problemColumn,
        string? statusColumn,
        string appKey,
        string? hostKey)
    {
        await using var conn = new SqlConnection(_fixture.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand(ReadWorkerSql(scriptName, hostKey), conn);
        await using var rdr = await cmd.ExecuteReaderAsync();

        var rows = new List<WorkerRow>();
        while (await rdr.ReadAsync())
        {
            if (!string.Equals(ReadText(rdr, "AppKey"), appKey, StringComparison.Ordinal))
            {
                continue;
            }

            rows.Add(new WorkerRow(
                ReadText(rdr, "HostKey"),
                ReadText(rdr, "WorkerInstanceKey"),
                ReadText(rdr, "DesiredVersion"),
                ReadText(rdr, "RuntimeVersion"),
                statusColumn is null ? null : ReadText(rdr, statusColumn),
                ReadText(rdr, problemColumn)));
        }

        return rows;
    }

    private static string? ReadText(SqlDataReader rdr, string columnName)
    {
        var ordinal = rdr.GetOrdinal(columnName);
        return rdr.IsDBNull(ordinal) ? null : rdr.GetString(ordinal);
    }

    /// <summary>
    /// Expands the app-detail here-string with the current schema's optional columns.
    /// </summary>
    private static string ReadAppSql(string hostKey)
    {
        var script = OmpRepositoryFiles.ReadRepositoryTextFile("scripts", "diagnostics", DetailScript);
        var sql = MatchScript(script, "\\$sql = @\"\\r?\\n(.*?)\\r?\\n\"@")
            .Replace("$hostFilter", $"AND h.HostKey = N'{hostKey}'", StringComparison.Ordinal)
            .Replace("$lastWarningColumn", "state.LastWarning", StringComparison.Ordinal)
            .Replace("$identityWarning", "1 = 0", StringComparison.Ordinal)
            .Replace("$MaxStateAgeSeconds", "300", StringComparison.Ordinal);

        Assert.DoesNotContain("$", sql, StringComparison.Ordinal);
        return sql;
    }

    /// <summary>
    /// Expands the script's here-string the way PowerShell does on a current database.
    /// </summary>
    private static string ReadWorkerSql(string scriptName, string? hostKey)
    {
        var script = OmpRepositoryFiles.ReadRepositoryTextFile("scripts", "diagnostics", scriptName);
        var sql = MatchScript(script, "\\$workerSql = @\"\\r?\\n(.*?)\\r?\\n\"@")
            .Replace("$hostFilter", hostKey is null ? string.Empty : $"AND h.HostKey = N'{hostKey}'", StringComparison.Ordinal)
            .Replace("$workerRuntimeJoin", ReadCurrentSchemaValue(script, "workerRuntimeJoin"), StringComparison.Ordinal)
            .Replace("$workerRuntimeVersionColumns", ReadCurrentSchemaValue(script, "workerRuntimeVersionColumns"), StringComparison.Ordinal)
            .Replace("$MaxStateAgeSeconds", "300", StringComparison.Ordinal)
            .Replace("$(if ($PendingOnly) { 'WHERE Rank <> 3' })", string.Empty, StringComparison.Ordinal);

        Assert.DoesNotContain("$", sql, StringComparison.Ordinal);
        return sql;
    }

    /// <summary>
    /// Reads the first branch of "$name = if (...) { '...' } else { '...' }", which is the
    /// one the script takes when the database has the current schema.
    /// </summary>
    private static string ReadCurrentSchemaValue(string script, string variableName)
        => MatchScript(script, $"\\${variableName} = if \\([^)]*\\) \\{{\\s*'([^']*)'");

    private static string MatchScript(string script, string pattern)
    {
        var match = Regex.Match(script, pattern, RegexOptions.Singleline);
        Assert.True(match.Success, $"The script has no text that matches: {pattern}");
        return match.Groups[1].Value;
    }

    private async Task<Topology> SeedTopologyAsync(string prefix)
    {
        var moduleId = await _fixture.InsertModuleAsync($"{prefix}-module");
        var instanceId = await _fixture.InsertInstanceAsync($"{prefix}-instance", null);
        var moduleInstanceId = await _fixture.InsertHandCreatedModuleInstanceAsync(instanceId, moduleId, "mod");
        var hostKey = $"{prefix}-host";
        var hostId = await InsertHostRowAsync(instanceId, hostKey);
        return new Topology(instanceId, moduleId, moduleInstanceId, hostId, hostKey);
    }

    private async Task<Guid> InsertHostRowAsync(Guid instanceId, string hostKey)
    {
        var hostId = Guid.NewGuid();
        await ExecuteAsync(
            "INSERT INTO omp.Hosts (HostId, InstanceId, HostKey) VALUES (@hostId, @instanceId, @hostKey);",
            ("@hostId", hostId),
            ("@instanceId", instanceId),
            ("@hostKey", hostKey));
        return hostId;
    }

    private async Task<int> InsertAppOfTypeAsync(int moduleId, string appKey, string appType)
        => (int)(await ScalarAsync(
            @"
INSERT INTO omp.Apps (ModuleId, AppKey, DisplayName, AppType)
VALUES (@moduleId, @appKey, @appKey, @appType);
SELECT CAST(SCOPE_IDENTITY() AS int);",
            ("@moduleId", moduleId),
            ("@appKey", appKey),
            ("@appType", appType)))!;

    private async Task<int> InsertArtifactAsync(int appId, string packageType, string version)
        => (int)(await ScalarAsync(
            @"
INSERT INTO omp.Artifacts (AppId, Version, PackageType)
VALUES (@appId, @version, @packageType);
SELECT CAST(SCOPE_IDENTITY() AS int);",
            ("@appId", appId),
            ("@version", version),
            ("@packageType", packageType)))!;

    private Task ProvisionAsync(Guid hostId, int artifactId)
        => ExecuteAsync(
            "INSERT INTO omp.HostArtifactStates (HostId, ArtifactId, ProvisioningState) VALUES (@hostId, @artifactId, 2);",
            ("@hostId", hostId),
            ("@artifactId", artifactId));

    private async Task<Guid> InsertAppInstanceAsync(
        Guid moduleInstanceId,
        int appId,
        string appInstanceKey,
        Guid? hostId,
        int artifactId)
    {
        var appInstanceId = Guid.NewGuid();
        await ExecuteAsync(
            @"
INSERT INTO omp.AppInstances (AppInstanceId, ModuleInstanceId, HostId, AppId, AppInstanceKey, DisplayName, ArtifactId)
VALUES (@appInstanceId, @moduleInstanceId, CAST(@hostId AS uniqueidentifier), @appId, @appInstanceKey, @appInstanceKey, @artifactId);",
            ("@appInstanceId", appInstanceId),
            ("@moduleInstanceId", moduleInstanceId),
            ("@hostId", hostId),
            ("@appId", appId),
            ("@appInstanceKey", appInstanceKey),
            ("@artifactId", artifactId));
        return appInstanceId;
    }

    private async Task<Guid> InsertWorkerInstanceAsync(
        Guid appInstanceId,
        string workerInstanceKey,
        Guid hostId,
        int? artifactId)
    {
        var workerInstanceId = Guid.NewGuid();
        await ExecuteAsync(
            @"
INSERT INTO omp.WorkerInstances (WorkerInstanceId, AppInstanceId, HostId, ArtifactId, WorkerInstanceKey, DisplayName)
VALUES (@workerInstanceId, @appInstanceId, @hostId, CAST(@artifactId AS int), @workerInstanceKey, @workerInstanceKey);",
            ("@workerInstanceId", workerInstanceId),
            ("@appInstanceId", appInstanceId),
            ("@hostId", hostId),
            ("@artifactId", artifactId),
            ("@workerInstanceKey", workerInstanceKey));
        return workerInstanceId;
    }

    private Task SetWorkerStateAsync(Guid workerInstanceId, int observedState, int? artifactId, int? hostArtifactId)
        => ExecuteAsync(
            @"
DELETE FROM omp.WorkerInstanceRuntimeStates WHERE WorkerInstanceId = @workerInstanceId;
INSERT INTO omp.WorkerInstanceRuntimeStates
    (WorkerInstanceId, AppInstanceId, WorkerInstanceKey, RuntimeKind, WorkerTypeKey, ObservedState, StartedUtc, LastSeenUtc,
     RuntimeArtifactId, RuntimeArtifactVersion, RuntimeHostArtifactId, RuntimeHostArtifactVersion)
SELECT wi.WorkerInstanceId, wi.AppInstanceId, wi.WorkerInstanceKey, N'windows-worker-plugin', N'test', @observedState,
       SYSUTCDATETIME(), SYSUTCDATETIME(),
       CAST(@artifactId AS int),
       (SELECT Version FROM omp.Artifacts WHERE ArtifactId = CAST(@artifactId AS int)),
       CAST(@hostArtifactId AS int),
       (SELECT Version FROM omp.Artifacts WHERE ArtifactId = CAST(@hostArtifactId AS int))
FROM omp.WorkerInstances wi
WHERE wi.WorkerInstanceId = @workerInstanceId;",
            ("@workerInstanceId", workerInstanceId),
            ("@observedState", observedState),
            ("@artifactId", artifactId),
            ("@hostArtifactId", hostArtifactId));

    private Task SetAppInstanceStateAsync(Guid appInstanceId, int observedState, int? artifactId)
        => ExecuteAsync(
            @"
DELETE FROM omp.AppInstanceRuntimeStates WHERE AppInstanceId = @appInstanceId;
INSERT INTO omp.AppInstanceRuntimeStates
    (AppInstanceId, RuntimeKind, WorkerTypeKey, ObservedState, StartedUtc, LastSeenUtc, RuntimeArtifactId, RuntimeArtifactVersion)
VALUES
    (@appInstanceId, N'windows-worker-plugin', N'test', @observedState, SYSUTCDATETIME(), SYSUTCDATETIME(),
     CAST(@artifactId AS int),
     (SELECT Version FROM omp.Artifacts WHERE ArtifactId = CAST(@artifactId AS int)));",
            ("@appInstanceId", appInstanceId),
            ("@observedState", observedState),
            ("@artifactId", artifactId));

    private Task SetTemplateArtifactAsync(int templateAppInstanceId, int artifactId)
        => ExecuteAsync(
            "UPDATE omp.InstanceTemplateAppInstances SET DesiredArtifactId = @artifactId WHERE InstanceTemplateAppInstanceId = @id;",
            ("@id", templateAppInstanceId),
            ("@artifactId", artifactId));

    private async Task ExecuteAsync(string sql, params (string Name, object? Value)[] parameters)
        => await ScalarAsync(sql, parameters);

    private async Task<object?> ScalarAsync(string sql, params (string Name, object? Value)[] parameters)
    {
        await using var conn = new SqlConnection(_fixture.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand(sql, conn);
        foreach (var (name, value) in parameters)
        {
            cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        return await cmd.ExecuteScalarAsync();
    }

    private sealed record Topology(Guid InstanceId, int ModuleId, Guid ModuleInstanceId, Guid HostId, string HostKey);

    private sealed record WorkerRow(
        string? HostKey,
        string? WorkerInstanceKey,
        string? DesiredVersion,
        string? RuntimeVersion,
        string? Status,
        string? Problem);
}

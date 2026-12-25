using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using OpenModulePlatform.TestSupport;

namespace OpenModulePlatform.Portal.Tests.Services;

/// <summary>
/// The example modules' initialize scripts run again on a live installation when a module
/// definition is imported or repaired. These tests run the shipped scripts twice and prove
/// that the second run keeps the state, configuration and placement an operator has chosen.
/// </summary>
public sealed class ExampleModuleSeedRerunTests : IClassFixture<ExampleModuleSeedRerunTestFixture>
{
    private const int OperatorConfigId = 4242;

    private readonly ExampleModuleSeedRerunTestFixture _fixture;

    public ExampleModuleSeedRerunTests(ExampleModuleSeedRerunTestFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task ServiceAppInitialize_RunAgain_KeepsOperatorStateAndConfiguration()
    {
        await _fixture.RunServiceAppInitializeAsync();

        var seededWebApp = await _fixture.ReadAppInstanceAsync("example_serviceapp_webapp");
        var seededService = await _fixture.ReadAppInstanceAsync("example_serviceapp_service");
        Assert.Equal("111", await _fixture.ReadEnabledFlagsAsync("example_serviceapp", "example_serviceapp_webapp"));
        Assert.Equal("111", await _fixture.ReadEnabledFlagsAsync("example_serviceapp", "example_serviceapp_service"));
        Assert.Equal((true, true, (byte)1), (seededWebApp.IsEnabled, seededWebApp.IsAllowed, seededWebApp.DesiredState));
        Assert.Equal("ExampleServiceAppModule", seededWebApp.RoutePath);
        Assert.Equal("webapp", seededWebApp.InstallationName);
        Assert.Equal((true, true, (byte)1), (seededService.IsEnabled, seededService.IsAllowed, seededService.DesiredState));
        Assert.NotNull(seededService.ConfigId);
        Assert.Equal(_fixture.SampleHostId, seededService.HostId);

        await _fixture.ExecuteAsync(
            @"
UPDATE omp.Modules SET IsEnabled = 0 WHERE ModuleKey = N'example_serviceapp';
UPDATE omp.Apps SET IsEnabled = 0 WHERE AppKey IN (N'example_serviceapp_webapp', N'example_serviceapp_service');
UPDATE omp.ModuleInstances SET IsEnabled = 0 WHERE ModuleInstanceKey = N'example_serviceapp';

UPDATE omp.AppInstances
SET RoutePath = N'operator-route', InstallationName = N'operator-webapp',
    IsEnabled = 0, IsAllowed = 0, DesiredState = 0
WHERE AppInstanceKey = N'example_serviceapp_webapp';

UPDATE omp.AppInstances
SET IsEnabled = 0, IsAllowed = 0, DesiredState = 0, ConfigId = @configId
WHERE AppInstanceKey = N'example_serviceapp_service';",
            new SqlParameter("@configId", OperatorConfigId));

        await _fixture.RunServiceAppInitializeAsync();

        var webApp = await _fixture.ReadAppInstanceAsync("example_serviceapp_webapp");
        var service = await _fixture.ReadAppInstanceAsync("example_serviceapp_service");
        Assert.Equal("000", await _fixture.ReadEnabledFlagsAsync("example_serviceapp", "example_serviceapp_webapp"));
        Assert.Equal("000", await _fixture.ReadEnabledFlagsAsync("example_serviceapp", "example_serviceapp_service"));
        Assert.Equal((false, false, (byte)0), (webApp.IsEnabled, webApp.IsAllowed, webApp.DesiredState));
        Assert.Equal("operator-route", webApp.RoutePath);
        Assert.Equal("operator-webapp", webApp.InstallationName);
        Assert.Equal((false, false, (byte)0), (service.IsEnabled, service.IsAllowed, service.DesiredState));
        Assert.Equal(OperatorConfigId, service.ConfigId);
    }

    [Fact]
    public async Task WorkerAppInitialize_RunAgain_KeepsOperatorStateConfigurationAndPlacement()
    {
        await _fixture.RunWorkerAppInitializeAsync();

        var seededWebApp = await _fixture.ReadAppInstanceAsync("example_workerapp_webapp");
        var seededWorkerApp = await _fixture.ReadAppInstanceAsync("example_workerapp_worker");
        var seededWorker = await _fixture.ReadWorkerInstanceAsync();
        Assert.Equal("111", await _fixture.ReadEnabledFlagsAsync("example_workerapp", "example_workerapp_webapp"));
        Assert.Equal("111", await _fixture.ReadEnabledFlagsAsync("example_workerapp", "example_workerapp_worker"));
        Assert.True(await _fixture.ReadWorkerDefinitionEnabledAsync());
        Assert.Equal((true, true, (byte)1), (seededWebApp.IsEnabled, seededWebApp.IsAllowed, seededWebApp.DesiredState));
        Assert.Equal("ExampleWorkerAppModule", seededWebApp.RoutePath);
        Assert.Equal("webapp", seededWebApp.InstallationName);
        Assert.Equal((true, true, (byte)1), (seededWorkerApp.IsEnabled, seededWorkerApp.IsAllowed, seededWorkerApp.DesiredState));
        Assert.NotNull(seededWorkerApp.ConfigId);
        Assert.Equal(
            new WorkerInstanceState(_fixture.SampleHostId, null, IsEnabled: true, IsAllowed: true, DesiredState: 1),
            seededWorker);

        await _fixture.ExecuteAsync(
            @"
UPDATE omp.Modules SET IsEnabled = 0 WHERE ModuleKey = N'example_workerapp';
UPDATE omp.Apps SET IsEnabled = 0 WHERE AppKey IN (N'example_workerapp_webapp', N'example_workerapp_worker');
UPDATE omp.AppWorkerDefinitions
SET IsEnabled = 0
WHERE AppId IN (SELECT AppId FROM omp.Apps WHERE AppKey = N'example_workerapp_worker');
UPDATE omp.ModuleInstances SET IsEnabled = 0 WHERE ModuleInstanceKey = N'example_workerapp';

UPDATE omp.AppInstances
SET IsEnabled = 0, IsAllowed = 0, DesiredState = 0, ConfigId = NULL
WHERE AppInstanceKey IN (N'example_workerapp_webapp', N'example_workerapp_worker');

UPDATE omp.AppInstances
SET RoutePath = N'operator-route', InstallationName = N'operator-webapp'
WHERE AppInstanceKey = N'example_workerapp_webapp';

UPDATE omp.WorkerInstances
SET HostId = @hostId, ConfigurationJson = N'{""operator"":true}', IsEnabled = 0, IsAllowed = 0, DesiredState = 0
WHERE WorkerInstanceKey = N'example_workerapp_worker_default';",
            new SqlParameter("@hostId", _fixture.OperatorHostId));

        await _fixture.RunWorkerAppInitializeAsync();

        var webApp = await _fixture.ReadAppInstanceAsync("example_workerapp_webapp");
        var workerApp = await _fixture.ReadAppInstanceAsync("example_workerapp_worker");
        Assert.Equal("000", await _fixture.ReadEnabledFlagsAsync("example_workerapp", "example_workerapp_webapp"));
        Assert.Equal("000", await _fixture.ReadEnabledFlagsAsync("example_workerapp", "example_workerapp_worker"));
        Assert.False(await _fixture.ReadWorkerDefinitionEnabledAsync());
        Assert.Equal((false, false, (byte)0), (webApp.IsEnabled, webApp.IsAllowed, webApp.DesiredState));
        Assert.Equal("operator-route", webApp.RoutePath);
        Assert.Equal("operator-webapp", webApp.InstallationName);
        Assert.Equal((false, false, (byte)0), (workerApp.IsEnabled, workerApp.IsAllowed, workerApp.DesiredState));
        Assert.Null(workerApp.ConfigId);
        Assert.Equal(
            new WorkerInstanceState(_fixture.OperatorHostId, "{\"operator\":true}", IsEnabled: false, IsAllowed: false, DesiredState: 0),
            await _fixture.ReadWorkerInstanceAsync());

        // A worker row that is created later follows its app instance: here the app instance
        // is placed on a host role, so pinning the worker to the sample host would override it.
        await _fixture.ExecuteAsync(
            @"
INSERT INTO omp.HostTemplates (TemplateKey, DisplayName) VALUES (N'seed-rerun-role', N'Seed rerun role');

UPDATE omp.AppInstances
SET HostId = NULL,
    TargetHostTemplateId = (SELECT HostTemplateId FROM omp.HostTemplates WHERE TemplateKey = N'seed-rerun-role')
WHERE AppInstanceKey = N'example_workerapp_worker';

DELETE FROM omp.WorkerInstances WHERE WorkerInstanceKey = N'example_workerapp_worker_default';");

        await _fixture.RunWorkerAppInitializeAsync();

        Assert.Equal(
            new WorkerInstanceState(null, null, IsEnabled: true, IsAllowed: true, DesiredState: 1),
            await _fixture.ReadWorkerInstanceAsync());
    }

    [Theory]
    [InlineData("WebAppModule", "webapp", "example_webapp", "ExampleWebAppModule")]
    [InlineData("WebAppBlazorModule", "webapp-blazor", "example_webapp_blazor", "ExampleWebAppBlazorModule")]
    public async Task WebAppInitialize_RunAgain_KeepsOperatorStateRouteAndPlacement(
        string moduleFolder,
        string scriptName,
        string moduleKey,
        string routePath)
    {
        var appKey = moduleKey + "_webapp";
        await _fixture.RunWebAppInitializeAsync(moduleFolder, scriptName);

        Assert.Equal("111", await _fixture.ReadEnabledFlagsAsync(moduleKey, appKey));
        Assert.Equal(
            new AppInstanceState(_fixture.SampleHostId, null, IsEnabled: true, IsAllowed: true, DesiredState: 1, routePath, "webapp"),
            await _fixture.ReadAppInstanceAsync(appKey));

        await _fixture.ExecuteAsync(
            @"
UPDATE omp.Modules SET IsEnabled = 0 WHERE ModuleKey = @moduleKey;
UPDATE omp.Apps SET IsEnabled = 0 WHERE AppKey = @appKey;
UPDATE omp.ModuleInstances SET IsEnabled = 0 WHERE ModuleInstanceKey = @moduleKey;
UPDATE omp.AppInstances
SET HostId = @hostId, RoutePath = N'operator-route', InstallationName = N'operator-webapp',
    IsEnabled = 0, IsAllowed = 0, DesiredState = 0
WHERE AppInstanceKey = @appKey;",
            new SqlParameter("@moduleKey", moduleKey),
            new SqlParameter("@appKey", appKey),
            new SqlParameter("@hostId", _fixture.OperatorHostId));

        await _fixture.RunWebAppInitializeAsync(moduleFolder, scriptName);

        Assert.Equal("000", await _fixture.ReadEnabledFlagsAsync(moduleKey, appKey));
        Assert.Equal(
            new AppInstanceState(_fixture.OperatorHostId, null, IsEnabled: false, IsAllowed: false, DesiredState: 0, "operator-route", "operator-webapp"),
            await _fixture.ReadAppInstanceAsync(appKey));
    }
}

public sealed record AppInstanceState(
    Guid? HostId,
    int? ConfigId,
    bool IsEnabled,
    bool IsAllowed,
    byte DesiredState,
    string? RoutePath,
    string? InstallationName);

public sealed record WorkerInstanceState(Guid? HostId, string? ConfigurationJson, bool IsEnabled, bool IsAllowed, byte DesiredState);

/// <summary>
/// A local SQL Server test database with the shipped core schema, the example module schemas,
/// a default instance and two hosts.
/// </summary>
public sealed class ExampleModuleSeedRerunTestFixture : IAsyncLifetime
{
    // Per-process name (pid + start time) so concurrent test hosts never share a
    // database; stale copies from crashed runs are swept by the provisioner.
    public static readonly string DatabaseName = OmpTestDatabaseNames.ForPortalTests("ExampleSeedRerun");

    public string ConnectionString { get; } = TestSqlConnection.ForDatabase(DatabaseName);

    public Guid SampleHostId { get; } = Guid.NewGuid();

    public Guid OperatorHostId { get; } = Guid.NewGuid();

    public async Task InitializeAsync()
    {
        var master = new SqlConnectionStringBuilder(ConnectionString) { InitialCatalog = "master" };
        await OmpTestDatabaseProvisioner.CreateDatabaseAsync(
            master.ConnectionString,
            $"IF DB_ID(N'{DatabaseName}') IS NULL CREATE DATABASE [{DatabaseName}];");

        await CoreSetupScript.ApplyAsync(ConnectionString);
        await ExecuteAsync(
            @"
INSERT INTO omp.InstanceTemplates (TemplateKey, DisplayName) VALUES (N'seed-rerun', N'Seed rerun');
DECLARE @templateId int = CAST(SCOPE_IDENTITY() AS int);
DECLARE @instanceId uniqueidentifier = NEWID();
INSERT INTO omp.Instances (InstanceId, InstanceKey, DisplayName, InstanceTemplateId)
VALUES (@instanceId, N'default', N'Default', @templateId);
INSERT INTO omp.Hosts (HostId, InstanceId, HostKey)
VALUES (@sampleHostId, @instanceId, N'sample-host'),
       (@operatorHostId, @instanceId, N'operator-host');",
            new SqlParameter("@sampleHostId", SampleHostId),
            new SqlParameter("@operatorHostId", OperatorHostId));

        await RunScriptAsync("ServiceAppModule", "1-setup-example-serviceapp.sql");
        await RunScriptAsync("WorkerAppModule", "1-setup-example-workerapp.sql");
        await RunScriptAsync("WebAppModule", "1-setup-example-webapp.sql");
        await RunScriptAsync("WebAppBlazorModule", "1-setup-example-webapp-blazor.sql");
    }

    public async Task DisposeAsync()
    {
        var master = new SqlConnectionStringBuilder(ConnectionString) { InitialCatalog = "master" };
        await using var conn = new SqlConnection(master.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand(
            $@"
ALTER DATABASE [{DatabaseName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
DROP DATABASE [{DatabaseName}];",
            conn);
        try
        {
            await cmd.ExecuteNonQueryAsync();
        }
        catch (SqlException ex)
        {
            OmpTestCleanupLog.RecordFailure(
                nameof(ExampleModuleSeedRerunTestFixture),
                $"Could not drop test database '{DatabaseName}': {ex.Message}");
        }
    }

    public Task RunServiceAppInitializeAsync()
        => RunScriptAsync("ServiceAppModule", "2-initialize-example-serviceapp.sql");

    public Task RunWorkerAppInitializeAsync()
        => RunScriptAsync("WorkerAppModule", "2-initialize-example-workerapp.sql");

    public Task RunWebAppInitializeAsync(string moduleFolder, string scriptName)
        => RunScriptAsync(moduleFolder, $"2-initialize-example-{scriptName}.sql");

    /// <summary>The enabled flags of the module, one of its app definitions and its module instance.</summary>
    public async Task<string> ReadEnabledFlagsAsync(string moduleKey, string appKey)
    {
        await using var conn = new SqlConnection(ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand(
            @"
SELECT CONCAT(m.IsEnabled, a.IsEnabled, mi.IsEnabled)
FROM omp.Modules m
INNER JOIN omp.Apps a ON a.ModuleId = m.ModuleId
INNER JOIN omp.ModuleInstances mi ON mi.ModuleId = m.ModuleId
WHERE m.ModuleKey = @moduleKey
  AND a.AppKey = @appKey;",
            conn);
        cmd.Parameters.AddWithValue("@moduleKey", moduleKey);
        cmd.Parameters.AddWithValue("@appKey", appKey);
        return Assert.IsType<string>(await cmd.ExecuteScalarAsync());
    }

    public async Task<bool> ReadWorkerDefinitionEnabledAsync()
    {
        await using var conn = new SqlConnection(ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand(
            @"
SELECT d.IsEnabled
FROM omp.AppWorkerDefinitions d
INNER JOIN omp.Apps a ON a.AppId = d.AppId
WHERE a.AppKey = N'example_workerapp_worker';",
            conn);
        return Assert.IsType<bool>(await cmd.ExecuteScalarAsync());
    }

    public async Task<AppInstanceState> ReadAppInstanceAsync(string appInstanceKey)
    {
        await using var conn = new SqlConnection(ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand(
            "SELECT HostId, ConfigId, IsEnabled, IsAllowed, DesiredState, RoutePath, InstallationName FROM omp.AppInstances WHERE AppInstanceKey = @key;",
            conn);
        cmd.Parameters.AddWithValue("@key", appInstanceKey);
        await using var rdr = await cmd.ExecuteReaderAsync();
        Assert.True(await rdr.ReadAsync(), $"App instance '{appInstanceKey}' was not seeded.");
        return new AppInstanceState(
            rdr.IsDBNull(0) ? null : rdr.GetGuid(0),
            rdr.IsDBNull(1) ? null : rdr.GetInt32(1),
            rdr.GetBoolean(2),
            rdr.GetBoolean(3),
            rdr.GetByte(4),
            rdr.IsDBNull(5) ? null : rdr.GetString(5),
            rdr.IsDBNull(6) ? null : rdr.GetString(6));
    }

    public async Task<WorkerInstanceState> ReadWorkerInstanceAsync()
    {
        await using var conn = new SqlConnection(ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand(
            @"
SELECT HostId, ConfigurationJson, IsEnabled, IsAllowed, DesiredState
FROM omp.WorkerInstances
WHERE WorkerInstanceKey = N'example_workerapp_worker_default';",
            conn);
        await using var rdr = await cmd.ExecuteReaderAsync();
        Assert.True(await rdr.ReadAsync(), "The example worker instance was not seeded.");
        return new WorkerInstanceState(
            rdr.IsDBNull(0) ? null : rdr.GetGuid(0),
            rdr.IsDBNull(1) ? null : rdr.GetString(1),
            rdr.GetBoolean(2),
            rdr.GetBoolean(3),
            rdr.GetByte(4));
    }

    public async Task ExecuteAsync(string sql, params SqlParameter[] parameters)
    {
        await using var conn = new SqlConnection(ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.AddRange(parameters);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task RunScriptAsync(string moduleFolder, string fileName)
    {
        var script = OmpRepositoryFiles.ReadRepositoryTextFile("examples", moduleFolder, "Sql", fileName);

        // One connection for the whole file: the scripts set session options in the first batch.
        await using var conn = new SqlConnection(ConnectionString);
        await conn.OpenAsync();
        foreach (var batch in Regex.Split(script, @"^\s*GO\s*$", RegexOptions.Multiline)
                     .Where(static batch => !string.IsNullOrWhiteSpace(batch)))
        {
            await using var cmd = new SqlCommand(batch, conn);
            await cmd.ExecuteNonQueryAsync();
        }
    }
}

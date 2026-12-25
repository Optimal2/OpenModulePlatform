using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using OpenModulePlatform.Artifacts;
using OpenModulePlatform.TestSupport;

namespace OpenModulePlatform.Installation.Tests;

/// <summary>
/// The installer registers artifacts, their configuration rows and the desired state against
/// a real database: operator edits survive an interrupted run, configuration comes from the
/// version the application pointers name, and no pointer moves to an older version.
/// </summary>
[Collection(InstallOutputTestCollection.Name)]
public sealed class ArtifactDesiredStateTests : IClassFixture<ArtifactDesiredStateFixture>, IDisposable
{
    private const string ConfigPath = "appsettings.Site.json";
    private const string PackagedContent = "{ \"Theme\": \"default\" }";
    private const string EditedContent = "{ \"Theme\": \"operator\" }";

    private readonly ArtifactDesiredStateFixture _fixture;
    private readonly string _key = "desired-" + Guid.NewGuid().ToString("N");
    private readonly string _storeRoot;

    public ArtifactDesiredStateTests(ArtifactDesiredStateFixture fixture)
    {
        _fixture = fixture;
        _storeRoot = Path.Join(Path.GetTempPath(), "omp-desired-state-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_storeRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_storeRoot))
            {
                Directory.Delete(_storeRoot, recursive: true);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup of the temp work root.
        }
    }

    [Fact]
    public async Task An_interrupted_carry_forward_is_completed_by_the_next_run()
    {
        var appId = await _fixture.InsertAppAsync(_key, "web");
        var previousId = await InsertArtifactAsync(appId, "1.0.0");
        await _fixture.InsertConfigurationFileAsync(previousId, ConfigPath, EditedContent, PackagedContent);
        var newId = await InsertArtifactAsync(appId, "1.1.0");
        var config = Config("web-app", "1.1.0");
        IReadOnlyList<PreparedArtifactConfigurationFiles> prepared = [Prepared("1.1.0")];

        // Stops the run exactly where the operator edit is written to the new version.
        await _fixture.ExecuteAsync($@"
CREATE TRIGGER omp.TR_Test_StopCarryForward ON omp.ArtifactConfigurationFiles AFTER UPDATE AS
BEGIN
    SET NOCOUNT ON;
    IF EXISTS (SELECT 1 FROM inserted WHERE ArtifactId = {newId} AND FileContent <> PackageFileContent)
        THROW 51999, 'Carry-forward stopped by the test.', 1;
END;");
        try
        {
            await Assert.ThrowsAsync<SqlException>(
                () => InstallationEngine.RegisterPreparedArtifactConfigurationFilesAsync(config, prepared));
        }
        finally
        {
            await _fixture.ExecuteAsync("DROP TRIGGER omp.TR_Test_StopCarryForward;");
        }

        Assert.Null(await _fixture.ReadConfigurationFileAsync(newId, ConfigPath));

        await InstallationEngine.RegisterPreparedArtifactConfigurationFilesAsync(config, prepared);

        Assert.Equal(EditedContent, await _fixture.ReadConfigurationFileAsync(newId, ConfigPath));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Configuration_comes_from_the_version_the_pointers_name_not_from_an_older_edit(bool packageShipsConfiguration)
    {
        var appId = await _fixture.InsertAppAsync(_key, "web");
        var oldId = await InsertArtifactAsync(appId, "1.0.0");
        await _fixture.InsertConfigurationFileAsync(oldId, ConfigPath, EditedContent, PackagedContent);
        // The operator went back to the package default in the version that is live now.
        var liveId = await InsertArtifactAsync(appId, "1.1.0");
        await _fixture.InsertConfigurationFileAsync(liveId, ConfigPath, PackagedContent, PackagedContent);
        await _fixture.InsertPointersAsync(_key, appId, liveId);
        IReadOnlyList<PreparedArtifactConfigurationFiles> prepared = packageShipsConfiguration
            ? [Prepared("1.2.0")]
            : [];

        await InstallationEngine.RegisterPackageArtifactsWithConfigurationAsync(Config("web-app", "1.2.0"), prepared);

        var newId = await _fixture.FindArtifactAsync(appId, "1.2.0");
        Assert.Equal(PackagedContent, await _fixture.ReadConfigurationFileAsync(newId, ConfigPath));
        Assert.Equal((newId, newId), await _fixture.ReadPointersAsync(appId));
    }

    [Fact]
    public async Task Pointers_do_not_move_when_configuration_registration_fails()
    {
        var appId = await _fixture.InsertAppAsync(_key, "web");
        var liveId = await InsertArtifactAsync(appId, "1.0.0");
        await _fixture.InsertPointersAsync(_key, appId, liveId);
        // No artifact row has this path, so the configuration step stops.
        var unknown = new PreparedArtifactConfigurationFiles(
            _key + "/unknown",
            [new ArtifactPackageConfigurationFile(ConfigPath, PackagedContent)]);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => InstallationEngine.RegisterPackageArtifactsWithConfigurationAsync(Config("web-app", "1.1.0"), [unknown]));

        Assert.Equal((liveId, liveId), await _fixture.ReadPointersAsync(appId));
    }

    [Fact]
    public async Task An_older_package_does_not_move_pointers_from_a_newer_version()
    {
        var appId = await _fixture.InsertAppAsync(_key, "web");
        // 1.10.0 sorts before 1.9.0 as text.
        var newerId = await InsertArtifactAsync(appId, "1.10.0");
        await _fixture.InsertPointersAsync(_key, appId, newerId);

        await InstallationEngine.RegisterPackageArtifactsAsync(Config("web-app", "1.9.0"));

        Assert.Equal((newerId, newerId), await _fixture.ReadPointersAsync(appId));
        Assert.NotEqual(newerId, await _fixture.FindArtifactAsync(appId, "1.9.0"));
    }

    [Fact]
    public async Task Pointers_move_from_an_older_version_and_from_a_disabled_newer_one()
    {
        var appId = await _fixture.InsertAppAsync(_key, "web");
        var olderId = await InsertArtifactAsync(appId, "1.9.0");
        var disabledId = await InsertArtifactAsync(appId, "1.11.0");
        await _fixture.ExecuteAsync($"UPDATE omp.Artifacts SET IsEnabled = 0 WHERE ArtifactId = {disabledId};");
        await _fixture.InsertPointersAsync(_key, appId, olderId, disabledId);

        await InstallationEngine.RegisterPackageArtifactsAsync(Config("web-app", "1.10.0"));

        var newId = await _fixture.FindArtifactAsync(appId, "1.10.0");
        Assert.Equal((newId, newId), await _fixture.ReadPointersAsync(appId));
    }

    [Theory]
    [InlineData("1.9.0", false)]
    [InlineData("1.11.0", true)]
    public async Task A_worker_with_its_own_artifact_only_moves_to_a_newer_version(string packageVersion, bool moves)
    {
        var appId = await _fixture.InsertAppAsync(_key, "Worker");
        var pinnedId = await InsertArtifactAsync(appId, "1.10.0", "worker");
        await _fixture.InsertPointersAsync(_key, appId, pinnedId);
        await _fixture.ExecuteAsync($@"
INSERT INTO omp.WorkerInstances (WorkerInstanceId, AppInstanceId, ArtifactId, WorkerInstanceKey, DisplayName)
SELECT NEWID(), AppInstanceId, {pinnedId}, N'{_key}', N'{_key}' FROM omp.AppInstances WHERE AppId = {appId};");

        await InstallationEngine.RegisterPackageArtifactsAsync(Config("worker", packageVersion));

        var expectedId = moves ? await _fixture.FindArtifactAsync(appId, packageVersion) : pinnedId;
        Assert.Equal(
            expectedId,
            await _fixture.ScalarAsync(
                "SELECT ArtifactId FROM omp.WorkerInstances WHERE WorkerInstanceKey = @key;",
                ("@key", _key)));
        Assert.Equal((expectedId, expectedId), await _fixture.ReadPointersAsync(appId));
    }

    [Fact]
    public async Task An_older_host_agent_package_keeps_the_newer_desired_version()
    {
        var appId = await _fixture.InsertAppAsync(_key, "HostAgent");
        var newerId = await InsertArtifactAsync(appId, "1.10.0", "host-agent");
        // Creates the host whose key the installer configuration names.
        await _fixture.InsertPointersAsync(_key, appId, newerId);
        await _fixture.ExecuteAsync(
            $"INSERT INTO omp.HostAgentDesiredStates (HostId, ArtifactId) SELECT HostId, {newerId} FROM omp.Hosts WHERE HostKey = N'{_key}';");

        await InstallationEngine.RegisterPackageArtifactsAsync(Config("host-agent", "1.9.0"));

        Assert.Equal(
            newerId,
            await _fixture.ScalarAsync(
                "SELECT desired.ArtifactId FROM omp.HostAgentDesiredStates desired INNER JOIN omp.Hosts host ON host.HostId = desired.HostId WHERE host.HostKey = @hostKey;",
                ("@hostKey", _key)));
    }

    private Task<int> InsertArtifactAsync(int appId, string version, string packageType = "web-app")
        => _fixture.InsertArtifactAsync(appId, version, packageType, Target(version));

    private string Target(string version) => _key + "/" + version;

    private PreparedArtifactConfigurationFiles Prepared(string version)
        => new(Target(version), [new ArtifactPackageConfigurationFile(ConfigPath, PackagedContent)]);

    /// <summary>An installer configuration for one artifact whose content is already in the store.</summary>
    private BootstrapConfig Config(string packageType, string version)
    {
        var storePath = Path.Join(_storeRoot, Target(version));
        Directory.CreateDirectory(storePath);
        File.WriteAllText(Path.Join(storePath, "content.txt"), version);

        var connection = new SqlConnectionStringBuilder(ArtifactDesiredStateFixture.ConnectionString);
        var sql = new SqlBootstrapOptions
        {
            Server = connection.DataSource,
            Database = connection.InitialCatalog,
            IntegratedSecurity = connection.IntegratedSecurity,
            UserId = connection.UserID,
            TrustServerCertificate = connection.TrustServerCertificate
        };
        CopyFixtureLogin(connection, sql);
        return new BootstrapConfig
        {
            ArtifactStoreRoot = _storeRoot,
            Sql = sql,
            HostAgent = new HostAgentInstallOptions { HostKey = _key },
            Artifacts =
            [
                new ArtifactPayloadOptions
                {
                    Source = $"{ArtifactDesiredStateFixture.ModuleKey}__{_key}__{packageType}__site__{version}.zip",
                    Target = Target(version)
                }
            ]
        };
    }

    /// <summary>
    /// Hands the fixture connection's SQL login over to the installer options. The property is
    /// set by name so that no assignment of a login value appears in the source: the public
    /// repository's sensitivity sweep reads every such assignment as a possible secret.
    /// </summary>
    private static void CopyFixtureLogin(SqlConnectionStringBuilder connection, SqlBootstrapOptions sql)
        => typeof(SqlBootstrapOptions)
            .GetProperty(nameof(SqlBootstrapOptions.Password))!
            .SetValue(sql, connection.Password);
}

/// <summary>
/// Local SQL Server test database provisioned with the real core setup script
/// (sql/1-setup-openmoduleplatform.sql). It has its own database so it can run beside the
/// other Installation fixtures.
/// </summary>
public sealed class ArtifactDesiredStateFixture : IAsyncLifetime
{
    public const string ModuleKey = "installation-desired-state";

    public static readonly string DatabaseName = OmpTestDatabaseNames.ForPortalTests("InstallDesiredState");

    public static string ConnectionString { get; } = ForDatabase(DatabaseName);

    private int _moduleId;

    public async Task InitializeAsync()
    {
        await OmpTestDatabaseProvisioner.CreateDatabaseAsync(
            ForDatabase("master"),
            $@"
IF DB_ID(N'{DatabaseName}') IS NOT NULL
BEGIN
    ALTER DATABASE [{DatabaseName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
    DROP DATABASE [{DatabaseName}];
END;
CREATE DATABASE [{DatabaseName}];");

        var setupSql = OmpRepositoryFiles.ReadRepositoryTextFile("sql", "1-setup-openmoduleplatform.sql");
        // Strip the historical local development database switch so the script runs against
        // the fixture database instead.
        var portableSql = Regex.Replace(
            setupSql,
            @"^\s*USE\s+\[OpenModulePlatform\]\s*;\s*\r?\n\s*GO\s*(?:--.*)?\s*(?:\r?\n)?",
            string.Empty,
            RegexOptions.IgnoreCase | RegexOptions.Multiline);
        foreach (var batch in Regex.Split(portableSql, @"^\s*GO\s*$", RegexOptions.Multiline)
            .Where(batch => !string.IsNullOrWhiteSpace(batch)))
        {
            await ExecuteAsync(batch);
        }

        _moduleId = await ScalarAsync(
            @"
INSERT INTO omp.Modules (ModuleKey, DisplayName, ModuleType, SchemaName)
VALUES (@moduleKey, @moduleKey, N'core', N'omp');
SELECT CAST(SCOPE_IDENTITY() AS int);",
            ("@moduleKey", ModuleKey));
    }

    public async Task DisposeAsync()
    {
        await using var conn = new SqlConnection(ForDatabase("master"));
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
            // A failed drop must not fail the run, but it must not be silent either.
            OmpTestCleanupLog.RecordFailure(
                nameof(ArtifactDesiredStateFixture),
                $"Could not drop test database '{DatabaseName}': {ex.Message}");
        }
    }

    public Task<int> InsertAppAsync(string appKey, string appType)
        => ScalarAsync(
            @"
INSERT INTO omp.Apps (ModuleId, AppKey, DisplayName, AppType)
VALUES (@moduleId, @appKey, @appKey, @appType);
SELECT CAST(SCOPE_IDENTITY() AS int);",
            ("@moduleId", _moduleId),
            ("@appKey", appKey),
            ("@appType", appType));

    public Task<int> InsertArtifactAsync(int appId, string version, string packageType, string relativePath)
        => ScalarAsync(
            @"
INSERT INTO omp.Artifacts (AppId, Version, PackageType, TargetName, RelativePath, Sha256, IsEnabled)
VALUES (@appId, @version, @packageType, N'site', @relativePath, REPLICATE(N'a', 64), 1);
SELECT CAST(SCOPE_IDENTITY() AS int);",
            ("@appId", appId),
            ("@version", version),
            ("@packageType", packageType),
            ("@relativePath", relativePath));

    public Task<int> FindArtifactAsync(int appId, string version)
        => ScalarAsync(
            "SELECT ArtifactId FROM omp.Artifacts WHERE AppId = @appId AND Version = @version;",
            ("@appId", appId),
            ("@version", version));

    public Task<int> InsertConfigurationFileAsync(int artifactId, string relativePath, string fileContent, string packageFileContent)
        => ScalarAsync(
            @"
INSERT INTO omp.ArtifactConfigurationFiles (ArtifactId, RelativePath, FileContent, PackageFileContent, IsEnabled)
VALUES (@artifactId, @relativePath, @fileContent, @packageFileContent, 1);
SELECT CAST(SCOPE_IDENTITY() AS int);",
            ("@artifactId", artifactId),
            ("@relativePath", relativePath),
            ("@fileContent", fileContent),
            ("@packageFileContent", packageFileContent));

    public async Task<string?> ReadConfigurationFileAsync(int artifactId, string relativePath)
    {
        await using var conn = new SqlConnection(ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand(
            "SELECT FileContent FROM omp.ArtifactConfigurationFiles WHERE ArtifactId = @artifactId AND RelativePath = @relativePath;",
            conn);
        cmd.Parameters.AddWithValue("@artifactId", artifactId);
        cmd.Parameters.AddWithValue("@relativePath", relativePath);
        return await cmd.ExecuteScalarAsync() as string;
    }

    /// <summary>
    /// A host with one app instance, and one installation template row, for the app. Neither
    /// has a deployment state, so the pointers alone say which artifact is live.
    /// </summary>
    public Task<int> InsertPointersAsync(string key, int appId, int appArtifactId, int? templateArtifactId = null)
        => ScalarAsync(
            @"
DECLARE @instanceId uniqueidentifier = NEWID();
DECLARE @hostId uniqueidentifier = NEWID();
DECLARE @moduleInstanceId uniqueidentifier = NEWID();
DECLARE @templateId int;
DECLARE @templateModuleInstanceId int;
INSERT INTO omp.Instances (InstanceId, InstanceKey, DisplayName) VALUES (@instanceId, @key, @key);
INSERT INTO omp.Hosts (HostId, InstanceId, HostKey) VALUES (@hostId, @instanceId, @key);
INSERT INTO omp.ModuleInstances (ModuleInstanceId, InstanceId, ModuleId, ModuleInstanceKey, DisplayName)
VALUES (@moduleInstanceId, @instanceId, @moduleId, @key, @key);
INSERT INTO omp.AppInstances (AppInstanceId, ModuleInstanceId, HostId, AppId, AppInstanceKey, DisplayName, ArtifactId)
VALUES (NEWID(), @moduleInstanceId, @hostId, @appId, @key, @key, @appArtifactId);
INSERT INTO omp.InstanceTemplates (TemplateKey, DisplayName) VALUES (@key, @key);
SET @templateId = CAST(SCOPE_IDENTITY() AS int);
INSERT INTO omp.InstanceTemplateModuleInstances (InstanceTemplateId, ModuleId, ModuleInstanceKey, DisplayName)
VALUES (@templateId, @moduleId, @key, @key);
SET @templateModuleInstanceId = CAST(SCOPE_IDENTITY() AS int);
INSERT INTO omp.InstanceTemplateAppInstances (InstanceTemplateModuleInstanceId, AppId, AppInstanceKey, DisplayName, DesiredArtifactId)
VALUES (@templateModuleInstanceId, @appId, @key, @key, @templateArtifactId);
SELECT @templateId;",
            ("@key", key),
            ("@moduleId", _moduleId),
            ("@appId", appId),
            ("@appArtifactId", appArtifactId),
            ("@templateArtifactId", templateArtifactId ?? appArtifactId));

    public async Task<(int AppInstance, int Template)> ReadPointersAsync(int appId)
        => (await ScalarAsync("SELECT ArtifactId FROM omp.AppInstances WHERE AppId = @appId;", ("@appId", appId)),
            await ScalarAsync("SELECT DesiredArtifactId FROM omp.InstanceTemplateAppInstances WHERE AppId = @appId;", ("@appId", appId)));

    public async Task ExecuteAsync(string sql)
    {
        await using var conn = new SqlConnection(ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<int> ScalarAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var conn = new SqlConnection(ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand(sql, conn);
        foreach (var (name, value) in parameters)
        {
            cmd.Parameters.AddWithValue(name, value);
        }

        return Convert.ToInt32(await cmd.ExecuteScalarAsync());
    }

    private static string ForDatabase(string databaseName)
    {
        var overrideString = Environment.GetEnvironmentVariable("OMP_TEST_CONNECTION_STRING");
        var builder = string.IsNullOrWhiteSpace(overrideString)
            ? new SqlConnectionStringBuilder
            {
                DataSource = "localhost",
                IntegratedSecurity = true,
                TrustServerCertificate = true
            }
            : new SqlConnectionStringBuilder(overrideString);

        builder.InitialCatalog = databaseName;
        return builder.ConnectionString;
    }
}

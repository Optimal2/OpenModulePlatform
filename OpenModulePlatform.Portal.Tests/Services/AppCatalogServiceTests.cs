using Microsoft.AspNetCore.Http;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using OpenModulePlatform.Portal.Models;
using OpenModulePlatform.Portal.Services;
using OpenModulePlatform.TestSupport;
using OpenModulePlatform.Web.Shared.Services;

namespace OpenModulePlatform.Portal.Tests.Services;

public sealed class AppCatalogServiceTests : IClassFixture<AppCatalogTestFixture>
{
    private readonly AppCatalogTestFixture _fixture;

    public AppCatalogServiceTests(AppCatalogTestFixture fixture)
    {
        _fixture = fixture;
    }

    [Theory]
    [InlineData("omp.Modules", "ModuleKey")]
    [InlineData("omp.ModuleInstances", "ModuleInstanceKey")]
    [InlineData("omp.AppInstances", "AppInstanceKey")]
    public async Task FilterByPermissions_WhenOneLevelIsDisabled_LeavesOnlyThatAppOut(string table, string keyColumn)
    {
        var key = "catalog_" + keyColumn.ToLowerInvariant();
        var otherKey = key + "_other";
        var appInstanceId = await _fixture.AddWebAppAsync(key, routePath: key);
        var otherAppInstanceId = await _fixture.AddWebAppAsync(otherKey, routePath: otherKey);
        var catalog = new AppCatalogService(_fixture.CreateConnectionFactory());

        var before = await LoadAccessibleAppsAsync(catalog);
        Assert.Contains(before, app => app.AppInstanceId == appInstanceId);

        await _fixture.SetEnabledAsync(table, keyColumn, key, isEnabled: false);
        var disabled = await LoadAccessibleAppsAsync(catalog);
        Assert.DoesNotContain(disabled, app => app.AppInstanceId == appInstanceId);
        Assert.Contains(disabled, app => app.AppInstanceId == otherAppInstanceId);

        await _fixture.SetEnabledAsync(table, keyColumn, key, isEnabled: true);
        var enabledAgain = await LoadAccessibleAppsAsync(catalog);
        Assert.Contains(enabledAgain, app => app.AppInstanceId == appInstanceId);
    }

    [WindowsTheory]
    [InlineData("omp.Modules", "ModuleKey")]
    [InlineData("omp.ModuleInstances", "ModuleInstanceKey")]
    public async Task LinkResolver_WhenTheModuleIsDisabled_HidesAppLinksAndPathsUnderItsRoute(string table, string keyColumn)
    {
        var key = "links_" + keyColumn.ToLowerInvariant();
        var appInstanceId = await _fixture.AddWebAppAsync(key, routePath: key);
        var appLink = PortalEntryService.BuildAppEntryKey(appInstanceId);
        var pageLink = $"/{key}/page";

        var before = await CreateLinkResolverAsync();
        Assert.True(before.Resolve(appLink).IsVisible);
        Assert.True(before.Resolve(pageLink).IsVisible);

        await _fixture.SetEnabledAsync(table, keyColumn, key, isEnabled: false);
        var disabled = await CreateLinkResolverAsync();
        Assert.False(disabled.Resolve(appLink).IsVisible);
        Assert.False(disabled.Resolve(pageLink).IsVisible);

        // Anonymous development mode skips the permissions, not the switch.
        var anonymous = await CreateLinkResolverAsync(allowAll: true);
        Assert.False(anonymous.Resolve(appLink).IsVisible);
    }

    [WindowsFact]
    public async Task LinkResolver_WhenAnEnabledAppHasTakenOverTheRoute_KeepsPathsUnderItVisible()
    {
        const string route = "shared_route";
        await _fixture.AddWebAppAsync("takeover_1_old", route);
        await _fixture.AddWebAppAsync("takeover_2_new", route);
        await _fixture.SetEnabledAsync("omp.Modules", "ModuleKey", "takeover_1_old", isEnabled: false);

        var resolver = await CreateLinkResolverAsync();

        Assert.True(resolver.Resolve($"/{route}/page").IsVisible);
    }

    private static async Task<IReadOnlyList<PortalAppEntry>> LoadAccessibleAppsAsync(AppCatalogService catalog)
        => catalog.FilterByPermissions(
            await catalog.GetEnabledWebAppsAsync(CancellationToken.None),
            new HashSet<string>());

    private async Task<PortalEntryService.PortalLinkResolver> CreateLinkResolverAsync(bool allowAll = false)
    {
        var db = _fixture.CreateConnectionFactory();
        var entries = new PortalEntryService(db, new AppCatalogService(db));
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Scheme = "https";
        httpContext.Request.Host = new HostString("portal.example.test");
        return await entries.CreateLinkResolverAsync(
            httpContext.Request,
            new HashSet<string>(),
            allowAll,
            CancellationToken.None);
    }
}

public sealed class AppCatalogTestFixture : IAsyncLifetime
{
    private static readonly string DatabaseName = OmpTestDatabaseNames.ForPortalTests("AppCatalog");

    private readonly string _connectionString = TestSqlConnection.ForDatabase(DatabaseName);

    public SqlConnectionFactory CreateConnectionFactory()
        => new(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:OmpDb"] = _connectionString })
            .Build());

    public async Task InitializeAsync()
    {
        var master = new SqlConnectionStringBuilder(_connectionString) { InitialCatalog = "master" };
        await OmpTestDatabaseProvisioner.CreateDatabaseAsync(
            master.ConnectionString,
            $"IF DB_ID(N'{DatabaseName}') IS NULL CREATE DATABASE [{DatabaseName}];");
        await CoreSetupScript.ApplyAsync(_connectionString);
    }

    /// <summary>Adds an enabled module, module instance and web app instance that share one key.</summary>
    public async Task<Guid> AddWebAppAsync(string key, string routePath)
    {
        var appInstanceId = Guid.NewGuid();
        await using var conn = new SqlConnection(_connectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand(
            """
            DECLARE @instanceId uniqueidentifier = NEWID();
            DECLARE @moduleInstanceId uniqueidentifier = NEWID();
            DECLARE @moduleId int;
            DECLARE @appId int;

            INSERT INTO omp.Instances (InstanceId, InstanceKey, DisplayName) VALUES (@instanceId, @key, @key);
            INSERT INTO omp.Modules (ModuleKey, DisplayName, ModuleType, SchemaName) VALUES (@key, @key, N'WebModule', N'omp_' + @key);
            SELECT @moduleId = ModuleId FROM omp.Modules WHERE ModuleKey = @key;
            INSERT INTO omp.ModuleInstances (ModuleInstanceId, InstanceId, ModuleId, ModuleInstanceKey, DisplayName)
            VALUES (@moduleInstanceId, @instanceId, @moduleId, @key, @key);
            INSERT INTO omp.Apps (ModuleId, AppKey, DisplayName, AppType) VALUES (@moduleId, @key, @key, N'WebApp');
            SELECT @appId = AppId FROM omp.Apps WHERE ModuleId = @moduleId AND AppKey = @key;
            INSERT INTO omp.AppInstances (AppInstanceId, ModuleInstanceId, AppId, AppInstanceKey, DisplayName, RoutePath)
            VALUES (@appInstanceId, @moduleInstanceId, @appId, @key, @key, @routePath);
            """,
            conn);
        cmd.Parameters.AddWithValue("@key", key);
        cmd.Parameters.AddWithValue("@appInstanceId", appInstanceId);
        cmd.Parameters.AddWithValue("@routePath", routePath);
        await cmd.ExecuteNonQueryAsync();
        return appInstanceId;
    }

    public async Task SetEnabledAsync(string table, string keyColumn, string key, bool isEnabled)
    {
        await using var conn = new SqlConnection(_connectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand($"UPDATE {table} SET IsEnabled = @enabled WHERE {keyColumn} = @key;", conn);
        cmd.Parameters.AddWithValue("@enabled", isEnabled);
        cmd.Parameters.AddWithValue("@key", key);
        Assert.Equal(1, await cmd.ExecuteNonQueryAsync());
    }

    public async Task DisposeAsync()
    {
        var master = new SqlConnectionStringBuilder(_connectionString) { InitialCatalog = "master" };
        try
        {
            await using var conn = new SqlConnection(master.ConnectionString);
            await conn.OpenAsync();
            await using var cmd = new SqlCommand(
                $"ALTER DATABASE [{DatabaseName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{DatabaseName}];",
                conn);
            await cmd.ExecuteNonQueryAsync();
        }
        catch (Exception ex) when (ex is SqlException or InvalidOperationException)
        {
            OmpTestCleanupLog.RecordFailure(
                nameof(AppCatalogServiceTests),
                $"Could not drop test database '{DatabaseName}': {ex.Message}");
        }
    }
}

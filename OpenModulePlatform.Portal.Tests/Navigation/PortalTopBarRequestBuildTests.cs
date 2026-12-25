using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OpenModulePlatform.EventPublisher;
using OpenModulePlatform.Portal.Tests.Services;
using OpenModulePlatform.TestSupport;
using OpenModulePlatform.Web.Shared.Localization;
using OpenModulePlatform.Web.Shared.Navigation;
using OpenModulePlatform.Web.Shared.Notifications;
using OpenModulePlatform.Web.Shared.Options;
using OpenModulePlatform.Web.Shared.Runtime;
using OpenModulePlatform.Web.Shared.Security;
using OpenModulePlatform.Web.Shared.Services;
using OpenModulePlatform.Web.Shared.Telemetry;

namespace OpenModulePlatform.Portal.Tests.Navigation;

public sealed class PortalTopBarRequestBuildTests : IClassFixture<PortalTopBarRequestBuildTestFixture>
{
    private readonly PortalTopBarRequestBuildTestFixture _fixture;

    public PortalTopBarRequestBuildTests(PortalTopBarRequestBuildTestFixture fixture)
    {
        _fixture = fixture;
    }

    [WindowsFact]
    public async Task CreateAsync_WhenPortalRunsAtRoot_ShowsExternalAndPortalLinksButNotAdminPages()
    {
        var model = await BuildAsync("/", _ => { });

        Assert.Equal(
            ["External admin", "External wiki", "Notifications"],
            model.NavigationGroups.Select(group => group.Title).Order(StringComparer.Ordinal).ToList());
    }

    [WindowsTheory]
    [InlineData("/", "")]
    [InlineData("/portal", "/portal")]
    public async Task CreateAsync_WhenBuiltInAModuleApp_PointsPushAtThePortal(
        string portalBaseUrl,
        string expectedPrefix)
    {
        var model = await BuildAsync(portalBaseUrl, request => request.PathBase = "/content");

        Assert.Equal(expectedPrefix + TopBarNotificationHub.Path, model.NotificationPushUrl);
    }

    [Theory]
    [InlineData("GET", "?ompTokenExpired=1", 1)]
    [InlineData("GET", "?selectedKey=7", 0)]
    [InlineData("POST", "?ompTokenExpired=1", 0)]
    public async Task CreateAsync_WhenReloadedAfterRejectedForm_WarnsThatNothingWasSaved(
        string method,
        string query,
        int expectedWarnings)
    {
        var model = await BuildAsync("/", request =>
        {
            request.Method = method;
            request.QueryString = new QueryString(query);
        });

        Assert.Equal(expectedWarnings, model.Banners.Count);
        Assert.All(model.Banners, banner =>
        {
            Assert.Equal(BannerService.LevelWarning, banner.Level);
            Assert.NotEmpty(banner.Title);
            Assert.NotEmpty(banner.Content);
        });
    }

    private async Task<PortalTopBarModel> BuildAsync(string portalBaseUrl, Action<HttpRequest> configureRequest)
    {
        await using var provider = CreateServices();
        await using var scope = provider.CreateAsyncScope();

        var user = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.Name, "portal-user")],
            authenticationType: "test"));
        var httpContext = new DefaultHttpContext { User = user };
        httpContext.Request.Method = HttpMethods.Get;
        httpContext.Request.Scheme = "https";
        httpContext.Request.Host = new HostString("portal.example.test");
        httpContext.Items["OMP.RbacService.RoleContext"] = new UserRoleContext
        {
            EffectivePermissions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        };
        configureRequest(httpContext.Request);
        scope.ServiceProvider.GetRequiredService<IHttpContextAccessor>().HttpContext = httpContext;

        return await scope.ServiceProvider.GetRequiredService<PortalTopBarService>().CreateAsync(
            new WebAppOptions
            {
                DefaultCulture = "en-US",
                SupportedCultures = ["en-US"],
                PortalTopBar = new PortalTopBarOptions { Enabled = true, PortalBaseUrl = portalBaseUrl },
                TopBarPolling = new TopBarPollingOptions { Enabled = false }
            },
            httpContext.Request,
            user,
            CancellationToken.None);
    }

    private ServiceProvider CreateServices()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:OmpDb"] = _fixture.ConnectionString
            })
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddLocalization(options => options.ResourcesPath = "Resources");
        services.AddMemoryCache();
        services.AddHttpContextAccessor();
        services.Configure<OmpAuthOptions>(_ => { });
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton<SqlConnectionFactory>();
        services.AddScoped<OmpConfigurationService>();
        services.AddScoped<RbacService>();
        services.AddScoped<OmpBrandingService>();
        services.AddScoped<CultureSelectionService>();
        services.AddSingleton<ITopBarNotificationStatePublisher, NoOpTopBarNotificationStatePublisher>();
        services.AddSingleton<IPushEventPublisher, NoOpPushEventPublisher>();
        services.AddScoped<NotificationService>();
        services.AddScoped<MessageService>();
        services.AddScoped<BannerService>();
        services.AddSingleton(new OmpPerformanceTelemetryOptions { Enabled = false });
        services.AddSingleton<OmpPerformanceTelemetry>();
        services.AddSingleton<IOmpRuntimeAdvisorySource>(
            new PortalTopBarRuntimeAdvisoryTests.StubRuntimeAdvisorySource(
                () => OmpRuntimeAdvisory.Compare(new Version(10, 0, 15), "10.0.15")));
        services.AddScoped<PortalTopBarService>();
        return services.BuildServiceProvider();
    }

    private sealed class NoOpPushEventPublisher : IPushEventPublisher
    {
        public Task<long> PublishAsync(PushEvent pushEvent, CancellationToken ct) => Task.FromResult(0L);
    }

    private sealed class NoOpTopBarNotificationStatePublisher : ITopBarNotificationStatePublisher
    {
        public Task NotifyChangedAsync(int userId, CancellationToken ct) => Task.CompletedTask;

        public Task NotifyChangedAsync(int userId, int? unreadCount, CancellationToken ct) => Task.CompletedTask;
    }
}

public sealed class PortalTopBarRequestBuildTestFixture : IAsyncLifetime
{
    public static readonly string DatabaseName = OmpTestDatabaseNames.ForPortalTests("TopBarRequestBuild");

    public string ConnectionString { get; } = TestSqlConnection.ForDatabase(DatabaseName);

    public async Task InitializeAsync()
    {
        var master = new SqlConnectionStringBuilder(ConnectionString) { InitialCatalog = "master" };
        await OmpTestDatabaseProvisioner.CreateDatabaseAsync(
            master.ConnectionString,
            $"IF DB_ID(N'{DatabaseName}') IS NULL CREATE DATABASE [{DatabaseName}];");
        await CoreSetupScript.ApplyAsync(ConnectionString);
        await ExecuteAsync("IF SCHEMA_ID(N'omp_portal') IS NULL EXEC(N'CREATE SCHEMA omp_portal');");
        await ExecuteAsync(
            """
            DROP TABLE IF EXISTS omp_portal.portal_entries;
            CREATE TABLE omp_portal.portal_entries (
                portal_entry_id int IDENTITY PRIMARY KEY,
                parent_entry_id int NULL,
                entry_key nvarchar(200) NOT NULL UNIQUE,
                display_name nvarchar(200) NOT NULL,
                description nvarchar(1000) NULL,
                target_url nvarchar(600) NULL,
                target_entry_key nvarchar(200) NULL,
                source_app_instance_id uniqueidentifier NULL,
                is_enabled bit NOT NULL DEFAULT 1,
                default_sort_order int NOT NULL DEFAULT 0);
            INSERT INTO omp_portal.portal_entries (entry_key, display_name, target_url)
            VALUES (N'external-wiki', N'External wiki', N'https://intranet.example.test/wiki'),
                   (N'external-admin', N'External admin', N'https://intranet.example.test/admin'),
                   (N'notifications', N'Notifications', N'/notifications'),
                   (N'local-admin', N'Local admin', N'/admin/users'),
                   (N'absolute-admin', N'Absolute admin', N'https://portal.example.test/admin/users');
            """);
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    public async Task DisposeAsync()
    {
        var master = new SqlConnectionStringBuilder(ConnectionString) { InitialCatalog = "master" };
        try
        {
            await using var connection = new SqlConnection(master.ConnectionString);
            await connection.OpenAsync();
            await using var command = new SqlCommand(
                $"ALTER DATABASE [{DatabaseName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{DatabaseName}];",
                connection);
            await command.ExecuteNonQueryAsync();
        }
        catch (Exception ex) when (ex is SqlException or InvalidOperationException)
        {
            OmpTestCleanupLog.RecordFailure(
                nameof(PortalTopBarRequestBuildTests),
                $"Could not drop test database '{DatabaseName}': {ex.Message}");
        }
    }
}

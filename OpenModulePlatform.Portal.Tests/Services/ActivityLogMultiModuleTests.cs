using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using OpenModulePlatform.Portal.Services;
using OpenModulePlatform.TestSupport;
using OpenModulePlatform.Web.Shared.ActivityLog;
using OpenModulePlatform.Web.Shared.Services;

namespace OpenModulePlatform.Portal.Tests.Services;

/// <summary>
/// The activity log viewer reads every module's table in one query. These tests
/// run it against two module schemas, as in a standard installation.
/// </summary>
public sealed class ActivityLogMultiModuleTests : IClassFixture<ActivityLogMultiModuleTestFixture>
{
    private readonly ActivityLogMultiModuleTestFixture _fixture;

    public ActivityLogMultiModuleTests(ActivityLogMultiModuleTestFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task SearchActivityLogAsync_WhenTwoModulesHaveATable_MergesEntriesNewestFirst()
    {
        var (repo, modules) = await LoadAsync();

        var rows = await repo.SearchActivityLogAsync(modules, new ActivityLogFilter(), CancellationToken.None);

        Assert.Equal(["beta 4", "alpha 3", "beta 2", "alpha 1"], Summaries(rows));
        Assert.Equal(
            ["multi_beta", "multi_alpha", "multi_beta", "multi_alpha"],
            rows.Select(row => row.ModuleKey));
        Assert.Equal("Multi beta", rows[0].ModuleDisplayName);
    }

    [Fact]
    public async Task SearchActivityLogAsync_WhenTakeIsSmallerThanTheUnion_KeepsTheNewestAcrossModules()
    {
        var (repo, modules) = await LoadAsync();

        var newest = await repo.SearchActivityLogAsync(modules, new ActivityLogFilter { Take = 1 }, CancellationToken.None);
        var newestThree = await repo.SearchActivityLogAsync(modules, new ActivityLogFilter { Take = 3 }, CancellationToken.None);

        Assert.Equal(["beta 4"], Summaries(newest));
        Assert.Equal(["beta 4", "alpha 3", "beta 2"], Summaries(newestThree));
    }

    [Fact]
    public async Task SearchActivityLogAsync_WhenFiltered_AppliesTheFilterToEveryModule()
    {
        var (repo, modules) = await LoadAsync();

        var byPeriod = await repo.SearchActivityLogAsync(
            modules,
            new ActivityLogFilter
            {
                FromUtc = ActivityLogMultiModuleTestFixture.FirstEntryUtc.AddMinutes(1),
                ToUtc = ActivityLogMultiModuleTestFixture.FirstEntryUtc.AddMinutes(3)
            },
            CancellationToken.None);
        var byText = await repo.SearchActivityLogAsync(modules, new ActivityLogFilter { Text = "alpha" }, CancellationToken.None);
        var byModule = await repo.SearchActivityLogAsync(modules, new ActivityLogFilter { ModuleKeys = ["multi_beta"] }, CancellationToken.None);

        Assert.Equal(["alpha 3", "beta 2"], Summaries(byPeriod));
        Assert.Equal(["alpha 3", "alpha 1"], Summaries(byText));
        Assert.Equal(["beta 4", "beta 2"], Summaries(byModule));
    }

    private async Task<(OmpAdminRepository Repo, IReadOnlyList<ActivityLogModule> Modules)> LoadAsync()
    {
        var repo = new OmpAdminRepository(_fixture.CreateConnectionFactory());
        var modules = await repo.GetActivityLogModulesAsync(CancellationToken.None);
        Assert.Equal(2, modules.Count);
        return (repo, modules);
    }

    private static IEnumerable<string?> Summaries(IEnumerable<ActivityLogRow> rows)
        => rows.Select(row => ActivityLogJson.TryParse(row.Entry)?.Summary);
}

public sealed class ActivityLogMultiModuleTestFixture : IAsyncLifetime
{
    public static readonly DateTime FirstEntryUtc = new(2026, 1, 15, 12, 0, 0, DateTimeKind.Utc);

    private static readonly string DatabaseName = OmpTestDatabaseNames.ForPortalTests("ActivityLogMultiModule");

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

        await using var conn = new SqlConnection(_connectionString);
        await conn.OpenAsync();
        await AddModuleAsync(conn, "multi_alpha", "Multi alpha", "omp_multi_alpha");
        await AddModuleAsync(conn, "multi_beta", "Multi beta", "omp_multi_beta");
        await AddEntryAsync(conn, "omp_multi_alpha", 0, "alpha 1");
        await AddEntryAsync(conn, "omp_multi_beta", 1, "beta 2");
        await AddEntryAsync(conn, "omp_multi_alpha", 2, "alpha 3");
        await AddEntryAsync(conn, "omp_multi_beta", 3, "beta 4");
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
                nameof(ActivityLogMultiModuleTests),
                $"Could not drop test database '{DatabaseName}': {ex.Message}");
        }
    }

    private static async Task AddModuleAsync(SqlConnection conn, string moduleKey, string displayName, string schemaName)
    {
        await using (var schema = new SqlCommand($"EXEC(N'CREATE SCHEMA [{schemaName}]');", conn))
        {
            await schema.ExecuteNonQueryAsync();
        }

        await using (var table = new SqlCommand(ActivityLogSql.CreateTableStatement(schemaName), conn))
        {
            await table.ExecuteNonQueryAsync();
        }

        await using var module = new SqlCommand(
            "INSERT INTO omp.Modules (ModuleKey, DisplayName, ModuleType, SchemaName, IsEnabled) VALUES (@key, @name, N'module', @schema, 1);",
            conn);
        module.Parameters.AddWithValue("@key", moduleKey);
        module.Parameters.AddWithValue("@name", displayName);
        module.Parameters.AddWithValue("@schema", schemaName);
        await module.ExecuteNonQueryAsync();
    }

    private static async Task AddEntryAsync(SqlConnection conn, string schemaName, int minute, string summary)
    {
        await using var cmd = new SqlCommand(
            $"INSERT INTO [{schemaName}].[{ActivityLogSql.TableName}] (LoggedUtc, OmpUserId, Entry) VALUES (@logged, NULL, @entry);",
            conn);
        cmd.Parameters.AddWithValue("@logged", FirstEntryUtc.AddMinutes(minute));
        cmd.Parameters.AddWithValue("@entry", $$"""{"v":1,"event":"test.entry","summary":"{{summary}}"}""");
        await cmd.ExecuteNonQueryAsync();
    }
}

using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using OpenModulePlatform.TestSupport;
using System.Text.RegularExpressions;
using PortalSqlConnectionFactory = OpenModulePlatform.Web.Shared.Services.SqlConnectionFactory;

namespace OpenModulePlatform.Portal.Tests.Services;

/// <summary>
/// A local test database built by the real core and Portal setup scripts. Each
/// fixture passes its own suffix, so two test classes never share a database.
/// </summary>
public abstract class PortalScriptsTestDatabase : IAsyncLifetime
{
    private readonly string _databaseName;

    protected PortalScriptsTestDatabase(string suffix)
    {
        _databaseName = OmpTestDatabaseNames.ForPortalTests(suffix);
        ConnectionString = TestSqlConnection.ForDatabase(_databaseName);
    }

    public string ConnectionString { get; }

    public PortalSqlConnectionFactory CreateConnectionFactory()
        => new(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:OmpDb"] = ConnectionString })
            .Build());

    public async Task InitializeAsync()
    {
        await OmpTestDatabaseProvisioner.CreateDatabaseAsync(
            MasterConnectionString(),
            $"IF DB_ID(N'{_databaseName}') IS NULL CREATE DATABASE [{_databaseName}];");
        await CoreSetupScript.ApplyAsync(ConnectionString);
        await RunPortalScriptAsync("1-setup-omp-portal.sql");
    }

    public async Task RunPortalScriptAsync(string fileName)
    {
        var script = Regex.Replace(
            OmpRepositoryFiles.ReadRepositoryTextFile("OpenModulePlatform.Portal", "sql", fileName),
            @"^\s*USE\s+\[OpenModulePlatform\]\s*;\s*\r?\n\s*GO\s*(?:--.*)?\s*(?:\r?\n)?",
            string.Empty,
            RegexOptions.IgnoreCase | RegexOptions.Multiline);

        await using var conn = await OpenAsync();
        foreach (var batch in Regex.Split(script, @"^\s*GO\s*$", RegexOptions.Multiline).Where(b => !string.IsNullOrWhiteSpace(b)))
        {
            await using var cmd = new SqlCommand(batch, conn);
            await cmd.ExecuteNonQueryAsync();
        }
    }

    public async Task ExecuteAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var conn = await OpenAsync();
        await using var cmd = CreateCommand(sql, conn, parameters);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<T> ScalarAsync<T>(string sql, params (string Name, object Value)[] parameters)
    {
        await using var conn = await OpenAsync();
        await using var cmd = CreateCommand(sql, conn, parameters);
        return Assert.IsType<T>(await cmd.ExecuteScalarAsync());
    }

    public async Task<IReadOnlyList<string>> ReadStringsAsync(string sql, params (string Name, object Value)[] parameters)
    {
        var rows = new List<string>();
        await using var conn = await OpenAsync();
        await using var cmd = CreateCommand(sql, conn, parameters);
        await using var rdr = await cmd.ExecuteReaderAsync();
        while (await rdr.ReadAsync())
        {
            rows.Add(rdr.GetString(0));
        }

        return rows;
    }

    public async Task DisposeAsync()
    {
        try
        {
            await using var conn = new SqlConnection(MasterConnectionString());
            await conn.OpenAsync();
            await using var cmd = new SqlCommand(
                $"ALTER DATABASE [{_databaseName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{_databaseName}];",
                conn);
            await cmd.ExecuteNonQueryAsync();
        }
        catch (Exception ex) when (ex is SqlException or InvalidOperationException)
        {
            OmpTestCleanupLog.RecordFailure(
                GetType().Name,
                $"Could not drop test database '{_databaseName}': {ex.Message}");
        }
    }

    private static SqlCommand CreateCommand(string sql, SqlConnection conn, (string Name, object Value)[] parameters)
    {
        var cmd = new SqlCommand(sql, conn);
        foreach (var (name, value) in parameters)
        {
            cmd.Parameters.AddWithValue(name, value);
        }

        return cmd;
    }

    private string MasterConnectionString()
        => new SqlConnectionStringBuilder(ConnectionString) { InitialCatalog = "master" }.ConnectionString;

    private async Task<SqlConnection> OpenAsync()
        => await OwnedConnectionOpening.OpenAsync(new SqlConnection(ConnectionString));
}

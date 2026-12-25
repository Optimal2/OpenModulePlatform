using System.Globalization;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using OpenModulePlatform.TestSupport;
using PortalSqlConnectionFactory = OpenModulePlatform.Web.Shared.Services.SqlConnectionFactory;

namespace OpenModulePlatform.Portal.Tests.Services;

/// <summary>
/// Local SQL Server test database provisioned with the real core setup script. Test classes run
/// in parallel, so each one derives its own fixture with its own database name suffix.
/// </summary>
public abstract class CoreSchemaTestDatabase : IAsyncLifetime
{
    private readonly string _databaseName;

    protected CoreSchemaTestDatabase(string databaseNameSuffix)
    {
        // Per-process name (pid + start time) so concurrent test hosts never share a
        // database; stale copies from crashed runs are swept by the provisioner.
        _databaseName = OmpTestDatabaseNames.ForPortalTests(databaseNameSuffix);
        ConnectionString = TestSqlConnection.ForDatabase(_databaseName);
    }

    public string ConnectionString { get; }

    public async Task InitializeAsync()
    {
        var master = new SqlConnectionStringBuilder(ConnectionString) { InitialCatalog = "master" };
        await OmpTestDatabaseProvisioner.CreateDatabaseAsync(
            master.ConnectionString,
            $"IF DB_ID(N'{_databaseName}') IS NULL CREATE DATABASE [{_databaseName}];");
        await CoreSetupScript.ApplyAsync(ConnectionString);
    }

    public async Task DisposeAsync()
    {
        var master = new SqlConnectionStringBuilder(ConnectionString) { InitialCatalog = "master" };
        await using var conn = new SqlConnection(master.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand(
            $"ALTER DATABASE [{_databaseName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{_databaseName}];",
            conn);
        try
        {
            await cmd.ExecuteNonQueryAsync();
        }
        catch (SqlException ex)
        {
            // A failed drop must not fail the run, but it must not be silent either:
            // the shared log is what CI turns into a warning about the leaked database.
            OmpTestCleanupLog.RecordFailure(
                GetType().Name,
                $"Could not drop test database '{_databaseName}': {ex.Message}");
        }
    }

    public async Task ExecuteAsync(string sql, params (string Name, object? Value)[] parameters)
    {
        await using var conn = new SqlConnection(ConnectionString);
        await conn.OpenAsync();
        await using var cmd = CreateCommand(conn, sql, parameters);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<T> ScalarAsync<T>(string sql, params (string Name, object? Value)[] parameters)
    {
        await using var conn = new SqlConnection(ConnectionString);
        await conn.OpenAsync();
        await using var cmd = CreateCommand(conn, sql, parameters);
        return (T)Convert.ChangeType((await cmd.ExecuteScalarAsync())!, typeof(T), CultureInfo.InvariantCulture);
    }

    private protected PortalSqlConnectionFactory CreateConnectionFactory()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:OmpDb"] = ConnectionString
            })
            .Build();
        return new PortalSqlConnectionFactory(configuration);
    }

    private static SqlCommand CreateCommand(
        SqlConnection conn,
        string sql,
        (string Name, object? Value)[] parameters)
    {
        var cmd = new SqlCommand(sql, conn);
        foreach (var (name, value) in parameters)
        {
            cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        return cmd;
    }
}

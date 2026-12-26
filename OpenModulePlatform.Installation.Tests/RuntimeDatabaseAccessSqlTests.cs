using Microsoft.Data.SqlClient;
using OpenModulePlatform.TestSupport;

namespace OpenModulePlatform.Installation.Tests;

/// <summary>
/// Runs the installer's runtime-access batches against a real SQL Server. Logins are
/// server-wide, so each scenario is created in a transaction that is always rolled back.
/// </summary>
public sealed class RuntimeDatabaseAccessSqlTests : IAsyncLifetime
{
    private readonly string _databaseName = "OmpRuntimeAccess_" + Guid.NewGuid().ToString("N");
    private readonly string _login = "OmpAccess_" + Guid.NewGuid().ToString("N");

    public Task InitializeAsync() =>
        OmpTestDatabaseProvisioner.CreateDatabaseAsync(ConnectionString("master"), $"CREATE DATABASE [{_databaseName}];");

    public async Task DisposeAsync()
    {
        await using var connection = new SqlConnection(ConnectionString("master"));
        await connection.OpenAsync();
        await using var command = new SqlCommand($"ALTER DATABASE [{_databaseName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{_databaseName}];", connection);
        await command.ExecuteNonQueryAsync();
    }

    [Theory]
    // The login that owns the database is dbo there: CREATE USER fails with 15063 and dbo cannot join a role.
    [InlineData("ALTER AUTHORIZATION ON DATABASE::[{db}] TO [{login}];", true, "dbo", 0)]
    [InlineData("CREATE USER [Renamed] FOR LOGIN [{login}];", true, "Renamed", 2)]
    [InlineData("", false, "{login}", 2)]
    public async Task Ensure_KeepsExistingUserAndCreatesMissingOne(string setup, bool existsBefore, string expectedUser, int expectedRoles)
    {
        await using var connection = new SqlConnection(ConnectionString(_databaseName));
        await connection.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        await ScalarAsync(connection, transaction, Expand(
            "CREATE LOGIN [{login}] WITH PASSWORD = '" + Guid.NewGuid().ToString("N") + "aA1!', CHECK_POLICY = OFF; " + setup));

        Assert.Equal(existsBefore, await ProbeUserExistsAsync(connection, transaction));
        // Twice: a repeated installation must be a no-op.
        Assert.Equal(1, await ScalarAsync(connection, transaction, InstallationEngine.EnsureReaderWriterBatchSql));
        Assert.Equal(1, await ScalarAsync(connection, transaction, InstallationEngine.EnsureReaderWriterBatchSql));
        Assert.True(await ProbeUserExistsAsync(connection, transaction));

        Assert.Equal(Expand(expectedUser), await ScalarAsync(connection, transaction,
            "SELECT name FROM sys.database_principals WHERE sid = SUSER_SID(@runtime_user_name);"));
        Assert.Equal(expectedRoles, await ScalarAsync(connection, transaction, """
            SELECT COUNT(*)
            FROM sys.database_role_members m
            JOIN sys.database_principals r ON r.principal_id = m.role_principal_id
            JOIN sys.database_principals u ON u.principal_id = m.member_principal_id
            WHERE u.sid = SUSER_SID(@runtime_user_name) AND r.name IN (N'db_datareader', N'db_datawriter');
            """));
    }

    private string Expand(string text) => text
        .Replace("{login}", _login, StringComparison.Ordinal)
        .Replace("{db}", _databaseName, StringComparison.Ordinal);

    private async Task<bool> ProbeUserExistsAsync(SqlConnection connection, SqlTransaction transaction)
    {
        await using var command = new SqlCommand(InstallationEngine.ProbeRuntimeAccountBatchSql, connection, transaction);
        command.Parameters.AddWithValue("@runtime_user_name", _login);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return !reader.IsDBNull(3);
    }

    private async Task<object?> ScalarAsync(SqlConnection connection, SqlTransaction transaction, string sql)
    {
        await using var command = new SqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("@runtime_user_name", _login);
        return await command.ExecuteScalarAsync();
    }

    private static string ConnectionString(string databaseName)
    {
        var configured = Environment.GetEnvironmentVariable("OMP_TEST_CONNECTION_STRING");
        var builder = string.IsNullOrWhiteSpace(configured)
            ? new SqlConnectionStringBuilder { DataSource = "localhost", IntegratedSecurity = true, TrustServerCertificate = true }
            : new SqlConnectionStringBuilder(configured);
        builder.InitialCatalog = databaseName;
        return builder.ConnectionString;
    }
}

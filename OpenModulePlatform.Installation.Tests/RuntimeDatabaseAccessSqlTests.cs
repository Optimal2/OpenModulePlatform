using Microsoft.Data.SqlClient;
using OpenModulePlatform.TestSupport;

namespace OpenModulePlatform.Installation.Tests;

public sealed class RuntimeDatabaseAccessSqlTests : IAsyncLifetime
{
    private readonly string _databaseName = "OmpRuntimeAccess_" + Guid.NewGuid().ToString("N");
    private string _login = null!;
    private bool _created;

    public async Task InitializeAsync()
    {
        await using var connection = new SqlConnection(ConnectionString("master"));
        try
        {
            await connection.OpenAsync();
        }
        catch (SqlException) when (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OMP_TEST_CONNECTION_STRING")))
        {
            return;
        }
        await OmpTestDatabaseProvisioner.CreateDatabaseAsync(ConnectionString("master"), $"CREATE DATABASE [{_databaseName}];");
        _created = true;
    }

    public async Task DisposeAsync()
    {
        if (!_created) return;
        await using var connection = new SqlConnection(ConnectionString("master"));
        await connection.OpenAsync();
        await using var command = new SqlCommand($"ALTER DATABASE [{_databaseName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{_databaseName}];", connection);
        await command.ExecuteNonQueryAsync();
    }

    [SkippableTheory]
    // The login that owns the database is dbo there: CREATE USER fails with 15063 and dbo cannot join a role.
    [InlineData("", true, "dbo", 0)]
    [InlineData("CREATE USER [Renamed] FOR LOGIN [{login}];", true, "Renamed", 2)]
    [InlineData("", false, "{login}", 2)]
    public async Task Ensure_KeepsExistingUserAndCreatesMissingOne(string setup, bool existsBefore, string expectedUser, int expectedRoles)
    {
        Skip.If(!_created, "Local SQL Server unavailable.");
        await using var connection = new SqlConnection(ConnectionString(_databaseName));
        await connection.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        var query = expectedUser == "dbo" ? "SELECT SUSER_SNAME();" : """
            SELECT TOP (1) p.name FROM sys.server_principals p
            WHERE p.type IN ('S','U') AND p.name NOT LIKE '##%'
              AND IS_SRVROLEMEMBER('sysadmin', p.name) = 0
              AND NOT EXISTS (SELECT 1 FROM sys.database_principals d WHERE d.sid = p.sid)
            ORDER BY p.type, p.principal_id;
            """;
        await using var candidate = new SqlCommand(query, connection, transaction);
        var login = await candidate.ExecuteScalarAsync() as string;
        Skip.If(login is null, "No existing unmapped non-sysadmin login.");
        _login = login!;
        if (setup.Length > 0)
            await ScalarAsync(connection, transaction, setup.Replace("{login}", _login.Replace("]", "]]")));

        Assert.Equal(existsBefore, await ProbeUserExistsAsync(connection, transaction));
        // Twice: a repeated installation must be a no-op.
        Assert.Equal(1, await ScalarAsync(connection, transaction, InstallationEngine.EnsureReaderWriterBatchSql));
        Assert.Equal(1, await ScalarAsync(connection, transaction, InstallationEngine.EnsureReaderWriterBatchSql));
        Assert.True(await ProbeUserExistsAsync(connection, transaction));

        Assert.Equal(expectedUser.Replace("{login}", _login), await ScalarAsync(connection, transaction,
            "SELECT name FROM sys.database_principals WHERE sid = SUSER_SID(@runtime_user_name);"));
        Assert.Equal(expectedRoles, await ScalarAsync(connection, transaction, """
            SELECT COUNT(*)
            FROM sys.database_role_members m
            JOIN sys.database_principals r ON r.principal_id = m.role_principal_id
            JOIN sys.database_principals u ON u.principal_id = m.member_principal_id
            WHERE u.sid = SUSER_SID(@runtime_user_name) AND r.name IN (N'db_datareader', N'db_datawriter');
            """));
    }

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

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
        string? login;
        if (expectedUser == "dbo")
        {
            await using var owner = new SqlCommand("SELECT SUSER_SNAME();", connection);
            login = await owner.ExecuteScalarAsync() as string;
        }
        else
        {
            login = await OmpTestSqlLogins.FindUnmappedLoginAsync(connection, sysadmin: false);
        }

        Skip.If(login is null, "No usable unmapped non-sysadmin login.");
        _login = login!;
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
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

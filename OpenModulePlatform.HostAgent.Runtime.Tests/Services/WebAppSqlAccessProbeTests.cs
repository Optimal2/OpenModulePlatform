using Microsoft.Data.SqlClient;
using OpenModulePlatform.HostAgent.Runtime.Services;

namespace OpenModulePlatform.HostAgent.Runtime.Tests.Services;

/// <summary>
/// Runs <see cref="WebAppSqlAccessCheck.ProbeSql"/> against a real SQL Server. Logins are
/// server-wide, so each scenario is created in a transaction that is always rolled back.
/// </summary>
public sealed class WebAppSqlAccessProbeTests : IAsyncLifetime
{
    private readonly string _databaseName = "OmpSqlAccessProbe_" + Guid.NewGuid().ToString("N");
    private readonly string _login = "OmpProbe_" + Guid.NewGuid().ToString("N");
    private string _connectionString = null!;

    public async Task InitializeAsync()
    {
        var builder = new SqlConnectionStringBuilder(OmpHostArtifactRepositoryTestDatabase.GetBaseConnectionString());
        await OmpTestDatabaseProvisioner.CreateDatabaseAsync(builder.ConnectionString, $"CREATE DATABASE [{_databaseName}];");
        builder.InitialCatalog = _databaseName;
        _connectionString = builder.ConnectionString;
    }

    public async Task DisposeAsync()
    {
        await using var connection = new SqlConnection(OmpHostArtifactRepositoryTestDatabase.GetBaseConnectionString());
        await connection.OpenAsync();
        await using var command = new SqlCommand($"ALTER DATABASE [{_databaseName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{_databaseName}];", connection);
        await command.ExecuteNonQueryAsync();
    }

    [Theory]
    // The login that owns the database is dbo there and has no user of its own name.
    [InlineData("ALTER AUTHORIZATION ON DATABASE::[{db}] TO [{login}];", true, true, true, "dbo")]
    [InlineData("ALTER SERVER ROLE sysadmin ADD MEMBER [{login}];", true, true, true, "dbo")]
    [InlineData("CREATE USER [{login}] FOR LOGIN [{login}]; ALTER ROLE db_owner ADD MEMBER [{login}];", true, true, true, "{login}")]
    [InlineData("CREATE USER [Renamed] FOR LOGIN [{login}]; ALTER ROLE db_datareader ADD MEMBER [Renamed]; ALTER ROLE db_datawriter ADD MEMBER [Renamed];", true, true, true, "Renamed")]
    [InlineData("CREATE USER [{login}] FOR LOGIN [{login}]; ALTER ROLE db_datareader ADD MEMBER [{login}];", true, true, false, "{login}")]
    [InlineData("CREATE USER [{login}] FOR LOGIN [{login}];", true, false, false, "{login}")]
    [InlineData("", false, false, false, null)]
    public async Task ProbeSql_ReportsEffectiveAccess(string setup, bool userExists, bool isReader, bool isWriter, string? user)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        var sql = ("CREATE LOGIN [{login}] WITH PASSWORD = '" + Guid.NewGuid().ToString("N") + "aA1!', CHECK_POLICY = OFF; " + setup)
            .Replace("{login}", _login, StringComparison.Ordinal)
            .Replace("{db}", _databaseName, StringComparison.Ordinal);
        await using (var arrange = new SqlCommand(sql, connection, transaction))
        {
            await arrange.ExecuteNonQueryAsync();
        }

        await using var probe = new SqlCommand(WebAppSqlAccessCheck.ProbeSql, connection, transaction);
        probe.Parameters.AddWithValue("@runtime_user_name", _login);
        await using var reader = await probe.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());

        Assert.False(reader.IsDBNull(1));
        Assert.Equal(userExists, !reader.IsDBNull(3));
        Assert.Equal(isReader, reader.GetInt32(4) == 1);
        Assert.Equal(isWriter, reader.GetInt32(5) == 1);
        Assert.Equal(user?.Replace("{login}", _login, StringComparison.Ordinal), reader.IsDBNull(6) ? null : reader.GetString(6));
    }
}

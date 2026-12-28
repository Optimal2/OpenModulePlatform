using Microsoft.Data.SqlClient;
using OpenModulePlatform.HostAgent.Runtime.Services;

namespace OpenModulePlatform.HostAgent.Runtime.Tests.Services;

public sealed class SqlRuntimeAccountAccessRuleSqlTests
{
    [SkippableFact]
    public async Task Database_creator_maps_to_dbo()
    {
        await WithDatabaseAsync(async connection =>
        {
            var owner = (string)(await ScalarAsync(connection, "SELECT SUSER_SNAME();"))!;
            await ProbeAsync(connection, owner, "dbo", WebAppSqlAccessState.Ok);
        });
    }

    [SkippableFact]
    public async Task Sysadmin_without_explicit_user_has_access()
    {
        await WithDatabaseAsync(async connection =>
        {
            var admin = await FindLoginAsync(connection, 1);
            await ProbeAsync(connection, admin, null, WebAppSqlAccessState.Ok);
        });
    }

    [SkippableFact]
    public async Task Missing_then_renamed_user_requires_owner_or_both_roles()
    {
        await WithDatabaseAsync(async connection =>
        {
            var login = await FindLoginAsync(connection, 0);
            await ProbeAsync(connection, login, null, WebAppSqlAccessState.UserMissing);
            await ScalarAsync(connection, $"CREATE USER [MappedUser] FOR LOGIN [{login.Replace("]", "]]", StringComparison.Ordinal)}];");
            await ScalarAsync(connection, "ALTER ROLE db_owner ADD MEMBER [MappedUser];");
            await ProbeAsync(connection, login, "MappedUser", WebAppSqlAccessState.Ok);
            await ScalarAsync(connection, "ALTER ROLE db_owner DROP MEMBER [MappedUser]; ALTER ROLE db_datareader ADD MEMBER [MappedUser];");
            await ProbeAsync(connection, login, "MappedUser", WebAppSqlAccessState.RoleMissing);
            await ScalarAsync(connection, "ALTER ROLE db_datawriter ADD MEMBER [MappedUser];");
            await ProbeAsync(connection, login, "MappedUser", WebAppSqlAccessState.Ok);
        });
    }

    internal static async Task<string> FindLoginAsync(SqlConnection connection, int admin)
    {
        var login = await ScalarAsync(connection, $"""
            SELECT TOP (1) p.name FROM sys.server_principals p
            WHERE p.type IN ('S','U') AND p.name NOT LIKE '##%'
              AND IS_SRVROLEMEMBER('sysadmin', p.name) = {admin}
              AND NOT EXISTS (SELECT 1 FROM sys.database_principals d WHERE d.sid = p.sid)
            ORDER BY p.type, p.principal_id;
            """);
        Skip.If(login is null, $"No existing unmapped login with sysadmin membership = {admin}.");
        return (string)login!;
    }

    private static async Task ProbeAsync(SqlConnection connection, string account, string? user, WebAppSqlAccessState expected)
    {
        await using var command = new SqlCommand(WebAppSqlAccessCheck.ProbeSql, connection);
        command.Parameters.AddWithValue("@runtime_user_name", account);
        await using var row = await command.ExecuteReaderAsync();
        Assert.True(await row.ReadAsync());
        var server = row.GetInt32(0) == 1;
        var database = row.GetInt32(2) == 1;
        var finding = WebAppSqlAccessCheck.Classify(new(account, server, server ? !row.IsDBNull(1) : null,
            database, database ? !row.IsDBNull(3) : null, row.GetInt32(4) == 1, row.GetInt32(5) == 1,
            SidResolves: server ? row.GetInt32(7) == 1 : null,
            SqlServerIsLocal: row.IsDBNull(8) ? null : string.Equals(row.GetString(8), Environment.MachineName, StringComparison.OrdinalIgnoreCase)));
        Assert.Equal(expected, finding.State);
        Assert.Equal(user, row.IsDBNull(6) ? null : row.GetString(6));
    }

    private static async Task<object?> ScalarAsync(SqlConnection connection, string sql)
    {
        await using var command = new SqlCommand(sql, connection);
        return await command.ExecuteScalarAsync();
    }

    internal static async Task WithDatabaseAsync(Func<SqlConnection, Task> test)
    {
        var builder = new SqlConnectionStringBuilder(OmpHostArtifactRepositoryTestDatabase.GetBaseConnectionString())
        {
            InitialCatalog = "master", Pooling = false
        };
        await using var connection = new SqlConnection(builder.ConnectionString);
        try
        {
            await connection.OpenAsync();
        }
        catch (SqlException) when (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OMP_TEST_CONNECTION_STRING")))
        {
            Skip.If(true, "Local SQL Server unavailable.");
            return;
        }

        var name = "OmpAccess_" + Guid.NewGuid().ToString("N");
        await ScalarAsync(connection, $"CREATE DATABASE [{name}];");
        try
        {
            connection.ChangeDatabase(name);
            await test(connection);
        }
        finally
        {
            connection.ChangeDatabase("master");
            await ScalarAsync(connection, $"DROP DATABASE [{name}];");
        }
    }
}

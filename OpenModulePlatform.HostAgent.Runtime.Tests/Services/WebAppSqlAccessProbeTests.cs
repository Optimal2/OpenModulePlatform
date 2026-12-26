using Microsoft.Data.SqlClient;
using OpenModulePlatform.HostAgent.Runtime.Services;

namespace OpenModulePlatform.HostAgent.Runtime.Tests.Services;

public sealed class WebAppSqlAccessProbeTests
{
    [SkippableTheory]
    [InlineData("owner", true, true, true, "dbo")]
    [InlineData("sysadmin", true, true, true, "dbo")]
    [InlineData("CREATE USER [{login}] FOR LOGIN [{login}]; ALTER ROLE db_owner ADD MEMBER [{login}];", true, true, true, "{login}")]
    [InlineData("CREATE USER [Renamed] FOR LOGIN [{login}]; ALTER ROLE db_datareader ADD MEMBER [Renamed]; ALTER ROLE db_datawriter ADD MEMBER [Renamed];", true, true, true, "Renamed")]
    [InlineData("CREATE USER [{login}] FOR LOGIN [{login}]; ALTER ROLE db_datareader ADD MEMBER [{login}];", true, true, false, "{login}")]
    [InlineData("CREATE USER [{login}] FOR LOGIN [{login}];", true, false, false, "{login}")]
    [InlineData("", false, false, false, null)]
    public async Task ProbeSql_ReportsEffectiveAccess(string setup, bool userExists, bool isReader, bool isWriter, string? user)
    {
        await SqlRuntimeAccountAccessRuleSqlTests.WithDatabaseAsync(async connection =>
        {
            var login = setup == "owner"
                ? (string)(await new SqlCommand("SELECT SUSER_SNAME();", connection).ExecuteScalarAsync())!
                : await SqlRuntimeAccountAccessRuleSqlTests.FindLoginAsync(connection, setup == "sysadmin" ? 1 : 0);
            await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
            if (setup.StartsWith("CREATE USER", StringComparison.Ordinal))
            {
                var sql = setup.Replace("{login}", login.Replace("]", "]]"), StringComparison.Ordinal);
                await using var arrange = new SqlCommand(sql, connection, transaction);
                await arrange.ExecuteNonQueryAsync();
            }

            await using var probe = new SqlCommand(WebAppSqlAccessCheck.ProbeSql, connection, transaction);
            probe.Parameters.AddWithValue("@runtime_user_name", login);
            await using var reader = await probe.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());

            Assert.False(reader.IsDBNull(1));
            Assert.Equal(userExists, !reader.IsDBNull(3));
            Assert.Equal(isReader, reader.GetInt32(4) == 1);
            Assert.Equal(isWriter, reader.GetInt32(5) == 1);
            Assert.Equal(user?.Replace("{login}", login, StringComparison.Ordinal), reader.IsDBNull(3) ? null : reader.GetString(3));
            var mapping = setup == "sysadmin" ? null : user?.Replace("{login}", login, StringComparison.Ordinal);
            Assert.Equal(mapping, reader.IsDBNull(6) ? null : reader.GetString(6));
        });
    }
}

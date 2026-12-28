using Microsoft.Data.SqlClient;

namespace OpenModulePlatform.TestSupport;

/// <summary>Finds existing logins that database access tests can map to a user.</summary>
internal static class OmpTestSqlLogins
{
    private const int WindowsAccountNotReadable = 15404;

    /// <summary>
    /// Returns the first login that has no user in the current database, or null.
    /// SQL Server can create a user for a login whose Windows account it cannot look up,
    /// such as a removed app pool or its own service account, but IS_ROLEMEMBER then
    /// fails with error 15404. Such logins are passed over. Call this before starting a
    /// transaction, because error 15404 rolls the whole transaction back.
    /// </summary>
    public static async Task<string?> FindUnmappedLoginAsync(SqlConnection connection, bool sysadmin)
    {
        var candidates = new List<(string Name, bool IsWindows)>();
        await using (var command = new SqlCommand("""
            SELECT p.name, p.type FROM sys.server_principals p
            WHERE p.type IN ('S','U') AND p.name NOT LIKE '##%'
              AND IS_SRVROLEMEMBER('sysadmin', p.name) = @sysadmin
              AND NOT EXISTS (SELECT 1 FROM sys.database_principals d WHERE d.sid = p.sid)
            ORDER BY p.type, p.principal_id;
            """, connection))
        {
            command.Parameters.AddWithValue("@sysadmin", sysadmin ? 1 : 0);
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                candidates.Add((reader.GetString(0), reader.GetString(1).Trim() == "U"));
            }
        }

        foreach (var (name, isWindows) in candidates)
        {
            if (!isWindows || await CanReadRoleMembershipAsync(connection, name))
            {
                return name;
            }
        }

        return null;
    }

    private static async Task<bool> CanReadRoleMembershipAsync(SqlConnection connection, string login)
    {
        var quoted = login.Replace("]", "]]", StringComparison.Ordinal);
        await ExecuteAsync(connection, $"CREATE USER [LoginCandidate] FOR LOGIN [{quoted}];");
        try
        {
            await ExecuteAsync(connection, "SELECT IS_ROLEMEMBER(N'db_owner', N'LoginCandidate');");
            return true;
        }
        catch (SqlException exception) when (exception.Number == WindowsAccountNotReadable)
        {
            return false;
        }
        finally
        {
            await ExecuteAsync(connection, "DROP USER [LoginCandidate];");
        }
    }

    private static async Task ExecuteAsync(SqlConnection connection, string sql)
    {
        await using var command = new SqlCommand(sql, connection);
        await command.ExecuteScalarAsync();
    }
}

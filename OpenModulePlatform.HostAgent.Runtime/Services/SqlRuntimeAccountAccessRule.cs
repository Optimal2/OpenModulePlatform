namespace OpenModulePlatform.HostAgent.Runtime.Services;

/// <summary>Database evidence retained for display when the server login is missing.</summary>
public sealed record SqlDatabaseUserAccess(bool? Exists, string? Name, bool IsReader, bool IsWriter);

/// <summary>Shared runtime access probe and decision for the installer and HostAgent.</summary>
public static class SqlRuntimeAccountAccessRule
{
    public const string ResolveSql = """
        DECLARE @LoginId int = SUSER_ID(@runtime_user_name);
        DECLARE @Sid varbinary(85) = SUSER_SID(@runtime_user_name);
        DECLARE @UserName sysname = (SELECT name FROM sys.database_principals WHERE sid = @Sid);
        DECLARE @ServerVisible int = CASE WHEN HAS_PERMS_BY_NAME(NULL, NULL, 'VIEW ANY DEFINITION') = 1
            OR IS_SRVROLEMEMBER(N'sysadmin') = 1 OR IS_SRVROLEMEMBER(N'securityadmin') = 1 THEN 1 ELSE 0 END;
        DECLARE @DatabaseVisible int = CASE WHEN HAS_PERMS_BY_NAME(NULL, 'DATABASE', 'VIEW DEFINITION') = 1
            OR IS_ROLEMEMBER(N'db_owner') = 1 THEN 1 ELSE 0 END;
        DECLARE @Admin int = IS_SRVROLEMEMBER(N'sysadmin', @runtime_user_name);
        DECLARE @Owner int = IS_ROLEMEMBER(N'db_owner', @UserName);
        DECLARE @Reader int = IS_ROLEMEMBER(N'db_datareader', @UserName);
        DECLARE @Writer int = IS_ROLEMEMBER(N'db_datawriter', @UserName);
        DECLARE @FullAccess int = CASE WHEN @Admin = 1 OR @UserName = N'dbo'
            OR (@UserName IS NOT NULL AND (@Owner = 1 OR (@Reader = 1 AND @Writer = 1)))
            THEN 1 ELSE 0 END;
        """;

    // A sysadmin has an implicit dbo mapping even without a row.
    // The last columns preserve the actual mapping for diagnostics, whether
    // the Windows name resolved to a SID at all, and which machine hosts the
    // SQL Server (to decide if a virtual pool account can have a login).
    // Callers read columns 0-6 by index; the appended columns keep those stable.
    public const string ProbeSql = ResolveSql + """

        SELECT @ServerVisible, @LoginId,
            CASE WHEN @Admin = 1 THEN 1
                 WHEN @Sid IS NULL OR (@UserName IS NOT NULL AND @FullAccess = 0
                      AND (@Reader IS NULL OR @Writer IS NULL OR @Owner IS NULL)) THEN 0
                 ELSE @DatabaseVisible END,
            CASE WHEN @Admin = 1 THEN N'dbo' ELSE @UserName END,
            CASE WHEN @FullAccess = 1 OR @Reader = 1 THEN 1 ELSE 0 END,
            CASE WHEN @FullAccess = 1 OR @Writer = 1 THEN 1 ELSE 0 END,
            @UserName,
            CASE WHEN @Sid IS NOT NULL THEN 1 ELSE 0 END,
            CAST(SERVERPROPERTY('MachineName') AS nvarchar(128));
        """;

    /// <summary>Display only. Never submit these lines to a SQL connection.</summary>
    public static IEnumerable<string> MissingLoginAdvice(string account, SqlDatabaseUserAccess? user,
        string? database = null, bool requiresExecute = false)
    {
        var login = WebAppSqlAccessCheck.QuoteBracket(account);
        yield return $"CREATE LOGIN {login} FROM WINDOWS;";
        if (user?.Exists == true && (user.Name is null || (user.IsReader && user.IsWriter)
            || string.Equals(user.Name, "dbo", StringComparison.OrdinalIgnoreCase)))
            yield break;

        if (database != null)
            yield return $"USE {WebAppSqlAccessCheck.QuoteBracket(database)};";

        if (user?.Exists == true)
        {
            var member = WebAppSqlAccessCheck.QuoteBracket(user.Name!);
            if (!user.IsReader)
                yield return $"ALTER ROLE [db_datareader] ADD MEMBER {member};";
            if (!user.IsWriter)
                yield return $"ALTER ROLE [db_datawriter] ADD MEMBER {member};";
            yield break;
        }

        // Keep grants inside the guard too. An existing SID may have a different name.
        var guard = user?.Exists is null;
        if (guard)
        {
            var literal = account.Replace("'", "''", StringComparison.Ordinal);
            yield return $"IF NOT EXISTS (SELECT 1 FROM sys.database_principals WHERE sid = SUSER_SID(N'{literal}'))";
            yield return "BEGIN";
        }
        var indent = guard ? "    " : "";
        yield return $"{indent}CREATE USER {login} FOR LOGIN {login};";
        yield return $"{indent}ALTER ROLE [db_datareader] ADD MEMBER {login};";
        yield return $"{indent}ALTER ROLE [db_datawriter] ADD MEMBER {login};";
        if (requiresExecute)
            yield return $"{indent}GRANT EXECUTE ON SCHEMA::[omp] TO {login};";
        if (guard)
            yield return "END;";
    }

    public static WebAppSqlAccessState Classify(bool? loginExists, bool? userExists, bool isReader, bool isWriter)
    {
        if (loginExists == false)
            return WebAppSqlAccessState.LoginMissing;
        if (userExists is null)
            return WebAppSqlAccessState.NotReadable;
        if (!userExists.Value)
            return WebAppSqlAccessState.UserMissing;
        return isReader && isWriter ? WebAppSqlAccessState.Ok : WebAppSqlAccessState.RoleMissing;
    }
}

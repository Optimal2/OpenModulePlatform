using OpenModulePlatform.HostAgent.Runtime.Models;

namespace OpenModulePlatform.HostAgent.Runtime.Services;

/// <summary>
/// Outcome of the post-deployment SQL-access check for one web app runtime account.
/// </summary>
/// <remarks>
/// A check that cannot be made (for example the HostAgent SQL account may not read
/// server principals) is <see cref="NotReadable"/>: unmeasured, never "ok" and
/// never "missing". The HostAgent never creates SQL logins and never grants
/// server-level permissions; those stay an administrator decision. The
/// remediation SQL is stored for the Portal to display only, never executed.
/// </remarks>
public enum WebAppSqlAccessState
{
    Ok,
    LoginMissing,
    UserMissing,
    RoleMissing,
    NotReadable,
}

/// <summary>
/// What the database probe observed for one runtime account. A null
/// existence flag means "not readable", which is different from missing:
/// SUSER_ID() and sys.database_principals give no answer both for a missing
/// principal and for a principal the caller cannot see. DatabaseUserName is the
/// user the login is mapped to, which need not carry the login's name.
/// </summary>
public sealed record WebAppSqlAccessObservation(
    string AccountName,
    bool CanSeeServerPrincipals,
    bool? LoginExists,
    bool CanSeeDatabasePrincipals,
    bool? UserExists,
    bool IsReader,
    bool IsWriter,
    string? DatabaseUserName = null);

/// <summary>Classified outcome for one runtime account, for the deployment warning.</summary>
public sealed record WebAppSqlAccessFinding(
    string AccountName,
    WebAppSqlAccessState State,
    string Detail,
    WebAppSqlAccessCause? Cause = null,
    string? DatabaseUserName = null);

// Names are persisted as params[1] for SqlAccess.Unmeasured.
public enum WebAppSqlAccessCause
{
    ServerPrincipalsNotReadable,
    DatabasePrincipalsNotReadable,
    IdentityNotResolved,
    ProbeFailed
}

/// <summary>
/// Pure classification and remediation-text generation for the post-deployment
/// SQL-access check. No SQL is executed here; the caller probes, this unit
/// decides, and the stored warning carries administrator guidance only.
/// </summary>
/// <remarks>
/// Counterpart of WP1 <c>OpenModulePlatform.Installation.RuntimeDatabaseAccessReport</c>
/// (installer/Bootstrapper final summary) and WP2
/// <c>scripts/diagnostics/Get-OmpDeploymentDrift.ps1</c> (drift check): the
/// states, message wording and remediation statements are kept consistent
/// across all three on purpose. Detection only: the deployment itself still
/// succeeds and the finding is appended to LastWarning as a structured line.
/// </remarks>
public static class WebAppSqlAccessCheck
{
    /// <summary>
    /// Read-only probe for one runtime account. Establishes principal
    /// visibility first: SUSER_ID() and sys.database_principals give no answer
    /// both for a missing principal and for one the caller cannot see, so the
    /// HAS_PERMS_BY_NAME / IS_SRVROLEMEMBER / IS_ROLEMEMBER gates decide
    /// whether NULL means "missing" or "unmeasured". Never contains
    /// CREATE LOGIN, CREATE USER, ALTER ROLE or GRANT.
    /// </summary>
    /// <remarks>
    /// The database user is found by SID, because it need not carry the login's
    /// name: the login that owns the database is mapped to dbo, and a sysadmin
    /// login enters every database as dbo. dbo and db_owner members can read and
    /// write everything without the two fixed roles.
    /// </remarks>
    internal const string ProbeSql = @"
DECLARE @user_id int =
    CASE WHEN IS_SRVROLEMEMBER(N'sysadmin', @runtime_user_name) = 1 THEN 1
         ELSE (SELECT MIN(principal_id) FROM sys.database_principals WHERE sid = SUSER_SID(@runtime_user_name)) END;
DECLARE @is_owner bit =
    CASE WHEN @user_id = 1 OR IS_ROLEMEMBER(N'db_owner', USER_NAME(@user_id)) = 1 THEN 1 ELSE 0 END;

SELECT
    CASE WHEN HAS_PERMS_BY_NAME(NULL, NULL, 'VIEW ANY DEFINITION') = 1
          OR IS_SRVROLEMEMBER(N'sysadmin') = 1
          OR IS_SRVROLEMEMBER(N'securityadmin') = 1 THEN 1 ELSE 0 END,
    SUSER_ID(@runtime_user_name),
    CASE WHEN HAS_PERMS_BY_NAME(NULL, 'DATABASE', 'VIEW DEFINITION') = 1
          OR IS_ROLEMEMBER(N'db_owner') = 1 THEN 1 ELSE 0 END,
    @user_id,
    CASE WHEN @is_owner = 1 OR IS_ROLEMEMBER(N'db_datareader', USER_NAME(@user_id)) = 1 THEN 1 ELSE 0 END,
    CASE WHEN @is_owner = 1 OR IS_ROLEMEMBER(N'db_datawriter', USER_NAME(@user_id)) = 1 THEN 1 ELSE 0 END,
    USER_NAME(@user_id);";

    /// <summary>
    /// Maps the pool identity HostAgent configured (or the pool name alone) to
    /// the Windows account the app authenticates with. Returns null when no
    /// checkable account can be resolved: built-in service identities
    /// authenticate as the machine account, which this read-only check does
    /// not resolve, and an unknown pool name leaves nothing to check.
    /// </summary>
    public static string? ResolveSqlAccountName(string? appPoolName, string? identityUserName)
    {
        var user = string.IsNullOrWhiteSpace(identityUserName) ? null : identityUserName.Trim();
        if (user is not null
            && !user.Equals("ApplicationPoolIdentity", StringComparison.OrdinalIgnoreCase)
            && !IsBuiltInServiceIdentity(user))
        {
            return user;
        }

        // ApplicationPoolIdentity (or no configured user at all) means the app runs
        // as the virtual IIS AppPool\<pool> account below. True machine-account
        // identities (LocalSystem/LocalService/NetworkService) authenticate as the
        // machine account instead and have no checkable login.
        if (user is not null
            && IsBuiltInServiceIdentity(user)
            && !user.Equals("ApplicationPoolIdentity", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var pool = string.IsNullOrWhiteSpace(appPoolName) ? null : appPoolName.Trim();
        return pool is null ? null : $@"IIS AppPool\{pool}";
    }

    public static WebAppSqlAccessFinding Classify(WebAppSqlAccessObservation observation)
    {
        if (!observation.CanSeeServerPrincipals || observation.LoginExists is null)
        {
            return new WebAppSqlAccessFinding(
                observation.AccountName,
                WebAppSqlAccessState.NotReadable,
                $"Database access for '{observation.AccountName}' could not be verified: the HostAgent connection "
                    + "cannot read SQL Server principals (VIEW ANY DEFINITION, or membership in sysadmin/securityadmin, "
                    + "is required to tell 'missing' from 'not visible'). Treated as unmeasured, not as ok.",
                WebAppSqlAccessCause.ServerPrincipalsNotReadable);
        }

        if (observation.LoginExists == false)
        {
            return new WebAppSqlAccessFinding(
                observation.AccountName,
                WebAppSqlAccessState.LoginMissing,
                $"No SQL Server login exists for '{observation.AccountName}'. The HostAgent does not create logins.");
        }

        if (!observation.CanSeeDatabasePrincipals || observation.UserExists is null)
        {
            return new WebAppSqlAccessFinding(
                observation.AccountName,
                WebAppSqlAccessState.NotReadable,
                $"The SQL Server login for '{observation.AccountName}' exists, but the database user check "
                    + "could not be read (VIEW DEFINITION on the database, or db_owner, is required to tell "
                    + "'missing' from 'not visible'). Treated as unmeasured, not as ok.",
                WebAppSqlAccessCause.DatabasePrincipalsNotReadable);
        }

        if (observation.UserExists == false)
        {
            return new WebAppSqlAccessFinding(
                observation.AccountName,
                WebAppSqlAccessState.UserMissing,
                $"The SQL Server login for '{observation.AccountName}' exists, but the database has no user for it.");
        }

        if (!observation.IsReader || !observation.IsWriter)
        {
            var missing = new List<string>(2);
            if (!observation.IsReader)
            {
                missing.Add("db_datareader");
            }

            if (!observation.IsWriter)
            {
                missing.Add("db_datawriter");
            }

            return new WebAppSqlAccessFinding(
                observation.AccountName,
                WebAppSqlAccessState.RoleMissing,
                $"'{observation.AccountName}' is missing database role membership ({string.Join(", ", missing)}).",
                DatabaseUserName: observation.DatabaseUserName);
        }

        return new WebAppSqlAccessFinding(
            observation.AccountName,
            WebAppSqlAccessState.Ok,
            $"Database access for '{observation.AccountName}' is in place.");
    }

    /// <summary>
    /// Administrator SQL for one finding. Displayed in the Portal only; no
    /// caller may execute this text. Returns empty when there is nothing an
    /// administrator must run (ok, or unmeasured with no verifiable fact).
    /// </summary>
    public static string BuildRemediationSql(string accountName, WebAppSqlAccessState state, string? databaseUserName = null)
    {
        var login = QuoteBracket(accountName);
        var lines = new List<string>
        {
            $"-- Administrator action for account '{accountName}':",
        };

        switch (state)
        {
            case WebAppSqlAccessState.LoginMissing:
                lines.Add($"CREATE LOGIN {login} FROM WINDOWS;");
                lines.Add($"CREATE USER {login} FOR LOGIN {login};");
                lines.Add($"ALTER ROLE [db_datareader] ADD MEMBER {login};");
                lines.Add($"ALTER ROLE [db_datawriter] ADD MEMBER {login};");
                break;
            case WebAppSqlAccessState.UserMissing:
                lines.Add($"CREATE USER {login} FOR LOGIN {login};");
                lines.Add($"ALTER ROLE [db_datareader] ADD MEMBER {login};");
                lines.Add($"ALTER ROLE [db_datawriter] ADD MEMBER {login};");
                break;
            case WebAppSqlAccessState.RoleMissing:
                var user = QuoteBracket(databaseUserName ?? accountName);
                lines.Add($"ALTER ROLE [db_datareader] ADD MEMBER {user};");
                lines.Add($"ALTER ROLE [db_datawriter] ADD MEMBER {user};");
                break;
            default:
                return string.Empty;
        }

        return string.Join(Environment.NewLine, lines);
    }

    /// <summary>
    /// Builds the stored structured warning for one finding, or null when the
    /// check is ok and there is nothing to store. The remediation SQL rides
    /// along as a parameter so the Portal can display it; it is guidance
    /// only and is never executed.
    /// </summary>
    public static WebAppSqlAccessWarning? ToWarning(WebAppSqlAccessFinding finding)
    {
        var sql = BuildRemediationSql(finding.AccountName, finding.State, finding.DatabaseUserName);
        return finding.State switch
        {
            WebAppSqlAccessState.LoginMissing => new WebAppSqlAccessWarning(
                WebAppSqlAccessWarning.LoginMissingCode,
                [finding.AccountName, sql],
                finding.Detail),
            WebAppSqlAccessState.UserMissing => new WebAppSqlAccessWarning(
                WebAppSqlAccessWarning.UserMissingCode,
                [finding.AccountName, sql],
                finding.Detail),
            WebAppSqlAccessState.RoleMissing => new WebAppSqlAccessWarning(
                WebAppSqlAccessWarning.RoleMissingCode,
                [finding.AccountName, sql],
                finding.Detail),
            WebAppSqlAccessState.NotReadable => new WebAppSqlAccessWarning(
                WebAppSqlAccessWarning.UnmeasuredCode,
                finding.Cause is { } cause ? [finding.AccountName, cause.ToString()] : [finding.AccountName],
                finding.Detail),
            _ => null,
        };
    }

    private static bool IsBuiltInServiceIdentity(string accountName)
    {
        var normalized = accountName.Trim();
        return normalized.Equals("LocalSystem", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("LocalService", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("NetworkService", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("ApplicationPoolIdentity", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("NT AUTHORITY\\SYSTEM", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("NT AUTHORITY\\LOCAL SERVICE", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("NT AUTHORITY\\NETWORK SERVICE", StringComparison.OrdinalIgnoreCase);
    }

    internal static string QuoteBracket(string name) => "[" + name.Replace("]", "]]", StringComparison.Ordinal) + "]";
}

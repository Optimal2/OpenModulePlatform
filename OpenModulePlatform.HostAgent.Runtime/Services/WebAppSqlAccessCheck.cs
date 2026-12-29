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
/// Login and SID lookups return NULL both for a missing
/// principal and for a principal the caller cannot see.
/// <see cref="SidResolves"/> tells whether SUSER_SID resolved the Windows
/// name at all: a resolved SID without an individual login means access may
/// still arrive through a Windows group login. <see cref="SqlServerIsLocal"/>
/// tells whether the probed SQL Server runs on this machine, which decides
/// whether a virtual IIS application-pool account can have a login there.
/// Null means the probe did not report the value (legacy callers).
/// </summary>
public sealed record WebAppSqlAccessObservation(
    string AccountName,
    bool CanSeeServerPrincipals,
    bool? LoginExists,
    bool CanSeeDatabasePrincipals,
    bool? UserExists,
    bool IsReader,
    bool IsWriter,
    string? DatabaseUser = null,
    bool? SidResolves = null,
    bool? SqlServerIsLocal = null);

/// <summary>Classified outcome for one runtime account, for the deployment warning.</summary>
public sealed record WebAppSqlAccessFinding(
    string AccountName,
    WebAppSqlAccessState State,
    string Detail,
    WebAppSqlAccessCause? Cause = null,
    SqlDatabaseUserAccess? DatabaseAccess = null);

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
    internal const string ProbeSql = SqlRuntimeAccountAccessRule.ProbeSql;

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
        var login = observation.CanSeeServerPrincipals ? observation.LoginExists : null;
        var state = SqlRuntimeAccountAccessRule.Classify(login,
            observation.CanSeeDatabasePrincipals ? observation.UserExists : null,
            observation.IsReader, observation.IsWriter);
        if (state == WebAppSqlAccessState.NotReadable && login is null)
        {
            return new WebAppSqlAccessFinding(
                observation.AccountName,
                WebAppSqlAccessState.NotReadable,
                $"Database access for '{observation.AccountName}' could not be verified: the HostAgent connection "
                    + "cannot read SQL Server principals (VIEW ANY DEFINITION, or membership in sysadmin/securityadmin, "
                    + "is required to tell 'missing' from 'not visible'). Treated as unmeasured, not as ok.",
                WebAppSqlAccessCause.ServerPrincipalsNotReadable);
        }

        if (state == WebAppSqlAccessState.LoginMissing)
        {
            // A virtual pool account only exists on the web host. Against a
            // remote SQL Server the app authenticates as the machine account,
            // so the virtual name can never have a login there and LoginMissing
            // with CREATE LOGIN advice would be a permanent false positive.
            if (IsVirtualPoolAccount(observation.AccountName) && observation.SqlServerIsLocal == false)
            {
                return new WebAppSqlAccessFinding(
                    observation.AccountName,
                    WebAppSqlAccessState.NotReadable,
                    $"Database access for '{observation.AccountName}' could not be verified: virtual IIS "
                        + "application-pool accounts exist only on the web host, and the SQL Server runs on "
                        + "another machine, so the app authenticates with the machine account instead of this "
                        + "name. Treated as unmeasured, not as ok.",
                    WebAppSqlAccessCause.IdentityNotResolved);
            }

            // The Windows principal resolves but has no individual login, so
            // its database access may arrive through a Windows group login,
            // which this read-only check cannot see for another principal.
            // Virtual IIS application-pool accounts cannot be added to Windows groups,
            // so this downgrade does not apply to them. They do belong to IIS_IUSRS:
            // where that group has a login, this finding is a false alarm. Remote virtual
            // accounts returned above; unknown locality retains the legacy path
            // because there is no evidence that the SQL Server is remote.
            if (observation.SidResolves == true && !IsVirtualPoolAccount(observation.AccountName))
            {
                return new WebAppSqlAccessFinding(
                    observation.AccountName,
                    WebAppSqlAccessState.NotReadable,
                    $"Database access for '{observation.AccountName}' could not be verified: no individual SQL "
                        + "Server login exists, but the Windows account resolves, so access may arrive through "
                        + "a Windows group login this read-only check cannot see. Treated as unmeasured, not as ok.",
                    WebAppSqlAccessCause.IdentityNotResolved);
            }

            return new WebAppSqlAccessFinding(
                observation.AccountName,
                WebAppSqlAccessState.LoginMissing,
                $"No SQL Server login exists for '{observation.AccountName}'. The HostAgent does not create logins.",
                DatabaseAccess: new(observation.CanSeeDatabasePrincipals ? observation.UserExists : null,
                    observation.DatabaseUser, observation.IsReader, observation.IsWriter));
        }

        if (state == WebAppSqlAccessState.NotReadable)
        {
            return new WebAppSqlAccessFinding(
                observation.AccountName,
                WebAppSqlAccessState.NotReadable,
                $"The SQL Server login for '{observation.AccountName}' exists, but the database user check "
                    + "could not be read (VIEW DEFINITION on the database, or db_owner, is required to tell "
                    + "'missing' from 'not visible'). Treated as unmeasured, not as ok.",
                WebAppSqlAccessCause.DatabasePrincipalsNotReadable);
        }

        if (state == WebAppSqlAccessState.UserMissing)
        {
            return new WebAppSqlAccessFinding(
                observation.AccountName,
                WebAppSqlAccessState.UserMissing,
                $"No database user maps to the SID of '{observation.AccountName}'.");
        }

        if (state == WebAppSqlAccessState.RoleMissing)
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
                DatabaseAccess: new(true, observation.DatabaseUser, observation.IsReader, observation.IsWriter));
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
    public static string BuildRemediationSql(string accountName, WebAppSqlAccessState state,
        SqlDatabaseUserAccess? databaseAccess = null)
    {
        var login = QuoteBracket(accountName);
        var lines = new List<string>
        {
            $"-- Administrator action for account '{accountName}':",
        };

        switch (state)
        {
            case WebAppSqlAccessState.LoginMissing:
                lines.AddRange(SqlRuntimeAccountAccessRule.MissingLoginAdvice(accountName, databaseAccess));
                break;
            case WebAppSqlAccessState.UserMissing:
                lines.Add($"CREATE USER {login} FOR LOGIN {login};");
                lines.Add($"ALTER ROLE [db_datareader] ADD MEMBER {login};");
                lines.Add($"ALTER ROLE [db_datawriter] ADD MEMBER {login};");
                break;
            case WebAppSqlAccessState.RoleMissing:
                if (databaseAccess?.Name is { } name)
                {
                    if (string.Equals(name, "dbo", StringComparison.OrdinalIgnoreCase))
                        return string.Empty;
                    var member = QuoteBracket(name);
                    if (!databaseAccess.IsReader)
                        lines.Add($"ALTER ROLE [db_datareader] ADD MEMBER {member};");
                    if (!databaseAccess.IsWriter)
                        lines.Add($"ALTER ROLE [db_datawriter] ADD MEMBER {member};");
                    break;
                }
                // Resolve the mapping at execution time when only the state is available.
                var literal = accountName.Replace("'", "''", StringComparison.Ordinal);
                lines.Add($"DECLARE @runtime_user_name sysname = N'{literal}';");
                lines.Add(SqlRuntimeAccountAccessRule.ResolveSql);
                lines.Add("IF @UserName <> N'dbo' AND @Owner = 0 AND ISNULL(@Admin, 0) = 0");
                lines.Add("BEGIN");
                lines.Add("    DECLARE @Member nvarchar(258) = QUOTENAME(@UserName);");
                lines.Add("    IF @Reader = 0 EXEC(N'ALTER ROLE [db_datareader] ADD MEMBER ' + @Member);");
                lines.Add("    IF @Writer = 0 EXEC(N'ALTER ROLE [db_datawriter] ADD MEMBER ' + @Member);");
                lines.Add("END;");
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
        var sql = BuildRemediationSql(finding.AccountName, finding.State, finding.DatabaseAccess);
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

    internal static bool IsVirtualPoolAccount(string accountName)
        => accountName.StartsWith(@"IIS AppPool\", StringComparison.OrdinalIgnoreCase);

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

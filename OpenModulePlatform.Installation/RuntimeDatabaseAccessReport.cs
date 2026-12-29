using OpenModulePlatform.HostAgent.Runtime.Services;

namespace OpenModulePlatform.Installation;

/// <summary>
/// Outcome of the runtime-account database access check for one account name.
/// </summary>
/// <remarks>
/// A check that cannot be made (for example the install connection may not read
/// server principals) is <see cref="NotReadable"/>: unmeasured, never "ok" and
/// never "missing". The installer never creates SQL logins and never grants
/// server-level permissions; those stay an administrator decision. The
/// remediation SQL is printed for an administrator to run, never executed by
/// the installer.
/// </remarks>
public enum RuntimeDatabaseAccessState
{
    Ok,
    LoginMissing,
    UserMissing,
    NotReadable,
    ExecuteMissing,
    RoleMissing,
}

/// <summary>
/// Central switch for whether runtime accounts need an EXECUTE grant beyond
/// db_datareader/db_datawriter. Today the installer and Bootstrapper do not
/// require it (evidence: no GRANT EXECUTE, no CREATE ROLE and no server-level
/// GRANT in sql/ or any module-definition SQL; InstallationEngine only ever
/// grants the two fixed roles in InstallationEngine.Sql.cs EnsureReaderWriterBatchSql;
/// web and service-app request paths use direct DML plus sp_getapplock/
/// sp_releaseapplock, which are system procedures executable by public).
/// The only EXECUTE call sites as a runtime account are the hourly telemetry
/// maintenance inside every web app (OmpPerformanceTelemetryHostedService:
/// omp.RollUpAndPrunePerformanceSamples, omp.CaptureQueryCostSnapshot), which
/// fails safe to a logged warning and retries, and the HostAgent convergence
/// procedures (OmpHostArtifactRepository.MaterializeTemplatesForHostAsync,
/// PruneHostResourceSamplesAsync), whose identity model belongs to the
/// HostAgent post-deployment check (WP3). The classification and SQL generation
/// below still understand EXECUTE so a future module (or WP3) can flip this
/// without redesigning the unit.
/// </summary>
public static class RuntimeDatabaseAccessPolicy
{
    public const bool RequiresExecuteGrant = false;
}

/// <summary>
/// What the database probe observed for one runtime account. A null
/// existence flag means "not readable", which is different from missing:
/// Login and SID lookups return NULL both for a missing
/// principal and for a principal the caller cannot see.
/// </summary>
public sealed record RuntimeDatabaseAccessObservation(
    string AccountName,
    bool? LoginExists,
    bool? UserExists,
    bool RequiresExecute,
    bool? HasExecute,
    bool IsReader,
    bool IsWriter,
    string? DatabaseUser = null);

/// <summary>Classified outcome for one runtime account, for the final summary.</summary>
public sealed record RuntimeDatabaseAccessFinding(
    string AccountName,
    RuntimeDatabaseAccessState State,
    string Detail,
    SqlDatabaseUserAccess? DatabaseAccess = null);

/// <summary>
/// Pure classification and remediation-text generation for runtime database
/// access. No SQL is executed here; the installer engine probes, this unit
/// decides, and the printed SQL is administrator guidance only.
/// </summary>
public static class RuntimeDatabaseAccessReport
{
    public static RuntimeDatabaseAccessFinding Classify(RuntimeDatabaseAccessObservation observation)
    {
        var state = SqlRuntimeAccountAccessRule.Classify(observation.LoginExists, observation.UserExists,
            observation.IsReader, observation.IsWriter);
        if (state == WebAppSqlAccessState.NotReadable && observation.LoginExists is null)
        {
            return new RuntimeDatabaseAccessFinding(
                observation.AccountName,
                RuntimeDatabaseAccessState.NotReadable,
                $"Database access for '{observation.AccountName}' could not be verified: the install connection "
                    + "cannot read SQL Server principals (VIEW ANY DEFINITION, or membership in sysadmin/securityadmin, "
                    + "is required to tell 'missing' from 'not visible'). Treated as unmeasured, not as ok.");
        }

        if (state == WebAppSqlAccessState.LoginMissing)
        {
            return new RuntimeDatabaseAccessFinding(
                observation.AccountName,
                RuntimeDatabaseAccessState.LoginMissing,
                $"No SQL Server login exists for '{observation.AccountName}'. The installer does not create logins. "
                    + "Access through a Windows group login is not checked; if the account has it, no action is needed.",
                new(observation.UserExists, observation.DatabaseUser, observation.IsReader, observation.IsWriter));
        }

        if (state == WebAppSqlAccessState.NotReadable)
        {
            return new RuntimeDatabaseAccessFinding(
                observation.AccountName,
                RuntimeDatabaseAccessState.NotReadable,
                $"The SQL Server login for '{observation.AccountName}' exists, but the database user check "
                    + "could not be read (VIEW DEFINITION on the database, or db_owner, is required to tell "
                    + "'missing' from 'not visible'). Treated as unmeasured, not as ok.");
        }

        if (state == WebAppSqlAccessState.UserMissing)
        {
            return new RuntimeDatabaseAccessFinding(
                observation.AccountName,
                RuntimeDatabaseAccessState.UserMissing,
                $"No database user maps to the SID of '{observation.AccountName}'.");
        }

        if (state == WebAppSqlAccessState.RoleMissing)
        {
            return new(observation.AccountName, RuntimeDatabaseAccessState.RoleMissing,
                $"'{observation.AccountName}' lacks database reader or writer membership.");
        }

        if (observation.RequiresExecute && observation.HasExecute is null)
        {
            return new RuntimeDatabaseAccessFinding(
                observation.AccountName,
                RuntimeDatabaseAccessState.NotReadable,
                $"EXECUTE for '{observation.AccountName}' could not be verified. Treated as unmeasured, not as ok.");
        }

        if (observation.RequiresExecute && observation.HasExecute == false)
        {
            return new RuntimeDatabaseAccessFinding(
                observation.AccountName,
                RuntimeDatabaseAccessState.ExecuteMissing,
                $"'{observation.AccountName}' has no EXECUTE grant on the module schema.");
        }

        return new RuntimeDatabaseAccessFinding(
            observation.AccountName,
            RuntimeDatabaseAccessState.Ok,
            $"Database access for '{observation.AccountName}' is in place.");
    }

    /// <summary>
    /// Administrator SQL for one finding. Printed in the final summary only;
    /// no caller may execute this text. Returns empty when there is nothing an
    /// administrator must run (ok, or unmeasured with no verifiable fact).
    /// </summary>
    public static string BuildRemediationSql(
        string accountName,
        string databaseName,
        RuntimeDatabaseAccessState state,
        bool requiresExecute,
        SqlDatabaseUserAccess? databaseAccess = null)
    {
        var login = QuoteBracket(accountName);
        var database = QuoteBracket(databaseName);
        var lines = new List<string>
        {
            $"-- Administrator action for account '{accountName}' (database '{databaseName}'):",
        };

        switch (state)
        {
            case RuntimeDatabaseAccessState.LoginMissing:
                lines.AddRange(SqlRuntimeAccountAccessRule.MissingLoginAdvice(
                    accountName, databaseAccess, databaseName, requiresExecute));
                break;
            case RuntimeDatabaseAccessState.RoleMissing:
                lines.Add($"USE {database};");
                lines.Add(WebAppSqlAccessCheck.BuildRemediationSql(accountName, WebAppSqlAccessState.RoleMissing));
                break;
            case RuntimeDatabaseAccessState.UserMissing:
                lines.Add($"USE {database};");
                lines.Add($"CREATE USER {login} FOR LOGIN {login};");
                lines.Add($"ALTER ROLE [db_datareader] ADD MEMBER {login};");
                lines.Add($"ALTER ROLE [db_datawriter] ADD MEMBER {login};");
                break;
            case RuntimeDatabaseAccessState.ExecuteMissing:
                lines.Add($"USE {database};");
                lines.Add($"GRANT EXECUTE ON SCHEMA::[omp] TO {login};");
                break;
            default:
                return string.Empty;
        }

        if (requiresExecute
            && state == RuntimeDatabaseAccessState.UserMissing)
        {
            lines.Add($"GRANT EXECUTE ON SCHEMA::[omp] TO {login};");
        }

        return string.Join(Environment.NewLine, lines);
    }

    /// <summary>Final-summary lines for every non-ok finding; empty when there is nothing to warn about.</summary>
    public static IReadOnlyList<string> BuildFinalSummaryLines(
        string databaseName,
        IReadOnlyList<RuntimeDatabaseAccessFinding> findings,
        bool requiresExecute)
    {

        var actionable = findings
            .Where(static finding => finding.State != RuntimeDatabaseAccessState.Ok)
            .OrderBy(static finding => finding.AccountName, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (actionable.Count == 0)
        {
            return [];
        }

        var lines = new List<string>
        {
            $"WARNING: runtime database access is incomplete for {actionable.Count} account(s):",
        };
        foreach (var finding in actionable)
        {
            lines.Add($"WARNING: {finding.AccountName}: {finding.Detail}");
            var sql = BuildRemediationSql(finding.AccountName, databaseName, finding.State, requiresExecute, finding.DatabaseAccess);
            if (!string.IsNullOrEmpty(sql))
            {
                lines.Add("  Ask a database administrator to run:");
                foreach (var sqlLine in sql.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries))
                {
                    lines.Add("  " + sqlLine);
                }
            }
            else
            {
                lines.Add("  No administrator SQL can be suggested until the check itself is readable; "
                    + "check SQL permissions and retry.");
            }
        }

        return lines;
    }

    /// <summary>Writes <see cref="BuildFinalSummaryLines"/> to a progress sink; silent when there is nothing to warn about.</summary>
    public static void WriteFinalSummary(
        IInstallProgress progress,
        string databaseName,
        IReadOnlyList<RuntimeDatabaseAccessFinding> findings,
        bool requiresExecute)
    {
        foreach (var line in BuildFinalSummaryLines(databaseName, findings, requiresExecute))
        {
            progress.Info(line);
        }
    }

    internal static string QuoteBracket(string name) => "[" + name.Replace("]", "]]", StringComparison.Ordinal) + "]";
}

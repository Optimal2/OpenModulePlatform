using OpenModulePlatform.Installation;

namespace OpenModulePlatform.Bootstrapper.Tests;

/// <summary>
/// Pins the Bootstrapper's end of WP1: the exact summary helper the Program
/// calls emits the WARNING with account name and admin SQL, and no EXECUTE
/// grant is required of runtime accounts (so none is checked or printed).
/// </summary>
public sealed class RuntimeAccessSummaryTests
{
    [Fact]
    public void No_module_requires_an_execute_grant()
    {
        // Evidence: no GRANT EXECUTE in sql/, no custom database role in the
        // module definitions, and the engine only ever grants db_datareader /
        // db_datawriter. Application code reaches the database through direct
        // DML plus sp_getapplock (executable by public); the omp-schema
        // maintenance procedures degrade gracefully when they cannot run.
        Assert.False(RuntimeDatabaseAccessPolicy.RequiresExecuteGrant);
    }

    [Fact]
    public void Bootstrapper_summary_contains_warning_with_account_and_sql()
    {
        var findings = new List<RuntimeDatabaseAccessFinding>
        {
            new(@"CONTOSO\svc-webapp", RuntimeDatabaseAccessState.LoginMissing, "No SQL Server login exists."),
            new(@"CONTOSO\svc-pool", RuntimeDatabaseAccessState.UserMissing, "The login exists but the database has no user for it."),
        };

        var lines = RuntimeDatabaseAccessReport.BuildFinalSummaryLines(
            "OpenModulePlatform", findings, RuntimeDatabaseAccessPolicy.RequiresExecuteGrant);
        var text = string.Join(Environment.NewLine, lines);

        Assert.Contains("WARNING", text, StringComparison.Ordinal);
        Assert.Contains(@"CONTOSO\svc-webapp", text, StringComparison.Ordinal);
        Assert.Contains("CREATE LOGIN", text, StringComparison.Ordinal);
        Assert.Contains(@"CONTOSO\svc-pool", text, StringComparison.Ordinal);
        Assert.Contains("CREATE USER", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Bootstrapper_summary_is_silent_when_access_is_in_place()
    {
        var findings = new List<RuntimeDatabaseAccessFinding>
        {
            new(@"CONTOSO\svc-webapp", RuntimeDatabaseAccessState.Ok, "in place"),
        };

        Assert.Empty(RuntimeDatabaseAccessReport.BuildFinalSummaryLines(
            "OpenModulePlatform", findings, RuntimeDatabaseAccessPolicy.RequiresExecuteGrant));
    }
}

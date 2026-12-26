using OpenModulePlatform.Installation;

namespace OpenModulePlatform.Installation.Tests;

[Collection(InstallOutputTestCollection.Name)]
public sealed class RuntimeDatabaseAccessReportTests
{
    private const string Account = @"CONTOSO\svc-webapp";
    private const string Database = "OpenModulePlatform";

    [Fact]
    public void Classify_login_and_user_present_is_ok()
    {
        var finding = RuntimeDatabaseAccessReport.Classify(
            new RuntimeDatabaseAccessObservation(Account, LoginExists: true, UserExists: true, RequiresExecute: false, HasExecute: null));

        Assert.Equal(RuntimeDatabaseAccessState.Ok, finding.State);
        Assert.Equal(Account, finding.AccountName);
    }

    [Fact]
    public void Classify_missing_login_is_login_missing()
    {
        var finding = RuntimeDatabaseAccessReport.Classify(
            new RuntimeDatabaseAccessObservation(Account, LoginExists: false, UserExists: null, RequiresExecute: false, HasExecute: null));

        Assert.Equal(RuntimeDatabaseAccessState.LoginMissing, finding.State);
        Assert.Contains(Account, finding.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void Classify_login_without_user_is_user_missing()
    {
        var finding = RuntimeDatabaseAccessReport.Classify(
            new RuntimeDatabaseAccessObservation(Account, LoginExists: true, UserExists: false, RequiresExecute: false, HasExecute: null));

        Assert.Equal(RuntimeDatabaseAccessState.UserMissing, finding.State);
        Assert.Contains(Account, finding.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void Classify_unreadable_server_principals_is_not_readable()
    {
        var finding = RuntimeDatabaseAccessReport.Classify(
            new RuntimeDatabaseAccessObservation(Account, LoginExists: null, UserExists: null, RequiresExecute: false, HasExecute: null));

        Assert.Equal(RuntimeDatabaseAccessState.NotReadable, finding.State);
        Assert.Contains("unmeasured", finding.Detail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Classify_unreadable_database_principals_is_not_readable()
    {
        var finding = RuntimeDatabaseAccessReport.Classify(
            new RuntimeDatabaseAccessObservation(Account, LoginExists: true, UserExists: null, RequiresExecute: false, HasExecute: null));

        Assert.Equal(RuntimeDatabaseAccessState.NotReadable, finding.State);
        Assert.Contains("unmeasured", finding.Detail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Classify_missing_execute_is_execute_missing_when_required()
    {
        var finding = RuntimeDatabaseAccessReport.Classify(
            new RuntimeDatabaseAccessObservation(Account, LoginExists: true, UserExists: true, RequiresExecute: true, HasExecute: false));

        Assert.Equal(RuntimeDatabaseAccessState.ExecuteMissing, finding.State);
    }

    [Fact]
    public void Classify_unreadable_execute_is_not_readable_when_required()
    {
        var finding = RuntimeDatabaseAccessReport.Classify(
            new RuntimeDatabaseAccessObservation(Account, LoginExists: true, UserExists: true, RequiresExecute: true, HasExecute: null));

        Assert.Equal(RuntimeDatabaseAccessState.NotReadable, finding.State);
    }

    [Fact]
    public void Remediation_login_missing_prints_create_login_and_roles()
    {
        var sql = RuntimeDatabaseAccessReport.BuildRemediationSql(
            Account, Database, RuntimeDatabaseAccessState.LoginMissing, requiresExecute: false);

        Assert.Contains($"CREATE LOGIN [{Account}] FROM WINDOWS;", sql, StringComparison.Ordinal);
        Assert.Contains($"CREATE USER [{Account}] FOR LOGIN [{Account}];", sql, StringComparison.Ordinal);
        Assert.Contains($"ALTER ROLE [db_datareader] ADD MEMBER [{Account}];", sql, StringComparison.Ordinal);
        Assert.Contains($"ALTER ROLE [db_datawriter] ADD MEMBER [{Account}];", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void Remediation_user_missing_prints_user_and_roles_but_no_create_login()
    {
        var sql = RuntimeDatabaseAccessReport.BuildRemediationSql(
            Account, Database, RuntimeDatabaseAccessState.UserMissing, requiresExecute: false);

        Assert.DoesNotContain("CREATE LOGIN", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("CREATE USER", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("db_datareader", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("db_datawriter", sql, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Remediation_execute_missing_prints_grant_execute()
    {
        var sql = RuntimeDatabaseAccessReport.BuildRemediationSql(
            Account, Database, RuntimeDatabaseAccessState.ExecuteMissing, requiresExecute: true);

        Assert.Contains("GRANT EXECUTE", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(Account, sql, StringComparison.Ordinal);
    }

    [Fact]
    public void Remediation_unmeasured_has_no_sql_to_run()
    {
        Assert.Equal(
            string.Empty,
            RuntimeDatabaseAccessReport.BuildRemediationSql(Account, Database, RuntimeDatabaseAccessState.NotReadable, requiresExecute: false));
        Assert.Equal(
            string.Empty,
            RuntimeDatabaseAccessReport.BuildRemediationSql(Account, Database, RuntimeDatabaseAccessState.Ok, requiresExecute: false));
    }

    [Fact]
    public void Final_summary_contains_warning_with_account_and_sql()
    {
        var findings = new List<RuntimeDatabaseAccessFinding>
        {
            new(Account, RuntimeDatabaseAccessState.LoginMissing, "No SQL Server login exists."),
            new(@"CONTOSO\svc-ok", RuntimeDatabaseAccessState.Ok, "in place"),
            new(@"CONTOSO\svc-blind", RuntimeDatabaseAccessState.NotReadable, "could not be verified; unmeasured"),
        };

        var lines = RuntimeDatabaseAccessReport.BuildFinalSummaryLines(Database, findings, requiresExecute: false);
        var text = string.Join(Environment.NewLine, lines);

        Assert.Contains("WARNING", text, StringComparison.Ordinal);
        Assert.Contains(Account, text, StringComparison.Ordinal);
        Assert.Contains("CREATE LOGIN", text, StringComparison.Ordinal);
        Assert.Contains(@"CONTOSO\svc-blind", text, StringComparison.Ordinal);
        Assert.DoesNotContain(@"CONTOSO\svc-ok", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Final_summary_is_silent_when_everything_is_ok()
    {
        var findings = new List<RuntimeDatabaseAccessFinding>
        {
            new(Account, RuntimeDatabaseAccessState.Ok, "in place"),
        };

        Assert.Empty(RuntimeDatabaseAccessReport.BuildFinalSummaryLines(Database, findings, requiresExecute: false));
        Assert.Empty(RuntimeDatabaseAccessReport.BuildFinalSummaryLines(Database, [], requiresExecute: false));
    }

    [Fact]
    public void Final_summary_reaches_the_progress_sink()
    {
        var sink = new CollectingProgress();
        var findings = new List<RuntimeDatabaseAccessFinding>
        {
            new(Account, RuntimeDatabaseAccessState.LoginMissing, "No SQL Server login exists."),
        };

        RuntimeDatabaseAccessReport.WriteFinalSummary(sink, Database, findings, requiresExecute: false);

        var text = string.Join(Environment.NewLine, sink.InfoLines);
        Assert.Contains("WARNING", text, StringComparison.Ordinal);
        Assert.Contains(Account, text, StringComparison.Ordinal);
        Assert.Contains("CREATE LOGIN", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(null)]
    public async Task Unmeasured_login_ensures_roles_only_for_existing_user(bool? userExists)
    {
        var executed = new List<string>();
        var observation = new RuntimeDatabaseAccessObservation(Account, null, userExists, false, null);
        var finding = await InstallationEngine.EnsureOneRuntimeAccountAsync(
            sql =>
            {
                executed.Add(sql);
                return Task.FromResult(observation);
            },
            sql =>
            {
                executed.Add(sql);
                return Task.FromResult(true);
            });

        Assert.Equal(RuntimeDatabaseAccessState.NotReadable, finding.State);
        Assert.Contains("unmeasured", finding.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.All(executed, sql => Assert.DoesNotMatch(
            @"(?i)\b(CREATE\s+LOGIN|GRANT|ALTER\s+SERVER\s+ROLE|sp_addsrvrolemember)\b", sql));
        var expected = new List<string> { InstallationEngine.ProbeRuntimeAccountBatchSql };
        if (userExists == true)
        {
            expected.Add(InstallationEngine.EnsureReaderWriterBatchSql);
        }

        Assert.Equal(expected, executed);
    }

    [Fact]
    public void Executed_batches_contain_no_create_login_and_no_grant()
    {
        // Done-condition: printing CREATE LOGIN for an administrator is fine;
        // no statement the installer executes may contain it, and no executed
        // statement may grant anything: database role membership is conferred
        // with ALTER ROLE ... ADD MEMBER, never with GRANT (no server-level
        // permission is ever granted automatically).
        Assert.DoesNotContain("CREATE LOGIN", InstallationEngine.ProbeRuntimeAccountBatchSql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("CREATE LOGIN", InstallationEngine.EnsureReaderWriterBatchSql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("GRANT", InstallationEngine.ProbeRuntimeAccountBatchSql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("GRANT", InstallationEngine.EnsureReaderWriterBatchSql, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class CollectingProgress : IInstallProgress
    {
        public List<string> InfoLines { get; } = [];

        public void Info(string message) => InfoLines.Add(message);

        public void Error(string message) => InfoLines.Add("ERROR: " + message);
    }
}

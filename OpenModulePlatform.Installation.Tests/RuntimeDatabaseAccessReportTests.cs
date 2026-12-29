using Microsoft.Data.SqlClient;
using OpenModulePlatform.Installation;
using OpenModulePlatform.TestSupport;

namespace OpenModulePlatform.Installation.Tests;

[Collection(InstallOutputTestCollection.Name)]
public sealed class RuntimeDatabaseAccessReportTests
{
    private const string Account = @"CONTOSO\svc-webapp";
    private const string Database = "OpenModulePlatform";

    [Fact]
    public async Task Ensure_reports_each_configured_account_when_the_server_does_not_answer()
    {
        // Runs the production composition: configured accounts, one connection per account
        // and the account name on its own finding. Port 1 refuses the connection at once.
        var config = new BootstrapConfig();
        config.Sql.Server = "tcp:127.0.0.1,1";
        config.Sql.GrantRuntimeDatabaseAccess = true;
        config.HostAgent.ServiceAccountName = @"CONTOSO\svc-agent";
        config.HostAgent.IisAppPoolUserName = @"CONTOSO\svc-webapp";

        var findings = await InstallationEngine.EnsureRuntimeDatabaseAccessAsync(config);

        Assert.Equal([@"CONTOSO\svc-agent", @"CONTOSO\svc-webapp"], findings.Select(static finding => finding.AccountName));
        Assert.All(findings, static finding => Assert.Equal(RuntimeDatabaseAccessState.NotReadable, finding.State));

        config.Sql.GrantRuntimeDatabaseAccess = false;
        Assert.Empty(await InstallationEngine.EnsureRuntimeDatabaseAccessAsync(config));
    }

    [Fact]
    public void Classify_login_and_user_present_is_ok()
    {
        var finding = RuntimeDatabaseAccessReport.Classify(
            new RuntimeDatabaseAccessObservation(Account, LoginExists: true, UserExists: true, RequiresExecute: false, HasExecute: null, IsReader: true, IsWriter: true));

        Assert.Equal(RuntimeDatabaseAccessState.Ok, finding.State);
        Assert.Equal(Account, finding.AccountName);
    }

    [Fact]
    public void Classify_missing_login_is_login_missing()
    {
        var finding = RuntimeDatabaseAccessReport.Classify(
            new RuntimeDatabaseAccessObservation(Account, LoginExists: false, UserExists: null, RequiresExecute: false, HasExecute: null, IsReader: true, IsWriter: true));

        Assert.Equal(RuntimeDatabaseAccessState.LoginMissing, finding.State);
        Assert.Contains(Account, finding.Detail, StringComparison.Ordinal);
        Assert.Contains("Windows group login", finding.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void Classify_login_without_user_is_user_missing()
    {
        var finding = RuntimeDatabaseAccessReport.Classify(
            new RuntimeDatabaseAccessObservation(Account, LoginExists: true, UserExists: false, RequiresExecute: false, HasExecute: null, IsReader: true, IsWriter: true));

        Assert.Equal(RuntimeDatabaseAccessState.UserMissing, finding.State);
        Assert.Contains(Account, finding.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void Classify_unreadable_server_principals_is_not_readable()
    {
        var finding = RuntimeDatabaseAccessReport.Classify(
            new RuntimeDatabaseAccessObservation(Account, LoginExists: null, UserExists: null, RequiresExecute: false, HasExecute: null, IsReader: true, IsWriter: true));

        Assert.Equal(RuntimeDatabaseAccessState.NotReadable, finding.State);
        Assert.Contains("unmeasured", finding.Detail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Classify_unreadable_database_principals_is_not_readable()
    {
        var finding = RuntimeDatabaseAccessReport.Classify(
            new RuntimeDatabaseAccessObservation(Account, LoginExists: true, UserExists: null, RequiresExecute: false, HasExecute: null, IsReader: true, IsWriter: true));

        Assert.Equal(RuntimeDatabaseAccessState.NotReadable, finding.State);
        Assert.Contains("unmeasured", finding.Detail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Classify_missing_execute_is_execute_missing_when_required()
    {
        var finding = RuntimeDatabaseAccessReport.Classify(
            new RuntimeDatabaseAccessObservation(Account, LoginExists: true, UserExists: true, RequiresExecute: true, HasExecute: false, IsReader: true, IsWriter: true));

        Assert.Equal(RuntimeDatabaseAccessState.ExecuteMissing, finding.State);
    }

    [Fact]
    public void Classify_unreadable_execute_is_not_readable_when_required()
    {
        var finding = RuntimeDatabaseAccessReport.Classify(
            new RuntimeDatabaseAccessObservation(Account, LoginExists: true, UserExists: true, RequiresExecute: true, HasExecute: null, IsReader: true, IsWriter: true));

        Assert.Equal(RuntimeDatabaseAccessState.NotReadable, finding.State);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Mapped]User")]
    [InlineData("dbo")]
    public void MissingLogin_UsesVisibleSidMapping(string? user)
    {
        var observation = new RuntimeDatabaseAccessObservation(Account, false, user != null,
            RequiresExecute: true, HasExecute: false, IsReader: user != null, IsWriter: false, DatabaseUser: user);
        var finding = RuntimeDatabaseAccessReport.Classify(observation);
        var sql = string.Join(Environment.NewLine,
            RuntimeDatabaseAccessReport.BuildFinalSummaryLines(Database, [finding], requiresExecute: true));
        Assert.Contains($"CREATE LOGIN [{Account}]", sql);
        if (user is null)
        {
            Assert.DoesNotContain("IF NOT EXISTS", sql);
            Assert.Contains($"CREATE USER [{Account}] FOR LOGIN [{Account}]", sql);
            Assert.Contains($"ALTER ROLE [db_datareader] ADD MEMBER [{Account}]", sql);
            Assert.Contains($"ALTER ROLE [db_datawriter] ADD MEMBER [{Account}]", sql);
            Assert.Contains($"GRANT EXECUTE ON SCHEMA::[omp] TO [{Account}]", sql);
            return;
        }

        Assert.DoesNotContain("CREATE USER", sql);
        Assert.DoesNotContain("db_datareader", sql);
        if (user == "dbo")
            Assert.DoesNotContain("ALTER ROLE", sql);
        else
            Assert.Contains("ALTER ROLE [db_datawriter] ADD MEMBER [Mapped]]User]", sql);
    }

    [Fact]
    public void Remediation_login_missing_guards_unknown_user()
    {
        var sql = RuntimeDatabaseAccessReport.BuildRemediationSql(
            Account, Database, RuntimeDatabaseAccessState.LoginMissing, requiresExecute: false);

        Assert.Contains($"CREATE LOGIN [{Account}] FROM WINDOWS;", sql, StringComparison.Ordinal);
        Assert.Contains($"IF NOT EXISTS (SELECT 1 FROM sys.database_principals WHERE sid = SUSER_SID(N'{Account}'))", sql);
        Assert.Contains("CREATE USER", sql);
        Assert.Contains("ALTER ROLE", sql);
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
        var observation = new RuntimeDatabaseAccessObservation(Account, null, userExists, false, null, false, false);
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

        Assert.Equal(userExists switch
        {
            true => RuntimeDatabaseAccessState.Ok,
            false => RuntimeDatabaseAccessState.UserMissing,
            null => RuntimeDatabaseAccessState.NotReadable
        }, finding.State);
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

    [Fact]
    public async Task Account_error_is_reported_and_next_account_is_ensured()
    {
        string[] accounts = ["owner", "broken", "alias"];
        var executed = new List<(string Account, string Sql)>();
        var findings = await InstallationEngine.EnsureAccountsAsync(accounts, account =>
            InstallationEngine.EnsureOneRuntimeAccountAsync(sql =>
            {
                executed.Add((account, sql));
                // The shared probe projects effective reader/writer flags for dbo.
                return Task.FromResult(new RuntimeDatabaseAccessObservation(
                    account, true, true, false, null, account == "owner", account == "owner"));
            }, sql =>
            {
                executed.Add((account, sql));
                return account == "broken" ? throw new TestDatabaseException() : Task.FromResult(true);
            }));

        Assert.Equal([RuntimeDatabaseAccessState.Ok, RuntimeDatabaseAccessState.NotReadable,
            RuntimeDatabaseAccessState.Ok], findings.Select(f => f.State));
        Assert.Contains("broken", string.Join(" ", RuntimeDatabaseAccessReport.BuildFinalSummaryLines(
            Database, findings, false)), StringComparison.Ordinal);
        Assert.Equal(["owner", "broken", "broken", "alias", "alias"], executed.Select(e => e.Account));
        Assert.All(executed, e => Assert.DoesNotMatch(
            @"(?i)\b(CREATE\s+LOGIN|GRANT|ALTER\s+SERVER\s+ROLE|sp_addsrvrolemember)\b", e.Sql));
        Assert.Equal(InstallationEngine.ProbeRuntimeAccountBatchSql, executed[0].Sql);
        Assert.Equal(InstallationEngine.EnsureReaderWriterBatchSql, executed[^1].Sql);
    }

    [SkippableFact]
    public async Task Installer_preserves_owners_and_ensures_roles_for_the_mapped_user()
    {
        var configured = Environment.GetEnvironmentVariable("OMP_TEST_CONNECTION_STRING");
        var builder = new SqlConnectionStringBuilder(string.IsNullOrWhiteSpace(configured)
            ? "Server=(local);Integrated Security=true;TrustServerCertificate=true" : configured)
        {
            InitialCatalog = "master", Pooling = false
        };
        await using var connection = new SqlConnection(builder.ConnectionString);
        try
        {
            await connection.OpenAsync();
        }
        catch (SqlException) when (string.IsNullOrWhiteSpace(configured))
        {
            Skip.If(true, "Local SQL Server unavailable.");
            return;
        }

        async Task<object?> Scalar(string sql)
        {
            await using var command = new SqlCommand(sql, connection);
            return await command.ExecuteScalarAsync();
        }

        async Task AssertAccess(string login, RuntimeDatabaseAccessState expected)
        {
            var observation = await InstallationEngine.ProbeRuntimeAccountAsync(
                connection, login, 30, InstallationEngine.ProbeRuntimeAccountBatchSql);
            Assert.Equal(expected, RuntimeDatabaseAccessReport.Classify(observation).State);
            if (expected == RuntimeDatabaseAccessState.Ok)
            {
                var finding = await InstallationEngine.EnsureOneRuntimeAccountAsync(
                    _ => Task.FromResult(observation), _ => throw new InvalidOperationException("Unexpected role batch."));
                Assert.Equal(expected, finding.State);
            }
        }

        var database = "OmpInstallerAccess_" + Guid.NewGuid().ToString("N");
        await Scalar($"CREATE DATABASE [{database}];");
        try
        {
            connection.ChangeDatabase(database);
            await AssertAccess((string)(await Scalar("SELECT SUSER_SNAME();"))!, RuntimeDatabaseAccessState.Ok);
            if (await OmpTestSqlLogins.FindUnmappedLoginAsync(connection, sysadmin: true) is { } admin)
                await AssertAccess(admin, RuntimeDatabaseAccessState.Ok);

            var account = await OmpTestSqlLogins.FindUnmappedLoginAsync(connection, sysadmin: false);
            Skip.If(account is null, "No usable unmapped non-sysadmin login.");
            var login = account!;
            await AssertAccess(login, RuntimeDatabaseAccessState.UserMissing);
            await Scalar($"CREATE USER [MappedUser] FOR LOGIN [{login.Replace("]", "]]", StringComparison.Ordinal)}];");
            await Scalar("ALTER ROLE db_owner ADD MEMBER [MappedUser];");
            await AssertAccess(login, RuntimeDatabaseAccessState.Ok);
            await Scalar("ALTER ROLE db_owner DROP MEMBER [MappedUser];");
            await AssertAccess(login, RuntimeDatabaseAccessState.RoleMissing);
            var result = await InstallationEngine.EnsureOneRuntimeAccountAsync(connection, login, 30);
            Assert.Equal(RuntimeDatabaseAccessState.Ok, result.State);
            await AssertAccess(login, RuntimeDatabaseAccessState.Ok);
        }
        finally
        {
            connection.ChangeDatabase("master");
            await Scalar($"DROP DATABASE [{database}];");
        }
    }

    [Fact]
    public async Task Grouped_spellings_emit_one_ok_finding_and_stay_silent()
    {
        var qualified = Environment.MachineName + @"\ompsvc";
        var groups = InstallationEngine.GroupAccountNameSpellings([@".\ompsvc"]);
        Assert.Equal([qualified, @".\ompsvc"], Assert.Single(groups));

        var probed = new List<string>();
        var findings = await InstallationEngine.EnsureAccountsAsync(groups, group =>
            InstallationEngine.EnsureOneGroupedAccountAsync(
                spelling =>
                {
                    probed.Add(spelling);
                    return Task.FromResult(spelling.Equals(qualified, StringComparison.OrdinalIgnoreCase)
                        ? new RuntimeDatabaseAccessObservation(spelling, true, true, false, null, true, true)
                        : new RuntimeDatabaseAccessObservation(spelling, false, null, false, null, false, false));
                },
                _ => throw new InvalidOperationException("Unexpected role batch."),
                group),
            static group => group[0]);

        var finding = Assert.Single(findings);
        Assert.Equal(RuntimeDatabaseAccessState.Ok, finding.State);
        Assert.Equal(qualified, finding.AccountName);
        Assert.Equal([qualified], probed);
        Assert.Empty(RuntimeDatabaseAccessReport.BuildFinalSummaryLines(Database, findings, requiresExecute: false));
    }

    [Fact]
    public async Task Grouped_spellings_fall_through_to_the_spelling_whose_login_resolves()
    {
        var ensured = new List<string>();
        var finding = await InstallationEngine.EnsureOneGroupedAccountAsync(
            spelling => Task.FromResult(spelling == @"CONTOSO\svc"
                ? new RuntimeDatabaseAccessObservation(spelling, false, null, false, null, false, false)
                : new RuntimeDatabaseAccessObservation(spelling, true, false, false, null, false, false)),
            spelling =>
            {
                ensured.Add(spelling);
                return Task.FromResult(true);
            },
            [@"CONTOSO\svc", "svc@contoso.example"]);

        Assert.Equal(RuntimeDatabaseAccessState.Ok, finding.State);
        Assert.Equal(@"CONTOSO\svc", finding.AccountName);
        Assert.Equal(["svc@contoso.example"], ensured);
    }

    [Fact]
    public async Task Grouped_spellings_report_one_qualified_login_missing()
    {
        var qualified = Environment.MachineName + @"\ompsvc";
        var groups = InstallationEngine.GroupAccountNameSpellings([@".\ompsvc"]);

        var findings = await InstallationEngine.EnsureAccountsAsync(groups, group =>
            InstallationEngine.EnsureOneGroupedAccountAsync(
                spelling => Task.FromResult(new RuntimeDatabaseAccessObservation(
                    spelling, false, null, false, null, false, false)),
                _ => throw new InvalidOperationException("Unexpected role batch."),
                group),
            static group => group[0]);

        var finding = Assert.Single(findings);
        Assert.Equal(RuntimeDatabaseAccessState.LoginMissing, finding.State);
        Assert.Equal(qualified, finding.AccountName);
        var text = string.Join(Environment.NewLine,
            RuntimeDatabaseAccessReport.BuildFinalSummaryLines(Database, findings, requiresExecute: false));
        Assert.Contains($"CREATE LOGIN [{qualified}]", text, StringComparison.Ordinal);
        Assert.DoesNotContain(@".\ompsvc", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Grouped_spellings_prefer_unmeasured_over_missing()
    {
        var qualified = Environment.MachineName + @"\ompsvc";
        var finding = await InstallationEngine.EnsureOneGroupedAccountAsync(
            spelling => Task.FromResult(new RuntimeDatabaseAccessObservation(
                spelling, spelling.Equals(qualified, StringComparison.OrdinalIgnoreCase) ? false : (bool?)null,
                null, false, null, false, false)),
            _ => throw new InvalidOperationException("Unexpected role batch."),
            [qualified, @".\ompsvc"]);

        Assert.Equal(RuntimeDatabaseAccessState.NotReadable, finding.State);
        Assert.Equal(qualified, finding.AccountName);
    }

    private sealed class TestDatabaseException : System.Data.Common.DbException;

    private sealed class CollectingProgress : IInstallProgress
    {
        public List<string> InfoLines { get; } = [];

        public void Info(string message) => InfoLines.Add(message);

        public void Error(string message) => InfoLines.Add("ERROR: " + message);
    }
}

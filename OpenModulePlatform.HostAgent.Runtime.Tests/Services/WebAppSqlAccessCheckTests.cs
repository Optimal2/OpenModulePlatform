using OpenModulePlatform.HostAgent.Runtime.Models;
using OpenModulePlatform.HostAgent.Runtime.Services;

namespace OpenModulePlatform.HostAgent.Runtime.Tests.Services;

public sealed class WebAppSqlAccessCheckTests
{
    private const string Account = @"IIS AppPool\ExampleApp";

    [Fact]
    public void Classify_AllPresent_ReturnsOk()
    {
        var finding = WebAppSqlAccessCheck.Classify(Observation(
            canSeeServerPrincipals: true, loginExists: true,
            canSeeDatabasePrincipals: true, userExists: true,
            isReader: true, isWriter: true));

        Assert.Equal(WebAppSqlAccessState.Ok, finding.State);
        Assert.Equal(Account, finding.AccountName);
        Assert.Null(WebAppSqlAccessCheck.ToWarning(finding));
    }

    [Theory]
    [InlineData(true, true, WebAppSqlAccessState.Ok)]
    [InlineData(true, false, WebAppSqlAccessState.RoleMissing)]
    [InlineData(false, false, WebAppSqlAccessState.UserMissing)]
    public void Visible_database_decides_when_login_is_hidden(bool user, bool writer, WebAppSqlAccessState expected)
    {
        var finding = WebAppSqlAccessCheck.Classify(new(Account, false, null, true, user, true, writer));
        Assert.Equal(expected, finding.State);
    }

    [Fact]
    public void Classify_LoginMissing_ReturnsLoginMissing()
    {
        var finding = WebAppSqlAccessCheck.Classify(Observation(
            canSeeServerPrincipals: true, loginExists: false,
            canSeeDatabasePrincipals: true, userExists: null,
            isReader: false, isWriter: false));

        Assert.Equal(WebAppSqlAccessState.LoginMissing, finding.State);
        var warning = WebAppSqlAccessCheck.ToWarning(finding);
        Assert.NotNull(warning);
        Assert.Equal(WebAppSqlAccessWarning.LoginMissingCode, warning.Code);
        Assert.Equal([Account, WebAppSqlAccessCheck.BuildRemediationSql(Account, finding.State)], warning.Parameters);
    }

    [Fact]
    public void Classify_UserMissing_ReturnsUserMissing()
    {
        var finding = WebAppSqlAccessCheck.Classify(Observation(
            canSeeServerPrincipals: true, loginExists: true,
            canSeeDatabasePrincipals: true, userExists: false,
            isReader: false, isWriter: false));

        Assert.Equal(WebAppSqlAccessState.UserMissing, finding.State);
        var warning = WebAppSqlAccessCheck.ToWarning(finding);
        Assert.NotNull(warning);
        Assert.Equal(WebAppSqlAccessWarning.UserMissingCode, warning.Code);
        Assert.Equal([Account, WebAppSqlAccessCheck.BuildRemediationSql(Account, finding.State)], warning.Parameters);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public void Classify_RoleGap_ReturnsRoleMissing(bool isReader, bool isWriter)
    {
        var finding = WebAppSqlAccessCheck.Classify(Observation(
            canSeeServerPrincipals: true, loginExists: true,
            canSeeDatabasePrincipals: true, userExists: true,
            isReader: isReader, isWriter: isWriter));

        Assert.Equal(WebAppSqlAccessState.RoleMissing, finding.State);
        var warning = WebAppSqlAccessCheck.ToWarning(finding);
        Assert.NotNull(warning);
        Assert.Equal(WebAppSqlAccessWarning.RoleMissingCode, warning.Code);
        Assert.Contains("ALTER ROLE", warning.Parameters[1], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, null, true, null, "ServerPrincipalsNotReadable")]
    [InlineData(true, null, true, null, "ServerPrincipalsNotReadable")]
    [InlineData(true, true, false, null, "DatabasePrincipalsNotReadable")]
    [InlineData(true, true, true, null, "DatabasePrincipalsNotReadable")]
    public void Classify_Unreadable_ReturnsNotReadable(
        bool canSeeServerPrincipals, bool? loginExists,
        bool canSeeDatabasePrincipals, bool? userExists, string cause)
    {
        var finding = WebAppSqlAccessCheck.Classify(Observation(
            canSeeServerPrincipals, loginExists,
            canSeeDatabasePrincipals, userExists,
            isReader: false, isWriter: false));

        Assert.Equal(WebAppSqlAccessState.NotReadable, finding.State);
        var warning = WebAppSqlAccessCheck.ToWarning(finding);
        Assert.NotNull(warning);
        Assert.Equal(WebAppSqlAccessWarning.UnmeasuredCode, warning.Code);
        Assert.Equal([Account, cause], warning.Parameters);
        Assert.Equal(string.Empty, WebAppSqlAccessCheck.BuildRemediationSql(Account, finding.State));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Mapped]User")]
    [InlineData("dbo")]
    public void MissingLogin_UsesVisibleSidMapping(string? user)
    {
        var observation = new WebAppSqlAccessObservation(Account, true, false, true, user != null,
            IsReader: user != null, IsWriter: false, DatabaseUser: user);
        var warning = WebAppSqlAccessCheck.ToWarning(WebAppSqlAccessCheck.Classify(observation));
        Assert.NotNull(warning);
        var sql = warning.Parameters[1];
        Assert.Contains($"CREATE LOGIN [{Account}]", sql);
        if (user is null)
        {
            Assert.DoesNotContain("IF NOT EXISTS", sql);
            Assert.Contains($"CREATE USER [{Account}] FOR LOGIN [{Account}]", sql);
            Assert.Contains($"ALTER ROLE [db_datareader] ADD MEMBER [{Account}]", sql);
            Assert.Contains($"ALTER ROLE [db_datawriter] ADD MEMBER [{Account}]", sql);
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
    public void BuildRemediationSql_LoginMissing_GuardsUnknownUser()
    {
        var sql = WebAppSqlAccessCheck.BuildRemediationSql(Account, WebAppSqlAccessState.LoginMissing);

        Assert.Contains("CREATE LOGIN [IIS AppPool\\ExampleApp] FROM WINDOWS;", sql, StringComparison.Ordinal);
        Assert.Contains($"IF NOT EXISTS (SELECT 1 FROM sys.database_principals WHERE sid = SUSER_SID(N'{Account}'))", sql);
        Assert.Contains("CREATE USER", sql);
        Assert.Contains("ALTER ROLE", sql);
    }

    [Fact]
    public void BuildRemediationSql_UserMissing_PrintsUserAndRolesButNoLogin()
    {
        var sql = WebAppSqlAccessCheck.BuildRemediationSql(Account, WebAppSqlAccessState.UserMissing);

        Assert.DoesNotContain("CREATE LOGIN", sql, StringComparison.Ordinal);
        Assert.Contains("CREATE USER [IIS AppPool\\ExampleApp] FOR LOGIN [IIS AppPool\\ExampleApp];", sql, StringComparison.Ordinal);
        Assert.Contains("ALTER ROLE [db_datareader] ADD MEMBER [IIS AppPool\\ExampleApp];", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildRemediationSql_RoleMissing_PrintsRolesOnly()
    {
        var sql = WebAppSqlAccessCheck.BuildRemediationSql(Account, WebAppSqlAccessState.RoleMissing);

        Assert.DoesNotContain("CREATE LOGIN", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("CREATE USER", sql, StringComparison.Ordinal);
        Assert.Contains("WHERE sid = @Sid", sql, StringComparison.Ordinal);
        Assert.Contains("@UserName <> N'dbo'", sql, StringComparison.Ordinal);
        Assert.Contains("QUOTENAME(@UserName)", sql, StringComparison.Ordinal);
        Assert.Contains("ALTER ROLE [db_datawriter]", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void ToWarning_RoleMissingForRenamedUser_NamesTheDatabaseUser()
    {
        var finding = WebAppSqlAccessCheck.Classify(Observation(
            canSeeServerPrincipals: true, loginExists: true,
            canSeeDatabasePrincipals: true, userExists: true,
            isReader: true, isWriter: false) with { DatabaseUser = "Renamed" });

        var sql = WebAppSqlAccessCheck.ToWarning(finding)!.Parameters[1];
        Assert.Contains("ALTER ROLE [db_datawriter] ADD MEMBER [Renamed];", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("ADD MEMBER [IIS AppPool", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void Classify_VirtualPoolAccountAgainstRemoteSql_ReturnsUnmeasured()
    {
        // A virtual pool account only exists on the web host. Against a remote
        // SQL Server the app authenticates as the machine account, so the
        // virtual name can never have a login there: reporting LoginMissing
        // with CREATE LOGIN advice would be a permanent false positive.
        var observation = new WebAppSqlAccessObservation(
            Account, CanSeeServerPrincipals: true, LoginExists: false,
            CanSeeDatabasePrincipals: true, UserExists: null,
            IsReader: false, IsWriter: false,
            SidResolves: false, SqlServerIsLocal: false);

        var finding = WebAppSqlAccessCheck.Classify(observation);

        Assert.Equal(WebAppSqlAccessState.NotReadable, finding.State);
        Assert.Equal(WebAppSqlAccessCause.IdentityNotResolved, finding.Cause);
        var warning = WebAppSqlAccessCheck.ToWarning(finding);
        Assert.NotNull(warning);
        Assert.Equal(WebAppSqlAccessWarning.UnmeasuredCode, warning.Code);
        Assert.Equal([Account, "IdentityNotResolved"], warning.Parameters);
        Assert.Equal(string.Empty, WebAppSqlAccessCheck.BuildRemediationSql(Account, finding.State));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(null)]
    public void Classify_VirtualPoolAccountAgainstLocalOrUnknownSql_KeepsLoginMissing(bool? sqlServerIsLocal)
    {
        // Existing virtual pool accounts have resolvable SIDs, but cannot use
        // group logins. Unknown locality retains the legacy classification.
        var observation = new WebAppSqlAccessObservation(
            Account, true, false, true, null, false, false,
            SidResolves: true, SqlServerIsLocal: sqlServerIsLocal);

        var finding = WebAppSqlAccessCheck.Classify(observation);

        Assert.Equal(WebAppSqlAccessState.LoginMissing, finding.State);
        Assert.Contains("CREATE LOGIN", WebAppSqlAccessCheck.BuildRemediationSql(Account, finding.State), StringComparison.Ordinal);
    }

    [Fact]
    public void Classify_WindowsAccountWithResolvedSidButNoLogin_ReturnsUnmeasured()
    {
        // The Windows principal resolves but has no individual login, so its
        // database access may arrive through a Windows group login this
        // read-only check cannot see for another principal.
        const string account = @"CONTOSO\svc-webapp";
        var observation = new WebAppSqlAccessObservation(
            account, true, false, true, null, false, false,
            SidResolves: true);

        var finding = WebAppSqlAccessCheck.Classify(observation);

        Assert.Equal(WebAppSqlAccessState.NotReadable, finding.State);
        Assert.Equal(WebAppSqlAccessCause.IdentityNotResolved, finding.Cause);
        var warning = WebAppSqlAccessCheck.ToWarning(finding);
        Assert.NotNull(warning);
        Assert.Equal(WebAppSqlAccessWarning.UnmeasuredCode, warning.Code);
        Assert.Equal([account, "IdentityNotResolved"], warning.Parameters);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(null)]
    public void Classify_AccountWithoutResolvedSid_KeepsLoginMissing(bool? sidResolves)
    {
        const string account = @"CONTOSO\svc-webapp";
        var observation = new WebAppSqlAccessObservation(
            account, true, false, true, null, false, false,
            SidResolves: sidResolves);

        Assert.Equal(WebAppSqlAccessState.LoginMissing, WebAppSqlAccessCheck.Classify(observation).State);
    }

    [Fact]
    public void ProbeSql_IsReadOnly()
    {
        // The only SQL this check executes. CREATE/ALTER/GRANT must never
        // appear here: logins and grants are an administrator decision and
        // are only ever printed, never executed.
        Assert.Contains("SUSER_ID", WebAppSqlAccessCheck.ProbeSql, StringComparison.Ordinal);
        Assert.Contains("HAS_PERMS_BY_NAME", WebAppSqlAccessCheck.ProbeSql, StringComparison.Ordinal);
        Assert.Contains("VIEW ANY DEFINITION", WebAppSqlAccessCheck.ProbeSql, StringComparison.Ordinal);
        Assert.DoesNotContain("CREATE LOGIN", WebAppSqlAccessCheck.ProbeSql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("CREATE USER", WebAppSqlAccessCheck.ProbeSql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ALTER ROLE", WebAppSqlAccessCheck.ProbeSql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("GRANT", WebAppSqlAccessCheck.ProbeSql, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(@"CONTOSO\svc-webapp", "SomePool", @"CONTOSO\svc-webapp")]
    [InlineData("  CONTOSO\\svc-webapp  ", "SomePool", @"CONTOSO\svc-webapp")]
    [InlineData(null, "ExampleApp", @"IIS AppPool\ExampleApp")]
    [InlineData("", "ExampleApp", @"IIS AppPool\ExampleApp")]
    [InlineData("ApplicationPoolIdentity", "ExampleApp", @"IIS AppPool\ExampleApp")]
    [InlineData("NetworkService", "ExampleApp", null)]
    [InlineData("LocalSystem", "ExampleApp", null)]
    [InlineData(@"NT AUTHORITY\SYSTEM", "ExampleApp", null)]
    [InlineData(null, null, null)]
    [InlineData("", "", null)]
    public void ResolveSqlAccountName_MapsPoolIdentityToCheckableAccount(
        string? identityUserName, string? appPoolName, string? expected)
    {
        Assert.Equal(expected, WebAppSqlAccessCheck.ResolveSqlAccountName(appPoolName, identityUserName));
    }

    [Fact]
    public void ToStoredString_EmitsCodeAndParamsAsSingleLineJson()
    {
        var warning = new WebAppSqlAccessWarning(
            WebAppSqlAccessWarning.LoginMissingCode,
            [Account, "CREATE LOGIN [x] FROM WINDOWS;"],
            "No SQL Server login exists.");

        // This exact JSON shape is the storage contract parsed by the Portal render layer
        // (HostDeploymentWarningLocalizer); keep both sides in sync.
        Assert.Equal(
            @"{""code"":""SqlAccess.LoginMissing"",""params"":[""IIS AppPool\\ExampleApp"",""CREATE LOGIN [x] FROM WINDOWS;""]}",
            warning.ToStoredString());
    }

    private static WebAppSqlAccessObservation Observation(
        bool canSeeServerPrincipals, bool? loginExists,
        bool canSeeDatabasePrincipals, bool? userExists,
        bool isReader, bool isWriter)
        => new(
            Account,
            canSeeServerPrincipals,
            loginExists,
            canSeeDatabasePrincipals,
            userExists,
            isReader,
            isWriter);
}

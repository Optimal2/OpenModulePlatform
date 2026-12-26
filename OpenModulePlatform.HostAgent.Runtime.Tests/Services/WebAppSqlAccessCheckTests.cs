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

    [Fact]
    public void BuildRemediationSql_LoginMissing_PrintsLoginUserAndRoles()
    {
        var sql = WebAppSqlAccessCheck.BuildRemediationSql(Account, WebAppSqlAccessState.LoginMissing);

        Assert.Contains("CREATE LOGIN [IIS AppPool\\ExampleApp] FROM WINDOWS;", sql, StringComparison.Ordinal);
        Assert.Contains("CREATE USER [IIS AppPool\\ExampleApp] FOR LOGIN [IIS AppPool\\ExampleApp];", sql, StringComparison.Ordinal);
        Assert.Contains("ALTER ROLE [db_datareader] ADD MEMBER [IIS AppPool\\ExampleApp];", sql, StringComparison.Ordinal);
        Assert.Contains("ALTER ROLE [db_datawriter] ADD MEMBER [IIS AppPool\\ExampleApp];", sql, StringComparison.Ordinal);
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
        Assert.Contains("ALTER ROLE [db_datareader] ADD MEMBER [IIS AppPool\\ExampleApp];", sql, StringComparison.Ordinal);
        Assert.Contains("ALTER ROLE [db_datawriter] ADD MEMBER [IIS AppPool\\ExampleApp];", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void ToWarning_RoleMissingForRenamedUser_NamesTheDatabaseUser()
    {
        var finding = WebAppSqlAccessCheck.Classify(Observation(
            canSeeServerPrincipals: true, loginExists: true,
            canSeeDatabasePrincipals: true, userExists: true,
            isReader: true, isWriter: false) with { DatabaseUserName = "Renamed" });

        var sql = WebAppSqlAccessCheck.ToWarning(finding)!.Parameters[1];
        Assert.Contains("ALTER ROLE [db_datawriter] ADD MEMBER [Renamed];", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("ADD MEMBER [IIS AppPool", sql, StringComparison.Ordinal);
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

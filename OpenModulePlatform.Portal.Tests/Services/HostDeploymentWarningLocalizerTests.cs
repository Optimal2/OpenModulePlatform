using System.Globalization;
using Microsoft.Extensions.Localization;
using OpenModulePlatform.Portal.Services;

namespace OpenModulePlatform.Portal.Tests.Services;

public sealed class HostDeploymentWarningLocalizerTests
{
    [Fact]
    public void Localize_ReturnsNullOrWhitespaceUnchanged()
    {
        var localizer = new StubStringLocalizer();

        Assert.Null(HostDeploymentWarningLocalizer.Localize(null, localizer));
        Assert.Equal("   ", HostDeploymentWarningLocalizer.Localize("   ", localizer));
    }

    [Fact]
    public void Localize_KeepsPlainTextWarningAsIs()
    {
        var localizer = new StubStringLocalizer();
        const string raw = "Required config root section 'ConnectionStrings' is missing.";

        Assert.Equal(raw, HostDeploymentWarningLocalizer.Localize(raw, localizer));
    }

    [Fact]
    public void Localize_MapsNotUncPathCodeToLocalizedTemplate()
    {
        var localizer = new StubStringLocalizer();
        const string stored = @"{""code"":""OmpAuth.DataProtectionKeyPath.NotUncPath"",""params"":[""C:\\OMP\\Keys""]}";

        var result = HostDeploymentWarningLocalizer.Localize(stored, localizer);

        Assert.Equal(
            "OmpAuth:DataProtectionKeyPath 'C:\\OMP\\Keys' is not a UNC path. " +
            "A local key path will break auth-cookie sharing in load-balanced scenarios.",
            result);
    }

    [Fact]
    public void Localize_MapsMismatchCodeToLocalizedTemplate()
    {
        var localizer = new StubStringLocalizer();
        const string stored = @"{""code"":""OmpAuth.DataProtectionKeyPath.Mismatch"",""params"":[""D:\\App\\Keys"",""C:\\OMP\\Keys""]}";

        var result = HostDeploymentWarningLocalizer.Localize(stored, localizer);

        Assert.Equal(
            "OmpAuth:DataProtectionKeyPath is 'D:\\App\\Keys' but the HostAgent expects 'C:\\OMP\\Keys'. " +
            "Data protection keys must be shared across OMP web apps for auth-cookie compatibility.",
            result);
    }

    [Fact]
    public void Localize_MapsCookieNameAndApplicationNameCodes()
    {
        var localizer = new StubStringLocalizer();
        const string stored = @"{""code"":""OmpAuth.CookieName.UnexpectedValue"",""params"":["".Custom"","".OpenModulePlatform.Auth""]}"
            + "\n"
            + @"{""code"":""OmpAuth.ApplicationName.UnexpectedValue"",""params"":[""CustomApp"",""OpenModulePlatform""]}";

        var result = HostDeploymentWarningLocalizer.Localize(stored, localizer);

        Assert.Contains(
            "OmpAuth:CookieName is '.Custom' but the expected OMP default is '.OpenModulePlatform.Auth'.",
            result,
            StringComparison.Ordinal);
        Assert.Contains(
            "OmpAuth:ApplicationName is 'CustomApp' but the expected OMP default is 'OpenModulePlatform'.",
            result,
            StringComparison.Ordinal);
    }

    [Fact]
    public void Localize_KeepsUnknownCodeAsRawFallback()
    {
        var localizer = new StubStringLocalizer();
        const string stored = @"{""code"":""OmpAuth.Future.Unknown"",""params"":[""x""]}";

        Assert.Equal(stored, HostDeploymentWarningLocalizer.Localize(stored, localizer));
    }

    [Fact]
    public void Localize_KeepsMalformedJsonAsRawFallback()
    {
        var localizer = new StubStringLocalizer();
        const string stored = @"{""code"":""OmpAuth.DataProtectionKeyPath.NotUncPath"",";

        Assert.Equal(stored, HostDeploymentWarningLocalizer.Localize(stored, localizer));
    }

    [Fact]
    public void Localize_MapsSqlAccessLoginMissingCodeWithAccountAndSql()
    {
        var localizer = new StubStringLocalizer();
        const string stored = @"{""code"":""SqlAccess.LoginMissing"",""params"":[""IIS AppPool\\ExampleApp"",""CREATE LOGIN [IIS AppPool\\ExampleApp] FROM WINDOWS;""]}";

        var result = HostDeploymentWarningLocalizer.Localize(stored, localizer);

        Assert.Contains(@"IIS AppPool\ExampleApp", result, StringComparison.Ordinal);
        Assert.Contains("has no SQL Server login", result, StringComparison.Ordinal);
        Assert.Contains(@"CREATE LOGIN [IIS AppPool\ExampleApp] FROM WINDOWS;", result, StringComparison.Ordinal);
    }

    [Fact]
    public void Localize_MapsSqlAccessUserMissingAndRoleMissingCodes()
    {
        var localizer = new StubStringLocalizer();
        const string stored = @"{""code"":""SqlAccess.UserMissing"",""params"":[""CONTOSO\\svc-webapp"",""CREATE USER [x];""]}"
            + "\n"
            + @"{""code"":""SqlAccess.RoleMissing"",""params"":[""CONTOSO\\svc-webapp"",""ALTER ROLE [db_datareader] ADD MEMBER [x];""]}";

        var result = HostDeploymentWarningLocalizer.Localize(stored, localizer);

        Assert.Contains("has a SQL Server login but no user", result, StringComparison.Ordinal);
        Assert.Contains("CREATE USER [x];", result, StringComparison.Ordinal);
        Assert.Contains("missing database role membership", result, StringComparison.Ordinal);
        Assert.Contains("ALTER ROLE [db_datareader] ADD MEMBER [x];", result, StringComparison.Ordinal);
    }

    [Fact]
    public void Localize_MapsSqlAccessUnmeasuredCode()
    {
        var localizer = new StubStringLocalizer();
        const string stored = @"{""code"":""SqlAccess.Unmeasured"",""params"":[""IIS AppPool\\ExampleApp""]}";

        var result = HostDeploymentWarningLocalizer.Localize(stored, localizer);

        Assert.Contains("could not be verified", result, StringComparison.Ordinal);
        Assert.Contains("unmeasured, not as ok", result, StringComparison.Ordinal);
        Assert.DoesNotContain("CREATE LOGIN", result, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("en-US")]
    [InlineData("sv")]
    [InlineData("sv-SE")]
    public void Localize_UnmeasuredExplainsEachCauseAndPreservesLegacyText(string culture)
    {
        var previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
            var localizer = Pages.PageHandlerHarness.PortalLocalizer();
            const string account = @"CONTOSO\svc-webapp";
            string? Render(string? cause)
            {
                string[] parameters = cause is null ? [account] : [account, cause];
                var stored = System.Text.Json.JsonSerializer.Serialize(new { code = "SqlAccess.Unmeasured", @params = parameters });
                return HostDeploymentWarningLocalizer.Localize(stored, localizer);
            }

            string Expected(string template)
            {
                var text = localizer[template, account];
                if (culture.StartsWith("sv", StringComparison.Ordinal))
                {
                    Assert.False(text.ResourceNotFound);
                    Assert.NotEqual(string.Format(CultureInfo.InvariantCulture, template, account), text.Value);
                }

                return text.Value;
            }

            var expected = Expected("Database access for the IIS application pool account '{0}' could not be verified: the HostAgent connection cannot read SQL Server principals. Treated as unmeasured, not as ok.");
            Assert.Equal(expected, Render(null));
            Assert.Equal(expected, Render("FutureCause"));
            var messages = new HashSet<string>();
            foreach (var (cause, template) in new[]
            {
                ("ServerPrincipalsNotReadable", "Database access for '{0}' is unmeasured. The HostAgent cannot read SQL Server logins."),
                ("DatabasePrincipalsNotReadable", "Database access for '{0}' is unmeasured. The HostAgent cannot read database users."),
                ("IdentityNotResolved", "Database access for '{0}' is unmeasured. The HostAgent could not determine the SQL login for the application pool."),
                ("ProbeFailed", "Database access for '{0}' is unmeasured. The SQL access check failed."),
            })
            {
                var message = Render(cause);
                Assert.NotNull(message);
                Assert.Contains(account, message, StringComparison.Ordinal);
                Assert.Equal(Expected(template), message);
                Assert.True(messages.Add(message));
            }
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    [Fact]
    public void Localize_KeepsSqlAccessCodeWithWrongParamCountAsRawFallback()
    {
        var localizer = new StubStringLocalizer();
        const string stored = @"{""code"":""SqlAccess.LoginMissing"",""params"":[""only-account""]}";

        Assert.Equal(stored, HostDeploymentWarningLocalizer.Localize(stored, localizer));
    }

    [Fact]
    public void Localize_HandlesMixedStructuredAndPlainLines()
    {
        var localizer = new StubStringLocalizer();
        const string stored = @"{""code"":""OmpAuth.DataProtectionKeyPath.NotUncPath"",""params"":[""C:\\OMP\\Keys""]}"
            + "\r\n"
            + "Deploy-set inconsistency in set 'default': versions differ.";

        var result = HostDeploymentWarningLocalizer.Localize(stored, localizer);

        Assert.Contains("is not a UNC path", result, StringComparison.Ordinal);
        Assert.Contains("Deploy-set inconsistency", result, StringComparison.Ordinal);
    }

    private sealed class StubStringLocalizer : IStringLocalizer
    {
        public LocalizedString this[string name]
            => new(name, name);

        public LocalizedString this[string name, params object[] arguments]
            => new(name, string.Format(CultureInfo.InvariantCulture, name, arguments));

        public IEnumerable<LocalizedString> GetAllStrings(bool includeParentCultures)
            => [];
    }
}

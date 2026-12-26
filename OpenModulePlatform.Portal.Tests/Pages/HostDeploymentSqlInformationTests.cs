using System.Globalization;
using System.Text.Json;
using OpenModulePlatform.Portal.Models;
using OpenModulePlatform.Portal.Pages.Admin;
using OpenModulePlatform.Portal.Services;

namespace OpenModulePlatform.Portal.Tests.Pages;

public sealed class HostDeploymentSqlInformationTests
{
    private static string Unmeasured(string account, string? cause)
    {
        string[] parameters = cause is null ? [account] : [account, cause];
        return JsonSerializer.Serialize(new { code = "SqlAccess.Unmeasured", @params = parameters });
    }

    private static HostAppDeploymentStateRow Row(Guid host, string warning) => new()
    {
        HostId = host, HostKey = host.ToString(), AppInstanceId = Guid.NewGuid(), DeploymentState = 2, LastWarning = warning
    };

    [Theory]
    [InlineData("en-US")]
    [InlineData("sv-SE")]
    public void UnmeasuredOnlyStaysInSyncWithOneLinePerHostAndCause(string culture)
    {
        var previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
            var localizer = PageHandlerHarness.PortalLocalizer();
            var host = Guid.NewGuid();
            var other = Guid.NewGuid();
            string?[] causes = ["ServerPrincipalsNotReadable", "DatabasePrincipalsNotReadable", "IdentityNotResolved", "ProbeFailed", null];
            var rows = causes.SelectMany(cause => new[]
            {
                Row(host, Unmeasured("first", cause)),
                Row(host, Unmeasured("second", cause)),
                Row(other, Unmeasured("third", cause))
            }).ToArray();
            foreach (var row in rows)
            {
                Assert.False(HostDeploymentsModel.IsInterestingAppDeployment(row));
                Assert.True(string.IsNullOrWhiteSpace(HostDeploymentsModel.LocalizeDiagnosticWarning(row.LastWarning, localizer)));
            }

            var lines = HostDeploymentsModel.HostSqlInformation(rows, localizer).ToArray();
            Assert.Equal(10, lines.Length);
            const string template = "{0} · Affected apps: {1}. Example: {2}";
            if (culture == "sv-SE")
            {
                Assert.False(localizer[template].ResourceNotFound);
            }
            foreach (var cause in causes)
            {
                var first = HostDeploymentWarningLocalizer.Localize(Unmeasured("first", cause), localizer);
                var third = HostDeploymentWarningLocalizer.Localize(Unmeasured("third", cause), localizer);
                Assert.Contains(localizer[template, host, 2, first!].Value, lines);
                Assert.Contains(localizer[template, other, 1, third!].Value, lines);
            }
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    [Theory]
    [InlineData("SqlAccess.UserMissing")]
    [InlineData("SqlAccess.LoginMissing")]
    [InlineData("SqlAccess.RoleMissing")]
    [InlineData(null)]
    public void GenuineWarningsStillNeedAttentionAloneAndMixed(string? code)
    {
        var localizer = PageHandlerHarness.PortalLocalizer();
        var warning = code is null ? "Missing configuration" : JsonSerializer.Serialize(new { code, @params = new[] { "account", "hint" } });
        var info = Unmeasured("account", "ProbeFailed");
        var row = Row(Guid.NewGuid(), warning);
        foreach (var value in new[] { warning, $"{info}\r\n{warning}\n{info}" })
        {
            row.LastWarning = value;
            Assert.True(HostDeploymentsModel.IsInterestingAppDeployment(row));
            Assert.Equal(HostDeploymentWarningLocalizer.Localize(warning, localizer),
                HostDeploymentsModel.LocalizeDiagnosticWarning(value, localizer));
        }
        Assert.Single(HostDeploymentsModel.HostSqlInformation([row], localizer));
    }
}

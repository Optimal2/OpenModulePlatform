using OpenModulePlatform.HostAgent.Runtime.Models;
using OpenModulePlatform.HostAgent.Runtime.Services;

namespace OpenModulePlatform.HostAgent.Runtime.Tests.Services;

public sealed class ServiceStartModePolicyTests
{
    private const string ServiceName = "OMP.Example";
    private const string DisplayName = "OMP Example";
    private const string ExecutablePath = @"C:\Program Files\OMP\Example.exe";
    private const string QuotedExecutablePath = "\"" + ExecutablePath + "\"";

    [Theory]
    [InlineData(@"EXAMPLE\service-account", "delayed-auto")]
    [InlineData(@".\service-account", "delayed-auto")]
    [InlineData(@"EXAMPLE\LocalSystem", "delayed-auto")]
    [InlineData("LocalSystem", "auto")]
    [InlineData(@".\LocalSystem", "auto")]
    [InlineData(@"nt authority\system", "auto")]
    [InlineData("LocalService", "auto")]
    [InlineData(@"NT AUTHORITY\LocalService", "auto")]
    [InlineData(@"NT AUTHORITY\LOCAL SERVICE", "auto")]
    [InlineData("NetworkService", "auto")]
    [InlineData(@"NT AUTHORITY\NetworkService", "auto")]
    [InlineData(@"NT AUTHORITY\NETWORK SERVICE", "auto")]
    [InlineData(@" nt service\Example ", "auto")]
    [InlineData("", "auto")]
    [InlineData("  ", "auto")]
    [InlineData(null, "auto")]
    public void RuntimeBuildersApplyPolicyToCreateAndConfig(string? accountName, string expected)
    {
        var settings = new HostAgentSettings();
        foreach (var verb in new[] { "create", "config" })
        {
            AssertSelfUpgradeArguments(verb, accountName, settings.UseDelayedAutoStartForCustomAccounts, expected);
            AssertServiceAppArguments(verb, accountName, settings.UseDelayedAutoStartForCustomAccounts, expected);
        }
    }

    [Theory]
    [InlineData("create")]
    [InlineData("config")]
    public void RuntimeBuildersKeepLegacyArgumentsWhenDisabled(string verb)
    {
        const string accountName = @"EXAMPLE\service-account";
        AssertSelfUpgradeArguments(verb, accountName, enabled: false, "auto");
        AssertServiceAppArguments(verb, accountName, enabled: false, "auto");
    }

    [Theory]
    [InlineData(@"EXAMPLE\service-account", "delayed-auto")]
    [InlineData("LocalSystem", "auto")]
    public void ServiceAppAppliesStartModeAfterChangingAccount(string accountName, string expected)
    {
        var arguments = WindowsServiceControl.CreateAccountChangeStartModeArguments(ServiceName, accountName, true);
        Assert.NotNull(arguments);
        Assert.Equal(["config", ServiceName, "start=", expected], arguments);
        Assert.Null(WindowsServiceControl.CreateAccountChangeStartModeArguments(ServiceName, accountName, false));
    }

    [Fact]
    public void SelfUpgradeMergesInstallerOptOutWithPackagedDefaultRegardlessOfCasing()
    {
        var settings = HostAgentSelfUpgradeService.MergeSettingsJson(
            null, """{"HostAgent":{"UseDelayedAutoStartForCustomAccounts":true}}""");
        var merged = HostAgentSelfUpgradeService.MergeSettingsJson(
            settings, """{"hostAgent":{"useDelayedAutoStartForCustomAccounts":false}}""");

        var hostAgent = Assert.Single(merged!).Value!.AsObject();
        Assert.False(Assert.Single(hostAgent).Value!.GetValue<bool>());
    }

    [Theory]
    [InlineData("demand")]
    [InlineData("disabled")]
    [InlineData("delayed-auto")]
    public void PolicyPreservesExplicitStartMode(string startMode)
        => Assert.Equal(startMode, ServiceStartModePolicy.Resolve(startMode, @"EXAMPLE\service-account", true));

    [Theory]
    [InlineData(@"EXAMPLE\service-account", "2 AUTO_START", true, false)]
    [InlineData(@"EXAMPLE\service-account", "2 AUTO_START  (DELAYED)", true, true)]
    [InlineData(@"EXAMPLE\service-account", "2 AUTO_START", false, true)]
    [InlineData(@"EXAMPLE\service-account", "2 AUTO_START  (DELAYED)", false, true)]
    [InlineData("LocalSystem", "2 AUTO_START", true, true)]
    [InlineData("LocalSystem", "2 AUTO_START  (DELAYED)", true, false)]
    public void ServiceAppConfigurationChecksDelayedStart(
        string accountName, string startType, bool enabled, bool expectedMatch)
    {
        var output = $"""
            START_TYPE         : {startType}
            BINARY_PATH_NAME   : {QuotedExecutablePath}
            DISPLAY_NAME       : {DisplayName}
            SERVICE_START_NAME : {accountName}
            """;

        Assert.Equal(expectedMatch, WindowsServiceControl.ServiceConfigMatches(
            output, QuotedExecutablePath, DisplayName, enabled, out var actualAccount));
        Assert.Equal(accountName, actualAccount);
    }

    private static void AssertSelfUpgradeArguments(string verb, string? accountName, bool enabled, string expected)
    {
        var arguments = HostAgentSelfUpgradeService.CreateServiceArguments(
            verb, ServiceName, ExecutablePath, [$"--service-name={ServiceName}"], version: null, accountName, enabled);

        Assert.Equal(
            [verb, ServiceName, "binPath=", $"{QuotedExecutablePath} --service-name={ServiceName}", "start=", expected, "DisplayName=", DisplayName],
            arguments);
    }

    private static void AssertServiceAppArguments(string verb, string? accountName, bool enabled, string expected)
    {
        var arguments = WindowsServiceControl.CreateServiceArguments(
            verb, ServiceName, QuotedExecutablePath, DisplayName, accountName, enabled);

        Assert.Equal(
            [verb, ServiceName, "binPath=", QuotedExecutablePath, "start=", expected, "DisplayName=", DisplayName],
            arguments);
    }
}

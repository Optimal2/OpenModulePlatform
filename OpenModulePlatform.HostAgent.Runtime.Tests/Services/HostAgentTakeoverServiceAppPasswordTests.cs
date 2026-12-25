using System.Text.Json.Nodes;
using OpenModulePlatform.HostAgent.Runtime.Models;
using OpenModulePlatform.HostAgent.Runtime.Services;

namespace OpenModulePlatform.HostAgent.Runtime.Tests.Services;

public sealed class HostAgentTakeoverServiceAppPasswordTests
{
    private const string Password = "synthetic-value";

    [Theory]
    [InlineData("service-app:default", "")]
    [InlineData("", "hostagent:self-upgrade")]
    public void DefaultPassword_IsRemovedWhenACredentialKeyReplacesIt(string serviceAppKey, string selfUpgradeKey)
    {
        var settings = new HostAgentSettings { ServiceAppPasswordCredentialKey = serviceAppKey };
        settings.SelfUpgrade.ServiceAccountPasswordCredentialKey = selfUpgradeKey;
        var hostAgent = new JsonObject { ["ServiceAppUserName"] = "account", ["ServiceAppPassword"] = Password };

        HostAgentSelfUpgradeService.ScrubReplacedServiceAppPasswords(hostAgent, settings);

        Assert.False(hostAgent.ContainsKey("ServiceAppPassword"));
        Assert.True(hostAgent.ContainsKey("ServiceAppUserName"));
    }

    [Fact]
    public void DefaultPassword_IsKeptWhenItIsTheOnlySource()
    {
        var hostAgent = new JsonObject { ["ServiceAppPassword"] = Password };

        HostAgentSelfUpgradeService.ScrubReplacedServiceAppPasswords(hostAgent, new HostAgentSettings());

        Assert.True(hostAgent.ContainsKey("ServiceAppPassword"));
    }

    [Fact]
    public void OverridePassword_IsRemovedOnlyWhenThatOverrideHasACredentialKey()
    {
        var settings = new HostAgentSettings();
        settings.ServiceAppIdentityOverrides["with-key"] = new HostAgentServiceAppIdentitySettings
        {
            Password = Password,
            PasswordCredentialKey = "service-app:with-key"
        };
        settings.ServiceAppIdentityOverrides["without-key"] = new HostAgentServiceAppIdentitySettings
        {
            Password = Password
        };
        var withKey = new JsonObject { ["Password"] = Password };
        var withoutKey = new JsonObject { ["Password"] = Password };
        var hostAgent = new JsonObject
        {
            ["ServiceAppIdentityOverrides"] = new JsonObject
            {
                ["with-key"] = withKey,
                ["without-key"] = withoutKey
            }
        };

        HostAgentSelfUpgradeService.ScrubReplacedServiceAppPasswords(hostAgent, settings);

        Assert.False(withKey.ContainsKey("Password"));
        Assert.True(withoutKey.ContainsKey("Password"));
    }
}

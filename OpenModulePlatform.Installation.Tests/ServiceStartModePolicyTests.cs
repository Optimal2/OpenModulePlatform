using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using OpenModulePlatform.HostAgent.Runtime.Services;

namespace OpenModulePlatform.Installation.Tests;

public sealed class ServiceStartModePolicyTests
{
    private const string ExecutablePath = @"C:\Program Files\OMP\HostAgent.exe";
    private const string CustomAccount = @"EXAMPLE\service-account";
    private static readonly HostAgentBootstrapServiceIdentity Identity =
        new("OMP.HostAgent", "OMP.HostAgent.1.2.3", @"C:\Program Files\OMP", "OMP HostAgent 1.2.3", "1.2.3");

    [Theory]
    [InlineData(CustomAccount, "delayed-auto")]
    [InlineData("LocalSystem", "auto")]
    [InlineData(@".\LocalSystem", "auto")]
    [InlineData(@"NT AUTHORITY\SYSTEM", "auto")]
    [InlineData("LocalService", "auto")]
    [InlineData(@"NT AUTHORITY\LocalService", "auto")]
    [InlineData("NetworkService", "auto")]
    [InlineData(@"NT AUTHORITY\NetworkService", "auto")]
    [InlineData(@"NT SERVICE\Example", "auto")]
    [InlineData("", "auto")]
    public void InstallerAndSelfUpgradeUseTheSameStartMode(string accountName, string expected)
    {
        var options = new HostAgentInstallOptions { ServiceAccountName = accountName };
        // The runtime's internal builder is already visible to its own test assembly.
        // Compare both builders here without expanding that friend-assembly contract.
        var selfUpgradeBuilder = typeof(HostAgentSelfUpgradeService)
            .GetMethod("CreateServiceArguments", BindingFlags.NonPublic | BindingFlags.Static)!
            .CreateDelegate<Func<string, string, string, IReadOnlyList<string>, string?, string?, bool, string[]>>();

        foreach (var verb in new[] { "create", "config" })
        {
            var installerArguments = InstallationEngine.CreateServiceArguments(
                verb, options, Identity, ExecutablePath, serviceAccountPassword: "");
            var selfUpgradeArguments = selfUpgradeBuilder(
                verb, Identity.ServiceName, ExecutablePath, [], Identity.Version, accountName, true);

            Assert.Equal(expected, GetStartMode(installerArguments));
            Assert.Equal(GetStartMode(installerArguments), GetStartMode(selfUpgradeArguments));
        }
    }

    [Theory]
    [InlineData("create")]
    [InlineData("config")]
    public void InstallerKeepsLegacyArgumentsWhenDisabled(string verb)
    {
        var options = new HostAgentInstallOptions
        {
            ServiceAccountName = CustomAccount,
            UseDelayedAutoStartForCustomAccounts = false
        };
        const string password = "test-password";
        var arguments = InstallationEngine.CreateServiceArguments(verb, options, Identity, ExecutablePath, password);

        Assert.Equal(
            [verb, Identity.ServiceName, "binPath=", $"\"{ExecutablePath}\" --service-name={Identity.ServiceName}",
                "start=", "auto", "DisplayName=", Identity.DisplayName, "obj=", CustomAccount, "password=", password],
            arguments);
    }

    [Fact]
    public void InstallerConfigUsesExistingAccountWhenAccountIsNotSpecified()
    {
        var arguments = InstallationEngine.CreateServiceArguments(
            "config", new HostAgentInstallOptions(), Identity, ExecutablePath, "", CustomAccount);

        Assert.Equal("delayed-auto", GetStartMode(arguments));
        Assert.DoesNotContain("obj=", arguments);
    }

    [Theory]
    [InlineData("""{"hostAgent":{}}""", true)]
    [InlineData("""{"hostAgent":{"useDelayedAutoStartForCustomAccounts":false}}""", false)]
    public void BootstrapOptionFlowsIntoHostAgentConfiguration(string bootstrapJson, bool expected)
    {
        var config = JsonSerializer.Deserialize<BootstrapConfig>(bootstrapJson, BootstrapConfigLoader.SerializerOptions)!;
        config.ArtifactStoreRoot = Identity.InstallPath;
        config.Sql.Server = ".";
        var settings = JsonNode.Parse("""{"hostAgent":{"useDelayedAutoStartForCustomAccounts":true}}""")!;
        var credentialPlan = InstallationEngine.CreateHostAgentCredentialPlan(config, Identity.InstallPath);
        InstallationEngine.SynchronizeHostAgentSettings(settings, config, credentialPlan, Identity);

        Assert.Equal(expected, config.HostAgent.UseDelayedAutoStartForCustomAccounts);
        var hostAgent = settings["hostAgent"]!.AsObject();
        Assert.False(hostAgent.ContainsKey("useDelayedAutoStartForCustomAccounts"));
        Assert.Equal(expected, hostAgent["UseDelayedAutoStartForCustomAccounts"]!.GetValue<bool>());
    }

    private static string GetStartMode(string[] arguments) => arguments[Array.IndexOf(arguments, "start=") + 1];
}

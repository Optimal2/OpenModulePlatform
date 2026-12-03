using OpenModulePlatform.HostAgent.Runtime.Models;
using OpenModulePlatform.HostAgent.Runtime.Services;

namespace OpenModulePlatform.HostAgent.Runtime.Tests.Services;

public sealed class HostAgentServiceRecoveryRuntimeDirectoryTests
{
    [Theory]
    [InlineData(false, "create")]
    [InlineData(true, "config")]
    public void EnsureServiceAppliesRecoveryToNewAndExistingServices(bool serviceExists, string verb)
    {
        const string serviceName = "Contoso.HostAgent.1.2.3";
        var commands = new List<string[]>();
        HostAgentSelfUpgradeService.EnsureService(serviceName, @"C:\OMP\HostAgent.exe", [],
            new HostAgentUpgradeSettings(), "1.2.3", useDelayedAutoStartForCustomAccounts: false, serviceExists, commands.Add);

        Assert.Equal(verb, commands[0][0]);
        Assert.Equal(["failure", serviceName, "reset=", "86400", "actions=", "restart/5000/restart/30000/none/0"],
            Assert.Single(commands, command => command[0] == "failure"));
    }
}

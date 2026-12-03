using OpenModulePlatform.HostAgent.Runtime.Services;

namespace OpenModulePlatform.Installation.Tests;

public sealed class HostAgentInstallationRecoveryRuntimeDirectoryTests
{
    [Fact]
    public void InstallerAppliesHostAgentServiceRecoveryActions()
    {
        const string serviceName = "Contoso.HostAgent.1.2.3";
        string? fileName = null;
        string[]? arguments = null;

        InstallationEngine.ApplyHostAgentServiceRecovery(
            serviceName,
            (processPath, processArguments) =>
            {
                fileName = processPath;
                arguments = processArguments.ToArray();
            });

        Assert.Equal("sc.exe", Path.GetFileName(fileName));
        Assert.Equal(HostAgentSelfUpgradeService.CreateServiceRecoveryArguments(serviceName), arguments);
    }
}

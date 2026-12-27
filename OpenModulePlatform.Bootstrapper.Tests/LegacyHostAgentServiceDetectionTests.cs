using OpenModulePlatform.Bootstrapper;
using OpenModulePlatform.Installation;

namespace OpenModulePlatform.Bootstrapper.Tests;

/// <summary>
/// The bootstrapper leaves a host alone for self-upgrade when another HostAgent service is
/// installed. A service under an older prefix counts only when the profile lists that
/// prefix in HostAgent:LegacyHostAgentServiceNamePrefixes. "Legacy.*" is made up.
/// </summary>
public sealed class LegacyHostAgentServiceDetectionTests
{
    private static readonly HostAgentBootstrapServiceIdentity Identity =
        new("OMP.HostAgent", "OMP.HostAgent.1.2.3", @"C:\Program Files\OMP", "OMP HostAgent 1.2.3", "1.2.3");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LegacyPrefixedService_CountsOnlyWhenConfigured(bool configured)
    {
        var config = new BootstrapConfig();
        if (configured)
        {
            config.HostAgent.LegacyHostAgentServiceNamePrefixes = ["Legacy.HostAgent"];
        }

        // Not the HostAgent executable, so only the service name can match.
        WindowsServiceCandidate[] services = [new("Legacy.HostAgent.0.9.0", @"C:\Other\Legacy.exe")];

        Assert.Equal(configured, Program.OtherHostAgentServiceExists(config, Identity, () => services));
    }

    [Fact]
    public void BuiltInPrefixedService_CountsWithoutConfiguration()
    {
        WindowsServiceCandidate[] services = [new("OpenModulePlatform.HostAgent.0.9.0", @"C:\Other\Other.exe")];

        Assert.True(Program.OtherHostAgentServiceExists(new BootstrapConfig(), Identity, () => services));
    }
}

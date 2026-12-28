using OpenModulePlatform.HostAgent.Runtime.Models;
using OpenModulePlatform.HostAgent.Runtime.Services;

namespace OpenModulePlatform.HostAgent.Runtime.Tests.Services;

public sealed class HostAgentSupersededServiceCleanupTests
{
    private static readonly string TestRoot = Path.Join(Path.GetTempPath(), "omp-superseded-service-cleanup");
    private static readonly string HostAgentExecutable = Path.Join(
        TestRoot,
        "Legacy",
        "OpenModulePlatform.HostAgent.WindowsService.exe");

    [Fact]
    public void UnrelatedExecutableBelowLegacyPrefix_IsNotSelectedForRemoval()
    {
        var settings = new HostAgentSettings
        {
            LegacyHostAgentServiceNamePrefixes = ["Contoso.Finance"]
        };
        var unrelatedExecutable = Path.Join(TestRoot, "Reports", "Reports.exe");

        Assert.False(ShouldRemove("Contoso.Finance.Reports", unrelatedExecutable, settings));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void UnreadableExecutable_IsNotSelectedForRemoval(string? executablePath)
    {
        var settings = new HostAgentSettings
        {
            LegacyHostAgentServiceNamePrefixes = ["Legacy.HostAgent"]
        };

        Assert.False(ShouldRemove("Legacy.HostAgent.0.9.0", executablePath, settings));
    }

    [Fact]
    public void LegacyHostAgentExecutable_IsSelectedForRemoval()
    {
        var settings = new HostAgentSettings
        {
            LegacyHostAgentServiceNamePrefixes = ["Legacy.HostAgent"]
        };
        var mixedCaseExecutable = Path.Join(
            TestRoot,
            "Legacy",
            "OPENMODULEPLATFORM.HOSTAGENT.WINDOWSSERVICE.EXE");

        Assert.True(ShouldRemove("Legacy.HostAgent.0.9.0", mixedCaseExecutable, settings));
    }

    [Fact]
    public void LegacyPrefixOverlappingWorkerManager_IsNotSelectedForRemoval()
    {
        var settings = new HostAgentSettings
        {
            LegacyHostAgentServiceNamePrefixes = ["Legacy.WorkerManager.HostAgent"],
            LegacyWorkerManagerServiceNamePrefixes = ["Legacy.WorkerManager"]
        };

        Assert.False(ShouldRemove("Legacy.WorkerManager.HostAgent.0.9.0", HostAgentExecutable, settings));
    }

    [Fact]
    public void Sentinel_IsNotSelectedForRemoval()
    {
        Assert.False(ShouldRemove("OMP.HostAgent.Sentinel", HostAgentExecutable, new HostAgentSettings()));
    }

    private static bool ShouldRemove(
        string serviceName,
        string? executablePath,
        HostAgentSettings settings)
        => HostAgentSelfUpgradeService.ShouldRemoveSupersededHostAgentService(
            serviceName,
            executablePath,
            settings,
            "OMP.HostAgent");
}

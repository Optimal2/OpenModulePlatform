using Microsoft.Extensions.Configuration;
using OpenModulePlatform.HostAgent.Runtime.Models;
using OpenModulePlatform.HostAgent.Runtime.Services;

namespace OpenModulePlatform.HostAgent.Runtime.Tests.Services;

/// <summary>
/// Services installed under an older prefix are recognised only through the configured
/// legacy prefix lists; the built-in lists carry only the platform's own prefixes.
/// "Legacy.*" is a made-up prefix used throughout.
/// </summary>
public sealed class LegacyServiceNamePrefixTests
{
    [Fact]
    public void BuiltInLists_CarryOnlyThePlatformPrefixes()
    {
        Assert.Equal(["OMP.HostAgent", "OpenModulePlatform.HostAgent"], HostAgentServiceNames.BuiltInHostAgentServiceNamePrefixes);
        Assert.Equal(["OMP.WorkerManager", "OpenModulePlatform.WorkerManager"], HostAgentServiceNames.BuiltInWorkerManagerServiceNamePrefixes);
    }

    [Fact]
    public void Settings_DefaultToNoLegacyPrefixes()
    {
        var settings = new HostAgentSettings();

        Assert.Empty(settings.LegacyHostAgentServiceNamePrefixes);
        Assert.Empty(settings.LegacyWorkerManagerServiceNamePrefixes);
        Assert.Equal(
            HostAgentServiceNames.BuiltInHostAgentServiceNamePrefixes.Order(StringComparer.Ordinal),
            HostAgentServiceNames.GetHostAgentPrefixes(settings).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Settings_BindFromTheHostAgentSection()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["HostAgent:LegacyHostAgentServiceNamePrefixes:0"] = "Legacy.HostAgent",
                ["HostAgent:LegacyWorkerManagerServiceNamePrefixes:0"] = "Legacy.WorkerManager"
            })
            .Build();

        var settings = configuration.GetSection(HostAgentSettings.SectionName).Get<HostAgentSettings>()!;

        Assert.Equal(["Legacy.HostAgent"], settings.LegacyHostAgentServiceNamePrefixes);
        Assert.Equal(["Legacy.WorkerManager"], settings.LegacyWorkerManagerServiceNamePrefixes);
    }

    [Theory]
    [InlineData(@"""C:\OMP Runtime\Services\HostAgent\OpenModulePlatform.HostAgent.WindowsService.exe"" --environment Production", true)]
    [InlineData(@"""C:\OMP\OpenModulePlatform.HostAgent.WindowsService.exe""", true)]
    [InlineData(@"C:\OMP Runtime\Services\HostAgent\OpenModulePlatform.HostAgent.WindowsService.exe --environment Production", true)]
    [InlineData(@"C:\Tools.exe.d\openmoduleplatform.hostagent.windowsservice.EXE", true)]
    [InlineData(@"\??\C:\OMP\OpenModulePlatform.HostAgent.WindowsService.exe", true)]
    [InlineData(@"C:\OMP\OpenModulePlatform.HostAgent.WindowsService.exe.old", false)]
    [InlineData(@"C:\OMP\Other.exe C:\OMP\OpenModulePlatform.HostAgent.WindowsService.exe", false)]
    public void IsHostAgentWindowsServiceExecutable_ReadsRegisteredBinaryPaths(string binaryPathName, bool expected)
        => Assert.Equal(expected, HostAgentServiceNames.IsHostAgentWindowsServiceExecutable(
            WindowsServiceQuery.TryExtractExecutablePath(binaryPathName)));

    [Fact]
    public void GetKnownPrefixes_AddsConfiguredLegacyAndServiceNamePrefixes()
    {
        var prefixes = HostAgentServiceNames.GetKnownPrefixesIncludingOverlaps("Contoso.HostAgent.", [" Legacy.HostAgent. ", "", "legacy.hostagent"]);

        Assert.Contains("OMP.HostAgent", prefixes);
        Assert.Contains("OpenModulePlatform.HostAgent", prefixes);
        Assert.Contains("Contoso.HostAgent", prefixes);
        Assert.Contains("Legacy.HostAgent", prefixes);
        Assert.Equal(4, prefixes.Count);
    }

    [Theory]
    [InlineData("Legacy.HostAgent", true)]
    [InlineData("Legacy.HostAgent.1.2.3", true)]
    [InlineData("Legacy.HostAgent", false)]
    [InlineData("Legacy.HostAgent.1.2.3", false)]
    public void SelfUpgradeFilter_RecognisesLegacyHostAgentOnlyWhenConfigured(string serviceName, bool configured)
    {
        var settings = new HostAgentSettings();
        if (configured)
        {
            settings.LegacyHostAgentServiceNamePrefixes = ["Legacy.HostAgent"];
        }

        var isHostAgentService = HostAgentSelfUpgradeService.CreateHostAgentServiceFilter(settings, "OMP.HostAgent");

        Assert.Equal(configured, isHostAgentService(serviceName));
    }

    [Theory]
    [InlineData("Legacy")]
    [InlineData("Legacy.")]
    [InlineData(".HostAgent")]
    public void NormalizePrefixes_IgnoresSingleSegmentLegacyPrefixes(string configured)
    {
        var prefixes = HostAgentServiceNames.GetHostAgentPrefixes([configured]);

        Assert.DoesNotContain(configured.Trim().TrimEnd('.'), prefixes, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(
            HostAgentServiceNames.BuiltInHostAgentServiceNamePrefixes.Order(StringComparer.Ordinal),
            prefixes.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void GetIgnoredLegacyPrefixes_NamesIgnoredValues()
    {
        var ignored = HostAgentServiceNames.GetIgnoredLegacyPrefixes(
            ["Legacy", "Legacy.", ".HostAgent", string.Empty, "  ", "Legacy.HostAgent", "Legacy.WorkerManager"]);

        Assert.Equal(["Legacy", ".HostAgent"], ignored);
    }

    [Theory]
    [InlineData("OMP.WorkerManager", null)]
    [InlineData("OMP.WorkerManager.Legacy", null)]
    [InlineData("Legacy.WorkerManager", "Legacy.WorkerManager")]
    [InlineData("Legacy.WorkerManager.HostAgent", "Legacy.WorkerManager")]
    [InlineData("Legacy.WorkerManager", "Legacy.WorkerManager.HostAgent")]
    public void LegacyHostAgentPrefixOverlappingWorkerManager_IsIgnored(
        string hostAgentPrefix,
        string? workerManagerPrefix)
    {
        var settings = new HostAgentSettings { LegacyHostAgentServiceNamePrefixes = [hostAgentPrefix] };
        if (workerManagerPrefix is not null)
        {
            settings.LegacyWorkerManagerServiceNamePrefixes = [workerManagerPrefix];
        }

        var prefixes = HostAgentServiceNames.GetHostAgentPrefixes(settings);

        Assert.DoesNotContain(hostAgentPrefix, prefixes, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void NonOverlappingLegacyHostAgentPrefix_IsRetained()
    {
        var settings = new HostAgentSettings
        {
            LegacyHostAgentServiceNamePrefixes = ["Contoso.Finance"],
            LegacyWorkerManagerServiceNamePrefixes = ["Legacy.WorkerManager"]
        };

        Assert.Contains("Contoso.Finance", HostAgentServiceNames.GetHostAgentPrefixes(settings));
    }

    [Theory]
    [InlineData("Legacy.Finance")]
    [InlineData("Legacy.HostAgent.1.0")]
    public void SelfUpgradeFilter_IgnoresSingleSegmentLegacyPrefix(string serviceName)
    {
        var settings = new HostAgentSettings { LegacyHostAgentServiceNamePrefixes = ["Legacy"] };

        var isHostAgentService = HostAgentSelfUpgradeService.CreateHostAgentServiceFilter(settings, "OMP.HostAgent");

        Assert.False(isHostAgentService(serviceName));
    }

    [Theory]
    [InlineData("Legacy.Finance")]
    [InlineData("Legacy.HostAgent.1.0")]
    public void WorkerManagerFilter_IgnoresSingleSegmentLegacyPrefix(string serviceName)
    {
        var settings = new HostAgentSettings { LegacyWorkerManagerServiceNamePrefixes = ["Legacy"] };

        var isWorkerManagerService = RuntimeProcessTargetProvider.CreateWorkerManagerServiceFilter(settings);

        Assert.False(isWorkerManagerService(serviceName));
    }

    [Theory]
    [InlineData("Legacy.Finance")]
    [InlineData("Legacy.HostAgent.1.0")]
    public void GetKnownPrefixes_IgnoresSingleSegmentLegacyPrefix(string serviceName)
    {
        var prefixes = HostAgentServiceNames.GetKnownPrefixesIncludingOverlaps("OMP.HostAgent", ["Legacy"]);

        Assert.DoesNotContain("Legacy", prefixes, StringComparer.OrdinalIgnoreCase);
        Assert.False(HostAgentJobProcessor.IsServiceNameWithKnownPrefix(serviceName, prefixes));
    }

    [Fact]
    public void SelfUpgradeFilter_KeepsBuiltInAndConfiguredPrefixesAndExcludesTheSentinel()
    {
        var settings = new HostAgentSettings { LegacyHostAgentServiceNamePrefixes = ["Legacy.HostAgent"] };
        var isHostAgentService = HostAgentSelfUpgradeService.CreateHostAgentServiceFilter(settings, "Contoso.HostAgent");

        Assert.True(isHostAgentService("OMP.HostAgent.1.0.0"));
        Assert.True(isHostAgentService("OpenModulePlatform.HostAgent"));
        Assert.True(isHostAgentService("Contoso.HostAgent.2.0.0"));
        Assert.False(isHostAgentService("OMP.HostAgent.Sentinel"));
        Assert.False(isHostAgentService("Unknown.HostAgent"));
    }

    [Theory]
    [InlineData("Legacy.WorkerManager", true)]
    [InlineData("Legacy.WorkerManager.v2", true)]
    [InlineData("Legacy.WorkerManager", false)]
    [InlineData("Legacy.WorkerManager.v2", false)]
    public void RuntimeProcessTargetFilter_RecognisesLegacyWorkerManagerOnlyWhenConfigured(string serviceName, bool configured)
    {
        var settings = new HostAgentSettings();
        if (configured)
        {
            settings.LegacyWorkerManagerServiceNamePrefixes = ["Legacy.WorkerManager"];
        }

        var isWorkerManagerService = RuntimeProcessTargetProvider.CreateWorkerManagerServiceFilter(settings);

        Assert.Equal(configured, isWorkerManagerService(serviceName));
        Assert.True(isWorkerManagerService("OMP.WorkerManager"));
        Assert.False(isWorkerManagerService(string.Empty));
    }
}

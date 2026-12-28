using OpenModulePlatform.HostAgent.Runtime.Models;
using OpenModulePlatform.HostAgent.Runtime.Services;

namespace OpenModulePlatform.HostAgent.Runtime.Tests.Services;

/// <summary>
/// The service name of a cleanup action is read from the database, so only the services a
/// maintenance scan would report may be deleted.
/// </summary>
public sealed class HostAgentServiceDeletionScopeTests
{
    private static readonly string TestRoot = Path.Join(Path.GetTempPath(), "omp-service-scope");
    private static readonly string ServicesRoot = Path.Join(TestRoot, "Services");
    private static readonly string OutsideExecutable = Path.Join(TestRoot, "Other", "Vendor.exe");

    [Theory]
    [InlineData("OMP.HostAgent.0.3.1")]
    [InlineData("OpenModulePlatform.HostAgent.1.0.0")]
    public void HostAgentNameWithHostAgentExecutable_IsAllowed(string serviceName)
    {
        var executable = Path.Join(TestRoot, "HostAgent", "OpenModulePlatform.HostAgent.WindowsService.exe");

        Assert.Null(Evaluate(serviceName, executable));
    }

    [Theory]
    [InlineData("Legacy.HostAgent")]
    [InlineData("Legacy.HostAgent.0.9.0")]
    public void ConfiguredLegacyHostAgentPrefixWithHostAgentExecutable_IsAllowed(string serviceName)
    {
        var settings = CreateSettings();
        settings.LegacyHostAgentServiceNamePrefixes = ["Legacy.HostAgent"];
        var executable = Path.Join(TestRoot, "Legacy", "OpenModulePlatform.HostAgent.WindowsService.exe");

        Assert.Null(Evaluate(serviceName, executable, settings: settings));
    }

    [Fact]
    public void UnconfiguredLegacyHostAgentPrefix_IsRefusedWithoutExecutablePath()
    {
        var reason = Evaluate("Legacy.HostAgent", executablePath: null);

        Assert.NotNull(reason);
        Assert.Contains("could not be read", reason, StringComparison.Ordinal);
    }

    [Fact]
    public void UnrelatedExecutableBelowLegacyHostAgentPrefix_IsRefused()
    {
        var settings = CreateSettings();
        settings.LegacyHostAgentServiceNamePrefixes = ["Contoso.Finance"];

        var reason = Evaluate("Contoso.Finance.Reports", OutsideExecutable, settings: settings);

        Assert.NotNull(reason);
        Assert.Contains("HostAgent executable", reason, StringComparison.Ordinal);
    }

    [Fact]
    public void LegacyHostAgentWithUnreadableExecutable_IsRefused()
    {
        var settings = CreateSettings();
        settings.LegacyHostAgentServiceNamePrefixes = ["Legacy.HostAgent"];

        var reason = Evaluate("Legacy.HostAgent.0.9.0", executablePath: null, settings: settings);

        Assert.NotNull(reason);
        Assert.Contains("could not be read", reason, StringComparison.Ordinal);
    }

    [Fact]
    public void LegacyHostAgentWithHostAgentExecutable_IsAllowed()
    {
        var settings = CreateSettings();
        settings.LegacyHostAgentServiceNamePrefixes = ["Legacy.HostAgent"];
        var executable = Path.Join(TestRoot, "Legacy", "OpenModulePlatform.HostAgent.WindowsService.exe");

        Assert.Null(Evaluate("Legacy.HostAgent.0.9.0", executable, settings: settings));
    }

    [Fact]
    public void ConfiguredLegacyWorkerManagerPrefix_IsTreatedAsWorkerManager()
    {
        var executable = Path.Join(TestRoot, "LegacyWorkerManager", "WorkerManager.exe");
        var settings = CreateSettings();
        settings.LegacyWorkerManagerServiceNamePrefixes = ["Legacy.WorkerManager"];

        // Outside the services root, so only the WorkerManager rule can allow it.
        Assert.Null(Evaluate("Legacy.WorkerManager.Old", executable, runningWorkerManagers: [executable], settings: settings));
        Assert.NotNull(Evaluate("Legacy.WorkerManager.Old", executable, runningWorkerManagers: [executable]));
    }

    [Fact]
    public void ConfiguredHostAgentPrefix_IsAllowed()
    {
        var settings = CreateSettings();
        settings.SelfUpgrade.ServiceNamePrefix = "Contoso.HostAgent";
        var executable = Path.Join(TestRoot, "Custom", "OpenModulePlatform.HostAgent.WindowsService.exe");

        Assert.Null(Evaluate("Contoso.HostAgent.1.2.3", executable, settings: settings));
    }

    [Fact]
    public void ServiceUnderServicesRoot_IsAllowed()
    {
        Assert.Null(Evaluate("Orphan.Service", Path.Join(ServicesRoot, "Orphan", "Orphan.exe")));
    }

    [Fact]
    public void ServiceOutsideServicesRoot_IsRefused()
    {
        var reason = Evaluate("Vendor.Service", OutsideExecutable);

        Assert.NotNull(reason);
        Assert.Contains("not under the configured services root", reason, StringComparison.Ordinal);
    }

    [Fact]
    public void ServiceInSiblingOfServicesRoot_IsRefused()
    {
        Assert.NotNull(Evaluate("Vendor.Service", Path.Join(ServicesRoot + "Old", "Vendor.exe")));
    }

    [Fact]
    public void ServiceWithoutConfiguredServicesRoot_IsRefused()
    {
        Assert.NotNull(Evaluate(
            "Orphan.Service",
            Path.Join(ServicesRoot, "Orphan", "Orphan.exe"),
            settings: new HostAgentSettings()));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Vendor.exe")]
    public void ServiceWithUnreadableExecutablePath_IsRefused(string? executablePath)
    {
        var reason = Evaluate("Vendor.Service", executablePath);

        Assert.NotNull(reason);
        Assert.Contains("could not be read", reason, StringComparison.Ordinal);
    }

    [Fact]
    public void WorkerManager_IsAllowedWhenARunningServiceUsesTheSameExecutable()
    {
        var executable = Path.Join(ServicesRoot, "WorkerManager", "WorkerManager.exe");

        Assert.Null(Evaluate("OMP.WorkerManager.Old", executable, runningWorkerManagers: [null, executable]));
    }

    [Fact]
    public void WorkerManager_IsRefusedWhenNoRunningServiceUsesTheSameExecutable()
    {
        var executable = Path.Join(ServicesRoot, "WorkerManager", "WorkerManager.exe");

        Assert.NotNull(Evaluate("OMP.WorkerManager.Old", executable, runningWorkerManagers: [null, OutsideExecutable]));
        Assert.NotNull(Evaluate("OMP.WorkerManager.Old", executablePath: null, runningWorkerManagers: [null]));
    }

    private static HostAgentSettings CreateSettings() => new() { ServicesRoot = ServicesRoot };

    private static string? Evaluate(
        string serviceName,
        string? executablePath,
        string?[]? runningWorkerManagers = null,
        HostAgentSettings? settings = null)
        => HostAgentJobProcessor.EvaluateServiceDeletionScope(
            settings ?? CreateSettings(),
            serviceName,
            executablePath,
            () => runningWorkerManagers ?? []);
}

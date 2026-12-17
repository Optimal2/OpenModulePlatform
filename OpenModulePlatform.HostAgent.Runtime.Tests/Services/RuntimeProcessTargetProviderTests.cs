using OpenModulePlatform.HostAgent.Runtime.Models;
using OpenModulePlatform.HostAgent.Runtime.Services;

namespace OpenModulePlatform.HostAgent.Runtime.Tests.Services;

public sealed class RuntimeProcessTargetProviderTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("omp-runtime-targets-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (Exception)
        {
            // Best-effort cleanup of the test-owned temp folder.
        }
    }

    [Fact]
    public async Task FailedServiceEnumeration_MarksServicesIncomplete()
    {
        var repository = new FakeOmpHostArtifactRepository
        {
            DesiredServiceAppDeploymentsException = new InvalidOperationException("database unavailable")
        };
        var provider = CreateProvider(repository, new HostAgentSettings { HostKey = "test-host" });

        var snapshot = await provider.GetTargetsAsync(CancellationToken.None);

        Assert.False(snapshot.ManagedServicesComplete);
        Assert.True(snapshot.WorkerProcessesComplete);
        Assert.Empty(snapshot.RetainedHealthKeys);
        Assert.Contains(
            snapshot.Targets,
            target => target.HealthKey == RuntimeIntegrityHealthMonitor.SelfHealthKey);
    }

    [Fact]
    public async Task FailedWorkerEnumeration_MarksWorkersIncomplete()
    {
        var repository = new FakeOmpHostArtifactRepository
        {
            LocalWorkerProcessTargetsException = new InvalidOperationException("database unavailable")
        };
        var provider = CreateProvider(repository, new HostAgentSettings { HostKey = "test-host" });

        var snapshot = await provider.GetTargetsAsync(CancellationToken.None);

        Assert.False(snapshot.WorkerProcessesComplete);
        Assert.True(snapshot.ManagedServicesComplete);
    }

    [Fact]
    public async Task CappedServiceEnumeration_MarksServicesIncompleteAndTruncatesToCap()
    {
        var repository = new FakeOmpHostArtifactRepository();
        repository.DesiredServiceAppDeployments.Add(
            new ServiceAppDeploymentDescriptor { DeployedRuntimeName = "SvcA" });
        repository.DesiredServiceAppDeployments.Add(
            new ServiceAppDeploymentDescriptor { DeployedRuntimeName = "SvcB" });
        var serviceControl = new FakeServiceControl();
        serviceControl.SetRunning("SvcA", processId: 101);
        serviceControl.SetRunning("SvcB", processId: 102);
        var provider = CreateProvider(
            repository,
            new HostAgentSettings { HostKey = "test-host", MaxArtifactsPerCycle = 1 },
            serviceControl);

        var snapshot = await provider.GetTargetsAsync(CancellationToken.None);

        // One row more than the cap is requested so a full page proves
        // truncation; only the first page is turned into targets.
        var requestedPageSize = Assert.Single(repository.DesiredServiceAppMaxDeploymentsRequests);
        Assert.Equal(2, requestedPageSize);
        Assert.False(snapshot.ManagedServicesComplete);
        Assert.Contains(
            snapshot.Targets,
            target => target.HealthKey == $"{RuntimeProcessTargetProvider.RuntimeServiceHealthKeyPrefix}SvcA");
        Assert.DoesNotContain(
            snapshot.Targets,
            target => target.HealthKey == $"{RuntimeProcessTargetProvider.RuntimeServiceHealthKeyPrefix}SvcB");
        Assert.Empty(snapshot.RetainedHealthKeys);
    }

    [Fact]
    public async Task TransientProcessIdFailure_RetainsKeyWithoutTarget()
    {
        var repository = new FakeOmpHostArtifactRepository();
        repository.DesiredServiceAppDeployments.Add(
            new ServiceAppDeploymentDescriptor { DeployedRuntimeName = "SvcFlaky" });
        var serviceControl = new FakeServiceControl();
        serviceControl.SetRunning("SvcFlaky", processId: 201);
        serviceControl.PidFailures.Add("SvcFlaky");
        var provider = CreateProvider(
            repository,
            new HostAgentSettings { HostKey = "test-host" },
            serviceControl);

        var snapshot = await provider.GetTargetsAsync(CancellationToken.None);

        Assert.True(snapshot.ManagedServicesComplete);
        Assert.DoesNotContain(
            snapshot.Targets,
            target => target.HealthKey == $"{RuntimeProcessTargetProvider.RuntimeServiceHealthKeyPrefix}SvcFlaky");
        Assert.Contains(
            snapshot.RetainedHealthKeys,
            key => key == $"{RuntimeProcessTargetProvider.RuntimeServiceHealthKeyPrefix}SvcFlaky");
    }

    [Fact]
    public async Task TransientServiceStateFailure_RetainsKeyWithoutTarget()
    {
        var repository = new FakeOmpHostArtifactRepository();
        repository.DesiredServiceAppDeployments.Add(
            new ServiceAppDeploymentDescriptor { DeployedRuntimeName = "SvcFlaky" });
        var serviceControl = new FakeServiceControl();
        serviceControl.StateFailures.Add("SvcFlaky");
        var provider = CreateProvider(
            repository,
            new HostAgentSettings { HostKey = "test-host" },
            serviceControl);

        var snapshot = await provider.GetTargetsAsync(CancellationToken.None);

        Assert.True(snapshot.ManagedServicesComplete);
        Assert.DoesNotContain(
            snapshot.Targets,
            target => target.HealthKey == $"{RuntimeProcessTargetProvider.RuntimeServiceHealthKeyPrefix}SvcFlaky");
        Assert.Contains(
            snapshot.RetainedHealthKeys,
            key => key == $"{RuntimeProcessTargetProvider.RuntimeServiceHealthKeyPrefix}SvcFlaky");
    }

    [Fact]
    public async Task InconclusiveProcessId_RetainsKeyWithoutTarget()
    {
        // A null process id is inconclusive by contract, never proof that the
        // service is gone.
        var repository = new FakeOmpHostArtifactRepository();
        repository.DesiredServiceAppDeployments.Add(
            new ServiceAppDeploymentDescriptor { DeployedRuntimeName = "SvcUnknown" });
        var serviceControl = new FakeServiceControl();
        serviceControl.SetRunning("SvcUnknown", processId: null);
        var provider = CreateProvider(
            repository,
            new HostAgentSettings { HostKey = "test-host" },
            serviceControl);

        var snapshot = await provider.GetTargetsAsync(CancellationToken.None);

        Assert.True(snapshot.ManagedServicesComplete);
        Assert.DoesNotContain(
            snapshot.Targets,
            target => target.HealthKey == $"{RuntimeProcessTargetProvider.RuntimeServiceHealthKeyPrefix}SvcUnknown");
        Assert.Contains(
            snapshot.RetainedHealthKeys,
            key => key == $"{RuntimeProcessTargetProvider.RuntimeServiceHealthKeyPrefix}SvcUnknown");
    }

    [Fact]
    public async Task StoppedService_IsNeitherTargetNorRetained()
    {
        // A cleanly stopped service has vanished: its row may be cleaned up,
        // so its key must be neither a target nor retained.
        var repository = new FakeOmpHostArtifactRepository();
        repository.DesiredServiceAppDeployments.Add(
            new ServiceAppDeploymentDescriptor { DeployedRuntimeName = "SvcStopped" });
        var serviceControl = new FakeServiceControl();
        serviceControl.SetStopped("SvcStopped");
        var provider = CreateProvider(
            repository,
            new HostAgentSettings { HostKey = "test-host" },
            serviceControl);

        var snapshot = await provider.GetTargetsAsync(CancellationToken.None);

        Assert.True(snapshot.ManagedServicesComplete);
        Assert.DoesNotContain(
            snapshot.Targets,
            target => target.HealthKey == $"{RuntimeProcessTargetProvider.RuntimeServiceHealthKeyPrefix}SvcStopped");
        Assert.DoesNotContain(
            snapshot.RetainedHealthKeys,
            key => key == $"{RuntimeProcessTargetProvider.RuntimeServiceHealthKeyPrefix}SvcStopped");
    }

    [Fact]
    public async Task CappedEnumerationEndToEnd_KeepsStaleServiceRows()
    {
        // The full path: a host above the cap keeps every runtime:service:*
        // row even though the unobserved stale row looks vanished.
        var repository = new FakeOmpHostArtifactRepository();
        repository.DesiredServiceAppDeployments.Add(
            new ServiceAppDeploymentDescriptor { DeployedRuntimeName = "SvcA" });
        repository.DesiredServiceAppDeployments.Add(
            new ServiceAppDeploymentDescriptor { DeployedRuntimeName = "SvcB" });
        var serviceControl = new FakeServiceControl();
        serviceControl.SetRunning("SvcA", processId: 101);
        serviceControl.SetRunning("SvcB", processId: 102);
        var hostId = Guid.NewGuid();
        repository.UpsertedWebAppHealthStates.Add((hostId, new WebAppHealthProbeResult
        {
            HealthKey = "runtime:service:Retired",
            Status = WebAppHealthStatuses.Unhealthy
        }));
        var monitor = CreateMonitor(
            repository,
            new HostAgentSettings { HostKey = "test-host", MaxArtifactsPerCycle = 1 },
            serviceControl);

        await monitor.RunAsync(hostId, CancellationToken.None);

        Assert.DoesNotContain(
            repository.DeletedStaleRuntimeHealthKeys,
            deleted => deleted.HealthKey == "runtime:service:Retired");
        Assert.Contains(
            repository.UpsertedWebAppHealthStates,
            entry => entry.HostId == hostId && entry.Probe.HealthKey == "runtime:service:Retired");
    }

    [Fact]
    public async Task TransientPidFailureEndToEnd_KeepsThatServiceRowWhileRemovingVanishedWorkerRow()
    {
        // The full path: a transient process-id failure keeps that service's
        // row, while a vanished worker row under the complete worker category
        // is still removed.
        var repository = new FakeOmpHostArtifactRepository();
        repository.DesiredServiceAppDeployments.Add(
            new ServiceAppDeploymentDescriptor { DeployedRuntimeName = "SvcFlaky" });
        var serviceControl = new FakeServiceControl();
        serviceControl.SetRunning("SvcFlaky", processId: 201);
        serviceControl.PidFailures.Add("SvcFlaky");
        var hostId = Guid.NewGuid();
        repository.UpsertedWebAppHealthStates.Add((hostId, new WebAppHealthProbeResult
        {
            HealthKey = "runtime:service:SvcFlaky",
            Status = WebAppHealthStatuses.Unhealthy
        }));
        repository.UpsertedWebAppHealthStates.Add((hostId, new WebAppHealthProbeResult
        {
            HealthKey = "runtime:worker:OldWorker",
            Status = WebAppHealthStatuses.Unhealthy
        }));
        var monitor = CreateMonitor(
            repository,
            new HostAgentSettings { HostKey = "test-host" },
            serviceControl);

        await monitor.RunAsync(hostId, CancellationToken.None);

        Assert.Contains(
            repository.UpsertedWebAppHealthStates,
            entry => entry.HostId == hostId && entry.Probe.HealthKey == "runtime:service:SvcFlaky");
        var deleted = Assert.Single(repository.DeletedStaleRuntimeHealthKeys);
        Assert.Equal("runtime:worker:OldWorker", deleted.HealthKey);
    }

    private RuntimeProcessTargetProvider CreateProvider(
        FakeOmpHostArtifactRepository repository,
        HostAgentSettings settings,
        FakeServiceControl? serviceControl = null)
        => new(
            new FakeOptionsMonitor<HostAgentSettings> { CurrentValue = settings },
            repository,
            serviceControl ?? new FakeServiceControl(),
            new ListLogger<RuntimeProcessTargetProvider>());

    private RuntimeIntegrityHealthMonitor CreateMonitor(
        FakeOmpHostArtifactRepository repository,
        HostAgentSettings settings,
        FakeServiceControl serviceControl)
        => new(
            repository,
            new UnknownProcessRuntimeProbe(),
            new StaticSelfProbe(RuntimeIntegrityTestSupport.CreateFrameworkDirectory(
                _root, "Microsoft.NETCore.App", "10.0.1")),
            CreateProvider(repository, settings, serviceControl),
            new ListLogger<RuntimeIntegrityHealthMonitor>(),
            new ManualTimeProvider(new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero)));

    private sealed class FakeServiceControl : IWindowsServiceControl
    {
        private readonly Dictionary<string, bool> _running = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, int?> _processIds = new(StringComparer.OrdinalIgnoreCase);

        public HashSet<string> StateFailures { get; } = new(StringComparer.OrdinalIgnoreCase);

        public HashSet<string> PidFailures { get; } = new(StringComparer.OrdinalIgnoreCase);

        public void SetRunning(string serviceName, int? processId)
        {
            _running[serviceName] = true;
            _processIds[serviceName] = processId;
        }

        public void SetStopped(string serviceName)
        {
            _running[serviceName] = false;
            _processIds.Remove(serviceName);
        }

        public string? GetServiceState(string serviceName)
            => _running.TryGetValue(serviceName, out var running)
                ? running ? "RUNNING" : "STOPPED"
                : null;

        public string? GetServiceExecutablePath(string serviceName) => null;

        public bool IsServiceRunning(string serviceName)
        {
            if (StateFailures.Contains(serviceName))
            {
                throw new InvalidOperationException("Transient service-control failure.");
            }

            return _running.TryGetValue(serviceName, out var running) && running;
        }

        public int? GetServiceProcessId(string serviceName)
        {
            if (PidFailures.Contains(serviceName))
            {
                throw new InvalidOperationException("Transient service-control failure.");
            }

            return _processIds.TryGetValue(serviceName, out var processId) ? processId : null;
        }

        public void StartServiceIfStopped(string serviceName, int timeoutSeconds)
            => throw new NotSupportedException();

        public bool StopServiceIfRunning(string serviceName, int timeoutSeconds)
            => throw new NotSupportedException();

        public void EnsureServiceConfigured(
            string serviceName,
            string executablePath,
            string displayName,
            string description)
            => throw new NotSupportedException();

        public void DeleteService(string serviceName)
            => throw new NotSupportedException();

        public string? GetServiceStartName(string serviceName) => null;

        public void ChangeServiceStartAccount(string serviceName, string startName, string? startPassword)
            => throw new NotSupportedException();
    }

    private sealed class UnknownProcessRuntimeProbe : IServiceProcessRuntimeProbe
    {
        public ServiceProcessRuntimeProbeResult Probe(int processId)
            => ServiceProcessRuntimeProbeResult.Unknown();
    }

    private sealed class StaticSelfProbe(string directory) : IRuntimeSelfIntegrityProbe
    {
        public string? ResolveNetCoreAppDirectory() => directory;
    }
}

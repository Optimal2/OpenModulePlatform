using System.Net;
using System.Text;
using Microsoft.Extensions.Logging;
using OpenModulePlatform.HostAgent.Runtime.Models;
using OpenModulePlatform.HostAgent.Runtime.Services;
using OpenModulePlatform.Shared.RuntimeIntegrity;

namespace OpenModulePlatform.HostAgent.Runtime.Tests.Services;

/// <summary>
/// End-to-end HostAgent contract: a process whose loaded shared framework is
/// missing or incomplete on disk is never reported healthy by a health round.
/// Recycle tests use the real framework inspector and scanner; only process
/// discovery, HTTP and IIS are test doubles.
/// </summary>
public sealed class RuntimeIntegrityContractTests : IDisposable
{
    private static readonly Guid HostId = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private readonly string _dotnetRoot = Directory.CreateTempSubdirectory("omp-host-runtime-contract-").FullName;
    private readonly ManualTimeProvider _clock = new(new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero));

    [Fact]
    public async Task CompleteLoadedFramework_HealthRoundReportsProcessHealthy()
    {
        var directory = CreateFramework("Microsoft.NETCore.App", "10.0.1");
        var repository = new FakeOmpHostArtifactRepository();
        var monitor = CreateSelfHealthMonitor(directory, repository, out _);

        var states = await monitor.RunAsync(HostId, CancellationToken.None);

        var state = Assert.Single(states);
        Assert.Equal(RuntimeIntegrityState.Healthy, state.State);
        Assert.Null(state.Reason);
        var row = Assert.Single(repository.UpsertedWebAppHealthStates).Probe;
        Assert.Equal(RuntimeIntegrityHealthMonitor.SelfHealthKey, row.HealthKey);
        Assert.Equal(WebAppHealthStatuses.Healthy, row.Status);
        Assert.Equal(directory, row.ProbeUrl);
        Assert.Null(row.Error);
    }

    [Fact]
    public async Task MissingLoadedFrameworkDirectory_HealthRoundNeverReportsProcessHealthy()
    {
        var directory = Path.Combine(
            _dotnetRoot,
            "shared",
            "Microsoft.NETCore.App",
            "10.0.1");
        var repository = new FakeOmpHostArtifactRepository();
        var monitor = CreateSelfHealthMonitor(directory, repository, out var logger);

        await AssertHealthRoundRemainsUnhealthyAsync(
            monitor,
            repository,
            logger,
            "Microsoft.NETCore.App",
            directory,
            "missing");
    }

    [Fact]
    public async Task PartlyRemovedLoadedFramework_HealthRoundNeverReportsProcessHealthy()
    {
        var directory = CreateFramework("Microsoft.NETCore.App", "10.0.1");
        File.Delete(Path.Combine(directory, "System.Runtime.dll"));
        var repository = new FakeOmpHostArtifactRepository();
        var monitor = CreateSelfHealthMonitor(directory, repository, out var logger);

        await AssertHealthRoundRemainsUnhealthyAsync(
            monitor,
            repository,
            logger,
            "Microsoft.NETCore.App",
            directory,
            "System.Runtime.dll",
            "incomplete");
    }

    [Fact]
    public async Task DeletedDepsJson_HealthRoundNeverReportsProcessHealthy()
    {
        var directory = CreateFramework("Microsoft.NETCore.App", "10.0.1");
        File.Delete(Path.Combine(directory, RuntimeIntegrityScanner.NetCoreDepsFileName));
        var repository = new FakeOmpHostArtifactRepository();
        var monitor = CreateSelfHealthMonitor(directory, repository, out var logger);

        await AssertHealthRoundRemainsUnhealthyAsync(
            monitor,
            repository,
            logger,
            "Microsoft.NETCore.App",
            directory,
            RuntimeIntegrityScanner.NetCoreDepsFileName,
            "no");
    }

    [Fact]
    public async Task IntegrityFailure_WithoutCompleteDotNet10Pair_RefusesAndRecordsRecycle()
    {
        var broken = CreateFramework("Microsoft.NETCore.App", "10.0.1");
        CreateFramework("Microsoft.AspNetCore.App", "10.0.1");
        File.Delete(Path.Combine(broken, "System.Runtime.dll"));
        var integrity = ScanNetCore(broken);
        Assert.False(integrity.IsHealthy);

        var handler = new ReadinessHandler(HttpStatusCode.ServiceUnavailable, ReadinessBody(integrity.Reason));
        var repository = CreateHealthRepository();
        var recycler = new RecordingAppPoolRecycler();
        var logger = new ListLogger<WebAppHealthMonitor>();
        var monitor = CreateWebAppHealthMonitor(
            handler,
            repository,
            new DotNetSharedFrameworkInspector(_dotnetRoot),
            recycler,
            logger);

        var result = await monitor.ProbePortalAsync(HostId, recycleIfUnhealthy: false, CancellationToken.None);

        Assert.True(result!.HasRuntimeIntegrityFailure);
        Assert.Equal(integrity.Reason, result.RuntimeIntegrityReason);
        Assert.Empty(recycler.AppPoolNames);
        var action = Assert.Single(repository.RecordedWebAppHealthActions);
        Assert.Equal(WebAppHealthMonitor.RecycleRefusedNoCompleteFrameworkMessage, action.Message);
        var row = Assert.Single(repository.UpsertedWebAppHealthStates).Probe;
        Assert.Equal(WebAppHealthStatuses.Unhealthy, row.Status);
        Assert.Contains(integrity.Reason!, row.Error, StringComparison.Ordinal);
        Assert.Contains(
            logger.Entries,
            entry => entry.Level == LogLevel.Warning
                && entry.Message.Contains(WebAppHealthMonitor.RecycleRefusedNoCompleteFrameworkMessage, StringComparison.Ordinal));
    }

    [Fact]
    public async Task IntegrityFailure_WithCompleteDotNet10Pair_RecyclesExactlyOnceAndHonorsCooldown()
    {
        var broken = CreateFramework("Microsoft.NETCore.App", "10.0.1");
        CreateFramework("Microsoft.AspNetCore.App", "10.0.1");
        File.Delete(Path.Combine(broken, "System.Runtime.dll"));
        CreateFramework("Microsoft.NETCore.App", "10.0.2");
        CreateFramework("Microsoft.AspNetCore.App", "10.0.2");
        var integrity = ScanNetCore(broken);
        Assert.False(integrity.IsHealthy);

        var handler = new ReadinessHandler(HttpStatusCode.ServiceUnavailable, ReadinessBody(integrity.Reason));
        var repository = CreateHealthRepository();
        var recycler = new RecordingAppPoolRecycler();
        var monitor = CreateWebAppHealthMonitor(
            handler,
            repository,
            new DotNetSharedFrameworkInspector(_dotnetRoot),
            recycler,
            new ListLogger<WebAppHealthMonitor>());

        await monitor.ProbePortalAsync(HostId, recycleIfUnhealthy: false, CancellationToken.None);
        await monitor.ProbePortalAsync(HostId, recycleIfUnhealthy: false, CancellationToken.None);
        Assert.Single(recycler.AppPoolNames);

        // Recovery starts a new episode while the first action's cooldown is
        // still active. That failure is refused; after the injected clock passes
        // the cooldown, exactly one recycle is allowed for the new episode.
        handler.SetResponse(HttpStatusCode.OK, ReadinessBody(reason: null));
        await monitor.ProbePortalAsync(HostId, recycleIfUnhealthy: false, CancellationToken.None);
        handler.SetResponse(HttpStatusCode.ServiceUnavailable, ReadinessBody(integrity.Reason));
        await monitor.ProbePortalAsync(HostId, recycleIfUnhealthy: false, CancellationToken.None);
        Assert.Single(recycler.AppPoolNames);

        _clock.Advance(TimeSpan.FromMinutes(16));
        await monitor.ProbePortalAsync(HostId, recycleIfUnhealthy: false, CancellationToken.None);
        await monitor.ProbePortalAsync(HostId, recycleIfUnhealthy: false, CancellationToken.None);
        Assert.Equal(2, recycler.AppPoolNames.Count);
        Assert.Equal(2, repository.RecordedWebAppHealthActions.Count);
        Assert.All(
            repository.RecordedWebAppHealthActions,
            action => Assert.StartsWith("Recycled IIS application pool", action.Message, StringComparison.Ordinal));
    }

    private RuntimeIntegrityHealthMonitor CreateSelfHealthMonitor(
        string directory,
        FakeOmpHostArtifactRepository repository,
        out ListLogger<RuntimeIntegrityHealthMonitor> logger)
    {
        logger = new ListLogger<RuntimeIntegrityHealthMonitor>();
        return new RuntimeIntegrityHealthMonitor(
            repository,
            new UnknownProcessRuntimeProbe(),
            new StaticSelfIntegrityProbe(directory),
            new SingleSelfTargetProvider(),
            logger,
            _clock);
    }

    private static async Task AssertHealthRoundRemainsUnhealthyAsync(
        RuntimeIntegrityHealthMonitor monitor,
        FakeOmpHostArtifactRepository repository,
        ListLogger<RuntimeIntegrityHealthMonitor> logger,
        params string[] expectedReasonParts)
    {
        var first = await monitor.RunAsync(HostId, CancellationToken.None);
        var second = await monitor.RunAsync(HostId, CancellationToken.None);

        foreach (var state in first.Concat(second))
        {
            Assert.Equal(RuntimeIntegrityState.Unhealthy, state.State);
            Assert.NotNull(state.Reason);
            foreach (var expected in expectedReasonParts)
            {
                Assert.Contains(expected, state.Reason, StringComparison.OrdinalIgnoreCase);
            }
        }

        Assert.Equal(2, repository.UpsertedWebAppHealthStates.Count);
        Assert.All(
            repository.UpsertedWebAppHealthStates,
            entry =>
            {
                Assert.Equal(WebAppHealthStatuses.Unhealthy, entry.Probe.Status);
                Assert.NotNull(entry.Probe.Error);
            });

        // State-transition logging is already covered in detail by
        // RuntimeIntegrityHealthMonitorTests; the contract pins one event here
        // so repeated unhealthy rounds cannot be mistaken for healthy ones.
        Assert.Equal(1, logger.Entries.Count(entry => entry.Level == LogLevel.Error));
    }

    private WebAppHealthMonitor CreateWebAppHealthMonitor(
        ReadinessHandler handler,
        FakeOmpHostArtifactRepository repository,
        IDotNetSharedFrameworkInspector inspector,
        IWebAppAppPoolRecycler recycler,
        ListLogger<WebAppHealthMonitor> logger)
    {
        var settings = new HostAgentSettings
        {
            DeployWebApps = true,
            HostKey = "contract-host",
            IisBindingProtocol = "http",
            IisBindingPort = 8088,
            PortalHealthCheck = new HostAgentPortalHealthCheckSettings
            {
                Enabled = true,
                HealthKey = "portal",
                DisplayName = "OMP Portal",
                Path = "/health/ready",
                TimeoutSeconds = 5,
                AutoRecycleCooldownMinutes = 15
            }
        };
        return new WebAppHealthMonitor(
            new FakeOptionsMonitor<HostAgentSettings> { CurrentValue = settings },
            new ReadinessHttpClientFactory(handler),
            repository,
            logger,
            inspector,
            recycler,
            _clock);
    }

    private FakeOmpHostArtifactRepository CreateHealthRepository()
        => new() { UtcNow = () => _clock.GetUtcNow().UtcDateTime };

    private RuntimeIntegrityCheckResult ScanNetCore(string directory)
        => RuntimeIntegrityScanner.Scan(
            new RuntimeIntegrityCheckInput(directory, AspNetCoreAppDirectory: null),
            _clock.GetUtcNow());

    private string CreateFramework(string frameworkName, string version)
        => RuntimeIntegrityTestSupport.CreateFrameworkDirectory(_dotnetRoot, frameworkName, version);

    private static string ReadinessBody(string? reason)
    {
        var reasonJson = reason is null ? "null" : System.Text.Json.JsonSerializer.Serialize(reason);
        return $"{{\"isHealthy\":{(reason is null ? "true" : "false")},\"reason\":{reasonJson}}}";
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dotnetRoot, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup of the test-owned temporary directory.
        }
    }

    private sealed class StaticSelfIntegrityProbe(string directory) : IRuntimeSelfIntegrityProbe
    {
        public string ResolveNetCoreAppDirectory() => directory;
    }

    private sealed class UnknownProcessRuntimeProbe : IServiceProcessRuntimeProbe
    {
        public ServiceProcessRuntimeProbeResult Probe(int processId)
            => ServiceProcessRuntimeProbeResult.Unknown();
    }

    private sealed class SingleSelfTargetProvider : IRuntimeProcessTargetProvider
    {
        public Task<RuntimeIntegrityTargetSnapshot> GetTargetsAsync(CancellationToken cancellationToken)
            => Task.FromResult(
            new RuntimeIntegrityTargetSnapshot(
                [
                    new RuntimeIntegrityProcessTarget(
                        RuntimeIntegrityHealthMonitor.HostAgentKind,
                        "OMP.HostAgent",
                        RuntimeIntegrityHealthMonitor.SelfHealthKey,
                        ProcessId: 10)
                ],
                RetainedHealthKeys: [],
                ManagedServicesComplete: true,
                WorkerManagerServicesComplete: true,
                WorkerProcessesComplete: true));
    }

    private sealed class RecordingAppPoolRecycler : IWebAppAppPoolRecycler
    {
        public List<string> AppPoolNames { get; } = [];

        public string Recycle(string appPoolName)
        {
            AppPoolNames.Add(appPoolName);
            return $"Recycled IIS application pool '{appPoolName}'.";
        }
    }

    private sealed class ReadinessHttpClientFactory(ReadinessHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class ReadinessHandler(HttpStatusCode statusCode, string body) : HttpMessageHandler
    {
        private HttpStatusCode _statusCode = statusCode;
        private string _body = body;

        public void SetResponse(HttpStatusCode statusCode, string body)
        {
            _statusCode = statusCode;
            _body = body;
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(_statusCode)
            {
                Content = new StringContent(_body, Encoding.UTF8, "application/json")
            });
    }
}

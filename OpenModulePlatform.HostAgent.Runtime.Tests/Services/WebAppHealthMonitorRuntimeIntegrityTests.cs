using System.Net;
using System.Text;
using Microsoft.Extensions.Logging;
using OpenModulePlatform.HostAgent.Runtime.Models;
using OpenModulePlatform.HostAgent.Runtime.Services;

namespace OpenModulePlatform.HostAgent.Runtime.Tests.Services;

/// <summary>
/// Tests for the readiness-probe side of runtime integrity: the 503 reason from
/// <c>/health/ready</c> is surfaced, the recycle decision is bounded by the
/// complete-.NET-10 precondition, the cooldown and the one-per-episode rule, and
/// state changes are logged once each. All HTTP, IIS and framework directories
/// are fakes or synthetic temp folders.
/// </summary>
public sealed class WebAppHealthMonitorRuntimeIntegrityTests : IDisposable
{
    private static readonly Guid HostId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private const string MissingReason =
        "Microsoft.NETCore.App directory 'C:\\Program Files\\dotnet\\shared\\Microsoft.NETCore.App\\10.0.1' is missing.";
    private const string IncompleteReason =
        "Microsoft.NETCore.App directory 'C:\\Program Files\\dotnet\\shared\\Microsoft.NETCore.App\\10.0.1' is incomplete: 1 of 2 runtime files are missing (first: System.Runtime.dll).";

    private readonly string _root = Directory.CreateTempSubdirectory("omp-webapp-integrity-").FullName;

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
    public async Task IntegrityFailure_WithCompleteFramework_RecyclesOncePerEpisodeAndRespectsCooldown()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero));
        var handler = new StubHandler(HttpStatusCode.ServiceUnavailable, ReadinessBody(isHealthy: false, MissingReason));
        var repository = new FakeOmpHostArtifactRepository { UtcNow = () => clock.GetUtcNow().UtcDateTime };
        var inspector = new FakeFrameworkInspector
        {
            Availability = new DotNetSharedFrameworkAvailability(true, "10.0.2", "10.0.2")
        };
        var recycler = new FakeAppPoolRecycler();
        var logger = new ListLogger<WebAppHealthMonitor>();
        var monitor = CreateMonitor(handler, repository, inspector, recycler, clock, logger);

        var first = await monitor.ProbePortalAsync(HostId, recycleIfUnhealthy: false, CancellationToken.None);

        Assert.NotNull(first);
        Assert.True(first!.HasRuntimeIntegrityFailure);
        Assert.Equal(MissingReason, first.RuntimeIntegrityReason);
        Assert.Equal(@"C:\Program Files\dotnet\shared\Microsoft.NETCore.App\10.0.1", first.RuntimeIntegrityDirectory);
        Assert.Equal("10.0.1", first.RuntimeIntegrityVersion);
        Assert.Contains("HTTP 503", first.Error, StringComparison.Ordinal);
        Assert.Contains(MissingReason, first.Error, StringComparison.Ordinal);
        Assert.Single(recycler.Recycled);
        Assert.Single(repository.RecordedWebAppHealthActions);
        Assert.StartsWith("Recycled IIS application pool", repository.RecordedWebAppHealthActions[0].Message, StringComparison.Ordinal);
        Assert.Equal(1, logger.Entries.Count(entry => entry.Level == LogLevel.Error));

        // Same failing round again: no second recycle and no second event.
        await monitor.ProbePortalAsync(HostId, recycleIfUnhealthy: false, CancellationToken.None);
        await monitor.ProbePortalAsync(HostId, recycleIfUnhealthy: false, CancellationToken.None);
        Assert.Single(recycler.Recycled);
        Assert.Equal(1, logger.Entries.Count(entry => entry.Level == LogLevel.Error));
        Assert.Equal(1, logger.Entries.Count(entry => entry.Level == LogLevel.Warning));

        // Recovery logs one recover event and ends the episode.
        handler.SetResponse(HttpStatusCode.OK, ReadinessBody(isHealthy: true, reason: null));
        var healthy = await monitor.ProbePortalAsync(HostId, recycleIfUnhealthy: false, CancellationToken.None);
        Assert.True(healthy!.IsHealthy);
        await monitor.ProbePortalAsync(HostId, recycleIfUnhealthy: false, CancellationToken.None);
        Assert.Equal(1, logger.Entries.Count(entry => entry.Level == LogLevel.Information));

        // New integrity failure inside the cooldown: logged as a new state, but not recycled again.
        handler.SetResponse(HttpStatusCode.ServiceUnavailable, ReadinessBody(isHealthy: false, IncompleteReason));
        clock.Advance(TimeSpan.FromMinutes(5));
        await monitor.ProbePortalAsync(HostId, recycleIfUnhealthy: false, CancellationToken.None);
        Assert.Single(recycler.Recycled);
        Assert.Equal(2, logger.Entries.Count(entry => entry.Level == LogLevel.Error));

        // After the cooldown the new episode is recycled once.
        clock.Advance(TimeSpan.FromMinutes(11));
        await monitor.ProbePortalAsync(HostId, recycleIfUnhealthy: false, CancellationToken.None);
        Assert.Equal(2, recycler.Recycled.Count);
        await monitor.ProbePortalAsync(HostId, recycleIfUnhealthy: false, CancellationToken.None);
        Assert.Equal(2, recycler.Recycled.Count);
    }

    [Fact]
    public async Task IntegrityFailure_WithoutCompleteFramework_RefusesRecycleAndRecordsMessage()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero));
        var handler = new StubHandler(HttpStatusCode.ServiceUnavailable, ReadinessBody(isHealthy: false, IncompleteReason));
        var repository = new FakeOmpHostArtifactRepository { UtcNow = () => clock.GetUtcNow().UtcDateTime };
        var inspector = new FakeFrameworkInspector
        {
            Availability = new DotNetSharedFrameworkAvailability(false, null, "10.0.1")
        };
        var recycler = new FakeAppPoolRecycler();
        var logger = new ListLogger<WebAppHealthMonitor>();
        var monitor = CreateMonitor(handler, repository, inspector, recycler, clock, logger);

        var result = await monitor.ProbePortalAsync(HostId, recycleIfUnhealthy: false, CancellationToken.None);

        Assert.True(result!.HasRuntimeIntegrityFailure);
        Assert.Empty(recycler.Recycled);
        var action = Assert.Single(repository.RecordedWebAppHealthActions);
        Assert.Equal("no complete .NET 10 framework on disk; recycle refused", action.Message);
        Assert.Contains(
            logger.Entries,
            entry => entry.Level == LogLevel.Warning
                && entry.Message.Contains("no complete .NET 10 framework on disk; recycle refused", StringComparison.Ordinal));

        var row = Assert.Single(repository.UpsertedWebAppHealthStates).Probe;
        Assert.Equal(WebAppHealthStatuses.Unhealthy, row.Status);
        Assert.Contains(IncompleteReason, row.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NonIntegrityReadinessFailure_IsNotTreatedAsRuntimeIntegrityFailure()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero));
        var body = """{ "isHealthy": false, "machineName": "web1", "databaseOk": false, "error": "Database probe returned an unexpected value." }""";
        var handler = new StubHandler(HttpStatusCode.ServiceUnavailable, body);
        var repository = new FakeOmpHostArtifactRepository { UtcNow = () => clock.GetUtcNow().UtcDateTime };
        var inspector = new FakeFrameworkInspector
        {
            Availability = new DotNetSharedFrameworkAvailability(true, "10.0.1", "10.0.1")
        };
        var recycler = new FakeAppPoolRecycler();
        var monitor = CreateMonitor(handler, repository, inspector, recycler, clock, new ListLogger<WebAppHealthMonitor>());

        var result = await monitor.ProbePortalAsync(HostId, recycleIfUnhealthy: false, CancellationToken.None);

        Assert.False(result!.HasRuntimeIntegrityFailure);
        Assert.Null(result.RuntimeIntegrityReason);
        Assert.Equal("HTTP 503 Service Unavailable", result.Error);
        Assert.Empty(recycler.Recycled);
        Assert.Empty(repository.RecordedWebAppHealthActions);
        Assert.Equal(0, inspector.Calls);
    }

    [Fact]
    public async Task AuthStyleReadinessBody_UsesReasonProperty()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero));
        var body = ReadinessBody(isHealthy: false, MissingReason);
        var handler = new StubHandler(HttpStatusCode.ServiceUnavailable, body);
        var repository = new FakeOmpHostArtifactRepository { UtcNow = () => clock.GetUtcNow().UtcDateTime };
        var inspector = new FakeFrameworkInspector
        {
            Availability = new DotNetSharedFrameworkAvailability(true, "10.0.1", "10.0.1")
        };
        var monitor = CreateMonitor(
            handler,
            repository,
            inspector,
            new FakeAppPoolRecycler(),
            clock,
            new ListLogger<WebAppHealthMonitor>());

        var result = await monitor.ProbePortalAsync(HostId, recycleIfUnhealthy: false, CancellationToken.None);

        Assert.Equal(MissingReason, result!.RuntimeIntegrityReason);
    }

    [Fact]
    public async Task GenericAutoRecycle_RecyclesWithoutConsultingFrameworkInventory()
    {
        // A non-integrity readiness failure (database error, not a 503
        // runtime-integrity reason) must recycle through the generic path
        // exactly as before the runtime-integrity work, even when no
        // complete .NET 10 framework exists on disk.
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero));
        var body = """{ "isHealthy": false, "machineName": "web1", "databaseOk": false, "error": "Database probe returned an unexpected value." }""";
        var handler = new StubHandler(HttpStatusCode.ServiceUnavailable, body);
        var repository = new FakeOmpHostArtifactRepository { UtcNow = () => clock.GetUtcNow().UtcDateTime };
        var inspector = new FakeFrameworkInspector
        {
            Availability = DotNetSharedFrameworkAvailability.None
        };
        var recycler = new FakeAppPoolRecycler();
        var monitor = CreateMonitor(
            handler,
            repository,
            inspector,
            recycler,
            clock,
            new ListLogger<WebAppHealthMonitor>(),
            healthCheck =>
            {
                healthCheck.AutoRecycleAppPool = true;
                healthCheck.FailureThreshold = 1;
            });

        var result = await monitor.ProbePortalAsync(HostId, recycleIfUnhealthy: false, CancellationToken.None);

        Assert.False(result!.HasRuntimeIntegrityFailure);
        Assert.Single(recycler.Recycled);
        Assert.Equal(0, inspector.Calls);
        Assert.DoesNotContain(
            repository.RecordedWebAppHealthActions,
            action => action.Message.Contains(
                WebAppHealthMonitor.RecycleRefusedNoCompleteFrameworkMessage,
                StringComparison.Ordinal));
    }

    [Fact]
    public async Task ManualRecycle_RecyclesWithoutConsultingFrameworkInventory()
    {
        // An operator-initiated recycle never applies the complete-.NET-10
        // precondition, even when no complete framework exists on disk.
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero));
        var handler = new StubHandler(HttpStatusCode.OK, ReadinessBody(isHealthy: true, reason: null));
        var repository = new FakeOmpHostArtifactRepository { UtcNow = () => clock.GetUtcNow().UtcDateTime };
        var inspector = new FakeFrameworkInspector
        {
            Availability = DotNetSharedFrameworkAvailability.None
        };
        var recycler = new FakeAppPoolRecycler();
        var monitor = CreateMonitor(
            handler,
            repository,
            inspector,
            recycler,
            clock,
            new ListLogger<WebAppHealthMonitor>());

        var result = await monitor.RecyclePortalAppPoolAsync(HostId, healthKey: null, appPoolName: null, CancellationToken.None);

        Assert.StartsWith("Recycled IIS application pool", result.Message, StringComparison.Ordinal);
        Assert.Single(recycler.Recycled);
        Assert.Equal(0, inspector.Calls);
        Assert.DoesNotContain(
            repository.RecordedWebAppHealthActions,
            action => action.Message.Contains(
                WebAppHealthMonitor.RecycleRefusedNoCompleteFrameworkMessage,
                StringComparison.Ordinal));
    }

    private WebAppHealthMonitor CreateMonitor(
        StubHandler handler,
        FakeOmpHostArtifactRepository repository,
        FakeFrameworkInspector inspector,
        FakeAppPoolRecycler recycler,
        TimeProvider clock,
        ListLogger<WebAppHealthMonitor> logger,
        Action<HostAgentPortalHealthCheckSettings>? configureHealthCheck = null)
    {
        var healthCheck = new HostAgentPortalHealthCheckSettings
        {
            Enabled = true,
            HealthKey = "portal",
            DisplayName = "OMP Portal",
            Path = "/health/ready",
            TimeoutSeconds = 5,
            AutoRecycleCooldownMinutes = 15
        };
        configureHealthCheck?.Invoke(healthCheck);
        var settings = new HostAgentSettings
        {
            DeployWebApps = true,
            HostKey = "test-host",
            IisBindingProtocol = "http",
            IisBindingPort = 8088,
            PortalHealthCheck = healthCheck
        };
        var options = new FakeOptionsMonitor<HostAgentSettings> { CurrentValue = settings };
        return new WebAppHealthMonitor(
            options,
            new FakeHttpClientFactory(handler),
            repository,
            logger,
            inspector,
            recycler,
            clock);
    }

    private static string ReadinessBody(bool isHealthy, string? reason)
    {
        var reasonJson = reason is null ? "null" : System.Text.Json.JsonSerializer.Serialize(reason);
        return $"{{\"isHealthy\":{(isHealthy ? "true" : "false")},\"reason\":{reasonJson},\"checkedUtc\":\"2026-12-16T12:00:00Z\"}}";
    }

    private sealed class FakeFrameworkInspector : IDotNetSharedFrameworkInspector
    {
        public DotNetSharedFrameworkAvailability Availability { get; set; } = DotNetSharedFrameworkAvailability.None;

        public int Calls { get; private set; }

        public DotNetSharedFrameworkAvailability Inspect()
        {
            Calls++;
            return Availability;
        }
    }

    private sealed class FakeAppPoolRecycler : IWebAppAppPoolRecycler
    {
        public List<string> Recycled { get; } = [];

        public string Recycle(string appPoolName)
        {
            Recycled.Add(appPoolName);
            return $"Recycled IIS application pool '{appPoolName}'.";
        }
    }

    private sealed class FakeHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class StubResponse : HttpResponseMessage
    {
        public StubResponse(HttpStatusCode statusCode, string body) : base(statusCode)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json");
        }
    }

    private sealed class StubHandler(HttpStatusCode statusCode, string body) : HttpMessageHandler
    {
        public HttpStatusCode StatusCode { get; private set; } = statusCode;

        public string Body { get; private set; } = body;

        public void SetResponse(HttpStatusCode code, string body)
        {
            StatusCode = code;
            Body = body;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult<HttpResponseMessage>(new StubResponse(StatusCode, Body));
    }
}

using System.Net;
using System.Text;
using OpenModulePlatform.HostAgent.Runtime.Models;
using OpenModulePlatform.HostAgent.Runtime.Services;

namespace OpenModulePlatform.HostAgent.Runtime.Tests.Services;

/// <summary>
/// A failed app-pool recycle must not end the HostAgent cycle when the health probe
/// started it, and must reach the caller when an operator asked for it.
/// </summary>
public sealed class WebAppHealthMonitorRecycleFailureTests
{
    private const string IntegrityBody =
        """{ "isHealthy": false, "reason": "Microsoft.NETCore.App directory '/dotnet/shared/Microsoft.NETCore.App/10.0.1' is missing." }""";
    private const string DatabaseBody = """{ "isHealthy": false, "error": "Database probe failed." }""";

    private static readonly Guid HostId = Guid.Parse("44444444-4444-4444-4444-444444444444");

    private readonly ManualTimeProvider _clock = new(new DateTimeOffset(2026, 12, 23, 12, 0, 0, TimeSpan.Zero));
    private readonly FailingRecycler _recycler = new();

    [Theory]
    [InlineData(IntegrityBody)]
    [InlineData(DatabaseBody)]
    public async Task AutomaticRecycleFailure_IsRecordedAndRetriedAfterTheCooldown(string body)
    {
        var (monitor, repository) = CreateMonitor(body);

        var first = await monitor.ProbePortalAsync(HostId, recycleIfUnhealthy: false, CancellationToken.None);
        await monitor.ProbePortalAsync(HostId, recycleIfUnhealthy: false, CancellationToken.None);

        Assert.False(first!.IsHealthy);
        Assert.Equal(1, _recycler.Calls);
        var action = Assert.Single(repository.RecordedWebAppHealthActions);
        Assert.Contains("insufficient permissions", action.Message, StringComparison.Ordinal);

        _clock.Advance(TimeSpan.FromMinutes(16));
        await monitor.ProbePortalAsync(HostId, recycleIfUnhealthy: false, CancellationToken.None);

        Assert.Equal(2, _recycler.Calls);
    }

    [Theory]
    [InlineData(IntegrityBody)]
    [InlineData(DatabaseBody)]
    public async Task OperatorRequestedRecycleFailure_ReachesTheCaller(string body)
    {
        var (monitor, _) = CreateMonitor(body);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => monitor.ProbePortalAsync(HostId, recycleIfUnhealthy: true, CancellationToken.None));
    }

    private (WebAppHealthMonitor Monitor, FakeOmpHostArtifactRepository Repository) CreateMonitor(string body)
    {
        var repository = new FakeOmpHostArtifactRepository { UtcNow = () => _clock.GetUtcNow().UtcDateTime };
        var settings = new HostAgentSettings
        {
            DeployWebApps = true,
            HostKey = "test-host",
            IisBindingPort = 8088,
            PortalHealthCheck = new HostAgentPortalHealthCheckSettings
            {
                AutoRecycleAppPool = true,
                FailureThreshold = 1,
                AutoRecycleCooldownMinutes = 15
            }
        };
        var monitor = new WebAppHealthMonitor(
            new FakeOptionsMonitor<HostAgentSettings> { CurrentValue = settings },
            new UnavailableHttpClientFactory(body),
            repository,
            new ListLogger<WebAppHealthMonitor>(),
            new CompleteFrameworkInspector(),
            _recycler,
            _clock);
        return (monitor, repository);
    }

    private sealed class FailingRecycler : IWebAppAppPoolRecycler
    {
        public int Calls { get; private set; }

        public string Recycle(string appPoolName)
        {
            Calls++;
            throw new InvalidOperationException("appcmd.exe failed: insufficient permissions");
        }
    }

    private sealed class CompleteFrameworkInspector : IDotNetSharedFrameworkInspector
    {
        public DotNetSharedFrameworkAvailability Inspect() => new(true, "10.0.2", "10.0.2");
    }

    private sealed class UnavailableHttpClientFactory(string body) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new UnavailableHandler(body));
    }

    private sealed class UnavailableHandler(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
    }
}

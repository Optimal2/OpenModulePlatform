using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using OpenModulePlatform.HostAgent.Runtime.Models;
using OpenModulePlatform.HostAgent.Runtime.Services;

namespace OpenModulePlatform.HostAgent.Runtime.Tests.Services;

public sealed class HostAgentEngineSelfUpgradeIsolationTests
{
    private const string ServiceName = "OMP.HostAgent.Test";
    private const string PreviousServiceName = "OMP.HostAgent.TestPrevious";
    private const string StoppedMessage = "HostAgent stopped.";

    [Fact]
    public async Task RunSelfUpgradeStepIsolatedAsync_WhenUpgradeThrows_DoesNotPropagateAndPublishesTheReason()
    {
        var repository = new FakeOmpHostArtifactRepository();
        var engine = CreateEngine(repository);

        await engine.RunSelfUpgradeStepIsolatedAsync(
            Guid.NewGuid(),
            _ => throw new NotSupportedException("artifact could not be provisioned"),
            CancellationToken.None);

        var published = Assert.Single(repository.PublishedRuntimeStatusMessages);
        Assert.Contains("self-upgrade failed", published, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("artifact could not be provisioned", published, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunSelfUpgradeStepIsolatedAsync_WhenUpgradeKeepsFailing_CountsConsecutiveCycles()
    {
        var repository = new FakeOmpHostArtifactRepository();
        var engine = CreateEngine(repository);
        var hostId = Guid.NewGuid();

        await engine.RunSelfUpgradeStepIsolatedAsync(hostId, _ => throw new NotSupportedException("boom"), CancellationToken.None);
        await engine.RunSelfUpgradeStepIsolatedAsync(hostId, _ => throw new NotSupportedException("boom"), CancellationToken.None);

        Assert.Equal(2, repository.PublishedRuntimeStatusMessages.Count);
        Assert.Contains("2 consecutive", repository.PublishedRuntimeStatusMessages[^1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunSelfUpgradeStepIsolatedAsync_WhenUpgradeRecovers_ClearsThePublishedFailureOnce()
    {
        var repository = new FakeOmpHostArtifactRepository();
        var engine = CreateEngine(repository);
        var hostId = Guid.NewGuid();

        await engine.RunSelfUpgradeStepIsolatedAsync(hostId, _ => throw new NotSupportedException("boom"), CancellationToken.None);
        await engine.RunSelfUpgradeStepIsolatedAsync(hostId, _ => Task.CompletedTask, CancellationToken.None);
        await engine.RunSelfUpgradeStepIsolatedAsync(hostId, _ => Task.CompletedTask, CancellationToken.None);

        Assert.Equal(2, repository.PublishedRuntimeStatusMessages.Count);
        Assert.Contains("recovered", repository.PublishedRuntimeStatusMessages[^1], StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RunSelfUpgradeStepIsolatedAsync_WhenSuccessful_PublishesNothing()
    {
        var repository = new FakeOmpHostArtifactRepository();
        var engine = CreateEngine(repository);

        await engine.RunSelfUpgradeStepIsolatedAsync(Guid.NewGuid(), _ => Task.CompletedTask, CancellationToken.None);

        Assert.Empty(repository.PublishedRuntimeStatusMessages);
    }

    [Fact]
    public async Task RunSelfUpgradeStepIsolatedAsync_WhenCancelled_PropagatesAndPublishesNothing()
    {
        var repository = new FakeOmpHostArtifactRepository();
        var engine = CreateEngine(repository);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => engine.RunSelfUpgradeStepIsolatedAsync(Guid.NewGuid(), ct => Task.FromCanceled(ct), cts.Token));

        Assert.Empty(repository.PublishedRuntimeStatusMessages);
    }

    [Fact]
    public async Task RunSupersededCleanupIfDueAsync_WhenCleanupThrows_DoesNotPropagateAndWaitsForTheNextInterval()
    {
        var timeProvider = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var engine = CreateEngine(new FakeOmpHostArtifactRepository(), timeProvider: timeProvider);
        var calls = 0;
        Task FailingCleanup(CancellationToken cancellationToken)
        {
            calls++;
            throw new TimeoutException("the service did not stop");
        }

        await engine.RunSupersededCleanupIfDueAsync(FailingCleanup, CancellationToken.None);
        await engine.RunSupersededCleanupIfDueAsync(FailingCleanup, CancellationToken.None);
        Assert.Equal(1, calls);

        timeProvider.Advance(TimeSpan.FromHours(1));
        await engine.RunSupersededCleanupIfDueAsync(FailingCleanup, CancellationToken.None);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task RunSupersededCleanupIfDueAsync_WhenCancelled_PropagatesAndStaysDue()
    {
        var engine = CreateEngine(new FakeOmpHostArtifactRepository());
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var completed = false;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => engine.RunSupersededCleanupIfDueAsync(ct => Task.FromCanceled(ct), cts.Token));
        await engine.RunSupersededCleanupIfDueAsync(
            _ =>
            {
                completed = true;
                return Task.CompletedTask;
            },
            CancellationToken.None);

        Assert.True(completed);
    }

    [Fact]
    public async Task ShutdownAsync_AfterFailedTakeover_KeepsThePublishedFailureReason()
    {
        var repository = new FakeOmpHostArtifactRepository();
        var process = new HostAgentProcessContext(ServiceName, "0.0.0", HostAgentRuntimeMode.Takeover, PreviousServiceName);
        var engine = CreateEngine(repository, process);

        // The test output directory holds no HostAgent executable, so the readiness check fails.
        await Assert.ThrowsAnyAsync<Exception>(() => engine.RunOnceAsync(CancellationToken.None));
        Assert.True(process.IsQuiesceRequested);
        Assert.Equal(HostAgentRuntimeMode.Failed, process.RuntimeMode);

        await engine.ShutdownAsync(CancellationToken.None);

        Assert.DoesNotContain(StoppedMessage, repository.PublishedRuntimeStatusMessages);
    }

    [Fact]
    public async Task ShutdownAsync_AfterOrdinaryQuiesce_PublishesTheStopMessage()
    {
        var repository = new FakeOmpHostArtifactRepository();
        var process = new HostAgentProcessContext(ServiceName, "0.0.0", HostAgentRuntimeMode.Normal, null);
        var engine = CreateEngine(repository, process);
        process.RequestQuiesce();

        await engine.RunOnceAsync(CancellationToken.None);
        await engine.ShutdownAsync(CancellationToken.None);

        Assert.Contains(StoppedMessage, repository.PublishedRuntimeStatusMessages);
    }

    [Fact]
    public async Task RemoveSupersededServiceIsolatedAsync_WhenStopTimesOut_DoesNotPropagate()
    {
        var called = false;

        await HostAgentSelfUpgradeService.RemoveSupersededServiceIsolatedAsync(
            ServiceName,
            PreviousServiceName,
            () =>
            {
                called = true;
                throw new TimeoutException("the service did not stop");
            },
            NullLogger.Instance);

        Assert.True(called);
    }

    [Fact]
    public async Task RemoveSupersededServiceIsolatedAsync_WhenCancelled_Propagates()
    {
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => HostAgentSelfUpgradeService.RemoveSupersededServiceIsolatedAsync(
                ServiceName,
                PreviousServiceName,
                () => throw new OperationCanceledException(),
                NullLogger.Instance));
    }

    private static HostAgentEngine CreateEngine(
        FakeOmpHostArtifactRepository repository,
        HostAgentProcessContext? process = null,
        TimeProvider? timeProvider = null)
    {
        var settings = new HostAgentSettings();
        settings.SelfUpgrade.IsEnabled = false;
        var optionsMonitor = new FakeOptionsMonitor<HostAgentSettings> { CurrentValue = settings };
        process ??= new HostAgentProcessContext(ServiceName, "0.0.0", HostAgentRuntimeMode.Normal, null);

        var selfUpgradeService = new HostAgentSelfUpgradeService(
            optionsMonitor,
            new OmpHostArtifactRepository(new UnavailableConnectionFactory()),
            provisioner: null!,
            process,
            credentialStore: null!,
            NullLogger<HostAgentSelfUpgradeService>.Instance);

        return new HostAgentEngine(
            optionsMonitor,
            repository,
            provisioner: null!,
            artifactZipImportService: null!,
            webAppDeploymentService: null!,
            serviceAppDeploymentService: null!,
            selfUpgradeService,
            fileMirrorService: null!,
            webAppHealthMonitor: null!,
            runtimeIntegrityHealthMonitor: null!,
            resourceCollector: null!,
            jobProcessor: null!,
            new DeploySetConsistencyService(
                optionsMonitor,
                repository,
                NullLogger<DeploySetConsistencyService>.Instance),
            process,
            timeProvider ?? TimeProvider.System,
            NullLogger<HostAgentEngine>.Instance);
    }

    private sealed class UnavailableConnectionFactory : ISqlConnectionFactory
    {
        public string GetConnectionString() => throw new InvalidOperationException("No database is available in this test.");

        public SqlConnection Create() => throw new InvalidOperationException("No database is available in this test.");
    }
}

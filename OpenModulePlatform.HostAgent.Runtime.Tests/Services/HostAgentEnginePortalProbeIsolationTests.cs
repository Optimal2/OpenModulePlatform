using Microsoft.Extensions.Logging.Abstractions;
using OpenModulePlatform.HostAgent.Runtime.Models;
using OpenModulePlatform.HostAgent.Runtime.Services;

namespace OpenModulePlatform.HostAgent.Runtime.Tests.Services;

public sealed class HostAgentEnginePortalProbeIsolationTests
{
    [Fact]
    public async Task FailedProbe_DoesNotPropagate()
        => await CreateEngine().RunPortalProbeIsolatedAsync(
            _ => throw new InvalidOperationException("the portal state could not be read"),
            CancellationToken.None);

    [Fact]
    public async Task TimeoutInsideTheProbe_DoesNotPropagate()
        => await CreateEngine().RunPortalProbeIsolatedAsync(
            _ => throw new TaskCanceledException("the request timed out"),
            CancellationToken.None);

    [Fact]
    public async Task CancelledCycle_Propagates()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => CreateEngine().RunPortalProbeIsolatedAsync(ct => Task.FromCanceled(ct), cts.Token));
    }

    /// <summary>
    /// The other tests call the isolated steps directly. This one holds the cycle to them: an
    /// unguarded call would again let one failing step end the whole cycle.
    /// </summary>
    [Theory]
    [InlineData("_webAppHealthMonitor.ProbePortalAsync(", "RunPortalProbeIsolatedAsync(")]
    [InlineData("_selfUpgradeService.CheckAndPrepareUpgradeAsync(", "RunSelfUpgradeStepIsolatedAsync(")]
    public void TheCycle_CallsTheStepOnlyThroughItsIsolation(string step, string isolation)
    {
        var source = File.ReadAllText(Path.Join(
            OmpRepositoryFiles.FindRepositoryRoot(),
            "OpenModulePlatform.HostAgent.Runtime", "Services", "HostAgentEngine.cs"));

        for (var index = source.IndexOf(step, StringComparison.Ordinal);
             index >= 0;
             index = source.IndexOf(step, index + 1, StringComparison.Ordinal))
        {
            var statementStart = source.LastIndexOfAny([';', '{', '}'], index);
            Assert.Contains(isolation, source[statementStart..index], StringComparison.Ordinal);
        }

        Assert.Contains(step, source, StringComparison.Ordinal);
    }

    private static HostAgentEngine CreateEngine()
    {
        var optionsMonitor = new FakeOptionsMonitor<HostAgentSettings> { CurrentValue = new HostAgentSettings() };
        var repository = new FakeOmpHostArtifactRepository();
        return new HostAgentEngine(
            optionsMonitor,
            repository,
            provisioner: null!,
            artifactZipImportService: null!,
            webAppDeploymentService: null!,
            serviceAppDeploymentService: null!,
            selfUpgradeService: null!,
            fileMirrorService: null!,
            webAppHealthMonitor: null!,
            runtimeIntegrityHealthMonitor: null!,
            resourceCollector: null!,
            jobProcessor: null!,
            new DeploySetConsistencyService(
                optionsMonitor,
                repository,
                NullLogger<DeploySetConsistencyService>.Instance),
            new HostAgentProcessContext("OMP.HostAgent.Test", "0.0.0", HostAgentRuntimeMode.Normal, null),
            TimeProvider.System,
            NullLogger<HostAgentEngine>.Instance);
    }
}

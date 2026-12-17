using Microsoft.Extensions.Logging;
using OpenModulePlatform.HostAgent.Runtime.Services;

namespace OpenModulePlatform.HostAgent.Runtime.Tests.Services;

public sealed class ServiceAppRuntimeDirectoryTests : IDisposable
{
    private readonly ServiceAppDeploymentServiceTests _fixture = new();

    public void Dispose() => _fixture.Dispose();

    [Fact]
    public async Task ManagedServiceWithMissingRuntimeDirectory_IsRestartedAndCounted()
    {
        const int processId = 4242;
        const string runtimeDirectory = @"C:\Program Files\dotnet\shared\Microsoft.NETCore.App\10.0.0";
        var probe = new FakeServiceProcessRuntimeProbe
        {
            Result = ServiceProcessRuntimeProbeResult.Missing(runtimeDirectory)
        };
        var logger = new ServiceAppDeploymentServiceTests.CaptureLogger();
        var (service, repository, control, deployment, _) = _fixture.CreateScenario(
            logger: logger,
            processRuntimeProbe: probe);
        control.SetState(deployment.DeployedRuntimeName!, "RUNNING");
        control.SetProcessId(deployment.DeployedRuntimeName!, processId);

        await service.DeployDesiredServiceAppsAsync(deployment.HostKey, CancellationToken.None);

        Assert.Equal(processId, Assert.Single(probe.ProcessIds));
        Assert.Single(control.StopAttempts, deployment.DeployedRuntimeName!);
        Assert.Single(control.StartAttempts, deployment.DeployedRuntimeName!);
        Assert.True(control.IsServiceRunning(deployment.DeployedRuntimeName!));
        var warning = Assert.Single(logger.Entries, entry =>
            entry.Level == LogLevel.Warning
            && entry.Message.Contains("missing .NET runtime directory", StringComparison.OrdinalIgnoreCase));
        Assert.Null(warning.Exception);
        Assert.Contains(deployment.DeployedRuntimeName!, warning.Message, StringComparison.Ordinal);
        Assert.Contains(processId.ToString(), warning.Message, StringComparison.Ordinal);
        Assert.Contains(runtimeDirectory, warning.Message, StringComparison.Ordinal);
        Assert.Contains("Attempt=1", warning.Message, StringComparison.Ordinal);
        Assert.Single(repository.PublishedServiceAppResults);
        Assert.Contains(
            "missing .NET runtime directory",
            repository.PublishedServiceAppResults[0].Result.DiagnosticWarningMessage,
            StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(ServiceProcessRuntimeStatus.Healthy)]
    [InlineData(ServiceProcessRuntimeStatus.Unknown)]
    public async Task ManagedServiceWithHealthyOrUnknownRuntime_IsNotRestarted(ServiceProcessRuntimeStatus status)
    {
        var probe = new FakeServiceProcessRuntimeProbe
        {
            Result = status == ServiceProcessRuntimeStatus.Healthy
                ? ServiceProcessRuntimeProbeResult.Healthy(@"C:\Program Files\dotnet\shared\Microsoft.NETCore.App\10.0.1")
                : ServiceProcessRuntimeProbeResult.Unknown()
        };
        var (service, _, control, deployment, _) = _fixture.CreateScenario(processRuntimeProbe: probe);
        control.SetState(deployment.DeployedRuntimeName!, "RUNNING");
        control.SetProcessId(deployment.DeployedRuntimeName!, 4242);

        await service.DeployDesiredServiceAppsAsync(deployment.HostKey, CancellationToken.None);

        Assert.Equal(4242, Assert.Single(probe.ProcessIds));
        Assert.Empty(control.StopAttempts);
        Assert.Empty(control.StartAttempts);
        Assert.True(control.IsServiceRunning(deployment.DeployedRuntimeName!));
    }

    [Fact]
    public async Task MissingRuntimeDirectory_RestartsStopAfterBoundedAttempts()
    {
        const int threshold = 3;
        var probe = new FakeServiceProcessRuntimeProbe
        {
            Result = ServiceProcessRuntimeProbeResult.Missing(@"C:\Program Files\dotnet\shared\Microsoft.NETCore.App\10.0.0")
        };
        var (service, repository, control, deployment, _) = _fixture.CreateScenario(processRuntimeProbe: probe);
        control.SetState(deployment.DeployedRuntimeName!, "RUNNING");
        control.SetProcessId(deployment.DeployedRuntimeName!, 4242);

        for (var attempt = 0; attempt < threshold + 2; attempt++)
        {
            await service.DeployDesiredServiceAppsAsync(deployment.HostKey, CancellationToken.None);
            repository.PublishedServiceAppResults.Clear();
        }

        Assert.Equal(threshold, control.StopAttempts.Count);
        Assert.Equal(threshold, control.StartAttempts.Count);
        Assert.Equal(threshold + 2, probe.ProcessIds.Count);
    }

    [Fact]
    public async Task ManagedServiceWithIncompleteRuntimeDirectory_IsReportedButNotRestarted()
    {
        // An incomplete runtime directory must not trigger the automatic
        // service restart (that path stays specific to a missing runtime
        // directory). It is reported through the log event and a diagnostic
        // warning instead; the runtime health row carries the Unhealthy state.
        const int processId = 4243;
        const string runtimeDirectory = @"C:\Program Files\dotnet\shared\Microsoft.NETCore.App\10.0.1";
        const string reason = "Microsoft.NETCore.App directory 'C:\\Program Files\\dotnet\\shared\\Microsoft.NETCore.App\\10.0.1' is incomplete: 1 of 2 runtime files are missing (first: System.IO.dll).";
        var probe = new FakeServiceProcessRuntimeProbe
        {
            Result = ServiceProcessRuntimeProbeResult.Incomplete(runtimeDirectory, reason)
        };
        var logger = new ServiceAppDeploymentServiceTests.CaptureLogger();
        var (service, repository, control, deployment, _) = _fixture.CreateScenario(
            logger: logger,
            processRuntimeProbe: probe);
        control.SetState(deployment.DeployedRuntimeName!, "RUNNING");
        control.SetProcessId(deployment.DeployedRuntimeName!, processId);

        await service.DeployDesiredServiceAppsAsync(deployment.HostKey, CancellationToken.None);

        Assert.Equal(processId, Assert.Single(probe.ProcessIds));
        Assert.Empty(control.StopAttempts);
        Assert.Empty(control.StartAttempts);
        Assert.True(control.IsServiceRunning(deployment.DeployedRuntimeName!));
        var warning = Assert.Single(logger.Entries, entry =>
            entry.Level == LogLevel.Warning
            && entry.Message.Contains("incomplete .NET runtime directory", StringComparison.OrdinalIgnoreCase)
            && entry.Message.Contains("will not restart", StringComparison.OrdinalIgnoreCase));
        Assert.Null(warning.Exception);
        Assert.Contains(reason, warning.Message, StringComparison.Ordinal);
        var published = Assert.Single(repository.PublishedServiceAppResults);
        Assert.Contains(
            "incomplete .NET runtime directory",
            published.Result.DiagnosticWarningMessage,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "not attempted",
            published.Result.DiagnosticWarningMessage,
            StringComparison.OrdinalIgnoreCase);
    }

    private sealed class FakeServiceProcessRuntimeProbe : IServiceProcessRuntimeProbe
    {
        public required ServiceProcessRuntimeProbeResult Result { get; init; }
        public List<int> ProcessIds { get; } = [];

        public ServiceProcessRuntimeProbeResult Probe(int processId)
        {
            ProcessIds.Add(processId);
            return Result;
        }
    }
}

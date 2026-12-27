using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OpenModulePlatform.HostAgent.Runtime.Models;
using OpenModulePlatform.HostAgent.Runtime.Services;

namespace OpenModulePlatform.HostAgent.Runtime.Tests.Services;

public sealed class ServiceAppDeploymentServiceTests : IDisposable
{
    private readonly string _tempRoot;
    private bool _disposed;

    public ServiceAppDeploymentServiceTests()
    {
        _tempRoot = Directory.CreateTempSubdirectory("omp-serviceapp-tests-").FullName;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup of temp test artifacts.
        }
    }

    [Fact]
    public async Task ArtifactWithLiteralOmpDb_WarnsOncePerArtifactVersion()
    {
        var logger = new CaptureLogger();
        var (service, repository, _, deployment, _) = CreateScenario(logger: logger);
        repository.ArtifactConfigurationFiles.Add(new ArtifactConfigurationFileDescriptor
        {
            ArtifactConfigurationFileId = 1,
            ArtifactId = deployment.ArtifactId,
            RelativePath = "appsettings.json",
            FileContent = """{ "ConnectionStrings": { "OmpDb": null } }"""
        });

        await service.DeployDesiredServiceAppsAsync(deployment.HostKey, CancellationToken.None);
        await service.DeployDesiredServiceAppsAsync(deployment.HostKey, CancellationToken.None);
        Assert.Single(logger.ConnectionWarnings);

        var (nextVersion, _) = CreateAlreadyAppliedDeployment(version: "1.0.1");
        repository.DesiredServiceAppDeployments.Clear();
        repository.DesiredServiceAppDeployments.Add(nextVersion);
        await service.DeployDesiredServiceAppsAsync(nextVersion.HostKey, CancellationToken.None);
        await service.DeployDesiredServiceAppsAsync(nextVersion.HostKey, CancellationToken.None);
        Assert.Equal(2, logger.ConnectionWarnings.Count);
        Assert.Contains("1.0.1", logger.ConnectionWarnings[1], StringComparison.Ordinal);
        Assert.All(logger.ConnectionWarnings, message =>
            Assert.DoesNotContain(repository.GetConfiguredConnectionString(), message, StringComparison.Ordinal));
    }

    [Fact]
    public async Task AlreadyApplied_OverlaySkippedByVersionMinimum_EmitsWarningWithOverlayKeyAndVersions()
    {
        var (service, repository, _, deployment, _) = CreateScenario();
        repository.VersionSkippedConfigOverlays.Add(
            new ConfigOverlayVersionSkip("auth-oidc", "1.2.0", "0.3.183"));

        await service.DeployDesiredServiceAppsAsync("test-host", CancellationToken.None);

        var result = repository.PublishedServiceAppResults.Last().Result;
        Assert.Equal(HostDeploymentStatuses.Succeeded, result.State);
        Assert.Contains("auth-oidc", result.DiagnosticWarningMessage, StringComparison.Ordinal);
        Assert.Contains("0.3.183", result.DiagnosticWarningMessage, StringComparison.Ordinal);
        Assert.Contains(deployment.Version, result.DiagnosticWarningMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AlreadyApplied_ServiceStopped_DesiredRunning_StartsServiceAndEmitsWarning()
    {
        var (service, repository, control, deployment, targetPath) = CreateScenario();
        control.SetState(deployment.DeployedRuntimeName!, "STOPPED");

        await service.DeployDesiredServiceAppsAsync("test-host", CancellationToken.None);

        Assert.Single(repository.PublishedServiceAppResults);
        var result = repository.PublishedServiceAppResults[0].Result;
        // Succeeded + diagnostic warning, NOT state Warning: reconcile runs on the
        // already-applied path, and publishing Warning demoted the row out of
        // IsAlreadyApplied so the next cycle re-deployed the service -- a permanent
        // stop/mirror/start loop every RefreshSeconds (R6-D2). The warning is still
        // surfaced, via DiagnosticWarningMessage / LastWarning.
        Assert.Equal(HostDeploymentStatuses.Succeeded, result.State);
        Assert.Contains($"Service '{deployment.DeployedRuntimeName}' was stopped during reconcile", result.DiagnosticWarningMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("attempted restart", result.DiagnosticWarningMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Single(control.StartAttempts, deployment.DeployedRuntimeName!);
        Assert.True(control.IsServiceRunning(deployment.DeployedRuntimeName!));
        Assert.False(File.Exists(DeploymentRuntimeStopMarker.GetPath(targetPath)));
    }

    [Fact]
    public async Task AlreadyApplied_ServiceStopped_StartAfterDeploymentDisabled_LeavesServiceAlone()
    {
        var (service, repository, control, deployment, targetPath) = CreateScenario(startAfterDeployment: false);
        control.SetState(deployment.DeployedRuntimeName!, "STOPPED");

        await service.DeployDesiredServiceAppsAsync("test-host", CancellationToken.None);

        Assert.Single(repository.PublishedServiceAppResults);
        var result = repository.PublishedServiceAppResults[0].Result;
        Assert.Equal(HostDeploymentStatuses.Succeeded, result.State);
        Assert.Null(result.ErrorMessage);
        Assert.Empty(control.StartAttempts);
        Assert.False(control.IsServiceRunning(deployment.DeployedRuntimeName!));
        Assert.False(File.Exists(DeploymentRuntimeStopMarker.GetPath(targetPath)));
    }

    [Fact]
    public async Task AlreadyApplied_ServiceStopped_StopMarkerPresent_LeavesServiceAlone()
    {
        var (service, repository, control, deployment, targetPath) = CreateScenario();
        control.SetState(deployment.DeployedRuntimeName!, "STOPPED");
        DeploymentRuntimeStopMarker.Write(
            targetPath,
            "service-app",
            deployment.DeployedRuntimeName!,
            deployment.AppInstanceId,
            deployment.AppInstanceKey,
            deployment.HostKey);

        await service.DeployDesiredServiceAppsAsync("test-host", CancellationToken.None);

        Assert.Single(repository.PublishedServiceAppResults);
        var result = repository.PublishedServiceAppResults[0].Result;
        Assert.Equal(HostDeploymentStatuses.Succeeded, result.State);
        Assert.Null(result.ErrorMessage);
        Assert.Empty(control.StartAttempts);
        Assert.False(control.IsServiceRunning(deployment.DeployedRuntimeName!));
    }

    [Fact]
    public async Task AlreadyApplied_ServiceRunning_NoChange()
    {
        var (service, repository, control, deployment, targetPath) = CreateScenario();
        control.SetState(deployment.DeployedRuntimeName!, "RUNNING");

        await service.DeployDesiredServiceAppsAsync("test-host", CancellationToken.None);

        Assert.Single(repository.PublishedServiceAppResults);
        var result = repository.PublishedServiceAppResults[0].Result;
        Assert.Equal(HostDeploymentStatuses.Succeeded, result.State);
        Assert.Null(result.ErrorMessage);
        Assert.Empty(control.StartAttempts);
        Assert.True(control.IsServiceRunning(deployment.DeployedRuntimeName!));
        Assert.False(File.Exists(DeploymentRuntimeStopMarker.GetPath(targetPath)));
    }

    [Fact]
    public async Task AlreadyApplied_ContentSha256Unchanged_SkipsRedeployment()
    {
        var (service, repository, control, deployment, _) = CreateScenario(
            contentSha256: "aa11",
            deployedContentSha256: "AA11");
        control.SetState(deployment.DeployedRuntimeName!, "RUNNING");

        await service.DeployDesiredServiceAppsAsync("test-host", CancellationToken.None);

        Assert.Single(repository.PublishedServiceAppResults);
        var result = repository.PublishedServiceAppResults[0].Result;
        Assert.Equal(HostDeploymentStatuses.Succeeded, result.State);
        Assert.Null(result.ErrorMessage);
    }

    [Fact]
    public async Task ContentSha256Changed_SameArtifactIdAndVersion_TriggersRedeployment()
    {
        var (service, repository, control, deployment, _) = CreateScenario(
            contentSha256: "bb22",
            deployedContentSha256: "aa11");
        control.SetState(deployment.DeployedRuntimeName!, "RUNNING");

        await service.DeployDesiredServiceAppsAsync("test-host", CancellationToken.None);

        Assert.Equal(2, repository.PublishedServiceAppResults.Count);
        Assert.Equal(HostDeploymentStatuses.Running, repository.PublishedServiceAppResults[0].Result.State);
        var final = repository.PublishedServiceAppResults[1].Result;
        Assert.Equal(HostDeploymentStatuses.Succeeded, final.State);
        Assert.True(final.Applied);
    }

    [Fact]
    public async Task DeployedContentSha256Missing_DesiredHashKnown_TriggersRedeployment()
    {
        var (service, repository, control, deployment, _) = CreateScenario(
            contentSha256: "aa11",
            deployedContentSha256: null);
        control.SetState(deployment.DeployedRuntimeName!, "RUNNING");

        await service.DeployDesiredServiceAppsAsync("test-host", CancellationToken.None);

        Assert.Equal(2, repository.PublishedServiceAppResults.Count);
        var final = repository.PublishedServiceAppResults[1].Result;
        Assert.Equal(HostDeploymentStatuses.Succeeded, final.State);
        Assert.True(final.Applied);
    }

    [Fact]
    public async Task AlreadyApplied_ServiceStopsRepeatedly_AfterThresholdEmitsPersistentWarningAndStopsRestarting()
    {
        const int Threshold = 3;
        var (service, repository, control, deployment, targetPath) = CreateScenario();
        control.SetState(deployment.DeployedRuntimeName!, "STOPPED");
        // Simulate a start that succeeds transiently but the service dies again
        // before the next reconcile tick.
        control.StartChangesStateToRunning = false;

        for (var i = 0; i < Threshold + 2; i++)
        {
            await service.DeployDesiredServiceAppsAsync("test-host", CancellationToken.None);
            Assert.Single(repository.PublishedServiceAppResults);

            var result = repository.PublishedServiceAppResults[^1].Result;
            // State stays Succeeded throughout so the deployment keeps its
            // already-applied fast path; the escalation is carried by the diagnostic
            // warning instead (R6-D2).
            if (i < Threshold)
            {
                Assert.Equal(HostDeploymentStatuses.Succeeded, result.State);
                Assert.Contains($"Service '{deployment.DeployedRuntimeName}' was stopped during reconcile", result.DiagnosticWarningMessage, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("exceeded the maximum number of restart attempts", result.DiagnosticWarningMessage, StringComparison.OrdinalIgnoreCase);
                Assert.Equal(i + 1, control.StartAttempts.Count);
            }
            else
            {
                Assert.Equal(HostDeploymentStatuses.Succeeded, result.State);
                Assert.Contains("exceeded the maximum number of restart attempts", result.DiagnosticWarningMessage, StringComparison.OrdinalIgnoreCase);
                Assert.Equal(Threshold, control.StartAttempts.Count);
            }

            repository.PublishedServiceAppResults.Clear();
        }
    }

    [Fact]
    public async Task AlreadyApplied_ServiceRestartsThenRuns_CounterResets()
    {
        var (service, repository, control, deployment, targetPath) = CreateScenario();
        control.SetState(deployment.DeployedRuntimeName!, "STOPPED");

        // First reconcile: stopped -> start -> succeeded with a diagnostic warning
        // (state stays Succeeded to preserve the already-applied fast path, R6-D2).
        await service.DeployDesiredServiceAppsAsync("test-host", CancellationToken.None);
        Assert.Single(repository.PublishedServiceAppResults);
        Assert.Equal(HostDeploymentStatuses.Succeeded, repository.PublishedServiceAppResults[0].Result.State);
        Assert.Contains("was stopped during reconcile", repository.PublishedServiceAppResults[0].Result.DiagnosticWarningMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Single(control.StartAttempts);
        repository.PublishedServiceAppResults.Clear();

        // Second reconcile: running -> succeeded, counter resets.
        control.SetState(deployment.DeployedRuntimeName!, "RUNNING");
        await service.DeployDesiredServiceAppsAsync("test-host", CancellationToken.None);
        Assert.Single(repository.PublishedServiceAppResults);
        Assert.Equal(HostDeploymentStatuses.Succeeded, repository.PublishedServiceAppResults[0].Result.State);
        repository.PublishedServiceAppResults.Clear();

        // Third reconcile: stopped again -> should restart (counter was reset).
        control.SetState(deployment.DeployedRuntimeName!, "STOPPED");
        await service.DeployDesiredServiceAppsAsync("test-host", CancellationToken.None);
        Assert.Single(repository.PublishedServiceAppResults);
        Assert.Equal(HostDeploymentStatuses.Succeeded, repository.PublishedServiceAppResults[0].Result.State);
        Assert.Contains("was stopped during reconcile", repository.PublishedServiceAppResults[0].Result.DiagnosticWarningMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2, control.StartAttempts.Count);
    }

    [Fact]
    public async Task RenameCleanup_DeleteFailure_RetriesNextCycle_And_PersistsOldRuntimeNameUntilCleaned()
    {
        var (service, repository, control, deployment, newTargetPath, oldTargetPath) = CreateRenameScenario();
        var oldServiceName = "backend";
        var newServiceName = "OMP.xSample2.Backend";

        // Simulate a transient sc.exe delete failure on the first attempt.
        var deleteAttempts = 0;
        control.DeleteServiceSimulator = name =>
        {
            deleteAttempts++;
            return deleteAttempts == 1
                ? new InvalidOperationException($"Simulated failure deleting '{name}'.")
                : null;
        };

        // First cycle: cleanup fails -> abort, RuntimeName stays OLD.
        await service.DeployDesiredServiceAppsAsync("test-host", CancellationToken.None);

        Assert.Equal(2, repository.PublishedServiceAppResults.Count);
        var runningResult = repository.PublishedServiceAppResults[0].Result;
        var warningResult = repository.PublishedServiceAppResults[1].Result;

        Assert.Equal(HostDeploymentStatuses.Running, runningResult.State);
        Assert.Equal(oldServiceName, runningResult.RuntimeName);
        Assert.Equal(HostDeploymentStatuses.Warning, warningResult.State);
        Assert.Equal(oldServiceName, warningResult.RuntimeName);
        Assert.Contains("retry on the next deployment cycle", warningResult.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, deleteAttempts);
        Assert.Empty(control.DeletedServices);
        Assert.True(Directory.Exists(oldTargetPath));

        repository.PublishedServiceAppResults.Clear();

        // Second cycle: cleanup succeeds -> deployment proceeds, RuntimeName advances to NEW.
        await service.DeployDesiredServiceAppsAsync("test-host", CancellationToken.None);

        Assert.Equal(2, repository.PublishedServiceAppResults.Count);
        var secondRunningResult = repository.PublishedServiceAppResults[0].Result;
        var succeededResult = repository.PublishedServiceAppResults[1].Result;

        Assert.Equal(HostDeploymentStatuses.Running, secondRunningResult.State);
        Assert.Equal(oldServiceName, secondRunningResult.RuntimeName);
        Assert.Equal(HostDeploymentStatuses.Succeeded, succeededResult.State);
        Assert.Equal(newServiceName, succeededResult.RuntimeName);
        Assert.Equal(2, deleteAttempts);
        Assert.Single(control.DeletedServices, oldServiceName);
        Assert.False(Directory.Exists(oldTargetPath));
        Assert.True(Directory.Exists(newTargetPath));
    }

    /// <summary>
    /// A rename that keeps the same directory still removes the old Windows service.
    /// </summary>
    /// <remarks>
    /// R12-A1, the regression this test exists to fail on. R7-D put the "old and new share
    /// a target path" check in front of the whole cleanup branch, and DeleteService lived
    /// inside that branch, so the ordinary rename -- change InstallationName, keep the
    /// folder -- stopped removing the previous service. It stayed registered, auto-starting,
    /// with its ImagePath pointing at the very binaries the new service was about to run:
    /// two Windows services against one inbox. Asserting on DeletedServices is the point;
    /// asserting only that the directory survives is what let the regression through.
    /// </remarks>
    [Fact]
    public async Task RenameCleanup_SharedTargetPath_DeletesOldServiceAndKeepsDirectory()
    {
        var (service, repository, control, _, sharedPath, oldTargetPath) = CreateRenameScenario(useSharedInstallPath: true);
        Assert.Equal(sharedPath, oldTargetPath);
        control.SetState("backend", "RUNNING");

        await service.DeployDesiredServiceAppsAsync("test-host", CancellationToken.None);

        Assert.Single(control.DeletedServices, "backend");
        Assert.Null(control.GetServiceState("backend"));
        Assert.True(Directory.Exists(sharedPath));
        Assert.True(File.Exists(Path.Join(sharedPath, "xSample2.Backend.exe")));

        var final = repository.PublishedServiceAppResults[^1].Result;
        Assert.Equal(HostDeploymentStatuses.Succeeded, final.State);
        Assert.Equal("OMP.xSample2.Backend", final.RuntimeName);
    }

    /// <summary>
    /// An old directory that cannot be proved ours keeps its files and loses its service.
    /// </summary>
    /// <remarks>
    /// R12-A1, second half. The directory-ownership objection (R7-D4) answers a question
    /// about FILES. The name guards in rename evaluation have already established that no
    /// other app instance answers to the old runtime name, so that service registration is
    /// this instance's and stale, and keeping it costs exactly the duplicate-service failure
    /// the objection was never about.
    /// </remarks>
    [Fact]
    public async Task RenameCleanup_OldDirectoryHoldsForeignExecutable_DeletesOldServiceAndKeepsDirectory()
    {
        var (service, repository, control, _, _, oldTargetPath) = CreateRenameScenario(
            oldDirectoryExecutableName: "SomebodyElse.exe");

        await service.DeployDesiredServiceAppsAsync("test-host", CancellationToken.None);

        Assert.Single(control.DeletedServices, "backend");
        Assert.True(Directory.Exists(oldTargetPath));
        Assert.True(File.Exists(Path.Join(oldTargetPath, "SomebodyElse.exe")));

        var final = repository.PublishedServiceAppResults[^1].Result;
        Assert.Equal(HostDeploymentStatuses.Succeeded, final.State);
        Assert.Equal("OMP.xSample2.Backend", final.RuntimeName);
    }

    [Fact]
    public async Task NonRename_NoOldRuntimeNameChange_NoCleanupAttempted()
    {
        var (service, repository, control, deployment, targetPath) = CreateScenario();
        control.SetState(deployment.DeployedRuntimeName!, "RUNNING");

        await service.DeployDesiredServiceAppsAsync("test-host", CancellationToken.None);

        Assert.Single(repository.PublishedServiceAppResults);
        var result = repository.PublishedServiceAppResults[0].Result;
        Assert.Equal(HostDeploymentStatuses.Succeeded, result.State);
        Assert.Equal(deployment.DeployedRuntimeName, result.RuntimeName);
        Assert.Empty(control.DeletedServices);
    }

    [Fact]
    public void OrphanDuplicateCleanup_RunningOrphan_CanonicalClaimedAndRunning_IsStoppedAndDeleted()
    {
        var control = new FakeWindowsServiceControl();
        control.SetState("xSample2.Backend", "RUNNING");
        control.SetState("OMP.xSample2.Backend", "RUNNING");

        var deleted = HostAgentJobProcessor.TryCleanupOrphanDuplicateService(
            control,
            CreateGuardrailSettings(),
            serviceName: "xSample2.Backend",
            serviceState: "RUNNING",
            serviceExecutablePath: "E:\\OMP\\Services\\xSample2.Backend\\xSample2.Backend.exe",
            canonicalServiceName: "OMP.xSample2.Backend",
            canonicalState: "RUNNING",
            canonicalExecutablePath: "E:\\OMP\\Services\\OMP.xSample2.Backend\\xSample2.Backend.exe",
            claimedServiceNames: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "OMP.xSample2.Backend" },
            out var refusalReason);

        Assert.True(deleted);
        Assert.Null(refusalReason);
        Assert.Single(control.DeletedServices, "xSample2.Backend");
        Assert.Null(control.GetServiceState("xSample2.Backend"));
        // The canonical service must remain untouched.
        Assert.Equal("RUNNING", control.GetServiceState("OMP.xSample2.Backend"));
    }

    [Fact]
    public void OrphanDuplicateCleanup_TwinStillClaimedByAppInstance_IsRefused()
    {
        var control = new FakeWindowsServiceControl();
        control.SetState("xSample2.Backend", "RUNNING");
        control.SetState("OMP.xSample2.Backend", "RUNNING");

        var deleted = HostAgentJobProcessor.TryCleanupOrphanDuplicateService(
            control,
            CreateGuardrailSettings(),
            serviceName: "xSample2.Backend",
            serviceState: "RUNNING",
            serviceExecutablePath: "E:\\OMP\\Services\\xSample2.Backend\\xSample2.Backend.exe",
            canonicalServiceName: "OMP.xSample2.Backend",
            canonicalState: "RUNNING",
            canonicalExecutablePath: "E:\\OMP\\Services\\OMP.xSample2.Backend\\xSample2.Backend.exe",
            claimedServiceNames: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "OMP.xSample2.Backend", "xSample2.Backend" },
            out var refusalReason);

        Assert.False(deleted);
        Assert.Contains("still claimed", refusalReason, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(control.DeletedServices);
    }

    [Theory]
    [InlineData("STOPPED")]
    [InlineData(null)]
    public void OrphanDuplicateCleanup_CanonicalNotRunning_IsRefused(string? canonicalState)
    {
        var control = new FakeWindowsServiceControl();
        control.SetState("xSample2.Backend", "RUNNING");
        if (canonicalState is not null)
        {
            control.SetState("OMP.xSample2.Backend", canonicalState);
        }

        var deleted = HostAgentJobProcessor.TryCleanupOrphanDuplicateService(
            control,
            CreateGuardrailSettings(),
            serviceName: "xSample2.Backend",
            serviceState: "RUNNING",
            serviceExecutablePath: "E:\\OMP\\Services\\xSample2.Backend\\xSample2.Backend.exe",
            canonicalServiceName: "OMP.xSample2.Backend",
            canonicalState: canonicalState,
            canonicalExecutablePath: "E:\\OMP\\Services\\OMP.xSample2.Backend\\xSample2.Backend.exe",
            claimedServiceNames: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "OMP.xSample2.Backend" },
            out var refusalReason);

        Assert.False(deleted);
        Assert.NotNull(refusalReason);
        Assert.Empty(control.DeletedServices);
    }

    [Fact]
    public void OrphanDuplicateCleanup_CanonicalNotClaimed_IsRefused()
    {
        var control = new FakeWindowsServiceControl();
        control.SetState("xSample2.Backend", "RUNNING");

        var deleted = HostAgentJobProcessor.TryCleanupOrphanDuplicateService(
            control,
            CreateGuardrailSettings(),
            serviceName: "xSample2.Backend",
            serviceState: "RUNNING",
            serviceExecutablePath: "E:\\OMP\\Services\\xSample2.Backend\\xSample2.Backend.exe",
            canonicalServiceName: "OMP.xSample2.Backend",
            canonicalState: "RUNNING",
            canonicalExecutablePath: "E:\\OMP\\Services\\OMP.xSample2.Backend\\xSample2.Backend.exe",
            claimedServiceNames: new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            out var refusalReason);

        Assert.False(deleted);
        Assert.Contains("not claimed", refusalReason, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(control.DeletedServices);
    }

    [Theory]
    [InlineData("OMP.HostAgent")]
    [InlineData("OMP.WorkerManager")]
    public void OrphanDuplicateCleanup_HostAgentOrWorkerManagerTarget_IsNeverDeleted(string targetServiceName)
    {
        var control = new FakeWindowsServiceControl();
        control.SetState(targetServiceName, "RUNNING");
        control.SetState("OMP.xSample2.Backend", "RUNNING");

        var deleted = HostAgentJobProcessor.TryCleanupOrphanDuplicateService(
            control,
            CreateGuardrailSettings(),
            serviceName: targetServiceName,
            serviceState: "RUNNING",
            serviceExecutablePath: "E:\\OMP\\Services\\xSample2.Backend\\xSample2.Backend.exe",
            canonicalServiceName: "OMP.xSample2.Backend",
            canonicalState: "RUNNING",
            canonicalExecutablePath: "E:\\OMP\\Services\\OMP.xSample2.Backend\\xSample2.Backend.exe",
            claimedServiceNames: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "OMP.xSample2.Backend" },
            out var refusalReason);

        Assert.False(deleted);
        Assert.NotNull(refusalReason);
        Assert.Empty(control.DeletedServices);
    }

    [Fact]
    public void OrphanDuplicateCleanup_ExecutableIdentityMismatch_IsRefused()
    {
        var control = new FakeWindowsServiceControl();
        control.SetState("xSample2.Backend", "RUNNING");
        control.SetState("OMP.xSample2.Backend", "RUNNING");

        var deleted = HostAgentJobProcessor.TryCleanupOrphanDuplicateService(
            control,
            CreateGuardrailSettings(),
            serviceName: "xSample2.Backend",
            serviceState: "RUNNING",
            serviceExecutablePath: "E:\\OMP\\Services\\xSample2.Backend\\OtherApp.exe",
            canonicalServiceName: "OMP.xSample2.Backend",
            canonicalState: "RUNNING",
            canonicalExecutablePath: "E:\\OMP\\Services\\OMP.xSample2.Backend\\xSample2.Backend.exe",
            claimedServiceNames: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "OMP.xSample2.Backend" },
            out var refusalReason);

        Assert.False(deleted);
        Assert.Contains("executable", refusalReason, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(control.DeletedServices);
    }

    private static HostAgentSettings CreateGuardrailSettings()
        => new()
        {
            ServicesRoot = "E:\\OMP\\Services",
            ServiceName = "OMP.HostAgent"
        };

    private (ServiceAppDeploymentService Service, FakeOmpHostArtifactRepository Repository, FakeWindowsServiceControl Control, ServiceAppDeploymentDescriptor Deployment, string TargetPath, string OldTargetPath) CreateRenameScenario(
        bool useSharedInstallPath = false,
        string? oldDirectoryExecutableName = null)
    {
        var settings = new HostAgentSettings
        {
            DeployServiceApps = true,
            CentralArtifactRoot = _tempRoot,
            LocalArtifactCacheRoot = _tempRoot,
            ServicesRoot = _tempRoot,
            StartServiceAfterServiceAppDeployment = true,
            StopServiceForServiceAppDeployment = true,
            ServiceAppStopTimeoutSeconds = 1,
            ServiceAppStartTimeoutSeconds = 1
        };
        var optionsMonitor = new FakeOptionsMonitor<HostAgentSettings> { CurrentValue = settings };
        var repository = new FakeOmpHostArtifactRepository();
        var control = new FakeWindowsServiceControl();
        var credentialStore = new HostAgentCredentialStoreService(optionsMonitor);
        var service = new ServiceAppDeploymentService(
            optionsMonitor,
            repository,
            credentialStore,
            NullLogger<ServiceAppDeploymentService>.Instance,
            control);

        var (deployment, newTargetPath, oldTargetPath) = CreateRenameDeployment(
            useSharedInstallPath,
            oldDirectoryExecutableName);
        repository.DesiredServiceAppDeployments.Add(deployment);

        // The old service exists in the SCM and must be deleted during rename cleanup.
        control.SetState("backend", "STOPPED");

        return (service, repository, control, deployment, newTargetPath, oldTargetPath);
    }

    /// <param name="useSharedInstallPath">
    /// Pins both the old and the new runtime name to one directory, which is what an
    /// InstallationName-only rename looks like in practice (R12-A1).
    /// </param>
    /// <param name="oldDirectoryExecutableName">
    /// The executable planted in the old directory. Anything other than this app's own
    /// executable makes the directory-ownership objection fire (R7-D4).
    /// </param>
    private (ServiceAppDeploymentDescriptor Deployment, string NewTargetPath, string OldTargetPath) CreateRenameDeployment(
        bool useSharedInstallPath = false,
        string? oldDirectoryExecutableName = null)
    {
        var appInstanceId = Guid.NewGuid();
        var appInstanceKey = $"test-app-{appInstanceId:N}";
        var oldServiceName = "backend";
        var newServiceName = "OMP.xSample2.Backend";
        var executableRelativePath = "xSample2.Backend.exe";
        var sourcePath = Path.Join(_tempRoot, "source", appInstanceKey);
        var sharedPath = Path.Join(_tempRoot, $"shared-{appInstanceId:N}");
        var newTargetPath = useSharedInstallPath ? sharedPath : Path.Join(_tempRoot, newServiceName);
        var oldTargetPath = useSharedInstallPath ? sharedPath : Path.Join(_tempRoot, oldServiceName);
        Directory.CreateDirectory(sourcePath);
        Directory.CreateDirectory(oldTargetPath);
        File.WriteAllText(Path.Join(sourcePath, executableRelativePath), string.Empty);
        File.WriteAllText(
            Path.Join(oldTargetPath, oldDirectoryExecutableName ?? executableRelativePath),
            string.Empty);

        var deployment = new ServiceAppDeploymentDescriptor
        {
            HostId = Guid.NewGuid(),
            HostKey = "test-host",
            AppInstanceId = appInstanceId,
            AppInstanceKey = appInstanceKey,
            ModuleInstanceKey = $"module-{appInstanceId:N}",
            DisplayName = "OMP xSample Backend",
            ArtifactId = 42,
            Version = "1.0.0",
            SourceLocalPath = sourcePath,
            InstallPath = useSharedInstallPath ? sharedPath : null,
            InstallationName = newServiceName,
            DeployedArtifactId = 42,
            DeploymentState = HostDeploymentStatuses.Succeeded,
            DeployedSourceLocalPath = sourcePath,
            DeployedTargetPath = oldTargetPath,
            DeployedRuntimeName = oldServiceName
        };

        return (deployment, newTargetPath, oldTargetPath);
    }

    [Fact]
    public async Task DisabledInstance_StoppedService_IsRemoved()
    {
        var (service, _, control, candidate) = CreateDisabledScenario();
        control.SetState(candidate.RuntimeName, "STOPPED");
        control.SetExecutablePath(candidate.RuntimeName, Path.Join(candidate.TargetPath, $"{candidate.RuntimeName}.exe"));

        await service.DeployDesiredServiceAppsAsync("test-host", CancellationToken.None);

        Assert.Contains(candidate.RuntimeName, control.DeletedServices);
        Assert.Null(control.GetServiceState(candidate.RuntimeName));
    }

    [Fact]
    public async Task DisabledInstance_RunningService_IsStoppedAndRemoved()
    {
        // A switched-off instance kept its service RUNNING forever: the deploy loop
        // excludes disabled instances, so nothing ever stopped it. DeleteService stops
        // the service first -- the off-switch now actually turns the app off.
        var (service, _, control, candidate) = CreateDisabledScenario();
        control.SetState(candidate.RuntimeName, "RUNNING");
        control.SetExecutablePath(candidate.RuntimeName, Path.Join(candidate.TargetPath, $"{candidate.RuntimeName}.exe"));

        await service.DeployDesiredServiceAppsAsync("test-host", CancellationToken.None);

        Assert.Contains(candidate.RuntimeName, control.DeletedServices);
        Assert.Null(control.GetServiceState(candidate.RuntimeName));
    }

    [Fact]
    public async Task DisabledInstance_ServiceAlreadyMissing_IsLeftAlone()
    {
        var (service, _, control, candidate) = CreateDisabledScenario();

        await service.DeployDesiredServiceAppsAsync("test-host", CancellationToken.None);

        Assert.Empty(control.DeletedServices);
    }

    [Fact]
    public async Task DisabledInstance_ExecutableOutsideRecordedTargetPath_IsKept()
    {
        // A service whose binary does not live inside this instance's recorded
        // deployment directory is not provably ours -- refuse the removal.
        var (service, _, control, candidate) = CreateDisabledScenario();
        control.SetState(candidate.RuntimeName, "STOPPED");
        control.SetExecutablePath(candidate.RuntimeName, Path.Join(_tempRoot, "somewhere-else", $"{candidate.RuntimeName}.exe"));

        await service.DeployDesiredServiceAppsAsync("test-host", CancellationToken.None);

        Assert.Empty(control.DeletedServices);
        Assert.NotNull(control.GetServiceState(candidate.RuntimeName));
    }

    [Fact]
    public async Task DisabledInstance_UnconfirmableExecutableIdentity_IsKept()
    {
        var (service, _, control, candidate) = CreateDisabledScenario();
        control.SetState(candidate.RuntimeName, "STOPPED");

        await service.DeployDesiredServiceAppsAsync("test-host", CancellationToken.None);

        Assert.Empty(control.DeletedServices);
        Assert.NotNull(control.GetServiceState(candidate.RuntimeName));
    }

    [Fact]
    public async Task DisabledInstance_DeleteFailure_DoesNotAbortCycle()
    {
        var (service, _, control, candidate) = CreateDisabledScenario();
        control.SetState(candidate.RuntimeName, "STOPPED");
        control.SetExecutablePath(candidate.RuntimeName, Path.Join(candidate.TargetPath, $"{candidate.RuntimeName}.exe"));
        control.DeleteServiceSimulator = _ => new InvalidOperationException("simulated sc.exe delete failure");

        await service.DeployDesiredServiceAppsAsync("test-host", CancellationToken.None);

        Assert.NotNull(control.GetServiceState(candidate.RuntimeName));
    }

    [Fact]
    public void ValidateRemoval_AllowsRecordedDeploymentWithMatchingExecutable()
    {
        using var root = new TempRoot();
        var candidate = CreateDisabledCandidate(root.Path, out var targetPath);

        var refusal = ServiceAppDeploymentService.ValidateDisabledServiceAppServiceRemoval(
            CreateRemovalSettings(root.Path),
            candidate,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            [new HostRuntimeFootprint(candidate.AppInstanceId, candidate.RuntimeName, candidate.TargetPath)],
            "STOPPED",
            Path.Join(targetPath, $"{candidate.RuntimeName}.exe"),
            out var resolvedTargetPath);

        Assert.Null(refusal);
        Assert.NotNull(resolvedTargetPath);
    }

    [Fact]
    public void ValidateRemoval_RefusesNameClaimedByEnabledDeployment()
    {
        using var root = new TempRoot();
        var candidate = CreateDisabledCandidate(root.Path, out var targetPath);

        var refusal = ServiceAppDeploymentService.ValidateDisabledServiceAppServiceRemoval(
            CreateRemovalSettings(root.Path),
            candidate,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { candidate.RuntimeName },
            [new HostRuntimeFootprint(candidate.AppInstanceId, candidate.RuntimeName, candidate.TargetPath)],
            "STOPPED",
            Path.Join(targetPath, $"{candidate.RuntimeName}.exe"),
            out _);

        Assert.NotNull(refusal);
        Assert.Contains("claimed by an enabled desired AppInstance", refusal, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ValidateRemoval_RefusesNameRecordedByAnotherInstance()
    {
        using var root = new TempRoot();
        var candidate = CreateDisabledCandidate(root.Path, out var targetPath);
        var otherInstanceId = Guid.NewGuid();

        var refusal = ServiceAppDeploymentService.ValidateDisabledServiceAppServiceRemoval(
            CreateRemovalSettings(root.Path),
            candidate,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            [new HostRuntimeFootprint(otherInstanceId, candidate.RuntimeName, candidate.TargetPath)],
            "STOPPED",
            Path.Join(targetPath, $"{candidate.RuntimeName}.exe"),
            out _);

        Assert.NotNull(refusal);
        Assert.Contains(otherInstanceId.ToString("D"), refusal, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ValidateRemoval_RefusesRecordedTargetPathMismatch()
    {
        // The recorded runtime-state row no longer matches the instance's current
        // configuration -- stale or tampered rows fail closed.
        using var root = new TempRoot();
        var candidate = CreateDisabledCandidate(root.Path, out var targetPath);
        var mismatched = new DisabledServiceAppServiceDescriptor
        {
            AppInstanceId = candidate.AppInstanceId,
            AppInstanceKey = candidate.AppInstanceKey,
            IsEnabled = candidate.IsEnabled,
            DesiredState = candidate.DesiredState,
            InstallPath = candidate.InstallPath,
            InstallationName = candidate.InstallationName,
            RuntimeName = candidate.RuntimeName,
            TargetPath = Path.Join(root.Path, "tampered-location")
        };

        var refusal = ServiceAppDeploymentService.ValidateDisabledServiceAppServiceRemoval(
            CreateRemovalSettings(root.Path),
            mismatched,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            Array.Empty<HostRuntimeFootprint>(),
            "STOPPED",
            Path.Join(targetPath, $"{candidate.RuntimeName}.exe"),
            out _);

        Assert.NotNull(refusal);
        Assert.Contains("no longer matches", refusal, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("OMP.HostAgent")]
    [InlineData("OMP.HostAgent.v2")]
    [InlineData("OMP.WorkerManager")]
    [InlineData("OpenModulePlatform.WorkerManager.v2")]
    public void ValidateRemoval_RefusesHostAgentAndWorkerManagerNames(string serviceName)
    {
        using var root = new TempRoot();
        var targetPath = Path.Join(root.Path, serviceName);
        var candidate = new DisabledServiceAppServiceDescriptor
        {
            AppInstanceId = Guid.NewGuid(),
            AppInstanceKey = $"test-app-{Guid.NewGuid():N}",
            IsEnabled = false,
            DesiredState = 0,
            InstallPath = targetPath,
            RuntimeName = serviceName,
            TargetPath = targetPath
        };

        var refusal = ServiceAppDeploymentService.ValidateDisabledServiceAppServiceRemoval(
            CreateRemovalSettings(root.Path),
            candidate,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            Array.Empty<HostRuntimeFootprint>(),
            "STOPPED",
            Path.Join(targetPath, $"{serviceName}.exe"),
            out _);

        Assert.NotNull(refusal);
        Assert.Contains("HostAgent or WorkerManager", refusal, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("Legacy.HostAgent.v2", true)]
    [InlineData("Legacy.WorkerManager.v2", true)]
    [InlineData("Legacy.HostAgent.v2", false)]
    [InlineData("Legacy.WorkerManager.v2", false)]
    public void ValidateRemoval_RefusesLegacyNamesOnlyWhenConfigured(string serviceName, bool configured)
    {
        using var root = new TempRoot();
        var targetPath = Path.Join(root.Path, serviceName);
        var candidate = new DisabledServiceAppServiceDescriptor
        {
            AppInstanceId = Guid.NewGuid(),
            AppInstanceKey = $"test-app-{Guid.NewGuid():N}",
            IsEnabled = false,
            DesiredState = 0,
            InstallPath = targetPath,
            RuntimeName = serviceName,
            TargetPath = targetPath
        };
        var settings = CreateRemovalSettings(root.Path);
        if (configured)
        {
            settings.LegacyHostAgentServiceNamePrefixes = ["Legacy.HostAgent"];
            settings.LegacyWorkerManagerServiceNamePrefixes = ["Legacy.WorkerManager"];
        }

        var refusal = ServiceAppDeploymentService.ValidateDisabledServiceAppServiceRemoval(
            settings,
            candidate,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            Array.Empty<HostRuntimeFootprint>(),
            "STOPPED",
            Path.Join(targetPath, $"{serviceName}.exe"),
            out _);

        var refusedAsPlatformService = refusal?.Contains("HostAgent or WorkerManager", StringComparison.OrdinalIgnoreCase) == true;
        Assert.Equal(configured, refusedAsPlatformService);
    }

    [Fact]
    public void ValidateRemoval_RefusesWhenServiceNotInstalled()
    {
        using var root = new TempRoot();
        var candidate = CreateDisabledCandidate(root.Path, out _);

        var refusal = ServiceAppDeploymentService.ValidateDisabledServiceAppServiceRemoval(
            CreateRemovalSettings(root.Path),
            candidate,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            Array.Empty<HostRuntimeFootprint>(),
            null,
            null,
            out _);

        Assert.NotNull(refusal);
    }

    [Fact]
    public void ValidateRemoval_AllowsRootedInstallPathOutsideServicesRoot()
    {
        // InstallPath may be rooted anywhere; the ownership proof is the executable
        // inside the recorded directory, not the services root.
        using var root = new TempRoot();
        using var elsewhere = new TempRoot();
        var serviceName = "RootedApp";
        var targetPath = Path.Join(elsewhere.Path, serviceName);
        var candidate = new DisabledServiceAppServiceDescriptor
        {
            AppInstanceId = Guid.NewGuid(),
            AppInstanceKey = $"test-app-{Guid.NewGuid():N}",
            IsEnabled = false,
            DesiredState = 0,
            InstallPath = targetPath,
            RuntimeName = serviceName,
            TargetPath = targetPath
        };

        var refusal = ServiceAppDeploymentService.ValidateDisabledServiceAppServiceRemoval(
            CreateRemovalSettings(root.Path),
            candidate,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            [new HostRuntimeFootprint(candidate.AppInstanceId, serviceName, targetPath)],
            "RUNNING",
            Path.Join(targetPath, $"{serviceName}.exe"),
            out _);

        Assert.Null(refusal);
    }

    [Fact]
    public async Task Lifecycle_DesiredStateTwo_StopsButRetainsService()
    {
        var (service, repository, control, original) = CreateDisabledScenario();
        var candidate = new DisabledServiceAppServiceDescriptor
        {
            AppInstanceId = original.AppInstanceId, AppInstanceKey = original.AppInstanceKey,
            IsEnabled = true, DesiredState = 2, InstallPath = original.InstallPath,
            RuntimeName = original.RuntimeName, TargetPath = original.TargetPath
        };
        repository.DisabledServiceAppServices = [candidate];
        control.SetState(candidate.RuntimeName, "RUNNING");
        control.SetExecutablePath(candidate.RuntimeName, Path.Join(candidate.TargetPath, "worker.exe"));

        await service.DeployDesiredServiceAppsAsync("test-host", CancellationToken.None);

        Assert.Equal("STOPPED", control.GetServiceState(candidate.RuntimeName));
        Assert.Empty(control.DeletedServices);
        Assert.Contains((candidate.AppInstanceId, false), repository.InactiveServiceResults);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Lifecycle_RemovedOrAlreadyAbsentService_ClearsDeploymentState(bool installed)
    {
        var (service, repository, control, candidate) = CreateDisabledScenario();
        if (installed)
        {
            control.SetState(candidate.RuntimeName, "RUNNING");
            control.SetExecutablePath(candidate.RuntimeName, Path.Join(candidate.TargetPath, "worker.exe"));
        }

        await service.DeployDesiredServiceAppsAsync("test-host", CancellationToken.None);

        Assert.Contains((candidate.AppInstanceId, true), repository.InactiveServiceResults);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Lifecycle_FailedOrRefusedRemoval_DoesNotClearDeploymentState(bool failure)
    {
        var (service, repository, control, candidate) = CreateDisabledScenario();
        control.SetState(candidate.RuntimeName, "RUNNING");
        control.SetExecutablePath(candidate.RuntimeName,
            failure ? Path.Join(candidate.TargetPath, "worker.exe") : Path.Join(_tempRoot, "unrelated.exe"));
        if (failure)
            control.DeleteServiceSimulator = _ => new InvalidOperationException("simulated removal failure");

        await service.DeployDesiredServiceAppsAsync("test-host", CancellationToken.None);

        Assert.Empty(repository.InactiveServiceResults);
        Assert.NotNull(control.GetServiceState(candidate.RuntimeName));
    }

    private (ServiceAppDeploymentService Service, FakeOmpHostArtifactRepository Repository, FakeWindowsServiceControl Control, DisabledServiceAppServiceDescriptor Candidate) CreateDisabledScenario()
    {
        var settings = new HostAgentSettings
        {
            DeployServiceApps = true,
            CentralArtifactRoot = _tempRoot,
            LocalArtifactCacheRoot = _tempRoot,
            ServicesRoot = _tempRoot,
            ServiceName = "OMP.HostAgent",
            StartServiceAfterServiceAppDeployment = true,
            StopServiceForServiceAppDeployment = true,
            ServiceAppStopTimeoutSeconds = 1,
            ServiceAppStartTimeoutSeconds = 1
        };
        var optionsMonitor = new FakeOptionsMonitor<HostAgentSettings> { CurrentValue = settings };
        var repository = new FakeOmpHostArtifactRepository();
        var control = new FakeWindowsServiceControl();
        var credentialStore = new HostAgentCredentialStoreService(optionsMonitor);
        var service = new ServiceAppDeploymentService(
            optionsMonitor,
            repository,
            credentialStore,
            NullLogger<ServiceAppDeploymentService>.Instance,
            control);

        var candidate = CreateDisabledCandidate(_tempRoot, out _);
        repository.DisabledServiceAppServices.Add(candidate);
        repository.HostRuntimeFootprints.Add(
            new HostRuntimeFootprint(candidate.AppInstanceId, candidate.RuntimeName, candidate.TargetPath));

        return (service, repository, control, candidate);
    }

    private static DisabledServiceAppServiceDescriptor CreateDisabledCandidate(string root, out string targetPath)
    {
        var serviceName = $"LegacyApp{Guid.NewGuid():N}"[..20];
        targetPath = Path.Join(root, serviceName);
        return new DisabledServiceAppServiceDescriptor
        {
            AppInstanceId = Guid.NewGuid(),
            AppInstanceKey = $"test-app-{Guid.NewGuid():N}",
            IsEnabled = false,
            DesiredState = 0,
            InstallPath = targetPath,
            RuntimeName = serviceName,
            TargetPath = targetPath
        };
    }

    private static HostAgentSettings CreateRemovalSettings(string servicesRoot)
        => new()
        {
            ServicesRoot = servicesRoot,
            ServiceName = "OMP.HostAgent"
        };

    private sealed class TempRoot : IDisposable
    {
        public string Path { get; } = System.IO.Path.Join(
            System.IO.Path.GetTempPath(),
            $"omp-disabled-removal-test-{Guid.NewGuid():N}");

        public TempRoot() => Directory.CreateDirectory(Path);

        public void Dispose()
        {
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData("app")]
    [InlineData("host")]
    public async Task DeploymentLease_BusyDoesNotStopServiceOrReplaceFiles(string scope)
    {
        var (service, repository, control, deployment, targetPath) = CreateScenario(contentSha256: "new", deployedContentSha256: "old");
        repository.EnabledHostCount = 2;
        repository.DeploymentSettings["DeploymentLockScope"] = scope;
        control.SetState("TestService", "RUNNING");
        var marker = Path.Join(targetPath, "unchanged.txt");
        File.WriteAllText(marker, "original");
        await repository.AcquireAppDeploymentLeaseAsync(scope == "host" ? "host:*" : "app:" + deployment.AppKey,
            Guid.NewGuid(), "Other host", 600, default);
        await service.DeployDesiredServiceAppsAsync(deployment.HostKey, default);
        Assert.True(control.IsServiceRunning("TestService"));
        Assert.Empty(control.StopAttempts);
        Assert.Empty(control.StartAttempts);
        Assert.Equal("original", File.ReadAllText(marker));
        Assert.Contains("Waiting for lease", repository.PublishedServiceAppResults.Last().Result.DiagnosticWarningMessage);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeploymentLease_ServiceRunningHealthDeterminesReleaseReason(bool failHealth)
    {
        var (service, repository, control, deployment, _) = CreateScenario(contentSha256: "new", deployedContentSha256: "old");
        repository.EnabledHostCount = 2;
        control.SetState("TestService", "RUNNING");
        control.StartChangesStateToRunning = !failHealth;
        await service.DeployDesiredServiceAppsAsync(deployment.HostKey, default);
        Assert.Empty(repository.AppLeases);
        var release = Assert.Single(repository.ReleasedAppLeases);
        if (failHealth) Assert.Contains("not Running", release.Reason);
        else Assert.Null(release.Reason);
        Assert.Equal(failHealth ? HostDeploymentStatuses.Failed : HostDeploymentStatuses.Succeeded,
            repository.PublishedServiceAppResults.Last().Result.State);
    }

    [Theory]
    [InlineData("app")]
    [InlineData("host")]
    [InlineData("off")]
    public async Task DeploymentLease_SingleHostUsesOriginalServicePath(string scope)
    {
        var (service, repository, control, deployment, _) = CreateScenario(contentSha256: "new", deployedContentSha256: "old");
        repository.DeploymentSettings["DeploymentLockScope"] = scope;
        control.SetState("TestService", "RUNNING");
        await service.DeployDesiredServiceAppsAsync(deployment.HostKey, default);
        Assert.Equal(0, repository.AppLeaseCalls);
        Assert.Single(control.StopAttempts);
        Assert.True(control.IsServiceRunning("TestService"));
    }

    [Fact]
    public async Task DeploymentLease_IdentityRepairOnConvergedServiceWaitsForBusyLeaseWithoutStopping()
    {
        // Identity repair on an already-applied service stops and restarts it, so it is a
        // deployment change like any other: the cross-host lease must be held first, and a
        // busy lease must not degrade the row out of the already-applied fast path.
        var (service, repository, control, deployment, _) = CreateScenario(configure: ConfigureLocalServiceIdentityRepair);
        repository.EnabledHostCount = 2;
        control.SetState("TestService", "RUNNING");
        control.SetStartName("TestService", @"NT AUTHORITY\NetworkService");
        await repository.AcquireAppDeploymentLeaseAsync("app:" + deployment.AppKey, Guid.NewGuid(), "Other host", 600, default);
        await service.DeployDesiredServiceAppsAsync(deployment.HostKey, default);
        Assert.Empty(control.StopAttempts);
        Assert.Empty(control.StartAccountChanges);
        Assert.True(control.IsServiceRunning("TestService"));
        var result = repository.PublishedServiceAppResults.Last().Result;
        Assert.Equal(HostDeploymentStatuses.Succeeded, result.State);
        Assert.Contains("Waiting for lease", result.DiagnosticWarningMessage);
    }

    [Fact]
    public async Task DeploymentLease_IdentityRepairOnConvergedServiceRunsUnderLeaseAndReleasesHealthy()
    {
        var (service, repository, control, deployment, _) = CreateScenario(configure: ConfigureLocalServiceIdentityRepair);
        repository.EnabledHostCount = 2;
        control.SetState("TestService", "RUNNING");
        control.SetStartName("TestService", @"NT AUTHORITY\NetworkService");
        await service.DeployDesiredServiceAppsAsync(deployment.HostKey, default);
        Assert.Single(control.StopAttempts);
        Assert.Contains("LocalService", Assert.Single(control.StartAccountChanges).StartName);
        Assert.True(control.IsServiceRunning("TestService"));
        Assert.Equal(1, repository.AppLeaseCalls);
        Assert.Empty(repository.AppLeases);
        Assert.Null(Assert.Single(repository.ReleasedAppLeases).Reason);
        Assert.Equal(HostDeploymentStatuses.Succeeded, repository.PublishedServiceAppResults.Last().Result.State);
        Assert.Equal(0, repository.HostAgentLeaseCalls);
    }

    [Fact]
    public async Task DeploymentLease_CompliantIdentityOnConvergedServiceTakesNoLease()
    {
        var (service, repository, control, deployment, _) = CreateScenario(configure: ConfigureLocalServiceIdentityRepair);
        repository.EnabledHostCount = 2;
        control.SetState("TestService", "RUNNING");
        control.SetStartName("TestService", @"NT AUTHORITY\LocalService");
        await service.DeployDesiredServiceAppsAsync(deployment.HostKey, default);
        Assert.Empty(control.StopAttempts);
        Assert.Equal(0, repository.AppLeaseCalls);
        Assert.Equal(HostDeploymentStatuses.Succeeded, repository.PublishedServiceAppResults.Last().Result.State);
    }

    [Fact]
    public async Task UnresolvableCredentialKey_FailsTheDeploymentInsteadOfFallingBackToClearTextPassword()
    {
        // IIS app pools and the self-upgrade account already refuse a credential key that
        // is not in the store; the service-app path silently deployed under the legacy
        // clear-text Password instead (B66). All three now fail the same way.
        var (service, repository, control, deployment, _) = CreateScenario(configure: settings =>
        {
            settings.ServiceAppUserName = @"NT AUTHORITY\LocalService";
            settings.ServiceAppPassword = "clear-text-leftover";
            settings.ServiceAppPasswordCredentialKey = "service-app:missing";
            settings.CredentialStore.AutomationMode = HostAgentCredentialAutomationModes.Full;
            settings.CredentialStore.FilePath = Path.Join(_tempRoot, "hostagent.credentials.json");
        });
        control.SetState("TestService", "RUNNING");
        control.SetStartName("TestService", @"NT AUTHORITY\NetworkService");

        await service.DeployDesiredServiceAppsAsync(deployment.HostKey, default);

        Assert.Empty(control.StopAttempts);
        Assert.Empty(control.StartAccountChanges);
        var result = repository.PublishedServiceAppResults.Last().Result;
        Assert.Equal(HostDeploymentStatuses.Failed, result.State);
        Assert.Contains("service-app:missing", result.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("could not be resolved from HostAgent credential store", result.ErrorMessage, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("app")]
    [InlineData("host")]
    public async Task DeploymentLease_IdentityRepairOnStoppedServiceReleasesHealthyWhenReconcileStartsIt(string scope)
    {
        // The service was stopped, so the repair changes the account without a restart and
        // reconcile starts it afterwards. Reconcile reports that start as a diagnostic
        // warning; the lease outcome must follow the service state (Running), not the
        // presence of that report -- otherwise a host sweep aborts after a healthy start.
        var (service, repository, control, deployment, _) = CreateScenario(configure: ConfigureLocalServiceIdentityRepair);
        repository.EnabledHostCount = 2;
        repository.DeploymentSettings["DeploymentLockScope"] = scope;
        control.SetState("TestService", "STOPPED");
        control.SetStartName("TestService", @"NT AUTHORITY\NetworkService");
        await service.DeployDesiredServiceAppsAsync(deployment.HostKey, default);
        Assert.True(control.IsServiceRunning("TestService"));
        Assert.Contains("LocalService", Assert.Single(control.StartAccountChanges).StartName);
        Assert.Equal(HostDeploymentStatuses.Succeeded, repository.PublishedServiceAppResults.Last().Result.State);
        Assert.Null(Assert.Single(repository.ReleasedAppLeases).Reason);
    }

    [Fact]
    public async Task ServiceOverlay_EditChangesDeployedContentOnNextCycle()
    {
        var (service, repository, control, deployment, targetPath) = CreateScenario();
        control.SetState(deployment.DeployedRuntimeName!, "RUNNING");
        const string relativePath = "odv.site.config.js";
        repository.ArtifactConfigurationFiles.Add(CreateOverlayOwnedFile(deployment.ArtifactId, relativePath, "// overlay v1"));

        await service.DeployDesiredServiceAppsAsync(deployment.HostKey, CancellationToken.None);
        var overlayPath = Path.Join(targetPath, relativePath);
        Assert.Equal("// overlay v1", File.ReadAllText(overlayPath));

        // Overlay content edit with unchanged artifact identity: the already-applied
        // fast path must notice the desired bytes changed and re-apply on the next cycle.
        repository.ArtifactConfigurationFiles.Clear();
        repository.ArtifactConfigurationFiles.Add(CreateOverlayOwnedFile(deployment.ArtifactId, relativePath, "// overlay v2"));

        await service.DeployDesiredServiceAppsAsync(deployment.HostKey, CancellationToken.None);

        Assert.Equal("// overlay v2", File.ReadAllText(overlayPath));
        var last = repository.PublishedServiceAppResults.Last().Result;
        Assert.Equal(HostDeploymentStatuses.Succeeded, last.State);
        Assert.True(last.Applied);
    }

    [Fact]
    public async Task ServiceOverlay_RemovedOverlayOwnedFile_ReconciledOnFastPathWithoutRestart()
    {
        var (service, repository, control, deployment, targetPath) = CreateScenario();
        control.SetState(deployment.DeployedRuntimeName!, "RUNNING");
        const string relativePath = "odv.site.config.js";
        repository.ArtifactConfigurationFiles.Add(CreateOverlayOwnedFile(deployment.ArtifactId, relativePath, "// overlay"));

        await service.DeployDesiredServiceAppsAsync(deployment.HostKey, CancellationToken.None);
        var overlayPath = Path.Join(targetPath, relativePath);
        Assert.True(File.Exists(overlayPath));

        // Overlay removed, artifact unchanged: the already-applied path must remove the
        // recorded file WITHOUT stopping or restarting the running service.
        control.StopAttempts.Clear();
        control.StartAttempts.Clear();
        repository.ArtifactConfigurationFiles.Clear();

        await service.DeployDesiredServiceAppsAsync(deployment.HostKey, CancellationToken.None);

        Assert.False(File.Exists(overlayPath));
        var last = repository.PublishedServiceAppResults.Last().Result;
        Assert.Equal(HostDeploymentStatuses.Succeeded, last.State);
        Assert.True(last.Applied);
        Assert.Empty(control.StopAttempts);
        Assert.Empty(control.StartAttempts);
        Assert.True(control.IsServiceRunning(deployment.DeployedRuntimeName!));
    }

    [Fact]
    public async Task ServiceOverlay_RemovedOverlayOwnedFile_ReconciledOnFullPath()
    {
        var (service, repository, control, deployment, targetPath) = CreateScenario();
        control.SetState(deployment.DeployedRuntimeName!, "RUNNING");
        const string relativePath = "odv.site.config.js";
        repository.ArtifactConfigurationFiles.Add(CreateOverlayOwnedFile(deployment.ArtifactId, relativePath, "// overlay"));

        await service.DeployDesiredServiceAppsAsync(deployment.HostKey, CancellationToken.None);
        var overlayPath = Path.Join(targetPath, relativePath);
        Assert.True(File.Exists(overlayPath));

        // Overlay removed and artifact content changed: a full apply (not the fast path)
        // still removes the unchanged overlay-owned file.
        repository.ArtifactConfigurationFiles.Clear();
        var next = CreateServiceSuccessorDescriptor(deployment, targetPath);
        repository.DesiredServiceAppDeployments.Clear();
        repository.DesiredServiceAppDeployments.Add(next);

        await service.DeployDesiredServiceAppsAsync(next.HostKey, CancellationToken.None);

        Assert.False(File.Exists(overlayPath));
        var last = repository.PublishedServiceAppResults.Last().Result;
        Assert.Equal(HostDeploymentStatuses.Succeeded, last.State);
        Assert.True(last.Applied);
        Assert.NotEmpty(control.StopAttempts);
        Assert.NotEmpty(control.StartAttempts);

        var inventory = AppliedOverlayFileInventory.TryRead(_tempRoot, targetPath, deployment.AppInstanceId, out var diagnostic);
        Assert.Null(diagnostic);
        Assert.NotNull(inventory);
        Assert.Empty(inventory.Files);
    }

    [Fact]
    public async Task ServiceOverlay_PayloadOverlaidFile_RestoresPayloadBytesOnFastPath()
    {
        var (service, repository, control, deployment, targetPath) = CreateScenario();
        control.SetState(deployment.DeployedRuntimeName!, "RUNNING");
        File.WriteAllText(Path.Join(deployment.SourceLocalPath, "payload.config.js"), "// payload");
        repository.ArtifactConfigurationFiles.Add(CreateOverlayOwnedFile(deployment.ArtifactId, "payload.config.js", "// overlay"));

        await service.DeployDesiredServiceAppsAsync(deployment.HostKey, CancellationToken.None);
        var payloadPath = Path.Join(targetPath, "payload.config.js");
        Assert.Equal("// overlay", File.ReadAllText(payloadPath));

        // Overlay removed: the payload-owned file is never deleted, its current artifact
        // payload bytes are restored instead, and the service is not restarted.
        control.StopAttempts.Clear();
        control.StartAttempts.Clear();
        repository.ArtifactConfigurationFiles.Clear();

        await service.DeployDesiredServiceAppsAsync(deployment.HostKey, CancellationToken.None);

        Assert.True(File.Exists(payloadPath));
        Assert.Equal("// payload", File.ReadAllText(payloadPath));
        var last = repository.PublishedServiceAppResults.Last().Result;
        Assert.True(last.Applied);
        Assert.Empty(control.StopAttempts);
        Assert.Empty(control.StartAttempts);
    }

    [Fact]
    public async Task ServiceOverlay_ModifiedOverlayOwnedFile_IsLeftInPlaceAndWarns()
    {
        var (service, repository, control, deployment, targetPath) = CreateScenario();
        control.SetState(deployment.DeployedRuntimeName!, "RUNNING");
        const string relativePath = "odv.site.config.js";
        repository.ArtifactConfigurationFiles.Add(CreateOverlayOwnedFile(deployment.ArtifactId, relativePath, "// overlay"));

        await service.DeployDesiredServiceAppsAsync(deployment.HostKey, CancellationToken.None);
        var overlayPath = Path.Join(targetPath, relativePath);
        File.WriteAllText(overlayPath, "// operator modified");

        control.StopAttempts.Clear();
        control.StartAttempts.Clear();
        repository.ArtifactConfigurationFiles.Clear();

        await service.DeployDesiredServiceAppsAsync(deployment.HostKey, CancellationToken.None);

        Assert.True(File.Exists(overlayPath));
        Assert.Equal("// operator modified", File.ReadAllText(overlayPath));
        var last = repository.PublishedServiceAppResults.Last().Result;
        Assert.Equal(HostDeploymentStatuses.Succeeded, last.State);
        Assert.False(last.Applied);
        Assert.Contains("modified", last.DiagnosticWarningMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(control.StopAttempts);
        Assert.Empty(control.StartAttempts);
    }

    [Fact]
    public async Task ServiceOverlay_UnrelatedManualFile_IsPreservedDuringReconcile()
    {
        var (service, repository, control, deployment, targetPath) = CreateScenario();
        control.SetState(deployment.DeployedRuntimeName!, "RUNNING");
        const string relativePath = "odv.site.config.js";
        repository.ArtifactConfigurationFiles.Add(CreateOverlayOwnedFile(deployment.ArtifactId, relativePath, "// overlay"));

        await service.DeployDesiredServiceAppsAsync(deployment.HostKey, CancellationToken.None);
        var manualPath = Path.Join(targetPath, "operator-notes.txt");
        File.WriteAllText(manualPath, "operator");

        repository.ArtifactConfigurationFiles.Clear();
        await service.DeployDesiredServiceAppsAsync(deployment.HostKey, CancellationToken.None);

        Assert.False(File.Exists(Path.Join(targetPath, relativePath)));
        Assert.True(File.Exists(manualPath));
        Assert.Equal("operator", File.ReadAllText(manualPath));
    }

    [Fact]
    public async Task ServiceOverlay_Reconcile_IsIdempotentAcrossCycles()
    {
        var (service, repository, control, deployment, targetPath) = CreateScenario();
        control.SetState(deployment.DeployedRuntimeName!, "RUNNING");
        const string relativePath = "odv.site.config.js";
        repository.ArtifactConfigurationFiles.Add(CreateOverlayOwnedFile(deployment.ArtifactId, relativePath, "// overlay"));

        await service.DeployDesiredServiceAppsAsync(deployment.HostKey, CancellationToken.None);
        var overlayPath = Path.Join(targetPath, relativePath);
        Assert.True(File.Exists(overlayPath));

        repository.ArtifactConfigurationFiles.Clear();
        await service.DeployDesiredServiceAppsAsync(deployment.HostKey, CancellationToken.None);
        Assert.False(File.Exists(overlayPath));
        Assert.True(repository.PublishedServiceAppResults.Last().Result.Applied);

        // A restart-safe retry reports applied:false and changes nothing further.
        await service.DeployDesiredServiceAppsAsync(deployment.HostKey, CancellationToken.None);
        Assert.False(File.Exists(overlayPath));
        Assert.False(repository.PublishedServiceAppResults.Last().Result.Applied);
    }

    [Fact]
    public async Task ServiceOverlay_BusyLease_LeavesOverlayFileUntouched()
    {
        var (service, repository, control, deployment, targetPath) = CreateScenario();
        repository.EnabledHostCount = 2;
        repository.DeploymentSettings["DeploymentLockScope"] = "app";
        control.SetState(deployment.DeployedRuntimeName!, "RUNNING");
        const string relativePath = "odv.site.config.js";
        repository.ArtifactConfigurationFiles.Add(CreateOverlayOwnedFile(deployment.ArtifactId, relativePath, "// overlay"));

        await service.DeployDesiredServiceAppsAsync(deployment.HostKey, CancellationToken.None);
        var overlayPath = Path.Join(targetPath, relativePath);
        Assert.True(File.Exists(overlayPath));

        repository.ArtifactConfigurationFiles.Clear();
        await repository.AcquireAppDeploymentLeaseAsync("app:" + deployment.AppKey, Guid.NewGuid(), "Other host", 600, default);

        await service.DeployDesiredServiceAppsAsync(deployment.HostKey, default);

        Assert.True(File.Exists(overlayPath));
        var last = repository.PublishedServiceAppResults.Last().Result;
        Assert.Equal(HostDeploymentStatuses.Warning, last.State);
        Assert.Contains("Waiting for lease", last.DiagnosticWarningMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ServiceOverlay_ReservedControlPathOverlay_IsNotApplied()
    {
        var (service, repository, control, deployment, targetPath) = CreateScenario();
        control.SetState(deployment.DeployedRuntimeName!, "RUNNING");
        repository.ArtifactConfigurationFiles.Add(
            CreateOverlayOwnedFile(deployment.ArtifactId, @"App_Data\omp-deployment.lock.json", "{ \"forged\": true }"));

        await service.DeployDesiredServiceAppsAsync(deployment.HostKey, CancellationToken.None);

        var lockPath = Path.Join(targetPath, "App_Data", "omp-deployment.lock.json");
        Assert.False(File.Exists(lockPath) && File.ReadAllText(lockPath).Contains("forged", StringComparison.Ordinal));
        var last = repository.PublishedServiceAppResults.Last().Result;
        Assert.Contains("reserved", last.DiagnosticWarningMessage, StringComparison.OrdinalIgnoreCase);
    }

    [SkippableFact]
    public async Task ServiceOverlay_ReparsePointOverlayOwnedFile_IsLeftInPlaceAndWarns()
    {
        var (service, repository, control, deployment, targetPath) = CreateScenario();
        control.SetState(deployment.DeployedRuntimeName!, "RUNNING");
        const string relativePath = "odv.site.config.js";
        repository.ArtifactConfigurationFiles.Add(CreateOverlayOwnedFile(deployment.ArtifactId, relativePath, "// overlay"));

        await service.DeployDesiredServiceAppsAsync(deployment.HostKey, CancellationToken.None);
        var overlayPath = Path.Join(targetPath, relativePath);
        File.Delete(overlayPath);
        var victim = Path.Join(targetPath, "victim.txt");
        File.WriteAllText(victim, "victim");
        Skip.IfNot(TryCreateFileSymlink(overlayPath, victim),
            "This process cannot create a file symlink (symlink privilege or Developer Mode required); the reparse-point guard was not exercised.");

        repository.ArtifactConfigurationFiles.Clear();
        await service.DeployDesiredServiceAppsAsync(deployment.HostKey, CancellationToken.None);

        Assert.True(File.Exists(victim));
        Assert.Equal("victim", File.ReadAllText(victim));
        var last = repository.PublishedServiceAppResults.Last().Result;
        Assert.False(last.Applied);
        Assert.Contains("reparse point", last.DiagnosticWarningMessage, StringComparison.OrdinalIgnoreCase);
    }

    private static ServiceAppDeploymentDescriptor CreateServiceSuccessorDescriptor(
        ServiceAppDeploymentDescriptor deployment,
        string targetPath)
        => new()
        {
            HostId = deployment.HostId,
            HostKey = deployment.HostKey,
            AppInstanceId = deployment.AppInstanceId,
            AppInstanceKey = deployment.AppInstanceKey,
            ModuleInstanceKey = deployment.ModuleInstanceKey,
            AppKey = deployment.AppKey,
            DisplayName = deployment.DisplayName,
            ArtifactId = deployment.ArtifactId,
            Version = deployment.Version,
            SourceLocalPath = deployment.SourceLocalPath,
            ContentSha256 = "bb22",
            InstallPath = targetPath,
            DeployedArtifactId = deployment.ArtifactId,
            DeploymentState = HostDeploymentStatuses.Succeeded,
            DeployedSourceLocalPath = deployment.SourceLocalPath,
            DeployedTargetPath = targetPath,
            DeployedRuntimeName = deployment.DeployedRuntimeName,
            DeployedContentSha256 = null
        };

    private static ArtifactConfigurationFileDescriptor CreateOverlayOwnedFile(
        int artifactId,
        string relativePath,
        string fileContent)
        => new()
        {
            ArtifactConfigurationFileId = 100,
            ArtifactId = artifactId,
            RelativePath = relativePath,
            FileContent = fileContent,
            IsOverlayOwnedWholeFile = true
        };

    private static bool TryCreateFileSymlink(string linkPath, string targetPath)
    {
        try
        {
            File.CreateSymbolicLink(linkPath, targetPath);
            return File.Exists(linkPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return false;
        }
    }

    private static void ConfigureLocalServiceIdentityRepair(HostAgentSettings settings)
    {
        settings.ServiceAppUserName = @"NT AUTHORITY\LocalService";
        settings.CredentialStore.AutomationMode = HostAgentCredentialAutomationModes.Full;
    }
    internal (ServiceAppDeploymentService Service, FakeOmpHostArtifactRepository Repository, FakeWindowsServiceControl Control, ServiceAppDeploymentDescriptor Deployment, string TargetPath) CreateScenario(
        bool startAfterDeployment = true,
        string? contentSha256 = null,
        string? deployedContentSha256 = null,
        Action<HostAgentSettings>? configure = null,
        ILogger<ServiceAppDeploymentService>? logger = null,
        IServiceProcessRuntimeProbe? processRuntimeProbe = null)
    {
        var settings = new HostAgentSettings
        {
            DeployServiceApps = true,
            CentralArtifactRoot = _tempRoot,
            LocalArtifactCacheRoot = _tempRoot,
            ServicesRoot = _tempRoot,
            StartServiceAfterServiceAppDeployment = startAfterDeployment,
            StopServiceForServiceAppDeployment = true,
            ServiceAppStopTimeoutSeconds = 1,
            ServiceAppStartTimeoutSeconds = 1
        };
        configure?.Invoke(settings);
        var optionsMonitor = new FakeOptionsMonitor<HostAgentSettings> { CurrentValue = settings };
        var repository = new FakeOmpHostArtifactRepository();
        var control = new FakeWindowsServiceControl();
        var credentialStore = new HostAgentCredentialStoreService(optionsMonitor);
        var service = new ServiceAppDeploymentService(
            optionsMonitor,
            repository,
            credentialStore,
            logger ?? NullLogger<ServiceAppDeploymentService>.Instance,
            control,
            processRuntimeProbe);

        var (deployment, targetPath) = CreateAlreadyAppliedDeployment(contentSha256, deployedContentSha256);
        repository.DesiredServiceAppDeployments.Add(deployment);
        ApplyConfigurationForAlreadyAppliedDeployment(repository, settings, deployment, targetPath);

        return (service, repository, control, deployment, targetPath);
    }

    private static void ApplyConfigurationForAlreadyAppliedDeployment(
        FakeOmpHostArtifactRepository repository,
        HostAgentSettings settings,
        ServiceAppDeploymentDescriptor deployment,
        string targetPath)
    {
        var configuredConnectionString = repository.GetConfiguredConnectionString();
        var configurationFiles = repository.GetArtifactConfigurationFilesAsync(
            deployment.ArtifactId,
            deployment.HostKey,
            CancellationToken.None).GetAwaiter().GetResult();
        configurationFiles = ArtifactConfigurationFileWriter.WithBuiltInServiceAppConfiguration(
            configurationFiles,
            deployment,
            configuredConnectionString,
            settings);
        var configurationVariables = ArtifactConfigurationFileWriter.CreateVariables(
            deployment,
            configuredConnectionString,
            settings);
        ArtifactConfigurationFileWriter.ApplyAsync(
            targetPath,
            configurationFiles,
            configurationVariables,
            CancellationToken.None).GetAwaiter().GetResult();
    }

    private (ServiceAppDeploymentDescriptor Deployment, string TargetPath) CreateAlreadyAppliedDeployment(
        string? contentSha256 = null,
        string? deployedContentSha256 = null,
        string version = "1.0.0")
    {
        var appInstanceId = Guid.NewGuid();
        var appInstanceKey = $"test-app-{appInstanceId:N}";
        var serviceName = "TestService";
        var sourcePath = Path.Join(_tempRoot, "source", appInstanceKey);
        var targetPath = Path.Join(_tempRoot, "target", appInstanceKey);
        Directory.CreateDirectory(sourcePath);
        Directory.CreateDirectory(targetPath);
        var executableRelativePath = $"{serviceName}.exe";
        var sourceExecutablePath = Path.Join(sourcePath, executableRelativePath);
        var targetExecutablePath = Path.Join(targetPath, executableRelativePath);
        File.WriteAllText(sourceExecutablePath, string.Empty);
        File.WriteAllText(targetExecutablePath, string.Empty);

        var deployment = new ServiceAppDeploymentDescriptor
        {
            HostId = Guid.NewGuid(),
            HostKey = "test-host",
            AppInstanceId = appInstanceId,
            AppInstanceKey = appInstanceKey,
            ModuleInstanceKey = $"module-{appInstanceId:N}",
            AppKey = "test-service",
            DisplayName = serviceName,
            ArtifactId = 42,
            Version = version,
            SourceLocalPath = sourcePath,
            ContentSha256 = contentSha256,
            InstallPath = targetPath,
            DeployedArtifactId = 42,
            DeploymentState = HostDeploymentStatuses.Succeeded,
            DeployedSourceLocalPath = sourcePath,
            DeployedTargetPath = targetPath,
            DeployedRuntimeName = serviceName,
            DeployedContentSha256 = deployedContentSha256
        };

        return (deployment, targetPath);
    }

    internal sealed class CaptureLogger : ILogger<ServiceAppDeploymentService>
    {
        public List<string> ConnectionWarnings { get; } = [];
        public List<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception);
            Entries.Add((logLevel, message, exception));
            if (logLevel == LogLevel.Warning && message.Contains("ConnectionStrings:OmpDb", StringComparison.Ordinal))
            {
                ConnectionWarnings.Add(message);
            }
        }
    }

    internal sealed class FakeWindowsServiceControl : IWindowsServiceControl
    {
        private readonly Dictionary<string, string> _states = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _executablePaths = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, int> _processIds = new(StringComparer.OrdinalIgnoreCase);

        public List<string> StartAttempts { get; } = [];
        public List<string> StopAttempts { get; } = [];

        public List<string> DeletedServices { get; } = [];

        private readonly Dictionary<string, string> _startNames = new(StringComparer.OrdinalIgnoreCase);

        public List<(string ServiceName, string StartName)> StartAccountChanges { get; } = [];

        public void SetStartName(string serviceName, string startName)
            => _startNames[serviceName] = startName;

        public string? GetServiceStartName(string serviceName)
            => GetServiceState(serviceName) is null ? null
                : _startNames.TryGetValue(serviceName, out var startName) ? startName : "LocalSystem";

        public void ChangeServiceStartAccount(string serviceName, string startName, string? startPassword)
        {
            if (GetServiceState(serviceName) is null)
            {
                throw new InvalidOperationException($"Windows service '{serviceName}' was not found.");
            }

            _startNames[serviceName] = startName;
            StartAccountChanges.Add((serviceName, startName));
        }

        public bool StartChangesStateToRunning { get; set; } = true;

        public Func<string, Exception?>? DeleteServiceSimulator { get; set; }

        public void SetState(string serviceName, string state)
            => _states[serviceName] = state;

        public void SetExecutablePath(string serviceName, string executablePath)
            => _executablePaths[serviceName] = executablePath;

        public void SetProcessId(string serviceName, int processId)
            => _processIds[serviceName] = processId;

        public int? GetServiceProcessId(string serviceName)
            => _processIds.TryGetValue(serviceName, out var processId) ? processId : null;

        public string? GetServiceState(string serviceName)
            => _states.TryGetValue(serviceName, out var state) ? state : null;

        public string? GetServiceExecutablePath(string serviceName)
            => _executablePaths.TryGetValue(serviceName, out var executablePath) ? executablePath : null;

        public bool IsServiceRunning(string serviceName)
            => string.Equals(GetServiceState(serviceName), "RUNNING", StringComparison.OrdinalIgnoreCase);

        public void StartServiceIfStopped(string serviceName, int timeoutSeconds)
        {
            StartAttempts.Add(serviceName);
            if (GetServiceState(serviceName) is null)
            {
                throw new InvalidOperationException($"Windows service '{serviceName}' was not found.");
            }

            if (StartChangesStateToRunning)
            {
                _states[serviceName] = "RUNNING";
            }
        }

        public bool StopServiceIfRunning(string serviceName, int timeoutSeconds)
        {
            StopAttempts.Add(serviceName);
            if (!IsServiceRunning(serviceName))
            {
                return false;
            }

            _states[serviceName] = "STOPPED";
            return true;
        }

        public void EnsureServiceConfigured(
            string serviceName,
            string executablePath,
            string displayName,
            string description)
        {
            if (GetServiceState(serviceName) is null)
            {
                _states[serviceName] = "STOPPED";
            }
        }

        public void DeleteService(string serviceName)
        {
            if (DeleteServiceSimulator is not null)
            {
                var simulated = DeleteServiceSimulator(serviceName);
                if (simulated is not null)
                {
                    throw simulated;
                }
            }

            if (_states.Remove(serviceName))
            {
                _executablePaths.Remove(serviceName);
                DeletedServices.Add(serviceName);
            }
        }
    }
}

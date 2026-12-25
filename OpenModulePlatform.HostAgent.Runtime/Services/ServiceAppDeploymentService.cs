using System.Collections.Concurrent;
using System.Globalization;
using System.Management;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenModulePlatform.Artifacts;
using OpenModulePlatform.HostAgent.Runtime.Models;

namespace OpenModulePlatform.HostAgent.Runtime.Services;

public sealed class ServiceAppDeploymentService
{
    private const int MaxConsecutiveStartAttempts = 3;

    private readonly IOptionsMonitor<HostAgentSettings> _settings;
    private readonly IOmpHostArtifactRepository _repository;
    private readonly HostAgentCredentialStoreService _credentialStore;
    private readonly ILogger<ServiceAppDeploymentService> _logger;
    private readonly IWindowsServiceControl _serviceControl;
    private readonly IServiceProcessRuntimeProbe _processRuntimeProbe;
    private static readonly TimeSpan StartAttemptResetWindow = TimeSpan.FromMinutes(30);

    // One window for the whole directory, so many locked files cannot add up to a long outage.
    private static readonly TimeSpan RuntimeLocalFileCopyRetryWindow = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan RuntimeLocalFileCopyRetryDelay = TimeSpan.FromMilliseconds(500);
    private readonly ConcurrentDictionary<string, StartAttemptState> _consecutiveStartAttemptsByServiceName = new(StringComparer.OrdinalIgnoreCase);

    // Configuration preparation can replace a literal ConnectionStrings:OmpDb on each deploy pass.
    // Warn once for each artifact ID and version during this deployment service's lifetime.
    private readonly ConcurrentDictionary<(int ArtifactId, string Version), byte> _replacedOmpConnectionStringArtifacts = new();

    private sealed record StartAttemptState(int Count, DateTime LastAttemptUtc);

    public ServiceAppDeploymentService(
        IOptionsMonitor<HostAgentSettings> settings,
        IOmpHostArtifactRepository repository,
        HostAgentCredentialStoreService credentialStore,
        ILogger<ServiceAppDeploymentService> logger,
        IWindowsServiceControl? serviceControl = null,
        IServiceProcessRuntimeProbe? processRuntimeProbe = null)
    {
        _settings = settings;
        _repository = repository;
        _credentialStore = credentialStore;
        _logger = logger;
        _serviceControl = serviceControl ?? WindowsServiceControl.Instance;
        _processRuntimeProbe = processRuntimeProbe ?? ServiceProcessRuntimeProbe.Instance;
    }

    public async Task DeployDesiredServiceAppsAsync(string hostKey, CancellationToken cancellationToken)
        => await DeployDesiredServiceAppsAsync(hostKey, null, cancellationToken);

    public async Task DeployDesiredServiceAppsAsync(
        string hostKey,
        IReadOnlyDictionary<string, string>? deploySetWarningsByModuleInstanceKey,
        CancellationToken cancellationToken)
        => await DeployDesiredServiceAppsAsync(hostKey, deploySetWarningsByModuleInstanceKey, null, cancellationToken);

    public async Task DeployDesiredServiceAppsAsync(
        string hostKey,
        IReadOnlyDictionary<string, string>? deploySetWarningsByModuleInstanceKey,
        IReadOnlySet<string>? blockedModuleInstanceKeys,
        CancellationToken cancellationToken,
        AppDeploymentLeaseCycle? deploymentCycle = null)
    {
        var settings = _settings.CurrentValue;
        if (!settings.DeployServiceApps)
        {
            return;
        }

        if (!OperatingSystem.IsWindows())
        {
            throw new InvalidOperationException("Service app deployment requires Windows and sc.exe.");
        }

        await RecoverInterruptedDeploymentsAsync(hostKey, settings, cancellationToken);

        var deployments = await _repository.GetDesiredServiceAppDeploymentsAsync(
            hostKey,
            settings.MaxArtifactsPerCycle,
            cancellationToken);

        _logger.LogInformation(
            "Resolved desired service app deployments. HostKey={HostKey}, Count={Count}",
            hostKey,
            deployments.Count);

        // Resolve names defensively. ResolveExecutableRelativePath throws when an
        // artifact's cache directory is gone (the desired-set query only checks the
        // DB row) or when the artifact root has zero or several .exe files. This
        // pre-pass runs OUTSIDE the per-deployment try/catch in DeployAsync, so one
        // such artifact used to abort the whole method: every other service app on
        // the host stopped converging, no per-deployment result was published (so
        // the Portal showed nothing but a generic cycle failure), and everything
        // sequenced after service-app deployment -- self-upgrade, file mirroring,
        // host jobs and telemetry -- never ran (R6-D1). Skip the unresolvable entry
        // here; DeployAsync hits the same exception inside its own catch and
        // publishes a proper per-deployment failure for it.
        var resolvedServiceNames = new Dictionary<Guid, string>();
        foreach (var deployment in deployments)
        {
            try
            {
                resolvedServiceNames[deployment.AppInstanceId] =
                    ServiceAppDeploymentNaming.ResolveServiceName(deployment, ResolveExecutableRelativePath(deployment));
            }
            catch (Exception ex) when (IsExpectedDeploymentFailure(ex))
            {
                _logger.LogWarning(
                    ex,
                    "Could not resolve the service name for a desired service app; it is skipped in the rename-cleanup pre-pass and reported individually. AppInstanceId={AppInstanceId}, ArtifactId={ArtifactId}",
                    deployment.AppInstanceId,
                    deployment.ArtifactId);
            }
        }

        // Read once per cycle, and read every app instance on the host -- not just the
        // ones inside MaxArtifactsPerCycle, and not just the ones whose name resolved
        // above. Rename cleanup deletes a directory tree, so the set it must avoid has to
        // be complete or the guard is decorative (R7-D4).
        var hostRuntimeFootprints = await _repository.GetHostRuntimeFootprintsAsync(hostKey, cancellationToken);

        await using var ownedCycle = deploymentCycle is null
            ? await AppDeploymentLeaseCycle.CreateAsync(_repository, settings, _logger, cancellationToken)
            : null;
        deploymentCycle ??= ownedCycle!;

        foreach (var deployment in deployments)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await DeployAsync(settings, deployment, resolvedServiceNames, hostRuntimeFootprints, deploySetWarningsByModuleInstanceKey, blockedModuleInstanceKeys, deploymentCycle, cancellationToken);
        }

        // Instances that have been switched off are absent from the desired set above, so
        // the loop never touches them again: without this pass their Windows services stay
        // installed -- and keep running -- forever. Remove what the platform itself
        // recorded deploying, under the same two-layer discipline as the maintenance
        // cleanup: a decision-time check and a re-validated guard at the deletion point.
        // Blocked instances (IsAllowed = 0) are absent as well. One that is otherwise wanted
        // is reported with DesiredState 2, so its service is stopped and its installation is
        // retained.
        await RemoveDisabledServiceAppServicesAsync(
            hostKey,
            settings,
            deployments,
            resolvedServiceNames,
            hostRuntimeFootprints,
            cancellationToken);
    }

    private async Task DeployAsync(
        HostAgentSettings settings,
        ServiceAppDeploymentDescriptor deployment,
        IReadOnlyDictionary<Guid, string> resolvedServiceNames,
        IReadOnlyList<HostRuntimeFootprint> hostRuntimeFootprints,
        IReadOnlyDictionary<string, string>? deploySetWarningsByModuleInstanceKey,
        IReadOnlySet<string>? blockedModuleInstanceKeys,
        AppDeploymentLeaseCycle deploymentCycle,
        CancellationToken cancellationToken)
    {
        string? targetPath = null;
        string? serviceName = null;
        var serviceStopped = false;
        var stopMarkerWritten = false;
        var enteredDeployment = false;
        var deploymentHealthy = false;
        string? deploymentFailure = null;
        string? deploySetWarning = null;
        string? overlayRemovalWarning = null;
        if (deploySetWarningsByModuleInstanceKey is not null
            && deploySetWarningsByModuleInstanceKey.TryGetValue(deployment.ModuleInstanceKey, out var foundDeploySetWarning))
        {
            deploySetWarning = foundDeploySetWarning;
        }

        AppDeploymentResult WithDeploySetWarning(AppDeploymentResult result)
        {
            if (string.IsNullOrWhiteSpace(deploySetWarning))
            {
                return result;
            }

            var existing = result.DiagnosticWarningMessage;
            var combined = string.IsNullOrWhiteSpace(existing)
                ? deploySetWarning
                : existing + Environment.NewLine + deploySetWarning;
            return result.WithDiagnosticWarning(combined);
        }

        AppDeploymentResult WithOverlayWarning(AppDeploymentResult result)
        {
            if (string.IsNullOrWhiteSpace(overlayRemovalWarning))
            {
                return result;
            }

            var existing = result.DiagnosticWarningMessage;
            var combined = string.IsNullOrWhiteSpace(existing)
                ? overlayRemovalWarning
                : existing + Environment.NewLine + overlayRemovalWarning;
            return result.WithDiagnosticWarning(combined);
        }

        try
        {
            var executableRelativePath = ResolveExecutableRelativePath(deployment);
            serviceName = ServiceAppDeploymentNaming.ResolveServiceName(deployment, executableRelativePath);
            targetPath = ServiceAppDeploymentNaming.ResolveTargetPath(settings, deployment, serviceName);

            // (R5-D11) Deploy-set consistency Block: skip only this affected
            // module-instance's deployment (leaving the currently deployed version
            // live) and record the reason, instead of the cycle aborting host-wide.
            if (blockedModuleInstanceKeys is not null
                && blockedModuleInstanceKeys.Contains(deployment.ModuleInstanceKey))
            {
                var blockMessage = string.IsNullOrWhiteSpace(deploySetWarning)
                    ? "Deploy-set consistency Block is active for this module instance; deployment was skipped until a consistent artifact set is imported."
                    : deploySetWarning;
                _logger.LogWarning(
                    "Service app deployment skipped due to deploy-set consistency Block. AppInstanceId={AppInstanceId}, ArtifactId={ArtifactId}, ModuleInstance={ModuleInstanceKey}",
                    deployment.AppInstanceId,
                    deployment.ArtifactId,
                    deployment.ModuleInstanceKey);
                await _repository.PublishAppDeploymentResultAsync(
                    deployment,
                    AppDeploymentResult.Warning(targetPath, serviceName, blockMessage),
                    cancellationToken);
                return;
            }

            var targetExecutablePath = DeploymentPath.CombineUnderRoot(
                targetPath,
                executableRelativePath,
                $"Service app instance '{deployment.AppInstanceKey}' executable path");

            var renameCleanup = ServiceAppDeploymentNaming.EvaluateRenameCleanup(
                settings,
                deployment,
                executableRelativePath,
                serviceName,
                targetPath,
                resolvedServiceNames,
                hostRuntimeFootprints);

            var serviceIdentity = await ResolveServiceAppIdentityAsync(
                settings,
                deployment,
                serviceName,
                cancellationToken);

            var configuredConnectionString = _repository.GetConfiguredConnectionString();
            var configurationFiles = await _repository.GetArtifactConfigurationFilesAsync(
                deployment.ArtifactId,
                deployment.HostKey,
                cancellationToken);
            configurationFiles = ArtifactConfigurationFileWriter.WithBuiltInServiceAppConfiguration(
                configurationFiles,
                deployment,
                configuredConnectionString,
                settings,
                out var replacedOmpConnectionString);

            // F6: reserved HostAgent runtime control paths can never be supplied by a
            // configuration overlay. Deny them before apply/classification so an overlay
            // cannot overwrite the deployment lease or other control state; generic user
            // App_Data files remain allowed. This mirrors the web-app guard.
            var reservedFiles = configurationFiles
                .Where(static file => OverlayReservedPaths.IsReserved(file.RelativePath))
                .ToList();
            if (reservedFiles.Count > 0)
            {
                configurationFiles = configurationFiles
                    .Where(static file => !OverlayReservedPaths.IsReserved(file.RelativePath))
                    .ToList();
                var reservedWarning = "Configuration overlay supplied reserved HostAgent control path(s) and they were not applied: "
                    + string.Join(", ", reservedFiles.Select(static file => file.RelativePath)) + ".";
                _logger.LogWarning(
                    "Service app deployment refused reserved overlay control paths. AppInstanceId={AppInstanceId}, ArtifactId={ArtifactId}, Paths={Paths}",
                    deployment.AppInstanceId,
                    deployment.ArtifactId,
                    string.Join(", ", reservedFiles.Select(static file => file.RelativePath)));
                deploySetWarning = string.IsNullOrWhiteSpace(deploySetWarning)
                    ? reservedWarning
                    : deploySetWarning + Environment.NewLine + reservedWarning;
            }

            if (replacedOmpConnectionString
                && _replacedOmpConnectionStringArtifacts.TryAdd((deployment.ArtifactId, deployment.Version), 0))
            {
                // Never log the value: it is a connection string and may carry credentials.
                _logger.LogWarning(
                    "Service app artifact configuration set ConnectionStrings:OmpDb to a value other than the live OMP connection; the live connection was written instead. Package the artifact with the Omp.Json.ConnectionStrings.OmpDb placeholder instead. AppInstanceId={AppInstanceId}, ArtifactId={ArtifactId}, Version={Version}",
                    deployment.AppInstanceId,
                    deployment.ArtifactId,
                    deployment.Version);
            }
            var configurationVariables = ArtifactConfigurationFileWriter.CreateVariables(
                deployment,
                configuredConnectionString,
                settings);

            // Required config sections were validated for web apps only, which was an
            // accident of where the check was added rather than a decision -- a service app
            // shipped without its required section fails at startup with no deployment-time
            // signal at all (R7-D11).
            var requiredRootSections = await _repository.GetRequiredConfigRootSectionsAsync(
                deployment.ArtifactId,
                cancellationToken);
            var missingRequiredSectionsWarning = RequiredConfigSectionsValidator.Validate(
                configurationFiles,
                requiredRootSections);
            if (!string.IsNullOrWhiteSpace(missingRequiredSectionsWarning))
            {
                _logger.LogWarning(
                    "Required config section warning for service app deployment. AppInstanceId={AppInstanceId}, ArtifactId={ArtifactId}, Warning={Warning}",
                    deployment.AppInstanceId,
                    deployment.ArtifactId,
                    missingRequiredSectionsWarning);

                deploySetWarning = string.IsNullOrWhiteSpace(deploySetWarning)
                    ? missingRequiredSectionsWarning
                    : deploySetWarning + Environment.NewLine + missingRequiredSectionsWarning;
            }

            // ADR 0006: an enabled overlay that matches every selector except its
            // artifactVersion minimum did not apply. deploySetWarning doubles as
            // the diagnostic-warning accumulator for every publish site below, so
            // the skip warning is appended there (the blocked-path early return
            // above has already read it and is unaffected).
            var versionSkippedOverlays = await _repository.GetVersionSkippedConfigOverlaysAsync(
                deployment.ArtifactId,
                deployment.HostKey,
                cancellationToken);
            foreach (var skipWarning in versionSkippedOverlays.Select(skip => skip.ToDiagnosticWarning(deployment.Version)))
            {
                _logger.LogWarning(
                    "Config overlay skipped by artifact version minimum for service app deployment. AppInstanceId={AppInstanceId}, ArtifactId={ArtifactId}, Warning={Warning}",
                    deployment.AppInstanceId,
                    deployment.ArtifactId,
                    skipWarning);

                deploySetWarning = string.IsNullOrWhiteSpace(deploySetWarning)
                    ? skipWarning
                    : deploySetWarning + Environment.NewLine + skipWarning;
            }

            // Overlay-owned whole files the overlay no longer supplies are the one class of
            // content the already-applied fast path below leaves behind: AreApplied only
            // examines desired files, so a removed overlay file persisted forever. Resolve
            // the desired set and plan any reconciliation before the fast path so the
            // decision is made on the same cycle, exactly as the web app path does.
            var overlayStateRoot = settings.LocalArtifactCacheRoot;
            var overlayPayload = AppliedOverlayFileReconciler.EnumeratePayloadPaths(deployment.SourceLocalPath);
            var desiredOverlayFiles = AppliedOverlayFileReconciler.ResolveDesiredOverlayFiles(
                configurationFiles,
                configurationVariables,
                overlayPayload.Paths);
            // Payload-overlaid files are recorded too (separately classified): ApplyAsync
            // writes overlay content over the mirrored payload copy, so without a record a
            // later overlay removal could not prove the on-disk bytes are the overlay's and
            // restore the payload bytes. They are planned as restores, never removals.
            var desiredPayloadOverlaidFiles = AppliedOverlayFileReconciler.ResolveDesiredPayloadOverlaidFiles(
                configurationFiles,
                configurationVariables,
                overlayPayload.Paths);
            var desiredOverlayInventoryFiles = desiredOverlayFiles.Concat(desiredPayloadOverlaidFiles).ToList();
            var overlayRemovalPlan = AppliedOverlayFileReconciler.Plan(
                overlayStateRoot,
                targetPath,
                deployment,
                desiredOverlayInventoryFiles,
                overlayPayload,
                configurationFiles);
            overlayRemovalWarning = overlayRemovalPlan.Warning;

            // Already-applied is evaluated before the deployment lock, matching the web app
            // path. The other order published a Warning for a deployment that was in fact
            // converged, and Warning drops the row out of the already-applied fast path
            // (which requires Succeeded) -- so the cycle after the operator released the
            // lock ran a full redeploy and stopped and started a healthy service for
            // nothing. Neither branch below writes into the locked directory (R7-D9).
            var alreadyApplied = IsAlreadyApplied(deployment, targetPath, serviceName, targetExecutablePath)
                && ArtifactConfigurationFileWriter.AreApplied(targetPath, configurationFiles, configurationVariables);

            if (alreadyApplied && !overlayRemovalPlan.HasRemovals && !overlayRemovalPlan.HasRestores)
            {
                if (overlayRemovalWarning is null && overlayRemovalPlan.ShouldRefreshInventory)
                {
                    overlayRemovalWarning = AppliedOverlayFileReconciler.TryWriteInventory(
                        overlayStateRoot,
                        targetPath,
                        deployment,
                        desiredOverlayInventoryFiles);
                }

                var outcome = await CompleteConvergedServiceAppAsync(
                    settings,
                    deployment,
                    targetPath,
                    serviceName,
                    targetExecutablePath,
                    serviceIdentity,
                    applied: false,
                    leaseAlreadyEntered: false,
                    deploymentCycle,
                    finalize: result => WithDeploySetWarning(WithOverlayWarning(result)),
                    cancellationToken);
                enteredDeployment = outcome.EnteredDeployment;
                deploymentHealthy = outcome.Healthy;
                deploymentFailure = outcome.Failure;
                return;
            }

            var lockStatus = DeploymentLockFile.ReadStatus(targetPath, DateTimeOffset.UtcNow);
            if (lockStatus.IsLocked)
            {
                var message = lockStatus.ToDeploymentSkippedMessage("Service app");
                _logger.LogInformation(
                    "Service app deployment skipped because a deployment lock is active. AppInstanceId={AppInstanceId}, ArtifactId={ArtifactId}, Version={Version}, LockPath={LockPath}",
                    deployment.AppInstanceId,
                    deployment.ArtifactId,
                    deployment.Version,
                    lockStatus.Path);

                await _repository.PublishAppDeploymentResultAsync(
                    deployment,
                    WithDeploySetWarning(WithOverlayWarning(AppDeploymentResult.Warning(targetPath, serviceName, message))),
                    cancellationToken);
                return;
            }

            if (!await deploymentCycle.EnterAsync(deployment.HostId,
                string.IsNullOrWhiteSpace(deployment.AppKey) ? deployment.ModuleInstanceKey : deployment.AppKey, cancellationToken))
            {
                await _repository.PublishAppDeploymentResultAsync(deployment,
                    WithDeploySetWarning(WithOverlayWarning(AppDeploymentResult.Warning(targetPath, serviceName, deploymentCycle.WaitingMessage!)
                        .WithDiagnosticWarning(deploymentCycle.WaitingMessage))), cancellationToken);
                return;
            }
            enteredDeployment = true;

            var deploymentLock = await HostAgentDeploymentLockLease.TryAcquireAsync(
                targetPath,
                deployment.AppInstanceKey,
                $"HostAgent {deployment.HostKey}",
                "HostAgent service app deployment is running.",
                _logger,
                cancellationToken);
            if (deploymentLock.Lease is null)
            {
                var activeLock = deploymentLock.ExistingLockStatus
                    ?? DeploymentLockStatus.Locked(
                        DeploymentLockFile.GetPath(targetPath),
                        null,
                        "Deployment lock became active before HostAgent could begin deployment.");
                await deploymentCycle.SkipAppAsync("local deployment lock became active");
                enteredDeployment = false;
                var message = activeLock.ToDeploymentSkippedMessage("Service app");
                _logger.LogInformation(
                    "Service app deployment skipped because a deployment lock became active before HostAgent acquired its deployment lease. AppInstanceId={AppInstanceId}, ArtifactId={ArtifactId}, Version={Version}, LockPath={LockPath}",
                    deployment.AppInstanceId,
                    deployment.ArtifactId,
                    deployment.Version,
                    activeLock.Path);

                await _repository.PublishAppDeploymentResultAsync(
                    deployment,
                    WithDeploySetWarning(WithOverlayWarning(AppDeploymentResult.Warning(targetPath, serviceName, message))),
                    cancellationToken);
                return;
            }

            await using var deploymentLockLease = deploymentLock.Lease!;

            // When the runtime name is changing, do not persist the new name until the
            // old service has been confirmed removed. This makes rename cleanup durable:
            // a swallowed failure is retried on the next cycle because DeployedRuntimeName
            // still points to the old service.
            var runningRuntimeName = renameCleanup.ShouldRemoveOldService
                ? renameCleanup.OldServiceName!
                : serviceName;

            await _repository.PublishAppDeploymentResultAsync(
                deployment,
                WithDeploySetWarning(AppDeploymentResult.Running(targetPath, runningRuntimeName)),
                cancellationToken);

            if (alreadyApplied)
            {
                // Targeted reconciliation: only files recorded as overlay-owned whole files
                // are removed, and recorded payload files are restored to the artifact
                // payload bytes. The generic full mirror is not an owned-path proof and would
                // delete unrelated operator files, so it is deliberately not used here; the
                // service is already deployed and running, so it is not stopped or restarted.
                var removal = AppliedOverlayFileReconciler.RemoveOwnedFiles(targetPath, overlayRemovalPlan, _logger);
                overlayRemovalWarning = CombineWarnings(overlayRemovalWarning, removal.Warning);
                var restoration = AppliedOverlayFileReconciler.RestorePayloadFiles(
                    targetPath,
                    deployment.SourceLocalPath,
                    overlayRemovalPlan,
                    _logger);
                overlayRemovalWarning = CombineWarnings(overlayRemovalWarning, restoration.Warning);
                if (overlayRemovalWarning is null)
                {
                    overlayRemovalWarning = AppliedOverlayFileReconciler.TryWriteInventory(
                        overlayStateRoot,
                        targetPath,
                        deployment,
                        desiredOverlayInventoryFiles);
                }

                _logger.LogInformation(
                    "Service app overlay-owned files reconciled. AppInstanceId={AppInstanceId}, ArtifactId={ArtifactId}, Removed={Removed}, Restored={Restored}",
                    deployment.AppInstanceId,
                    deployment.ArtifactId,
                    removal.RemovedCount,
                    restoration.RestoredCount);

                var outcome = await CompleteConvergedServiceAppAsync(
                    settings,
                    deployment,
                    targetPath,
                    serviceName,
                    targetExecutablePath,
                    serviceIdentity,
                    applied: true,
                    leaseAlreadyEntered: true,
                    deploymentCycle,
                    finalize: result => WithDeploySetWarning(WithOverlayWarning(result)),
                    cancellationToken);
                enteredDeployment = outcome.EnteredDeployment;
                deploymentHealthy = outcome.Healthy;
                deploymentFailure = outcome.Failure;
                return;
            }

            if (settings.StopServiceForServiceAppDeployment)
            {
                if (settings.StartServiceAfterServiceAppDeployment && IsServiceRunning(serviceName))
                {
                    DeploymentRuntimeStopMarker.Write(
                        targetPath,
                        "service-app",
                        serviceName,
                        deployment.AppInstanceId,
                        deployment.AppInstanceKey,
                        deployment.HostKey);
                    stopMarkerWritten = true;
                }

                serviceStopped = StopServiceIfRunning(serviceName, settings.ServiceAppStopTimeoutSeconds);
                if (!serviceStopped && stopMarkerWritten)
                {
                    DeploymentRuntimeStopMarker.Delete(targetPath);
                    stopMarkerWritten = false;
                }
            }

            // R12-A1: the old service is removed whenever rename evaluation's NAME guards
            // allow it, and the directory objection below decides only whether the old
            // folder is deleted along with it. R7-D had a single combined branch, so a
            // rename that kept the same folder -- or an old folder that could not be proved
            // ours -- skipped DeleteService too and left the previous Windows service
            // registered and auto-starting against the same binaries. DeleteService also
            // stops the service first, which is what releases the file handles the mirror
            // below needs when both names share a directory.
            var directoryOwnershipObjection = renameCleanup.ShouldDeleteOldDirectory
                ? DescribeRenameCleanupDirectoryObjection(renameCleanup)
                : renameCleanup.DirectorySkipReason;
            var oldDirectoryToDelete = renameCleanup.ShouldDeleteOldDirectory
                && directoryOwnershipObjection is null
                && !string.IsNullOrWhiteSpace(renameCleanup.OldTargetPath)
                    ? renameCleanup.OldTargetPath
                    : null;

            if (renameCleanup.ShouldRemoveOldService && !string.IsNullOrWhiteSpace(renameCleanup.OldServiceName))
            {
                try
                {
                    _serviceControl.DeleteService(renameCleanup.OldServiceName);
                    _logger.LogInformation(
                        "Removed the old Windows service of a renamed service app. AppInstanceId={AppInstanceId}, OldServiceName={OldServiceName}, OldTargetPath={OldTargetPath}, NewServiceName={NewServiceName}, NewTargetPath={NewTargetPath}",
                        deployment.AppInstanceId,
                        renameCleanup.OldServiceName,
                        renameCleanup.OldTargetPath,
                        serviceName,
                        targetPath);
                }
                catch (Exception ex) when (IsExpectedDeploymentFailure(ex))
                {
                    deploymentFailure = ex.Message;
                    _logger.LogWarning(
                        ex,
                        "Failed to clean up renamed service app runtime; aborting deployment cycle to retry on next tick. AppInstanceId={AppInstanceId}, OldServiceName={OldServiceName}, OldTargetPath={OldTargetPath}",
                        deployment.AppInstanceId,
                        renameCleanup.OldServiceName,
                        renameCleanup.OldTargetPath);

                    await _repository.PublishAppDeploymentResultAsync(
                        deployment,
                        WithDeploySetWarning(
                            AppDeploymentResult.Warning(
                                targetPath,
                                renameCleanup.OldServiceName,
                                $"Failed to clean up the renamed service app service '{renameCleanup.OldServiceName}'. HostAgent will retry on the next deployment cycle.")),
                        cancellationToken);
                    return;
                }

                if (directoryOwnershipObjection is not null)
                {
                    _logger.LogWarning(
                        "Service app runtime name changed; the old service was removed but the old directory was left in place. AppInstanceId={AppInstanceId}, OldServiceName={OldServiceName}, OldTargetPath={OldTargetPath}, Reason={Reason}",
                        deployment.AppInstanceId,
                        renameCleanup.OldServiceName,
                        renameCleanup.OldTargetPath,
                        directoryOwnershipObjection);
                }

                if (oldDirectoryToDelete is not null && Directory.Exists(oldDirectoryToDelete))
                {
                    // Files the deployment writes itself, and overlay files it would have removed
                    // from the old directory, must not follow the app to the new one.
                    var oldOverlayPlan = AppliedOverlayFileReconciler.Plan(
                        overlayStateRoot,
                        oldDirectoryToDelete,
                        deployment,
                        desiredOverlayInventoryFiles,
                        overlayPayload);
                    var managedPaths = configurationFiles
                        .Select(static file => file.RelativePath)
                        .Concat(oldOverlayPlan.RemoveEntries.Select(static entry => entry.RelativePath))
                        .Concat(oldOverlayPlan.RestoreEntries.Select(static entry => entry.RelativePath))
                        .Select(static path => AppliedOverlayFileReconciler.NormalizeRelative(path))
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);

                    var preserveWarning = CopyRuntimeLocalFiles(
                        oldDirectoryToDelete,
                        targetPath,
                        settings.ServiceAppDeploymentExcludedEntries,
                        managedPaths,
                        cancellationToken);
                    if (preserveWarning is not null)
                    {
                        // The old directory still holds the only copy of something.
                        oldDirectoryToDelete = null;
                        deploySetWarning = CombineWarnings(deploySetWarning, preserveWarning);
                        _logger.LogWarning(
                            "Runtime-local files of a renamed service app were not all copied; the old directory is kept. AppInstanceId={AppInstanceId}, OldTargetPath={OldTargetPath}, NewTargetPath={NewTargetPath}, Warning={Warning}",
                            deployment.AppInstanceId,
                            renameCleanup.OldTargetPath,
                            targetPath,
                            preserveWarning);
                    }
                }
            }
            else if (renameCleanup.OldServiceName is not null)
            {
                _logger.LogWarning(
                    "Service app runtime name changed but old service was not cleaned up. AppInstanceId={AppInstanceId}, OldServiceName={OldServiceName}, NewServiceName={NewServiceName}, Reason={Reason}",
                    deployment.AppInstanceId,
                    renameCleanup.OldServiceName,
                    serviceName,
                    renameCleanup.ServiceSkipReason);
            }

            // Full-apply cycles must honour the same plan: the generic mirror skips excluded
            // entries (appsettings.*.json, App_Data, logs), so a stale overlay-owned file
            // there would survive the mirror and, if the inventory were then rewritten with
            // only the desired set, lose its ownership record forever. Remove planned files
            // first and preserve ownership below for anything left in place.
            if (overlayRemovalPlan.HasRemovals)
            {
                var fullRemoval = AppliedOverlayFileReconciler.RemoveOwnedFiles(targetPath, overlayRemovalPlan, _logger);
                overlayRemovalWarning = CombineWarnings(overlayRemovalWarning, fullRemoval.Warning);
            }

            // Restoring before the mirror also covers payload files under mirror exclusions
            // (App_Data, appsettings.*.json); for other paths the mirror then copies the
            // same payload bytes again.
            if (overlayRemovalPlan.HasRestores)
            {
                var fullRestore = AppliedOverlayFileReconciler.RestorePayloadFiles(
                    targetPath,
                    deployment.SourceLocalPath,
                    overlayRemovalPlan,
                    _logger);
                overlayRemovalWarning = CombineWarnings(overlayRemovalWarning, fullRestore.Warning);
            }

            // Retained (modified/unsafe) files must survive the mirror's stale-entry deletion
            // exactly as the warning states; reuse the mirror exclusion mechanism.
            var retainedOverlayPaths = AppliedOverlayFileReconciler.ResolveRetainedRelativePaths(targetPath, overlayRemovalPlan);
            ArtifactDirectoryMirror.MirrorDirectory(
                deployment.SourceLocalPath,
                targetPath,
                retainedOverlayPaths.Count > 0
                    ? [.. settings.ServiceAppDeploymentExcludedEntries, .. retainedOverlayPaths]
                    : settings.ServiceAppDeploymentExcludedEntries,
                cancellationToken);

            await ArtifactConfigurationFileWriter.ApplyAsync(targetPath, configurationFiles, configurationVariables, cancellationToken);

            var inventoryWriteWarning = AppliedOverlayFileReconciler.TryWriteInventory(
                overlayStateRoot,
                targetPath,
                deployment,
                AppliedOverlayFileReconciler.ResolveInventoryForWrite(targetPath, desiredOverlayInventoryFiles, overlayRemovalPlan));
            overlayRemovalWarning = CombineWarnings(overlayRemovalWarning, inventoryWriteWarning);

            EnsureWindowsService(settings, deployment, serviceName, targetExecutablePath);

            var postDeployIdentityCheck = EnsureServiceIdentity(
                settings,
                deployment,
                serviceName,
                serviceIdentity,
                keepsCurrentAccountOnFailure: serviceStopped || IsServiceRunning(serviceName),
                cancellationToken: cancellationToken);

            if (settings.StartServiceAfterServiceAppDeployment)
            {
                StartServiceIfStopped(serviceName, settings.ServiceAppStartTimeoutSeconds);
                serviceStopped = false;
                if (stopMarkerWritten)
                {
                    DeploymentRuntimeStopMarker.Delete(targetPath);
                    stopMarkerWritten = false;
                }
            }

            if (deploymentCycle.IsCoordinated && !IsServiceRunning(serviceName))
                throw new InvalidOperationException($"Deployment health check failed: service '{serviceName}' is not Running.");
            deploymentHealthy = true;

            if (oldDirectoryToDelete is not null)
            {
                deploySetWarning = CombineWarnings(
                    deploySetWarning,
                    RetireRenamedDirectory(settings, deployment, oldDirectoryToDelete, serviceName, cancellationToken));
            }

            if (!string.IsNullOrWhiteSpace(postDeployIdentityCheck.WarningMessage))
            {
                // The deployment itself completed here -- only the runtime IDENTITY
                // needs attention (e.g. ManualActionRequired when credential
                // automation is disabled). Publishing state Warning demoted the row
                // out of IsAlreadyApplied, so the next cycle stopped, re-mirrored and
                // restarted the service, and the identity warning recurred: a
                // permanent stop/start loop every RefreshSeconds (R6-D2). Succeeded
                // with a diagnostic warning keeps the operator signal in LastWarning
                // without breaking idempotency.
                await _repository.PublishAppDeploymentResultAsync(
                    deployment,
                    WithDeploySetWarning(
                        WithOverlayWarning(
                            AddIdentityCheck(
                                AppDeploymentResult
                                    .Succeeded(targetPath, serviceName, applied: true)
                                    .WithDiagnosticWarning(postDeployIdentityCheck.WarningMessage),
                                postDeployIdentityCheck))),
                    cancellationToken);
                return;
            }

            await _repository.PublishAppDeploymentResultAsync(
                deployment,
                WithDeploySetWarning(
                    WithOverlayWarning(
                        AddIdentityCheck(
                            AppDeploymentResult.Succeeded(targetPath, serviceName, applied: true),
                            postDeployIdentityCheck))),
                cancellationToken);

            _logger.LogInformation(
                "Service app deployed. AppInstanceId={AppInstanceId}, ArtifactId={ArtifactId}, Version={Version}, TargetPath={TargetPath}, ServiceName={ServiceName}",
                deployment.AppInstanceId,
                deployment.ArtifactId,
                deployment.Version,
                targetPath,
                serviceName);
        }
        catch (Exception ex) when (IsExpectedDeploymentFailure(ex))
        {
            deploymentFailure = ex.Message;
            _logger.LogError(
                ex,
                "Service app deployment failed. AppInstanceId={AppInstanceId}, ArtifactId={ArtifactId}, Version={Version}",
                deployment.AppInstanceId,
                deployment.ArtifactId,
                deployment.Version);

            if (serviceStopped
                && settings.StartServiceAfterServiceAppDeployment
                && !string.IsNullOrWhiteSpace(serviceName)
                && TryStartService(serviceName, settings.ServiceAppStartTimeoutSeconds, _logger)
                && stopMarkerWritten
                && !string.IsNullOrWhiteSpace(targetPath))
            {
                DeploymentRuntimeStopMarker.Delete(targetPath);
            }

            await _repository.PublishAppDeploymentResultAsync(
                deployment,
                WithDeploySetWarning(WithOverlayWarning(AppDeploymentResult.Failed(targetPath, serviceName, ex.Message))),
                cancellationToken);
        }
        catch (Exception ex)
        {
            deploymentFailure = ex.Message;
            throw;
        }
        finally
        {
            // Only an entered app affects the lease: a failure before entering (gate,
            // provisioning) never touched the service and must not abort a host sweep.
            if (enteredDeployment)
                await deploymentCycle.CompleteAppAsync(deploymentHealthy ? null : deploymentFailure ?? "Deployment interrupted before health confirmation.");
        }
    }

    /// <summary>
    /// Completes a converged (already-applied) service app: ensure the Windows service
    /// exists, repair its identity when needed (holding the cross-host lease when it is not
    /// already held), reconcile the desired running state, and publish a Succeeded result
    /// that keeps the row on the already-applied fast path. Reports the lease/health outcome
    /// so the caller can drive the finally-block lease release.
    /// </summary>
    private async Task<ConvergedDeploymentOutcome> CompleteConvergedServiceAppAsync(
        HostAgentSettings settings,
        ServiceAppDeploymentDescriptor deployment,
        string targetPath,
        string serviceName,
        string targetExecutablePath,
        ServiceAppIdentityResolution serviceIdentity,
        bool applied,
        bool leaseAlreadyEntered,
        AppDeploymentLeaseCycle deploymentCycle,
        Func<AppDeploymentResult, AppDeploymentResult> finalize,
        CancellationToken cancellationToken)
    {
        EnsureWindowsService(settings, deployment, serviceName, targetExecutablePath);

        var enteredDeployment = leaseAlreadyEntered;

        // Identity repair stops and restarts the service, so it is a change like any
        // other deployment and must hold the cross-host lease first. A busy lease
        // skips the repair this cycle WITHOUT degrading the row out of the
        // already-applied fast path -- a Warning here would trigger a full redeploy
        // (see the comment below); the wait is surfaced as a diagnostic warning.
        if (IdentityRepairWouldApply(settings, deployment, serviceName, serviceIdentity)
            && !enteredDeployment)
        {
            if (!await deploymentCycle.EnterAsync(deployment.HostId,
                string.IsNullOrWhiteSpace(deployment.AppKey) ? deployment.ModuleInstanceKey : deployment.AppKey, cancellationToken))
            {
                await _repository.PublishAppDeploymentResultAsync(
                    deployment,
                    finalize(
                        AppDeploymentResult.Succeeded(targetPath, serviceName, applied: false)
                            .WithDiagnosticWarning(deploymentCycle.WaitingMessage)),
                    cancellationToken);
                return new ConvergedDeploymentOutcome(false, false, null);
            }

            enteredDeployment = true;
        }

        var identityCheck = EnsureServiceIdentity(
            settings,
            deployment,
            serviceName,
            serviceIdentity,
            keepsCurrentAccountOnFailure: true,
            cancellationToken: cancellationToken);
        // Publishing Warning here degraded the row out of the already-applied
        // fast path (IsAlreadyApplied requires Succeeded), so the next cycle ran a
        // full redeploy -- stopping and restarting the Windows service -- and the
        // cycle after that landed here again. A service whose logon account needs
        // manual attention was therefore stopped and started every other
        // convergence cycle, indefinitely. R6-D2 fixed the two sibling warning
        // sites and left this one; it also put the text in ErrorMessage, so the
        // Portal showed the same condition as an error here and as a warning
        // there. Fall through to the reconcile call as well: the early return was
        // the only thing restarting a stopped service on this path, and dropping
        // it without the fall-through would trade a restart loop for a service
        // that never comes back (R7-D1).
        var identityWarning = identityCheck.WarningMessage;

        var reconcileRunningResult = await EnsureServiceRunningIfDesiredAsync(
            settings,
            deployment,
            targetPath,
            serviceName,
            identityCheck,
            cancellationToken);
        if (reconcileRunningResult is not null)
        {
            // Reconcile reports a start attempt (successful or not) as a diagnostic
            // warning on a Succeeded result, so the lease outcome must follow the
            // service state rather than the presence of that report.
            var healthy = IsServiceRunning(serviceName);
            await _repository.PublishAppDeploymentResultAsync(
                deployment,
                finalize(
                    AddIdentityCheck(
                        WithIdentityWarning(
                            AppDeploymentResult.Succeeded(targetPath, serviceName, applied: applied || identityCheck.Applied)
                                .WithDiagnosticWarning(reconcileRunningResult.DiagnosticWarningMessage),
                            identityWarning),
                        identityCheck)),
                cancellationToken);
            return new ConvergedDeploymentOutcome(
                enteredDeployment,
                healthy,
                healthy ? null : reconcileRunningResult.DiagnosticWarningMessage
                    ?? reconcileRunningResult.ErrorMessage
                    ?? "Service app was not confirmed Running after identity repair.");
        }

        await _repository.PublishAppDeploymentResultAsync(
            deployment,
            finalize(
                AddIdentityCheck(
                    WithIdentityWarning(
                        AppDeploymentResult.Succeeded(targetPath, serviceName, applied: applied || identityCheck.Applied),
                        identityWarning),
                    identityCheck)),
            cancellationToken);
        return new ConvergedDeploymentOutcome(enteredDeployment, true, null);
    }

    private sealed record ConvergedDeploymentOutcome(bool EnteredDeployment, bool Healthy, string? Failure);

    private static string? CombineWarnings(string? first, string? second)
    {
        if (string.IsNullOrWhiteSpace(first))
        {
            return second;
        }

        if (string.IsNullOrWhiteSpace(second))
        {
            return first;
        }

        return first + Environment.NewLine + second;
    }

    /// <summary>
    /// Removes the Windows services of service-app instances that have been switched off
    /// (IsEnabled = 0 or DesiredState = 0). DesiredState = 2 stops but retains the service;
    /// an otherwise wanted instance that is blocked (IsAllowed = 0) is reported that way.
    /// The desired-set query excludes them, so the
    /// deploy loop above never sees them again: the service stayed installed -- and kept
    /// running -- indefinitely, and a manual <c>sc delete</c> was re-created by
    /// <see cref="EnsureWindowsService"/> for as long as the instance row was enabled.
    /// Removal only targets instances outside the desired set, so it never fights the
    /// deploy loop; re-enabling the instance redeploys and re-creates the service.
    /// </summary>
    private async Task RemoveDisabledServiceAppServicesAsync(
        string hostKey,
        HostAgentSettings settings,
        IReadOnlyList<ServiceAppDeploymentDescriptor> desiredDeployments,
        IReadOnlyDictionary<Guid, string> resolvedServiceNames,
        IReadOnlyList<HostRuntimeFootprint> hostRuntimeFootprints,
        CancellationToken cancellationToken)
    {
        var disabledServices = await _repository.GetDisabledServiceAppServicesAsync(
            hostKey,
            settings.MaxArtifactsPerCycle,
            cancellationToken);
        if (disabledServices.Count == 0)
        {
            return;
        }

        // Names an enabled, desired deployment claims this cycle. A claimed service is
        // managed by the deploy loop above and must never be removed here -- this is also
        // the guard against an instance being re-enabled between the two queries.
        var claimedServiceNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var deployment in desiredDeployments)
        {
            if (resolvedServiceNames.TryGetValue(deployment.AppInstanceId, out var resolvedName)
                && !string.IsNullOrWhiteSpace(resolvedName))
            {
                claimedServiceNames.Add(resolvedName);
            }

            var recordedName = ServiceAppDeploymentNaming.Clean(deployment.DeployedRuntimeName);
            if (!string.IsNullOrWhiteSpace(recordedName))
            {
                claimedServiceNames.Add(recordedName);
            }
        }

        foreach (var candidate in disabledServices)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var removed = RemoveDisabledServiceAppService(settings, candidate, claimedServiceNames, hostRuntimeFootprints);
                if (removed.HasValue)
                {
                    await _repository.PublishInactiveServiceAppResultAsync(hostKey, candidate, removed.Value, cancellationToken);
                }
            }
            catch (Exception ex) when (IsExpectedDeploymentFailure(ex))
            {
                _logger.LogWarning(
                    ex,
                    "Failed to remove the Windows service of a disabled service app instance; HostAgent will retry on the next deployment cycle. AppInstanceId={AppInstanceId}, AppInstanceKey={AppInstanceKey}, ServiceName={ServiceName}",
                    candidate.AppInstanceId,
                    candidate.AppInstanceKey,
                    candidate.RuntimeName);
            }
        }
    }

    private bool? RemoveDisabledServiceAppService(
        HostAgentSettings settings,
        DisabledServiceAppServiceDescriptor candidate,
        IReadOnlySet<string> claimedServiceNames,
        IReadOnlyList<HostRuntimeFootprint> hostRuntimeFootprints)
    {
        var serviceName = candidate.RuntimeName.Trim();

        // Decision layer: evaluate against this cycle's data and the live service state.
        if (_serviceControl.GetServiceState(serviceName) is not { } state)
        {
            _logger.LogDebug(
                "Disabled service app instance has no installed Windows service; nothing to remove. AppInstanceId={AppInstanceId}, AppInstanceKey={AppInstanceKey}, ServiceName={ServiceName}",
                candidate.AppInstanceId,
                candidate.AppInstanceKey,
                serviceName);
            return true;
        }

        var refusal = ValidateDisabledServiceAppServiceRemoval(
            settings,
            candidate,
            claimedServiceNames,
            hostRuntimeFootprints,
            state,
            _serviceControl.GetServiceExecutablePath(serviceName),
            out var targetPath);
        if (refusal is not null)
        {
            LogDisabledServiceRemovalRefusal(candidate, serviceName, refusal);
            return null;
        }

        // Execution layer: re-read the live service immediately before deleting and run
        // the same guard again, so a service that was re-created or changed hands between
        // the decision and the deletion is refused here instead of removed.
        if (_serviceControl.GetServiceState(serviceName) is not { } liveState)
        {
            return true;
        }

        var executionRefusal = ValidateDisabledServiceAppServiceRemoval(
            settings,
            candidate,
            claimedServiceNames,
            hostRuntimeFootprints,
            liveState,
            _serviceControl.GetServiceExecutablePath(serviceName),
            out _);
        if (executionRefusal is not null)
        {
            LogDisabledServiceRemovalRefusal(candidate, serviceName, executionRefusal);
            return null;
        }

        if (candidate.IsEnabled && candidate.DesiredState == 2)
        {
            _serviceControl.StopServiceIfRunning(serviceName, settings.ServiceAppStopTimeoutSeconds);
            if (!string.Equals(_serviceControl.GetServiceState(serviceName), "STOPPED", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Windows service '{serviceName}' did not reach STOPPED.");

            _logger.LogInformation(
                "Stopped the Windows service by desired state; installation retained. AppInstanceId={AppInstanceId}, ServiceName={ServiceName}",
                candidate.AppInstanceId, serviceName);
            return false;
        }

        // DeleteService stops a running service first, so a switched-off instance is
        // actually turned off -- previously the service kept running, unmanaged.
        _serviceControl.DeleteService(serviceName);

        _logger.LogInformation(
            "Removed the Windows service of a disabled service app instance. AppInstanceId={AppInstanceId}, AppInstanceKey={AppInstanceKey}, ServiceName={ServiceName}, TargetPath={TargetPath}, Reason={Reason}",
            candidate.AppInstanceId,
            candidate.AppInstanceKey,
            serviceName,
            targetPath,
            DescribeDisabledReason(candidate));
        return true;
    }

    /// <summary>
    /// Two-layer guard for removing the Windows service of a switched-off service-app
    /// instance: runs at the removal decision AND again at the deletion point with
    /// freshly read service state. Returns <see langword="null"/> when removal is
    /// allowed, otherwise a refusal reason. Every check fails closed.
    /// </summary>
    /// <remarks>
    /// Attribution is the platform's own deployment record
    /// (omp.HostAppDeploymentStates RuntimeName/TargetPath) -- the same record the
    /// rename path already trusts when it deletes an old service -- hardened by
    /// re-deriving the target path from the instance's current configuration and by
    /// requiring the installed service's executable to live inside that directory. A
    /// hand-installed service that happens to share the name fails the executable
    /// check and is refused.
    /// </remarks>
    internal static string? ValidateDisabledServiceAppServiceRemoval(
        HostAgentSettings settings,
        DisabledServiceAppServiceDescriptor candidate,
        IReadOnlySet<string> claimedServiceNames,
        IReadOnlyList<HostRuntimeFootprint> hostRuntimeFootprints,
        string? serviceState,
        string? serviceExecutablePath,
        out string? resolvedTargetPath)
    {
        resolvedTargetPath = null;

        var serviceName = ServiceAppDeploymentNaming.Clean(candidate.RuntimeName);
        if (serviceName is null)
        {
            return "The instance has no recorded runtime service name.";
        }

        if (serviceState is null)
        {
            return $"The Windows service '{serviceName}' is not installed.";
        }

        if (string.Equals(serviceName, settings.ServiceName, StringComparison.OrdinalIgnoreCase)
            || HostAgentJobProcessor.IsServiceNameWithKnownPrefix(serviceName, HostAgentServiceNames.KnownHostAgentServiceNamePrefixes)
            || HostAgentJobProcessor.IsServiceNameWithKnownPrefix(serviceName, HostAgentJobProcessor.KnownWorkerManagerServiceNamePrefixes))
        {
            return $"Refusing to remove '{serviceName}': it is a HostAgent or WorkerManager service.";
        }

        if (claimedServiceNames.Contains(serviceName))
        {
            return $"Refusing to remove '{serviceName}': it is still claimed by an enabled desired AppInstance on this host.";
        }

        var otherClaimant = hostRuntimeFootprints.FirstOrDefault(footprint =>
            footprint.AppInstanceId != candidate.AppInstanceId
            && string.Equals(
                ServiceAppDeploymentNaming.Clean(footprint.RuntimeName),
                serviceName,
                StringComparison.OrdinalIgnoreCase));
        if (otherClaimant is not null)
        {
            return $"Refusing to remove '{serviceName}': another AppInstance ({otherClaimant.AppInstanceId:D}) also records this runtime name.";
        }

        var recordedTargetPath = ServiceAppDeploymentNaming.Clean(candidate.TargetPath);
        if (recordedTargetPath is null)
        {
            return "The instance has no recorded deployment target path, so service ownership cannot be proven.";
        }

        // Re-derive the expected target path from the instance's CURRENT configuration
        // rather than trusting the recorded value alone; a stale or tampered
        // runtime-state row pointing at an unrelated directory is refused here.
        string expectedTargetPath;
        try
        {
            expectedTargetPath = ServiceAppDeploymentNaming.ResolveTargetPath(
                settings,
                new ServiceAppDeploymentDescriptor
                {
                    AppInstanceKey = candidate.AppInstanceKey,
                    InstallPath = candidate.InstallPath,
                    InstallationName = candidate.InstallationName
                },
                serviceName);
        }
        catch (InvalidOperationException ex)
        {
            return $"The instance's configured target path cannot be resolved: {ex.Message}";
        }

        if (!string.Equals(
                NormalizeDirectoryPath(expectedTargetPath),
                NormalizeDirectoryPath(recordedTargetPath),
                StringComparison.OrdinalIgnoreCase))
        {
            return $"The recorded target path '{recordedTargetPath}' no longer matches the instance's configured install location '{expectedTargetPath}'.";
        }

        if (string.IsNullOrWhiteSpace(serviceExecutablePath))
        {
            return $"The executable identity of Windows service '{serviceName}' could not be confirmed.";
        }

        if (!DeploymentPath.IsUnderRoot(expectedTargetPath, serviceExecutablePath))
        {
            return $"The executable '{serviceExecutablePath}' of Windows service '{serviceName}' is not inside this instance's deployment directory '{expectedTargetPath}', so ownership is unproven.";
        }

        resolvedTargetPath = expectedTargetPath;
        return null;
    }

    private void LogDisabledServiceRemovalRefusal(
        DisabledServiceAppServiceDescriptor candidate,
        string serviceName,
        string refusal)
        => _logger.LogWarning(
            "Refusing to remove the Windows service of a disabled service app instance. AppInstanceId={AppInstanceId}, AppInstanceKey={AppInstanceKey}, ServiceName={ServiceName}, Reason={Reason}",
            candidate.AppInstanceId,
            candidate.AppInstanceKey,
            serviceName,
            refusal);

    private static string DescribeDisabledReason(DisabledServiceAppServiceDescriptor candidate)
        => !candidate.IsEnabled
            ? (candidate.DesiredState == 0 ? "IsEnabled=0, DesiredState=0" : "IsEnabled=0")
            // An instance that was moved to another host is read as desired state 0 as well.
            : "DesiredState=0, or the instance is no longer assigned to this host";

    private static string NormalizeDirectoryPath(string path)
        => Path.GetFullPath(path)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private async Task<AppDeploymentResult?> EnsureServiceRunningIfDesiredAsync(
        HostAgentSettings settings,
        ServiceAppDeploymentDescriptor deployment,
        string targetPath,
        string serviceName,
        ServiceIdentityCheckResult identityCheck,
        CancellationToken cancellationToken)
    {
        if (!settings.StartServiceAfterServiceAppDeployment)
        {
            // The deployment is configured to leave the service state alone.
            return null;
        }

        // A runtime stop-marker means the service was intentionally stopped for a
        // deployment that has not yet finished (or was interrupted). The recovery
        // path handles those; reconcile must not fight an intentional stop.
        // There is no other per-service "desired=Stopped" signal in this codebase.
        if (DeploymentRuntimeStopMarker.Exists(targetPath))
        {
            _logger.LogDebug(
                "Service app reconcile skipped auto-start because a runtime stop-marker is present. AppInstanceId={AppInstanceId}, ServiceName={ServiceName}, TargetPath={TargetPath}",
                deployment.AppInstanceId,
                serviceName,
                targetPath);
            return null;
        }

        ServiceProcessRuntimeProbeResult? runtimeProbeResult = null;
        int? serviceProcessId = null;
        if (_serviceControl.IsServiceRunning(serviceName))
        {
            serviceProcessId = _serviceControl.GetServiceProcessId(serviceName);
            if (serviceProcessId is null)
            {
                _consecutiveStartAttemptsByServiceName.TryRemove(serviceName, out _);
                return null;
            }

            runtimeProbeResult = _processRuntimeProbe.Probe(serviceProcessId.Value);
            if (runtimeProbeResult.Status == ServiceProcessRuntimeStatus.Incomplete)
            {
                // An incomplete runtime directory is reported through the
                // runtime health row and a diagnostic warning, but it never
                // triggers an automatic service restart: the existing
                // reconcile restart stays specific to a missing runtime
                // directory, and an incomplete framework remains a reported
                // action for the operator.
                _consecutiveStartAttemptsByServiceName.TryRemove(serviceName, out _);
                var incompleteWarning = $"Service '{serviceName}' is running from an incomplete .NET runtime directory '{runtimeProbeResult.RuntimeDirectory ?? "<unknown>"}'; automatic restart is not attempted. Repair the shared framework and restart the service manually if needed.";
                _logger.LogWarning(
                    "Service app reconcile detected an incomplete .NET runtime directory and will not restart the managed service. AppInstanceId={AppInstanceId}, ServiceName={ServiceName}, ProcessId={ProcessId}, RuntimeDirectory={RuntimeDirectory}, Reason={Reason}",
                    deployment.AppInstanceId,
                    serviceName,
                    serviceProcessId,
                    runtimeProbeResult.RuntimeDirectory,
                    runtimeProbeResult.Reason);
                return AppDeploymentResult
                    .Succeeded(targetPath, serviceName, applied: false)
                    .WithDiagnosticWarning(incompleteWarning);
            }

            if (runtimeProbeResult.Status != ServiceProcessRuntimeStatus.Missing)
            {
                // Healthy and inconclusive (Unknown) probes both leave the service alone:
                // an inspection that could not be completed never proves a runtime fault.
                _consecutiveStartAttemptsByServiceName.TryRemove(serviceName, out _);
                return null;
            }
        }

        var missingRuntimeDirectory = runtimeProbeResult is { IsUnhealthy: true }
            ? runtimeProbeResult.RuntimeDirectory ?? "<unknown>"
            : null;
        var runtimeFaultReason = runtimeProbeResult is { IsUnhealthy: true } ? runtimeProbeResult.Reason : null;
        var runtimeFaultDescription = runtimeProbeResult?.Status == ServiceProcessRuntimeStatus.Incomplete
            ? "incomplete .NET runtime directory"
            : "missing .NET runtime directory";

        // Decay the crash-loop counter over time. It previously reset only when the
        // service was observed RUNNING or the host process restarted, so after three
        // failed starts during (say) a nightly SQL outage the service was never
        // auto-started again — self-healing stayed disabled for days after the cause
        // cleared, until someone intervened by hand (R5-D13). Reset the window once
        // the last attempt is older than the cool-down.
        // The timestamp must record the last REAL start attempt, so evaluate first
        // and only write when we actually go on to attempt a start. The previous
        // AddOrUpdate refreshed LastAttemptUtc on every evaluation -- including the
        // suppressed ones past the threshold -- and reconcile runs every 30 s, so the
        // 30-minute gap could never open and the cool-down never elapsed: the decay
        // this code claims to implement did nothing, leaving self-healing disabled
        // exactly as before R5-D13 (R6-D4).
        var nowUtc = DateTime.UtcNow;
        _consecutiveStartAttemptsByServiceName.TryGetValue(serviceName, out var previousAttemptState);
        var withinWindow = previousAttemptState is not null
            && nowUtc - previousAttemptState.LastAttemptUtc <= StartAttemptResetWindow;
        var attempts = (withinWindow ? previousAttemptState!.Count : 0) + 1;
        if (attempts > MaxConsecutiveStartAttempts)
        {
            // Deliberately do NOT touch LastAttemptUtc here: leaving it at the last
            // real attempt is what lets the cool-down window actually expire.
            var persistentWarning = missingRuntimeDirectory is not null
                ? $"Service '{serviceName}' has a {runtimeFaultDescription} and has exceeded the maximum number of restart attempts ({MaxConsecutiveStartAttempts}). Manual intervention required."
                : $"Service '{serviceName}' was stopped during reconcile and has exceeded the maximum number of restart attempts ({MaxConsecutiveStartAttempts}). Manual intervention required.";
            _logger.LogWarning(
                "Service app reconcile will not restart a service because the crash-loop threshold has been reached. AppInstanceId={AppInstanceId}, ServiceName={ServiceName}, ProcessId={ProcessId}, Attempts={Attempts}, MissingRuntimeDirectory={MissingRuntimeDirectory}, Reason={Reason}",
                deployment.AppInstanceId,
                serviceName,
                serviceProcessId,
                attempts,
                missingRuntimeDirectory,
                runtimeFaultReason);
            // Succeeded-with-warning, not Warning: reconcile only runs on the
            // already-applied fast path, so the deployment content IS in place and
            // only the RUN state is wrong. Publishing state Warning demoted the row
            // out of IsAlreadyApplied (which requires Succeeded), so the very next
            // cycle stopped the service, re-mirrored it and started it again --
            // every RefreshSeconds, indefinitely (R6-D2). The warning stays visible
            // via LastWarning; applied:false leaves LastAppliedUtc untouched.
            return AppDeploymentResult
                .Succeeded(targetPath, serviceName, applied: false)
                .WithDiagnosticWarning(persistentWarning);
        }

        // A real start attempt happens below, so record it now (see R6-D4).
        _consecutiveStartAttemptsByServiceName[serviceName] = new StartAttemptState(attempts, nowUtc);

        if (missingRuntimeDirectory is not null)
        {
            _logger.LogWarning(
                "Service app reconcile detected a {RuntimeFault} and will restart the managed service. AppInstanceId={AppInstanceId}, ServiceName={ServiceName}, ProcessId={ProcessId}, RuntimeDirectory={RuntimeDirectory}, Reason={Reason}, Attempt={Attempt}",
                runtimeFaultDescription,
                deployment.AppInstanceId,
                serviceName,
                serviceProcessId,
                missingRuntimeDirectory,
                runtimeFaultReason,
                attempts);
        }
        else
        {
            _logger.LogWarning(
                "Service app reconcile detected a stopped service and will attempt to start it. AppInstanceId={AppInstanceId}, ServiceName={ServiceName}, Attempt={Attempt}",
                deployment.AppInstanceId,
                serviceName,
                attempts);
        }

        try
        {
            if (missingRuntimeDirectory is not null)
            {
                _serviceControl.StopServiceIfRunning(serviceName, settings.ServiceAppStopTimeoutSeconds);
            }

            _serviceControl.StartServiceIfStopped(serviceName, settings.ServiceAppStartTimeoutSeconds);
            return AppDeploymentResult
                .Succeeded(targetPath, serviceName, applied: false)
                .WithDiagnosticWarning(missingRuntimeDirectory is not null
                    ? $"Service '{serviceName}' was running from {runtimeFaultDescription} '{missingRuntimeDirectory}'; attempted restart. Verify service health."
                    : $"Service '{serviceName}' was stopped during reconcile; attempted restart. Verify service health.");
        }
        catch (Exception ex) when (IsExpectedDeploymentFailure(ex))
        {
            _logger.LogWarning(
                ex,
                missingRuntimeDirectory is not null
                    ? "Service app reconcile failed to restart a service with a missing .NET runtime directory. AppInstanceId={AppInstanceId}, ServiceName={ServiceName}"
                    : "Service app reconcile failed to restart a stopped service. AppInstanceId={AppInstanceId}, ServiceName={ServiceName}",
                deployment.AppInstanceId,
                serviceName);
            return AppDeploymentResult
                .Succeeded(targetPath, serviceName, applied: false)
                .WithDiagnosticWarning(missingRuntimeDirectory is not null
                    ? $"Service '{serviceName}' had {runtimeFaultDescription} '{missingRuntimeDirectory}'; attempted restart failed. {ex.Message}"
                    : $"Service '{serviceName}' was stopped during reconcile; attempted restart failed. {ex.Message}");
        }
    }

    private static string ResolveExecutableRelativePath(ServiceAppDeploymentDescriptor deployment)
    {
        if (!Directory.Exists(deployment.SourceLocalPath))
        {
            throw new DirectoryNotFoundException($"Provisioned service app artifact path was not found: '{deployment.SourceLocalPath}'.");
        }

        var executables = Directory.EnumerateFiles(deployment.SourceLocalPath, "*.exe", SearchOption.TopDirectoryOnly)
            .Select(path => Path.GetRelativePath(deployment.SourceLocalPath, path))
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (executables.Length == 0)
        {
            throw new InvalidOperationException(
                $"Service app artifact '{deployment.ArtifactId}' contains no executable in its root directory.");
        }

        if (executables.Length == 1)
        {
            return executables[0];
        }

        var installationName = ServiceAppDeploymentNaming.Clean(deployment.InstallationName);
        if (!ServiceAppDeploymentNaming.IsGenericInstallationName(installationName))
        {
            var expected = installationName + ".exe";
            var match = executables.FirstOrDefault(
                path => string.Equals(Path.GetFileName(path), expected, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                return match;
            }
        }

        throw new InvalidOperationException(
            $"Service app artifact '{deployment.ArtifactId}' contains more than one root executable. Set AppInstances.InstallationName to the Windows service/executable name.");
    }

    private bool IsAlreadyApplied(
        ServiceAppDeploymentDescriptor deployment,
        string targetPath,
        string serviceName,
        string targetExecutablePath)
    {
        return deployment.DeploymentState == HostDeploymentStatuses.Succeeded
            && deployment.DeployedArtifactId == deployment.ArtifactId
            && string.Equals(deployment.DeployedSourceLocalPath, deployment.SourceLocalPath, StringComparison.OrdinalIgnoreCase)
            && string.Equals(deployment.DeployedTargetPath, targetPath, StringComparison.OrdinalIgnoreCase)
            && string.Equals(deployment.DeployedRuntimeName, serviceName, StringComparison.OrdinalIgnoreCase)
            && ArtifactHash.MatchesDeployedContent(deployment.ContentSha256, deployment.DeployedContentSha256)
            && Directory.Exists(targetPath)
            && File.Exists(targetExecutablePath)
            && _serviceControl.GetServiceState(serviceName) is not null;
    }

    /// <summary>
    /// Returns why the old directory must not be deleted, or <c>null</c> when it is
    /// provably a previous deployment of this same app instance.
    /// </summary>
    /// <remarks>
    /// The name-based checks upstream establish that no *other* app instance claims this
    /// name or path. This one establishes the positive case: the directory contains the
    /// executable this app instance deploys. A folder holding somebody else's binaries is
    /// not our old deployment however plausibly its name resolved, and refusing to delete
    /// it costs a stale folder and a log line -- the opposite mistake costs a live
    /// installation (R7-D4).
    /// </remarks>
    private string? DescribeRenameCleanupDirectoryObjection(RenameCleanupEvaluation renameCleanup)
    {
        var oldTargetPath = renameCleanup.OldTargetPath;
        if (string.IsNullOrWhiteSpace(oldTargetPath) || !Directory.Exists(oldTargetPath))
        {
            // Nothing to delete; the service removal below still runs.
            return null;
        }

        string[] executables;
        try
        {
            executables = Directory.GetFiles(oldTargetPath, "*.exe", SearchOption.TopDirectoryOnly);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"The old directory '{oldTargetPath}' could not be inspected ({ex.GetType().Name}), so its ownership is unproven.";
        }

        if (executables.Length == 0)
        {
            // An empty or content-only folder carries no evidence either way, and deleting
            // it cannot destroy a running installation.
            return null;
        }

        var expected = renameCleanup.ExpectedExecutableFileName;
        if (string.IsNullOrWhiteSpace(expected))
        {
            return $"The old directory '{oldTargetPath}' holds executables but this deployment resolved no executable name to match them against.";
        }

        var matches = executables.Any(
            path => string.Equals(Path.GetFileName(path), expected, StringComparison.OrdinalIgnoreCase));

        return matches
            ? null
            : $"The old directory '{oldTargetPath}' holds executables but not '{expected}', so it is another application's directory.";
    }

    /// <summary>
    /// Copies the entries an ordinary upgrade preserves (local settings, logs, App_Data) from
    /// the directory a renamed service app leaves to the one it moves to. Returns a warning
    /// naming what was not copied, or <c>null</c> when the old directory holds nothing unique.
    /// </summary>
    /// <remarks>
    /// Never overwrites a file in the new directory and never follows a reparse point. A
    /// failure is reported instead of thrown: the old service is already removed, so the
    /// deployment has to continue.
    /// </remarks>
    private static string? CopyRuntimeLocalFiles(
        string oldDirectory,
        string newDirectory,
        IReadOnlyCollection<string> preservedEntries,
        IReadOnlySet<string> managedPaths,
        CancellationToken cancellationToken)
    {
        var notCopied = new List<string>();
        var retryUntilUtc = DateTime.UtcNow + RuntimeLocalFileCopyRetryWindow;
        try
        {
            OmpReparsePointGuard.EnsureNotReparsePoint(oldDirectory, "Renamed service app directory");

            var pending = new Stack<string>();
            pending.Push(oldDirectory);
            while (pending.TryPop(out var directory))
            {
                foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var isDirectory = entry.Attributes.HasFlag(FileAttributes.Directory);
                    var isReparsePoint = entry.Attributes.HasFlag(FileAttributes.ReparsePoint);
                    if (isDirectory && !isReparsePoint)
                    {
                        pending.Push(entry.FullName);
                    }

                    var relativePath = Path.GetRelativePath(oldDirectory, entry.FullName);
                    if (!IsPreservedEntry(relativePath, preservedEntries)
                        || OverlayReservedPaths.IsReserved(relativePath)
                        || managedPaths.Contains(AppliedOverlayFileReconciler.NormalizeRelative(relativePath)))
                    {
                        continue;
                    }

                    if (isReparsePoint
                        || !TryCopyRuntimeLocalEntry(entry, isDirectory, newDirectory, relativePath, retryUntilUtc, cancellationToken))
                    {
                        notCopied.Add(relativePath);
                    }
                }
            }
        }
        catch (Exception ex) when (IsExpectedDeploymentFailure(ex))
        {
            return $"The local files in the previous directory '{oldDirectory}' could not all be read ({ex.Message}). The directory was kept; copy the missing files to '{newDirectory}' manually.";
        }

        if (notCopied.Count == 0)
        {
            return null;
        }

        const int NamedLimit = 5;
        var named = string.Join(", ", notCopied.Take(NamedLimit));
        if (notCopied.Count > NamedLimit)
        {
            named += $" (and {notCopied.Count - NamedLimit} more)";
        }

        return $"Local files in the previous directory '{oldDirectory}' were not copied to '{newDirectory}' because they are links, are locked or already exist there with other content: {named}. The previous directory was kept.";
    }

    private static bool TryCopyRuntimeLocalEntry(
        FileSystemInfo entry,
        bool isDirectory,
        string newDirectory,
        string relativePath,
        DateTime retryUntilUtc,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            try
            {
                var target = DeploymentPath.CombineUnderRoot(newDirectory, relativePath, "Runtime-local file path");
                OmpReparsePointGuard.EnsureNoReparsePointInPath(target, newDirectory, "Runtime-local file path");
                if (isDirectory)
                {
                    Directory.CreateDirectory(target);
                    return true;
                }

                var existing = new FileInfo(target);
                if (existing.Exists)
                {
                    // File.Copy keeps the last-write time, so an interrupted deployment that
                    // is repeated recognizes its own copies.
                    var source = new FileInfo(entry.FullName);
                    return existing.Length == source.Length
                        && existing.LastWriteTimeUtc == source.LastWriteTimeUtc;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(entry.FullName, target, overwrite: false);
                return true;
            }
            catch (Exception ex) when (DateTime.UtcNow < retryUntilUtc && ex is IOException or UnauthorizedAccessException)
            {
                // The process of a service that just stopped can hold its files a moment longer.
                if (cancellationToken.WaitHandle.WaitOne(RuntimeLocalFileCopyRetryDelay))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }
            }
            catch (Exception ex) when (IsExpectedDeploymentFailure(ex))
            {
                return false;
            }
        }
    }

    // Must match what ArtifactDirectoryMirror leaves alone in a deployment target.
    private static bool IsPreservedEntry(string relativePath, IReadOnlyCollection<string> preservedEntries)
    {
        var normalized = relativePath.Replace('\\', '/').Trim('/');
        var firstSegment = normalized.Split('/')[0];
        var fileName = Path.GetFileName(normalized);
        foreach (var entry in preservedEntries)
        {
            if (string.IsNullOrWhiteSpace(entry))
            {
                continue;
            }

            var pattern = entry.Replace('\\', '/').Trim('/');
            if (pattern.EndsWith("/*", StringComparison.Ordinal))
            {
                pattern = pattern[..^2];
            }

            if (string.Equals(firstSegment, pattern, StringComparison.OrdinalIgnoreCase)
                || string.Equals(normalized, pattern, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            var wildcardParts = pattern.Split('*', 2);
            if (wildcardParts.Length == 2
                && fileName.StartsWith(wildcardParts[0], StringComparison.OrdinalIgnoreCase)
                && fileName.EndsWith(wildcardParts[1], StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Moves the directory a renamed service app has left to the maintenance quarantine, or
    /// deletes it when the quarantine is switched off. Returns a warning when the directory
    /// is still there: the renamed app already runs, so housekeeping must not fail it.
    /// </summary>
    /// <remarks>
    /// Whether the directory may be removed at all is decided by the caller: rename evaluation
    /// plus the directory-ownership objection.
    /// </remarks>
    private string? RetireRenamedDirectory(
        HostAgentSettings settings,
        ServiceAppDeploymentDescriptor deployment,
        string oldDirectory,
        string newServiceName,
        CancellationToken cancellationToken)
    {
        if (!Directory.Exists(oldDirectory))
        {
            return null;
        }

        string failure;
        try
        {
            if (!settings.MaintenanceQuarantine.IsEnabled)
            {
                DirectoryDeletion.DeleteWithRetry(oldDirectory, cancellationToken);
                _logger.LogInformation(
                    "Deleted the previous directory of a renamed service app. AppInstanceId={AppInstanceId}, OldTargetPath={OldTargetPath}",
                    deployment.AppInstanceId,
                    oldDirectory);
                return null;
            }

            var quarantineRoot = MaintenanceQuarantine.ResolveRootFor(settings, oldDirectory)
                ?? MaintenanceQuarantine.ResolveRoot(settings);
            if (quarantineRoot is null)
            {
                failure = "No maintenance quarantine root could be resolved.";
            }
            else if (MaintenanceQuarantine.TryMoveToQuarantine(
                quarantineRoot,
                oldDirectory,
                maintenanceFindingId: 0,
                $"Service app instance {deployment.AppInstanceId:D} was renamed to '{newServiceName}'",
                DateTime.UtcNow,
                cancellationToken,
                out var destination,
                out var refusal,
                out _))
            {
                _logger.LogInformation(
                    "Moved the previous directory of a renamed service app to the maintenance quarantine. AppInstanceId={AppInstanceId}, OldTargetPath={OldTargetPath}, QuarantinePath={QuarantinePath}",
                    deployment.AppInstanceId,
                    oldDirectory,
                    destination);
                return null;
            }
            else
            {
                failure = refusal;
            }
        }
        catch (Exception ex) when (IsExpectedDeploymentFailure(ex))
        {
            failure = ex.Message;
        }

        _logger.LogWarning(
            "The previous directory of a renamed service app could not be removed and was left in place. AppInstanceId={AppInstanceId}, OldTargetPath={OldTargetPath}, Reason={Reason}",
            deployment.AppInstanceId,
            oldDirectory,
            failure);
        return $"The previous directory '{oldDirectory}' of the renamed service app could not be removed and was left in place: {failure}";
    }

    private void EnsureWindowsService(
        HostAgentSettings settings,
        ServiceAppDeploymentDescriptor deployment,
        string serviceName,
        string executablePath)
    {
        if (!File.Exists(executablePath))
        {
            throw new FileNotFoundException($"Service executable was not found after deployment: '{executablePath}'.", executablePath);
        }

        var displayName = ResolveServiceDisplayName(deployment, serviceName);
        var description = string.IsNullOrWhiteSpace(deployment.Description)
            ? $"OMP service app instance {deployment.AppInstanceKey}."
            : deployment.Description.Trim();

        _serviceControl.EnsureServiceConfigured(
            serviceName, executablePath, displayName, description, settings.UseDelayedAutoStartForCustomAccounts);
    }

    private static string ResolveServiceDisplayName(ServiceAppDeploymentDescriptor deployment, string serviceName)
    {
        var displayName = string.IsNullOrWhiteSpace(deployment.DisplayName)
            ? serviceName
            : deployment.DisplayName.Trim();

        return displayName.StartsWith("OMP", StringComparison.OrdinalIgnoreCase)
            ? displayName
            : $"OMP {displayName}";
    }

    /// <summary>
    /// True when <see cref="EnsureServiceIdentity"/> would change the service logon
    /// account on this cycle: a configured desired identity with the password it needs, an
    /// existing service whose account differs, and an automation mode that allows the repair.
    /// </summary>
    private bool IdentityRepairWouldApply(
        HostAgentSettings settings,
        ServiceAppDeploymentDescriptor deployment,
        string serviceName,
        ServiceAppIdentityResolution desiredIdentity)
    {
        if (!desiredIdentity.IsConfigured || LacksRequiredPassword(desiredIdentity))
        {
            return false;
        }

        var actualIdentity = _serviceControl.GetServiceStartName(serviceName);
        if (actualIdentity is null || AccountsEqual(actualIdentity, desiredIdentity.UserName))
        {
            return false;
        }

        var automationMode = NormalizeAutomationMode(settings.CredentialStore.AutomationMode);
        return string.Equals(automationMode, HostAgentCredentialAutomationModes.Full, StringComparison.OrdinalIgnoreCase)
            || (string.Equals(automationMode, HostAgentCredentialAutomationModes.PortalAdminApproved, StringComparison.OrdinalIgnoreCase)
                && deployment.IdentityRepairRequestedUtc.HasValue);
    }

    // Synchronous on purpose: every step is a blocking SCM call. It used to be declared async
    // with nothing to await, and its token was never observed, so a shutdown arriving mid-cycle
    // could still rewrite a service logon account.
    //
    // keepsCurrentAccountOnFailure must be false for a service that has not run yet: it is
    // registered as LocalSystem and must not be started with more rights than configured. A
    // service under any other account has had an account applied and always keeps it.
    private ServiceIdentityCheckResult EnsureServiceIdentity(
        HostAgentSettings settings,
        ServiceAppDeploymentDescriptor deployment,
        string serviceName,
        ServiceAppIdentityResolution desiredIdentity,
        bool keepsCurrentAccountOnFailure,
        CancellationToken cancellationToken)
    {
        var automationMode = NormalizeAutomationMode(settings.CredentialStore.AutomationMode);
        if (!desiredIdentity.IsConfigured)
        {
            return new ServiceIdentityCheckResult(
                automationMode,
                null,
                _serviceControl.GetServiceStartName(serviceName),
                HostAppIdentityCheckStatuses.NotApplicable,
                null,
                Applied: false,
                ClearRepairRequest: false);
        }

        var actualIdentity = _serviceControl.GetServiceStartName(serviceName);
        if (actualIdentity is null)
        {
            return new ServiceIdentityCheckResult(
                automationMode,
                desiredIdentity.UserName,
                null,
                HostAppIdentityCheckStatuses.NotApplicable,
                null,
                Applied: false,
                ClearRepairRequest: false);
        }

        if (AccountsEqual(actualIdentity, desiredIdentity.UserName))
        {
            _logger.LogDebug(
                "Service app identity comparison is compliant. AppInstanceId={AppInstanceId}, ServiceName={ServiceName}, IdentitySource={IdentitySource}, DesiredIdentity={DesiredIdentity}, ActualIdentity={ActualIdentity}, AutomationMode={AutomationMode}",
                deployment.AppInstanceId,
                serviceName,
                desiredIdentity.Source,
                NormalizeAccountForAudit(desiredIdentity.UserName),
                NormalizeAccountForAudit(actualIdentity),
                automationMode);

            return new ServiceIdentityCheckResult(
                automationMode,
                desiredIdentity.UserName,
                actualIdentity,
                HostAppIdentityCheckStatuses.Compliant,
                null,
                Applied: false,
                ClearRepairRequest: true);
        }

        var canApply = string.Equals(automationMode, HostAgentCredentialAutomationModes.Full, StringComparison.OrdinalIgnoreCase)
            || (string.Equals(automationMode, HostAgentCredentialAutomationModes.PortalAdminApproved, StringComparison.OrdinalIgnoreCase)
                && deployment.IdentityRepairRequestedUtc.HasValue);
        _logger.LogInformation(
            "Service app identity mismatch detected. AppInstanceId={AppInstanceId}, ServiceName={ServiceName}, IdentitySource={IdentitySource}, DesiredIdentity={DesiredIdentity}, ActualIdentity={ActualIdentity}, AutomationMode={AutomationMode}, RepairRequested={RepairRequested}, WillApply={WillApply}",
            deployment.AppInstanceId,
            serviceName,
            desiredIdentity.Source,
            NormalizeAccountForAudit(desiredIdentity.UserName),
            NormalizeAccountForAudit(actualIdentity),
            automationMode,
            deployment.IdentityRepairRequestedUtc.HasValue,
            canApply);

        if (canApply)
        {
            if (!OperatingSystem.IsWindows())
            {
                throw new InvalidOperationException("Service app identity repair requires Windows service management.");
            }

            cancellationToken.ThrowIfCancellationRequested();
            string updatedIdentity;
            try
            {
                updatedIdentity = ChangeServiceAccount(settings, serviceName, desiredIdentity);
            }
            catch (Exception ex) when ((keepsCurrentAccountOnFailure || !AccountsEqual(actualIdentity, "LocalSystem"))
                && IsExpectedDeploymentFailure(ex)
                && !AccountsEqual(GetServiceStartName(serviceName), desiredIdentity.UserName))
            {
                // Failing the deployment here would take the row off the already-applied fast
                // path and restart a working service every cycle until the credential is fixed.
                _logger.LogWarning(
                    ex,
                    "Service app identity repair failed; the service keeps its current account. AppInstanceId={AppInstanceId}, ServiceName={ServiceName}, DesiredIdentity={DesiredIdentity}, ActualIdentity={ActualIdentity}",
                    deployment.AppInstanceId,
                    serviceName,
                    NormalizeAccountForAudit(desiredIdentity.UserName),
                    NormalizeAccountForAudit(actualIdentity));

                return new ServiceIdentityCheckResult(
                    automationMode,
                    desiredIdentity.UserName,
                    actualIdentity,
                    HostAppIdentityCheckStatuses.ManualActionRequired,
                    $"{ex.Message} The service keeps its current account '{actualIdentity}' until the configured service identity is corrected.",
                    Applied: false,
                    ClearRepairRequest: false);
            }

            if (IsServiceRunning(serviceName))
            {
                StopServiceIfRunning(serviceName, settings.ServiceAppStopTimeoutSeconds);
                StartServiceIfStopped(serviceName, settings.ServiceAppStartTimeoutSeconds);
            }

            _logger.LogInformation(
                "Service app identity repair applied. AppInstanceId={AppInstanceId}, ServiceName={ServiceName}, IdentitySource={IdentitySource}, DesiredIdentity={DesiredIdentity}, ActualIdentity={ActualIdentity}, AutomationMode={AutomationMode}",
                deployment.AppInstanceId,
                serviceName,
                desiredIdentity.Source,
                NormalizeAccountForAudit(desiredIdentity.UserName),
                NormalizeAccountForAudit(updatedIdentity),
                automationMode);

            return new ServiceIdentityCheckResult(
                automationMode,
                desiredIdentity.UserName,
                updatedIdentity,
                HostAppIdentityCheckStatuses.Compliant,
                null,
                Applied: true,
                ClearRepairRequest: true);
        }

        if (string.Equals(automationMode, HostAgentCredentialAutomationModes.PortalAdminApproved, StringComparison.OrdinalIgnoreCase))
        {
            var status = deployment.IdentityRepairRequestedUtc.HasValue
                ? HostAppIdentityCheckStatuses.RepairRequested
                : HostAppIdentityCheckStatuses.WaitingForPortalAdminApproval;
            var message = deployment.IdentityRepairRequestedUtc.HasValue
                ? $"Windows service '{serviceName}' is waiting for HostAgent to apply the PortalAdmin-approved service identity repair."
                : $"Windows service '{serviceName}' runs as '{actualIdentity}', but desired identity is '{desiredIdentity.UserName}'. PortalAdmin approval is required before HostAgent changes the service account.";
            return new ServiceIdentityCheckResult(
                automationMode,
                desiredIdentity.UserName,
                actualIdentity,
                status,
                message,
                Applied: false,
                ClearRepairRequest: false);
        }

        return new ServiceIdentityCheckResult(
            automationMode,
            desiredIdentity.UserName,
            actualIdentity,
            HostAppIdentityCheckStatuses.ManualActionRequired,
            $"Windows service '{serviceName}' runs as '{actualIdentity}', but desired identity is '{desiredIdentity.UserName}'. Credential automation is disabled; manually configure the Windows service logon account and restart the service.",
            Applied: false,
            ClearRepairRequest: false);
    }

    private async Task<ServiceAppIdentityResolution> ResolveServiceAppIdentityAsync(
        HostAgentSettings settings,
        ServiceAppDeploymentDescriptor deployment,
        string serviceName,
        CancellationToken cancellationToken)
    {
        var configuredOverride = ResolveServiceAppIdentityOverrideKeys(deployment, serviceName)
            .Select(key => TryGetServiceAppIdentityOverride(settings, key, out var identity)
                ? identity
                : null)
            .FirstOrDefault(identity => identity is not null && HasConfiguredServiceAppIdentity(identity));
        if (configuredOverride is not null)
        {
            var resolvedOverride = await ResolveStoredServiceAppPasswordAsync(
                configuredOverride,
                "Override",
                cancellationToken);
            LogServiceIdentityResolution(deployment, serviceName, resolvedOverride);
            return resolvedOverride;
        }

        var usesSelfUpgradeAccount = UsesSelfUpgradeAccount(settings);
        var usesSelfUpgradeFallback = usesSelfUpgradeAccount
            && ((string.IsNullOrWhiteSpace(settings.ServiceAppUserName)
                    && !string.IsNullOrWhiteSpace(settings.SelfUpgrade.ServiceAccountName))
                || (string.IsNullOrWhiteSpace(settings.ServiceAppPassword)
                    && !string.IsNullOrWhiteSpace(settings.SelfUpgrade.ServiceAccountPassword))
                || (string.IsNullOrWhiteSpace(settings.ServiceAppPasswordCredentialKey)
                    && !string.IsNullOrWhiteSpace(settings.SelfUpgrade.ServiceAccountPasswordCredentialKey)));
        var defaultIdentity = new HostAgentServiceAppIdentitySettings
        {
            UserName = string.IsNullOrWhiteSpace(settings.ServiceAppUserName)
                ? settings.SelfUpgrade.ServiceAccountName
                : settings.ServiceAppUserName,
            Password = usesSelfUpgradeAccount && string.IsNullOrWhiteSpace(settings.ServiceAppPassword)
                ? settings.SelfUpgrade.ServiceAccountPassword
                : settings.ServiceAppPassword,
            PasswordCredentialKey = usesSelfUpgradeAccount && string.IsNullOrWhiteSpace(settings.ServiceAppPasswordCredentialKey)
                ? settings.SelfUpgrade.ServiceAccountPasswordCredentialKey
                : settings.ServiceAppPasswordCredentialKey
        };

        var resolvedDefault = await ResolveStoredServiceAppPasswordAsync(
            defaultIdentity,
            usesSelfUpgradeFallback ? "SelfUpgradeFallback" : "ServiceAppDefault",
            cancellationToken);
        LogServiceIdentityResolution(deployment, serviceName, resolvedDefault);
        return resolvedDefault;
    }

    private async Task<ServiceAppIdentityResolution> ResolveStoredServiceAppPasswordAsync(
        HostAgentServiceAppIdentitySettings identity,
        string source,
        CancellationToken cancellationToken)
    {
        var userName = identity.UserName;
        var password = identity.Password;
        if (!string.IsNullOrWhiteSpace(identity.PasswordCredentialKey))
        {
            HostAgentPlainTextCredential? credential;
            try
            {
                credential = await _credentialStore.TryReadCredentialAsync(identity.PasswordCredentialKey, cancellationToken);
            }
            catch (Exception ex) when (ex is CryptographicException or FormatException or ArgumentException or JsonException)
            {
                throw new InvalidOperationException(
                    $"Service app credential '{identity.PasswordCredentialKey}' ({source}) could not be read or decrypted from the HostAgent credential store. Store it again on this host with an account and protection scope the HostAgent service can decrypt.",
                    ex);
            }

            if (credential is null)
            {
                // A configured key that does not resolve is a broken configuration, the same
                // as for IIS app pools and the self-upgrade account. Falling back to the
                // legacy clear-text Password here silently deployed under whatever that
                // field happened to hold (B66).
                throw new InvalidOperationException(
                    $"Service app credential '{identity.PasswordCredentialKey}' ({source}) could not be resolved from HostAgent credential store.");
            }

            if (string.IsNullOrWhiteSpace(userName))
            {
                userName = credential.UserName;
            }

            password = credential.Password;
        }

        return string.IsNullOrWhiteSpace(userName)
            ? ServiceAppIdentityResolution.NotConfigured
            : new ServiceAppIdentityResolution(userName.Trim(), password, source);
    }

    private void LogServiceIdentityResolution(
        ServiceAppDeploymentDescriptor deployment,
        string serviceName,
        ServiceAppIdentityResolution resolvedIdentity)
    {
        if (!resolvedIdentity.IsConfigured)
        {
            _logger.LogDebug(
                "Service app identity is not configured. AppInstanceId={AppInstanceId}, ServiceName={ServiceName}, IdentitySource={IdentitySource}",
                deployment.AppInstanceId,
                serviceName,
                resolvedIdentity.Source);
            return;
        }

        _logger.LogInformation(
            "Service app identity resolved. AppInstanceId={AppInstanceId}, ServiceName={ServiceName}, IdentitySource={IdentitySource}, DesiredIdentity={DesiredIdentity}",
            deployment.AppInstanceId,
            serviceName,
            resolvedIdentity.Source,
            NormalizeAccountForAudit(resolvedIdentity.UserName));
    }

    private static bool HasConfiguredServiceAppIdentity(HostAgentServiceAppIdentitySettings identity)
        => !string.IsNullOrWhiteSpace(identity.UserName)
            || !string.IsNullOrWhiteSpace(identity.PasswordCredentialKey);

    private static IEnumerable<string> ResolveServiceAppIdentityOverrideKeys(
        ServiceAppDeploymentDescriptor deployment,
        string serviceName)
    {
        yield return deployment.AppInstanceKey;

        if (!string.IsNullOrWhiteSpace(deployment.InstallationName))
        {
            yield return deployment.InstallationName.Trim();
        }

        if (!string.IsNullOrWhiteSpace(deployment.TargetName))
        {
            yield return deployment.TargetName.Trim();
        }

        yield return serviceName;
    }

    private static bool TryGetServiceAppIdentityOverride(
        HostAgentSettings settings,
        string key,
        out HostAgentServiceAppIdentitySettings identity)
    {
        var overrides = settings.ServiceAppIdentityOverrides;
        if (overrides is not { Count: > 0 } || string.IsNullOrWhiteSpace(key))
        {
            identity = new HostAgentServiceAppIdentitySettings();
            return false;
        }

        if (overrides.TryGetValue(key, out var configuredIdentity) && configuredIdentity is not null)
        {
            identity = configuredIdentity;
            return true;
        }

        var trimmedKey = key.Trim();
        var pair = overrides.FirstOrDefault(pair =>
            string.Equals(pair.Key?.Trim(), trimmedKey, StringComparison.OrdinalIgnoreCase)
            && pair.Value is not null);
        if (pair.Value is not null)
        {
            identity = pair.Value;
            return true;
        }

        identity = new HostAgentServiceAppIdentitySettings();
        return false;
    }

    /// <summary>
    /// Attaches an identity warning as a diagnostic warning, keeping the deployment state
    /// itself Succeeded so the row stays in the already-applied fast path (R7-D1).
    /// </summary>
    private static AppDeploymentResult WithIdentityWarning(AppDeploymentResult result, string? warningMessage)
        => string.IsNullOrWhiteSpace(warningMessage)
            ? result
            : result.WithDiagnosticWarning(warningMessage);

    private static AppDeploymentResult AddIdentityCheck(
        AppDeploymentResult result,
        ServiceIdentityCheckResult identityCheck)
        => result.WithIdentityCheck(
            identityCheck.AutomationMode,
            identityCheck.DesiredIdentity,
            identityCheck.ActualIdentity,
            identityCheck.Status,
            identityCheck.ClearRepairRequest);

    /// <summary>
    /// Changes the registered logon account and returns the account Windows then reports.
    /// </summary>
    /// <remarks>
    /// Does not stop the service: Windows accepts the change while it runs and applies it at
    /// the next start, so a rejected account costs no downtime.
    /// </remarks>
    [SupportedOSPlatform("windows")]
    private string ChangeServiceAccount(
        HostAgentSettings settings,
        string serviceName,
        ServiceAppIdentityResolution desiredIdentity)
    {
        if (LacksRequiredPassword(desiredIdentity))
        {
            throw new InvalidOperationException(
                $"Windows service '{serviceName}' must run as '{desiredIdentity.UserName}', but HostAgent has no stored password for that account.");
        }

        var serviceStartName = NormalizeAccountForSc(desiredIdentity.UserName);
        var serviceStartPassword = RequiresPassword(desiredIdentity.UserName)
            ? desiredIdentity.Password
            : null;
        _serviceControl.ChangeServiceStartAccount(
            serviceName, serviceStartName, serviceStartPassword, settings.UseDelayedAutoStartForCustomAccounts);

        var updatedIdentity = GetServiceStartName(serviceName);
        if (!AccountsEqual(updatedIdentity, desiredIdentity.UserName))
        {
            throw new InvalidOperationException(
                $"Windows service '{serviceName}' was configured to run as '{desiredIdentity.UserName}', but Windows still reports '{updatedIdentity}'.");
        }

        return updatedIdentity;
    }

    private bool StopServiceIfRunning(string serviceName, int timeoutSeconds)
        => _serviceControl.StopServiceIfRunning(serviceName, timeoutSeconds);

    private void StartServiceIfStopped(string serviceName, int timeoutSeconds)
        => _serviceControl.StartServiceIfStopped(serviceName, timeoutSeconds);

    private bool IsServiceRunning(string serviceName)
        => _serviceControl.IsServiceRunning(serviceName);

    private bool TryStartService(string serviceName, int timeoutSeconds, ILogger logger)
    {
        // The original deployment failure is the actionable error. Restart
        // recovery is best-effort and should not mask that primary failure.
        try
        {
            StartServiceIfStopped(serviceName, timeoutSeconds);
            return true;
        }
        catch (Exception ex) when (IsExpectedRecoveryStartFailure(ex))
        {
            logger.LogDebug(
                ex,
                "Failed to restart Windows service after deployment failure. ServiceName={ServiceName}",
                serviceName);
            return false;
        }
    }

    private async Task RecoverInterruptedDeploymentsAsync(
        string hostKey,
        HostAgentSettings settings,
        CancellationToken cancellationToken)
    {
        var candidates = await _repository.GetServiceAppDeploymentRecoveryCandidatesAsync(hostKey, cancellationToken);
        foreach (var candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!DeploymentRuntimeStopMarker.Exists(candidate.TargetPath))
            {
                continue;
            }

            try
            {
                var marker = DeploymentRuntimeStopMarker.TryRead(candidate.TargetPath);
                if (marker is null || marker.IsExpired(DateTimeOffset.UtcNow))
                {
                    DeploymentRuntimeStopMarker.Delete(candidate.TargetPath);
                    _logger.LogWarning(
                        "Deleted stale or unreadable interrupted service app deployment marker. AppInstanceId={AppInstanceId}, AppInstanceKey={AppInstanceKey}, TargetPath={TargetPath}",
                        candidate.AppInstanceId,
                        candidate.AppInstanceKey,
                        candidate.TargetPath);
                    continue;
                }

                var runtimeName = string.IsNullOrWhiteSpace(marker.RuntimeName)
                    ? candidate.RuntimeName
                    : marker.RuntimeName.Trim();
                if (string.IsNullOrWhiteSpace(runtimeName))
                {
                    _logger.LogWarning(
                        "Service app deployment recovery skipped because the interrupted deployment marker has no runtime name. AppInstanceId={AppInstanceId}, AppInstanceKey={AppInstanceKey}, TargetPath={TargetPath}",
                        candidate.AppInstanceId,
                        candidate.AppInstanceKey,
                        candidate.TargetPath);
                    continue;
                }

                StartServiceIfStopped(runtimeName, settings.ServiceAppStartTimeoutSeconds);
                DeploymentRuntimeStopMarker.Delete(candidate.TargetPath);
                _logger.LogInformation(
                    "Recovered Windows service after an interrupted service app deployment. AppInstanceId={AppInstanceId}, AppInstanceKey={AppInstanceKey}, ServiceName={ServiceName}, TargetPath={TargetPath}",
                    candidate.AppInstanceId,
                    candidate.AppInstanceKey,
                    runtimeName,
                    candidate.TargetPath);
            }
            catch (Exception ex) when (IsExpectedRecoveryStartFailure(ex))
            {
                _logger.LogWarning(
                    ex,
                    "Failed to recover Windows service after an interrupted service app deployment. AppInstanceId={AppInstanceId}, AppInstanceKey={AppInstanceKey}, RuntimeName={RuntimeName}, TargetPath={TargetPath}",
                    candidate.AppInstanceId,
                    candidate.AppInstanceKey,
                    candidate.RuntimeName,
                    candidate.TargetPath);
            }
        }
    }

    private string GetServiceStartName(string serviceName)
        => _serviceControl.GetServiceStartName(serviceName)
            ?? throw new InvalidOperationException($"Windows service '{serviceName}' was not found.");

    /// <summary>
    /// True when service apps run under the self-upgrade account: either no account is
    /// configured for them or it is the same one. Only then do the password and credential
    /// key of the self-upgrade account apply to them.
    /// </summary>
    internal static bool UsesSelfUpgradeAccount(HostAgentSettings settings)
        => string.IsNullOrWhiteSpace(settings.ServiceAppUserName)
            || (!string.IsNullOrWhiteSpace(settings.SelfUpgrade.ServiceAccountName)
                && AccountsEqual(settings.ServiceAppUserName, settings.SelfUpgrade.ServiceAccountName));

    private static bool AccountsEqual(string actual, string desired)
    {
        var desiredCandidates = NormalizeAccountCandidates(desired);
        return NormalizeAccountCandidates(actual).Any(desiredCandidates.Contains);
    }

    private static string NormalizeAccountForAudit(string value)
        => string.IsNullOrWhiteSpace(value)
            ? string.Empty
            : NormalizeAccountForComparison(value);

    private static string NormalizeAccountForComparison(string value)
    {
        var normalized = value.Trim();

        // The same spellings as ServiceStartModePolicy.IsBuiltInAccount. Windows displays
        // these accounts with a space, but the service control manager reports them without.
        switch (normalized.ToUpperInvariant())
        {
            case "LOCALSYSTEM" or ".\\LOCALSYSTEM" or "NT AUTHORITY\\SYSTEM":
                return "LocalSystem";
            case "LOCALSERVICE" or ".\\LOCALSERVICE" or "LOCAL SERVICE"
                or "NT AUTHORITY\\LOCALSERVICE" or "NT AUTHORITY\\LOCAL SERVICE":
                return "NT AUTHORITY\\LocalService";
            case "NETWORKSERVICE" or ".\\NETWORKSERVICE" or "NETWORK SERVICE"
                or "NT AUTHORITY\\NETWORKSERVICE" or "NT AUTHORITY\\NETWORK SERVICE":
                return "NT AUTHORITY\\NetworkService";
        }

        if (normalized.StartsWith(".\\", StringComparison.Ordinal))
        {
            return Environment.MachineName + "\\" + normalized[2..];
        }

        if (!normalized.Contains('\\', StringComparison.Ordinal)
            && !normalized.Contains('@', StringComparison.Ordinal))
        {
            return Environment.MachineName + "\\" + normalized;
        }

        return normalized;
    }

    private static HashSet<string> NormalizeAccountCandidates(string value)
    {
        var normalized = NormalizeAccountForComparison(value);
        var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            normalized
        };

        if (TrySplitDomainAccount(normalized, out var domain, out var accountName))
        {
            AddDomainAccountCandidates(candidates, domain, accountName);
        }
        else if (TrySplitUserPrincipalName(normalized, out accountName, out domain))
        {
            AddDomainAccountCandidates(candidates, domain, accountName);
        }

        return candidates;
    }

    private static void AddDomainAccountCandidates(HashSet<string> candidates, string domain, string accountName)
    {
        if (string.IsNullOrWhiteSpace(domain) || string.IsNullOrWhiteSpace(accountName))
        {
            return;
        }

        var trimmedDomain = domain.Trim();
        var trimmedAccount = accountName.Trim();
        candidates.Add(trimmedDomain + "\\" + trimmedAccount);
        candidates.Add(trimmedAccount + "@" + trimmedDomain);

        var shortDomain = GetShortDomainName(trimmedDomain);
        if (!shortDomain.Equals(trimmedDomain, StringComparison.OrdinalIgnoreCase))
        {
            candidates.Add(shortDomain + "\\" + trimmedAccount);
            candidates.Add(trimmedAccount + "@" + shortDomain);
        }
    }

    private static bool TrySplitDomainAccount(string value, out string domain, out string accountName)
    {
        var separatorIndex = value.IndexOf('\\', StringComparison.Ordinal);
        if (separatorIndex <= 0 || separatorIndex >= value.Length - 1)
        {
            domain = string.Empty;
            accountName = string.Empty;
            return false;
        }

        domain = value[..separatorIndex];
        accountName = value[(separatorIndex + 1)..];
        return true;
    }

    private static bool TrySplitUserPrincipalName(string value, out string accountName, out string domain)
    {
        var separatorIndex = value.IndexOf('@', StringComparison.Ordinal);
        if (separatorIndex <= 0 || separatorIndex >= value.Length - 1)
        {
            accountName = string.Empty;
            domain = string.Empty;
            return false;
        }

        accountName = value[..separatorIndex];
        domain = value[(separatorIndex + 1)..];
        return true;
    }

    private static string GetShortDomainName(string domain)
    {
        var dotIndex = domain.IndexOf('.', StringComparison.Ordinal);
        return dotIndex > 0 ? domain[..dotIndex] : domain;
    }

    private static string NormalizeAccountForSc(string value)
    {
        var normalized = NormalizeAccountForComparison(value);
        return normalized.Equals("NT AUTHORITY\\SYSTEM", StringComparison.OrdinalIgnoreCase)
            ? "LocalSystem"
            : normalized;
    }

    private static bool RequiresPassword(string userName)
        => !ServiceStartModePolicy.IsBuiltInAccount(userName);

    private static bool LacksRequiredPassword(ServiceAppIdentityResolution identity)
        => RequiresPassword(identity.UserName) && string.IsNullOrWhiteSpace(identity.Password);

    private static string NormalizeAutomationMode(string automationMode)
    {
        if (string.Equals(automationMode?.Trim(), HostAgentCredentialAutomationModes.Full, StringComparison.OrdinalIgnoreCase))
        {
            return HostAgentCredentialAutomationModes.Full;
        }

        if (string.Equals(automationMode?.Trim(), HostAgentCredentialAutomationModes.PortalAdminApproved, StringComparison.OrdinalIgnoreCase))
        {
            return HostAgentCredentialAutomationModes.PortalAdminApproved;
        }

        return HostAgentCredentialAutomationModes.Disabled;
    }

    /// <summary>
    /// Deployment faults this service records against the deployment row instead of
    /// letting them abort the whole HostAgent cycle. See <see cref="DeploymentFaults"/>
    /// for the list and the history of the copies it replaced.
    /// </summary>
    private static bool IsExpectedDeploymentFailure(Exception exception)
        => DeploymentFaults.IsRecordable(exception);

    /// <summary>
    /// Faults while restarting a service during recovery, recorded rather than allowed to
    /// abort the HostAgent cycle. Same list as deployment (R8-P4-10).
    /// </summary>
    private static bool IsExpectedRecoveryStartFailure(Exception exception)
        => DeploymentFaults.IsRecordable(exception);

    private sealed record ServiceAppIdentityResolution(string UserName, string Password, string Source)
    {
        public static ServiceAppIdentityResolution NotConfigured { get; } = new(string.Empty, string.Empty, "NotConfigured");

        public bool IsConfigured => !string.IsNullOrWhiteSpace(UserName);
    }

    private sealed record ServiceIdentityCheckResult(
        string AutomationMode,
        string? DesiredIdentity,
        string? ActualIdentity,
        string Status,
        string? WarningMessage,
        bool Applied,
        bool ClearRepairRequest);
}

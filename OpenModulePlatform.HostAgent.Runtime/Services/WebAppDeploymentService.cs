using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenModulePlatform.Artifacts;
using OpenModulePlatform.HostAgent.Runtime.Models;

namespace OpenModulePlatform.HostAgent.Runtime.Services;

public sealed class WebAppDeploymentService
{
    private const string IisSslBindingAppId = "{6E9C7F30-6D4E-4D8A-9D1E-9F086C35B508}";
    private const string SystemSecurityPermissionsAssemblyName = "System.Security.Permissions";
    private static readonly TimeSpan AppPoolStatePollDelay = TimeSpan.FromMilliseconds(250);

    private static readonly object IisAssemblyResolverLock = new();
    private static bool iisAssemblyResolverRegistered;

    private readonly IOptionsMonitor<HostAgentSettings> _settings;
    private readonly IOmpHostArtifactRepository _repository;
    private readonly HostAgentCredentialStoreService _credentialStore;
    private readonly ILogger<WebAppDeploymentService> _logger;
    private readonly Func<HostAgentSettings, WebAppDeploymentDescriptor, string?, CancellationToken, Task> _deploymentHealthCheck;
    private readonly ISqlConnectionFactory? _sqlConnections;
    private readonly Func<string, CancellationToken, Task<WebAppSqlAccessObservation>>? _sqlAccessProbe;

    private static readonly TimeSpan CancelledAppOfflineCleanupDeadline = TimeSpan.FromSeconds(10);

    // Artifacts already warned about for a replaced literal ConnectionStrings:OmpDb. The
    // replacement runs every deployment cycle; warn again for each artifact version.
    private readonly ConcurrentDictionary<(int ArtifactId, string Version), byte> _replacedOmpConnectionStringArtifacts = new();
    // The artifact version each app instance last logged a host-owned key carry-over
    // for. One entry per app instance at most: a new version replaces it.
    private readonly ConcurrentDictionary<Guid, (int ArtifactId, string Version)> _carriedHostOwnedKeyArtifacts = new();
    // The content each app instance has in place without a confirmed readiness answer.
    private readonly ConcurrentDictionary<Guid, (int ArtifactId, string SourceLocalPath, string? ContentSha256, string TargetPath, string? RuntimeName)> _unconfirmedReadiness = new();
    // The SQL-access warning last logged per runtime account. The check runs every
    // deployment cycle; log again only when the finding changes. LastWarning is
    // still stored every cycle.
    private readonly ConcurrentDictionary<string, string> _loggedSqlAccessWarnings = new(StringComparer.OrdinalIgnoreCase);

    public WebAppDeploymentService(
        IOptionsMonitor<HostAgentSettings> settings,
        IOmpHostArtifactRepository repository,
        HostAgentCredentialStoreService credentialStore,
        ILogger<WebAppDeploymentService> logger,
        Func<HostAgentSettings, WebAppDeploymentDescriptor, string?, CancellationToken, Task>? deploymentHealthCheck = null,
        ISqlConnectionFactory? sqlConnections = null,
        Func<string, CancellationToken, Task<WebAppSqlAccessObservation>>? sqlAccessProbe = null)
    {
        _settings = settings;
        _repository = repository;
        _credentialStore = credentialStore;
        _logger = logger;
        _deploymentHealthCheck = deploymentHealthCheck ?? VerifyDeploymentHealthAsync;
        _sqlConnections = sqlConnections;
        _sqlAccessProbe = sqlAccessProbe;
    }

    public async Task DeployDesiredWebAppsAsync(string hostKey, CancellationToken cancellationToken)
        => await DeployDesiredWebAppsAsync(hostKey, null, cancellationToken);

    public async Task DeployDesiredWebAppsAsync(
        string hostKey,
        IReadOnlyDictionary<string, string>? deploySetWarningsByModuleInstanceKey,
        CancellationToken cancellationToken)
        => await DeployDesiredWebAppsAsync(hostKey, deploySetWarningsByModuleInstanceKey, null, cancellationToken);

    public async Task DeployDesiredWebAppsAsync(
        string hostKey,
        IReadOnlyDictionary<string, string>? deploySetWarningsByModuleInstanceKey,
        IReadOnlySet<string>? blockedModuleInstanceKeys,
        CancellationToken cancellationToken,
        AppDeploymentLeaseCycle? deploymentCycle = null)
    {
        var settings = _settings.CurrentValue;
        if (!settings.DeployWebApps)
        {
            return;
        }

        if (!OperatingSystem.IsWindows())
        {
            throw new InvalidOperationException("Web app deployment requires Windows and IIS appcmd.exe.");
        }

        await RecoverInterruptedDeploymentsAsync(hostKey, cancellationToken);

        var deployments = await _repository.GetDesiredWebAppDeploymentsAsync(
            hostKey,
            settings.MaxArtifactsPerCycle,
            cancellationToken);

        _logger.LogInformation(
            "Resolved desired web app deployments. HostKey={HostKey}, Count={Count}",
            hostKey,
            deployments.Count);

        // A UNC data-protection key path is only required when auth cookies must be shared
        // across multiple enabled hosts; on single-host installs a local path is correct.
        var isMultiHost = deployments.Count > 0
            && await _repository.GetEnabledHostCountAsync(cancellationToken) > 1;

        await using var ownedCycle = deploymentCycle is null
            ? await AppDeploymentLeaseCycle.CreateAsync(_repository, settings, _logger, cancellationToken)
            : null;
        deploymentCycle ??= ownedCycle!;

        // SQL access is checked once per distinct runtime account per cycle: apps
        // sharing a pool share the probe result, and each app still records its
        // own warning line.
        var sqlAccessWarnings = new Dictionary<string, WebAppSqlAccessWarning?>(StringComparer.OrdinalIgnoreCase);

        foreach (var deployment in deployments)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await DeployAsync(settings, deployment, deploySetWarningsByModuleInstanceKey, blockedModuleInstanceKeys, isMultiHost, deploymentCycle, cancellationToken, sqlAccessWarnings);
        }
    }

    private async Task DeployAsync(
        HostAgentSettings settings,
        WebAppDeploymentDescriptor deployment,
        IReadOnlyDictionary<string, string>? deploySetWarningsByModuleInstanceKey,
        IReadOnlySet<string>? blockedModuleInstanceKeys,
        bool isMultiHost,
        AppDeploymentLeaseCycle deploymentCycle,
        CancellationToken cancellationToken,
        Dictionary<string, WebAppSqlAccessWarning?>? sqlAccessWarnings = null)
    {
        string? targetPath = null;
        string? runtimeName = null;
        var appPoolStopped = false;
        var stopMarkerWritten = false;
        var enteredDeployment = false;
        var deploymentHealthy = false;
        string? deploymentFailure = null;
        string? diagnosticWarning = null;
        OmpAuthValidationResult? ompAuthValidation = null;
        string? deploySetWarning = null;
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

        AppDeploymentResult WithExtractedOmpAuth(AppDeploymentResult result)
        {
            return WithDeploySetWarning(result).WithEffectiveOmpAuth(
                ompAuthValidation?.EffectiveCookieName,
                ompAuthValidation?.EffectiveApplicationName,
                ompAuthValidation?.EffectiveDataProtectionKeyPath);
        }

        try
        {
            targetPath = ResolveTargetPath(settings, deployment);
            var iisAppName = ResolveIisAppName(settings, deployment);
            var appPoolName = settings.EnsureIisSite
                ? ResolveIisAppPoolName(settings, deployment)
                : null;
            runtimeName = appPoolName ?? (UseAppCmdAppPoolControl(settings)
                ? GetIisAppPoolName(iisAppName)
                : iisAppName);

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
                    "Web app deployment skipped due to deploy-set consistency Block. AppInstanceId={AppInstanceId}, ArtifactId={ArtifactId}, ModuleInstance={ModuleInstanceKey}",
                    deployment.AppInstanceId,
                    deployment.ArtifactId,
                    deployment.ModuleInstanceKey);
                await _repository.PublishAppDeploymentResultAsync(
                    deployment,
                    AppDeploymentResult.Warning(targetPath, runtimeName, blockMessage),
                    cancellationToken);
                return;
            }

            var configuredConnectionString = _repository.GetConfiguredConnectionString();
            var configurationFiles = await _repository.GetArtifactConfigurationFilesAsync(
                deployment.ArtifactId,
                deployment.HostKey,
                cancellationToken);
            // The effective declaration supplies the continuity gate only.
            var retiredKeysFile = configurationFiles.SingleOrDefault(file => CanonicalRelativePath.AreEqual(
                file.RelativePath, ConfigurationContinuityGate.RetiredKeysRelativePath));
            if (retiredKeysFile is not null)
            {
                configurationFiles = configurationFiles.Where(file => file != retiredKeysFile).ToArray();
            }

            configurationFiles = ArtifactConfigurationFileWriter.WithBuiltInWebAppConfiguration(
                configurationFiles,
                deployment,
                configuredConnectionString,
                settings,
                out var replacedOmpConnectionString);

            // F6: reserved HostAgent runtime control paths can never be supplied by a
            // configuration overlay. Deny them before apply/classification so an overlay
            // cannot overwrite the deployment lease or other control state; generic user
            // App_Data files remain allowed.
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
                    "Web app deployment refused reserved overlay control paths. AppInstanceId={AppInstanceId}, ArtifactId={ArtifactId}, Paths={Paths}",
                    deployment.AppInstanceId,
                    deployment.ArtifactId,
                    string.Join(", ", reservedFiles.Select(static file => file.RelativePath)));
                diagnosticWarning = string.IsNullOrWhiteSpace(diagnosticWarning)
                    ? reservedWarning
                    : diagnosticWarning + Environment.NewLine + reservedWarning;
            }
            if (replacedOmpConnectionString
                && _replacedOmpConnectionStringArtifacts.TryAdd((deployment.ArtifactId, deployment.Version), 0))
            {
                // Never log the value: it is a connection string and may carry credentials.
                _logger.LogWarning(
                    "Web app artifact configuration set ConnectionStrings:OmpDb to a value other than the live OMP connection; the live connection was written instead. Package the artifact with the Omp.Json.ConnectionStrings.OmpDb placeholder instead. AppInstanceId={AppInstanceId}, ArtifactId={ArtifactId}, Version={Version}",
                    deployment.AppInstanceId,
                    deployment.ArtifactId,
                    deployment.Version);
            }
            var configurationVariables = ArtifactConfigurationFileWriter.CreateVariables(
                deployment,
                configuredConnectionString,
                settings);

            var hostDataProtectionKeyPath = ArtifactConfigurationFileWriter.ResolveWebAppDataProtectionKeyPath(settings);
            ompAuthValidation = ValidateOmpAuthConfiguration(configurationFiles, configurationVariables, hostDataProtectionKeyPath, isMultiHost);
            foreach (var warning in ompAuthValidation.Warnings)
            {
                _logger.LogWarning(
                    "OmpAuth configuration warning for web app deployment. AppInstanceId={AppInstanceId}, ArtifactId={ArtifactId}, Warning={Warning}",
                    deployment.AppInstanceId,
                    deployment.ArtifactId,
                    warning.Message);
            }

            diagnosticWarning = ompAuthValidation.Warnings.Count > 0
                ? CombineWarnings(diagnosticWarning, string.Join(Environment.NewLine, ompAuthValidation.Warnings.Select(warning => warning.ToStoredString())))
                : diagnosticWarning;

            var requiredRootSections = await _repository.GetRequiredConfigRootSectionsAsync(
                deployment.ArtifactId,
                cancellationToken);
            var missingRequiredSectionsWarning = RequiredConfigSectionsValidator.Validate(
                configurationFiles,
                requiredRootSections);
            if (!string.IsNullOrWhiteSpace(missingRequiredSectionsWarning))
            {
                _logger.LogWarning(
                    "Required config section warning for web app deployment. AppInstanceId={AppInstanceId}, ArtifactId={ArtifactId}, Warning={Warning}",
                    deployment.AppInstanceId,
                    deployment.ArtifactId,
                    missingRequiredSectionsWarning);

                diagnosticWarning = string.IsNullOrWhiteSpace(diagnosticWarning)
                    ? missingRequiredSectionsWarning
                    : diagnosticWarning + Environment.NewLine + missingRequiredSectionsWarning;
            }

            // ADR 0006: an enabled overlay that matches every selector except its
            // artifactVersion minimum did not apply. Surface it as a diagnostic
            // warning so the fallback to artifact-owned configuration is visible.
            var versionSkippedOverlays = await _repository.GetVersionSkippedConfigOverlaysAsync(
                deployment.ArtifactId,
                deployment.HostKey,
                cancellationToken);
            foreach (var skipWarning in versionSkippedOverlays.Select(skip => skip.ToDiagnosticWarning(deployment.Version)))
            {
                _logger.LogWarning(
                    "Config overlay skipped by artifact version minimum for web app deployment. AppInstanceId={AppInstanceId}, ArtifactId={ArtifactId}, Warning={Warning}",
                    deployment.AppInstanceId,
                    deployment.ArtifactId,
                    skipWarning);

                diagnosticWarning = string.IsNullOrWhiteSpace(diagnosticWarning)
                    ? skipWarning
                    : diagnosticWarning + Environment.NewLine + skipWarning;
            }

            // Host-owned keys (AllowedHosts, Logging) the new resolution leaves out keep
            // the value the host already has, so a restrictive AllowedHosts is never
            // dropped silently. Log the key names only: a value may be sensitive.
            configurationFiles = ConfigurationContinuityGate.CarryOverHostOwnedKeys(
                targetPath,
                configurationFiles,
                out var carriedHostOwnedKeys);
            var carriedArtifact = (deployment.ArtifactId, deployment.Version);
            if (carriedHostOwnedKeys.Count == 0)
            {
                _carriedHostOwnedKeyArtifacts.TryRemove(deployment.AppInstanceId, out _);
            }
            else if (!_carriedHostOwnedKeyArtifacts.TryGetValue(deployment.AppInstanceId, out var loggedArtifact)
                     || loggedArtifact != carriedArtifact)
            {
                _carriedHostOwnedKeyArtifacts[deployment.AppInstanceId] = carriedArtifact;
                _logger.LogInformation(
                    "Web app artifact configuration leaves out host-owned keys the deployed appsettings.json has; the deployed values were carried over. AppInstanceId={AppInstanceId}, ArtifactId={ArtifactId}, Version={Version}, Keys={Keys}",
                    deployment.AppInstanceId,
                    deployment.ArtifactId,
                    deployment.Version,
                    string.Join(", ", carriedHostOwnedKeys));
            }

            // Continuity gate: a previous successful deploy that provably had
            // more configuration (file or whole sections) must not be replaced
            // by a resolution that silently falls back to the built-in default.
            // Fail loudly and leave the currently deployed version untouched.
            var continuityViolation = ConfigurationContinuityGate.EvaluateViolation(
                targetPath,
                configurationFiles,
                configurationVariables,
                retiredKeysFile);
            if (continuityViolation is not null)
            {
                deploymentFailure = continuityViolation;
                _logger.LogWarning(
                    "Web app deployment failed the configuration continuity gate. AppInstanceId={AppInstanceId}, ArtifactId={ArtifactId}, Violation={Violation}",
                    deployment.AppInstanceId,
                    deployment.ArtifactId,
                    continuityViolation);

                await _repository.PublishAppDeploymentResultAsync(
                    deployment,
                    WithDeploySetWarning(
                        AppDeploymentResult.Failed(targetPath, runtimeName, continuityViolation)),
                    cancellationToken);
                return;
            }

            // Overlay-owned whole files the overlay no longer supplies are the one class of
            // content the fast path below leaves behind: AreApplied only looks at desired files,
            // so a removed overlay file persisted forever. Resolve the desired set and plan any
            // reconciliation before the fast path so the decision is made on the same cycle.
            var overlayStateRoot = settings.LocalArtifactCacheRoot;
            var payload = AppliedOverlayFileReconciler.EnumeratePayloadPaths(deployment.SourceLocalPath);
            var desiredOverlayFiles = AppliedOverlayFileReconciler.ResolveDesiredOverlayFiles(
                configurationFiles,
                configurationVariables,
                payload.Paths);
            // Payload-overlaid files are recorded too (separately classified): ApplyAsync
            // writes overlay content over the mirrored payload copy, so without a record a
            // later overlay removal could not prove the on-disk bytes are the overlay's and
            // restore the payload bytes (F1). They are planned as restores, never removals.
            var desiredPayloadOverlaidFiles = AppliedOverlayFileReconciler.ResolveDesiredPayloadOverlaidFiles(
                configurationFiles,
                configurationVariables,
                payload.Paths);
            var desiredInventoryFiles = desiredOverlayFiles.Concat(desiredPayloadOverlaidFiles).ToList();
            var overlayRemovalPlan = AppliedOverlayFileReconciler.Plan(
                overlayStateRoot,
                targetPath,
                deployment,
                desiredInventoryFiles,
                payload,
                configurationFiles);
            var overlayRemovalWarning = overlayRemovalPlan.Warning;

            var alreadyApplied = IsAlreadyApplied(settings, deployment, targetPath, iisAppName, runtimeName)
                && ArtifactConfigurationFileWriter.AreApplied(targetPath, configurationFiles, configurationVariables);

            if (alreadyApplied && !overlayRemovalPlan.HasRemovals && !overlayRemovalPlan.HasRestores)
            {
                if (overlayRemovalWarning is null && overlayRemovalPlan.ShouldRefreshInventory)
                {
                    overlayRemovalWarning = AppliedOverlayFileReconciler.TryWriteInventory(overlayStateRoot, targetPath, deployment, desiredInventoryFiles);
                }

                diagnosticWarning = CombineWarnings(
                    diagnosticWarning,
                    await GetSqlAccessWarningLineAsync(settings, deployment, appPoolName, sqlAccessWarnings, cancellationToken));

                await _repository.PublishAppDeploymentResultAsync(
                    deployment,
                    WithExtractedOmpAuth(
                        AppDeploymentResult.Succeeded(targetPath, runtimeName, applied: false)
                            .WithDiagnosticWarning(CombineWarnings(diagnosticWarning, overlayRemovalWarning))),
                    cancellationToken);
                return;
            }

            var lockStatus = DeploymentLockFile.ReadStatus(targetPath, DateTimeOffset.UtcNow);
            if (lockStatus.IsLocked)
            {
                var message = lockStatus.ToDeploymentSkippedMessage("Web app");
                _logger.LogInformation(
                    "Web app deployment skipped because a deployment lock is active. AppInstanceId={AppInstanceId}, ArtifactId={ArtifactId}, Version={Version}, LockPath={LockPath}",
                    deployment.AppInstanceId,
                    deployment.ArtifactId,
                    deployment.Version,
                    lockStatus.Path);

                await _repository.PublishAppDeploymentResultAsync(
                    deployment,
                    WithExtractedOmpAuth(AppDeploymentResult.Warning(targetPath, runtimeName, message)),
                    cancellationToken);
                return;
            }

            if (!await deploymentCycle.EnterAsync(deployment.HostId,
                string.IsNullOrWhiteSpace(deployment.AppKey) ? deployment.ModuleInstanceKey : deployment.AppKey, cancellationToken))
            {
                await _repository.PublishAppDeploymentResultAsync(deployment,
                    WithExtractedOmpAuth(AppDeploymentResult.Warning(targetPath, runtimeName, deploymentCycle.WaitingMessage!)
                        .WithDiagnosticWarning(deploymentCycle.WaitingMessage)), cancellationToken);
                return;
            }
            enteredDeployment = true;

            var deploymentLock = await HostAgentDeploymentLockLease.TryAcquireAsync(
                targetPath,
                deployment.AppInstanceKey,
                $"HostAgent {deployment.HostKey}",
                "HostAgent web app deployment is running.",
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
                var message = activeLock.ToDeploymentSkippedMessage("Web app");
                _logger.LogInformation(
                    "Web app deployment skipped because a deployment lock became active before HostAgent acquired its deployment lease. AppInstanceId={AppInstanceId}, ArtifactId={ArtifactId}, Version={Version}, LockPath={LockPath}",
                    deployment.AppInstanceId,
                    deployment.ArtifactId,
                    deployment.Version,
                    activeLock.Path);

                await _repository.PublishAppDeploymentResultAsync(
                    deployment,
                    WithExtractedOmpAuth(AppDeploymentResult.Warning(targetPath, runtimeName, message)),
                    cancellationToken);
                return;
            }

            await using var deploymentLockLease = deploymentLock.Lease!;

            // When only readiness was missing last cycle, probe the running app once more
            // instead of taking it offline again, which would restart the slow start. The
            // entry is spent here, so an app that stays unready is redeployed, and thereby
            // restarted, on the cycle after.
            var deployedContent = (deployment.ArtifactId, deployment.SourceLocalPath, deployment.ContentSha256, targetPath, runtimeName);
            var confirmReadinessOnly = _unconfirmedReadiness.TryRemove(deployment.AppInstanceId, out var unconfirmedContent)
                && unconfirmedContent == deployedContent
                && deploymentCycle.IsCoordinated
                && !alreadyApplied
                && deployment.DeploymentState != HostDeploymentStatuses.Succeeded
                && Directory.Exists(targetPath)
                && !overlayRemovalPlan.HasRemovals
                && !overlayRemovalPlan.HasRestores
                && IisApplicationIsPresentOrNotManaged(settings, iisAppName)
                && ArtifactConfigurationFileWriter.AreApplied(targetPath, configurationFiles, configurationVariables);

            // Rewriting the app pool identity can recycle the pool, so it is skipped too.
            if (settings.EnsureIisSite && !confirmReadinessOnly)
            {
                await EnsureIisApplicationAsync(settings, deployment, targetPath, iisAppName, runtimeName, cancellationToken);
            }

            await _repository.PublishAppDeploymentResultAsync(
                deployment,
                WithExtractedOmpAuth(
                    AppDeploymentResult.Running(targetPath, runtimeName)
                        .WithDiagnosticWarning(diagnosticWarning)),
                cancellationToken);

            if (alreadyApplied)
            {
                // Targeted reconciliation: only files recorded as overlay-owned whole files are
                // removed, and recorded payload files are restored to the artifact payload
                // bytes. The generic full mirror is not an owned-path proof and would delete
                // unrelated operator files, so it is deliberately not used here.
                var removal = AppliedOverlayFileReconciler.RemoveOwnedFiles(targetPath, overlayRemovalPlan, _logger);
                overlayRemovalWarning = CombineWarnings(overlayRemovalWarning, removal.Warning);
                var restoration = AppliedOverlayFileReconciler.RestorePayloadFiles(
                    targetPath, deployment.SourceLocalPath, overlayRemovalPlan, _logger);
                overlayRemovalWarning = CombineWarnings(overlayRemovalWarning, restoration.Warning);
                if (overlayRemovalWarning is null)
                {
                    overlayRemovalWarning = AppliedOverlayFileReconciler.TryWriteInventory(overlayStateRoot, targetPath, deployment, desiredInventoryFiles);
                }

                _logger.LogInformation(
                    "Web app overlay-owned files reconciled. AppInstanceId={AppInstanceId}, ArtifactId={ArtifactId}, Removed={Removed}, Restored={Restored}",
                    deployment.AppInstanceId,
                    deployment.ArtifactId,
                    removal.RemovedCount,
                    restoration.RestoredCount);
            }
            else if (confirmReadinessOnly)
            {
                await _deploymentHealthCheck(settings, deployment, runtimeName, cancellationToken);

                overlayRemovalWarning = CombineWarnings(
                    overlayRemovalWarning,
                    AppliedOverlayFileReconciler.TryWriteInventory(
                        overlayStateRoot,
                        targetPath,
                        deployment,
                        AppliedOverlayFileReconciler.ResolveInventoryForWrite(targetPath, desiredInventoryFiles, overlayRemovalPlan)));
            }
            else
            {
                if (UseAppCmdAppPoolControl(settings)
                    && settings.StopIisAppPoolForWebAppDeployment
                    && settings.StartIisAppPoolAfterWebAppDeployment
                    && !string.IsNullOrWhiteSpace(runtimeName))
                {
                    var initialAppPoolState = IisAppCmd.GetAppPoolState(runtimeName);
                    if (string.Equals(initialAppPoolState, "Started", StringComparison.OrdinalIgnoreCase))
                    {
                        DeploymentRuntimeStopMarker.Write(
                            targetPath,
                            "web-app",
                            runtimeName,
                            deployment.AppInstanceId,
                            deployment.AppInstanceKey,
                            deployment.HostKey);
                        stopMarkerWritten = true;
                    }

                    appPoolStopped = await StopAppPoolIfRunningAsync(
                        runtimeName,
                        settings.IisAppPoolStopTimeoutSeconds,
                        initialAppPoolState,
                        cancellationToken);
                    if (!appPoolStopped && stopMarkerWritten)
                    {
                        DeploymentRuntimeStopMarker.Delete(targetPath);
                        stopMarkerWritten = false;
                    }
                }

                // Full-apply cycles must honour the same plan: the generic mirror skips
                // excluded entries (appsettings.*.json, App_Data, logs), so a stale
                // overlay-owned file there would survive the mirror and, if the inventory
                // were then rewritten with only the desired set, lose its ownership record
                // forever. Remove planned files first and preserve ownership below for
                // anything left in place.
                if (overlayRemovalPlan.HasRemovals)
                {
                    var fullRemoval = AppliedOverlayFileReconciler.RemoveOwnedFiles(targetPath, overlayRemovalPlan, _logger);
                    overlayRemovalWarning = CombineWarnings(overlayRemovalWarning, fullRemoval.Warning);
                }

                // Restoring before the mirror also covers payload files under mirror
                // exclusions (App_Data, appsettings.*.json); for other paths the mirror
                // then copies the same payload bytes again.
                if (overlayRemovalPlan.HasRestores)
                {
                    var fullRestore = AppliedOverlayFileReconciler.RestorePayloadFiles(
                        targetPath, deployment.SourceLocalPath, overlayRemovalPlan, _logger);
                    overlayRemovalWarning = CombineWarnings(overlayRemovalWarning, fullRestore.Warning);
                }

                // F5: retained (modified/unsafe) files must survive the mirror's stale-entry
                // deletion exactly as the warning states. Reuse the mirror exclusion mechanism.
                var retainedPaths = AppliedOverlayFileReconciler.ResolveRetainedRelativePaths(targetPath, overlayRemovalPlan);
                await MirrorWebAppAsync(settings, deployment, targetPath, configurationFiles, configurationVariables, cancellationToken, retainedPaths);

                if (UseAppCmdAppPoolControl(settings)
                    && settings.StartIisAppPoolAfterWebAppDeployment
                    && !string.IsNullOrWhiteSpace(runtimeName))
                {
                    StartAppPoolIfStopped(runtimeName);
                    appPoolStopped = false;
                    if (stopMarkerWritten)
                    {
                        DeploymentRuntimeStopMarker.Delete(targetPath);
                        stopMarkerWritten = false;
                    }
                }

                if (deploymentCycle.IsCoordinated)
                {
                    _unconfirmedReadiness[deployment.AppInstanceId] = deployedContent;
                    await _deploymentHealthCheck(settings, deployment, runtimeName, cancellationToken);
                    _unconfirmedReadiness.TryRemove(deployment.AppInstanceId, out _);
                }

                var inventoryWriteWarning = AppliedOverlayFileReconciler.TryWriteInventory(
                    overlayStateRoot,
                    targetPath,
                    deployment,
                    AppliedOverlayFileReconciler.ResolveInventoryForWrite(targetPath, desiredInventoryFiles, overlayRemovalPlan));
                overlayRemovalWarning = CombineWarnings(overlayRemovalWarning, inventoryWriteWarning);
            }

            deploymentHealthy = true;

            diagnosticWarning = CombineWarnings(
                diagnosticWarning,
                await GetSqlAccessWarningLineAsync(settings, deployment, appPoolName, sqlAccessWarnings, cancellationToken));

            await _repository.PublishAppDeploymentResultAsync(
                deployment,
                WithExtractedOmpAuth(
                    AppDeploymentResult.Succeeded(targetPath, runtimeName, applied: true)
                        .WithDiagnosticWarning(CombineWarnings(diagnosticWarning, overlayRemovalWarning))),
                cancellationToken);

            _logger.LogInformation(
                "Web app deployed. AppInstanceId={AppInstanceId}, ArtifactId={ArtifactId}, Version={Version}, TargetPath={TargetPath}, RuntimeName={RuntimeName}",
                deployment.AppInstanceId,
                deployment.ArtifactId,
                deployment.Version,
                targetPath,
                runtimeName);
        }
        catch (Exception ex) when (IsExpectedDeploymentFailure(ex))
        {
            deploymentFailure = ex.Message;
            _logger.LogError(
                ex,
                "Web app deployment failed. AppInstanceId={AppInstanceId}, ArtifactId={ArtifactId}, Version={Version}",
                deployment.AppInstanceId,
                deployment.ArtifactId,
                deployment.Version);

            if (appPoolStopped
                && UseAppCmdAppPoolControl(settings)
                && settings.StartIisAppPoolAfterWebAppDeployment
                && !string.IsNullOrWhiteSpace(runtimeName)
                && TryStartAppPool(runtimeName, _logger)
                && stopMarkerWritten
                && !string.IsNullOrWhiteSpace(targetPath))
            {
                DeploymentRuntimeStopMarker.Delete(targetPath);
            }

            await _repository.PublishAppDeploymentResultAsync(
                deployment,
                WithExtractedOmpAuth(
                    AppDeploymentResult.Failed(targetPath, runtimeName, ex.Message)
                        .WithDiagnosticWarning(diagnosticWarning)),
                    cancellationToken);
        }
        catch (Exception ex)
        {
            deploymentFailure = ex.Message;
            throw;
        }
        finally
        {
            // Only an entered app affects the lease: a failure before entering (continuity
            // gate, provisioning) never touched the app and must not abort a host sweep.
            if (enteredDeployment)
                await deploymentCycle.CompleteAppAsync(deploymentHealthy ? null : deploymentFailure ?? "Deployment interrupted before health confirmation.");
        }
    }

    internal static async Task VerifyDeploymentHealthAsync(HostAgentSettings settings,
        WebAppDeploymentDescriptor deployment, string? runtimeName, CancellationToken ct)
    {
        var appKey = string.IsNullOrWhiteSpace(deployment.AppKey) ? deployment.ModuleInstanceKey : deployment.AppKey;
        if (settings.DeploymentHealthUrls.TryGetValue(appKey, out var url) && !string.IsNullOrWhiteSpace(url))
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
                throw new InvalidOperationException("Deployment readiness URL must be absolute.");
            await WebAppHealthMonitor.WaitForDeploymentReadinessAsync(uri,
                settings.PortalHealthCheck.TimeoutSeconds, ct);
            return;
        }
        if (settings.PortalHealthCheck.Enabled && string.Equals(deployment.RoutePath, "/", StringComparison.Ordinal))
        {
            await WebAppHealthMonitor.WaitForDeploymentReadinessAsync(WebAppHealthMonitor.BuildPortalHealthUrl(settings),
                settings.PortalHealthCheck.TimeoutSeconds, ct, hostHeader: settings.PortalHealthCheck.HostHeader);
            return;
        }
        var poolName = settings.EnsureIisSite || UseAppCmdAppPoolControl(settings)
            ? runtimeName
            : GetIisAppPoolName(ResolveIisAppName(settings, deployment));
        if (string.IsNullOrWhiteSpace(poolName)
            || !string.Equals(IisAppCmd.GetAppPoolState(poolName), "Started", StringComparison.OrdinalIgnoreCase)
            || !IisAppCmd.Run("list", "site", $"/name:{settings.IisSiteName}", "/text:state")
                .Any(line => string.Equals(line.Trim(), "Started", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Deployment health check failed: IIS application pool and site must both be Started.");
    }

    private async Task MirrorWebAppAsync(
        HostAgentSettings settings,
        WebAppDeploymentDescriptor deployment,
        string targetPath,
        IReadOnlyList<ArtifactConfigurationFileDescriptor> configurationFiles,
        IReadOnlyDictionary<string, string> configurationVariables,
        CancellationToken cancellationToken,
        IReadOnlyList<string>? additionalExcludedEntries = null)
    {
        string? appOfflinePath = null;
        try
        {
            if (settings.UseAppOfflineForWebAppDeployment)
            {
                appOfflinePath = CreateAppOfflineFile(targetPath, deployment);
                if (settings.AppOfflineShutdownDelayMilliseconds > 0)
                {
                    await Task.Delay(settings.AppOfflineShutdownDelayMilliseconds, cancellationToken);
                }
            }

            var excludedEntries = settings.WebAppDeploymentExcludedEntries;
            if (additionalExcludedEntries is { Count: > 0 })
            {
                excludedEntries = [.. excludedEntries, .. additionalExcludedEntries];
            }

            if (!string.IsNullOrWhiteSpace(appOfflinePath))
            {
                excludedEntries = [.. excludedEntries, "app_offline.htm"];
            }

            ArtifactDirectoryMirror.MirrorDirectory(
                deployment.SourceLocalPath,
                targetPath,
                excludedEntries,
                cancellationToken);

            await ArtifactConfigurationFileWriter.ApplyAsync(targetPath, configurationFiles, configurationVariables, cancellationToken);
        }
        finally
        {
            if (!string.IsNullOrWhiteSpace(appOfflinePath))
            {
                // Must also run when the deployment was cancelled: a file left here keeps the
                // app on the maintenance page until a HostAgent completes a new deployment.
                // A stopping service gets a short deadline, so that a held file cannot use up
                // the time Windows gives it to stop.
                using var cleanupDeadline = new CancellationTokenSource();
                if (cancellationToken.IsCancellationRequested)
                {
                    cleanupDeadline.CancelAfter(CancelledAppOfflineCleanupDeadline);
                }

                ArtifactDirectoryMirror.DeleteFileIfExistsWithRetry(appOfflinePath, cleanupDeadline.Token);
            }
        }
    }

    /// <summary>
    /// Whether the desired web app is already live, so this cycle can publish
    /// <c>applied: false</c> and move on.
    /// </summary>
    /// <remarks>
    /// The last condition is the one this method used to be missing. Every other check
    /// reads database columns or the file system, and none of them notices that the IIS
    /// application itself was removed -- so a deleted application served 404 forever while
    /// the Portal showed green, because the deployment that would have recreated it kept
    /// deciding it had nothing to do. The service-app sibling has always verified that its
    /// Windows service still exists, and self-healed when it did not (R7-D3).
    /// </remarks>
    private static bool IsAlreadyApplied(
        HostAgentSettings settings,
        WebAppDeploymentDescriptor deployment,
        string targetPath,
        string iisAppName,
        string? appPoolName)
    {
        return deployment.DeploymentState == HostDeploymentStatuses.Succeeded
            && deployment.DeployedArtifactId == deployment.ArtifactId
            && string.Equals(deployment.DeployedSourceLocalPath, deployment.SourceLocalPath, StringComparison.OrdinalIgnoreCase)
            && string.Equals(deployment.DeployedTargetPath, targetPath, StringComparison.OrdinalIgnoreCase)
            && string.Equals(deployment.DeployedRuntimeName ?? string.Empty, appPoolName ?? string.Empty, StringComparison.OrdinalIgnoreCase)
            && ArtifactHash.MatchesDeployedContent(deployment.ContentSha256, deployment.DeployedContentSha256)
            && Directory.Exists(targetPath)
            && IisApplicationIsPresentOrNotManaged(settings, iisAppName);
    }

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
    /// Post-deployment SQL-access check for one web app. Resolves the Windows
    /// account the application pool runs as, probes it once per distinct
    /// account per cycle (read-only), and returns the stored structured
    /// warning line, or null when access is in place or no SQL connection is
    /// configured. Detection only: a failure here never fails the deployment.
    /// </summary>
    private async Task<string?> GetSqlAccessWarningLineAsync(
        HostAgentSettings settings,
        WebAppDeploymentDescriptor deployment,
        string? appPoolName,
        Dictionary<string, WebAppSqlAccessWarning?>? cache,
        CancellationToken cancellationToken)
    {
        string? account = null;
        try
        {
            var poolName = string.IsNullOrWhiteSpace(appPoolName)
                ? ResolveIisAppPoolName(settings, deployment)
                : appPoolName.Trim();
            var identity = await ResolveIisAppPoolIdentityAsync(settings, deployment, poolName, cancellationToken);
            account = WebAppSqlAccessCheck.ResolveSqlAccountName(poolName, identity.UserName);
            if (string.IsNullOrWhiteSpace(account))
            {
                // Built-in service identities authenticate as the machine account when
                // remote, and an unknown pool leaves nothing to check: no verifiable
                // login, so record unmeasured, never ok.
                var label = string.IsNullOrWhiteSpace(identity.UserName) ? poolName : identity.UserName.Trim();
                return WebAppSqlAccessCheck.ToWarning(new WebAppSqlAccessFinding(
                    string.IsNullOrWhiteSpace(label) ? deployment.AppInstanceKey : label,
                    WebAppSqlAccessState.NotReadable,
                    $"Database access for '{label}' could not be verified: the runtime account is a built-in "
                        + "service identity or an unknown pool, so there is no checkable SQL Server login. "
                        + "Treated as unmeasured, not as ok.",
                    WebAppSqlAccessCause.IdentityNotResolved))?.ToStoredString();
            }

            if (cache is not null && cache.TryGetValue(account, out var cached))
            {
                return cached?.ToStoredString();
            }

            if (_sqlAccessProbe is null && _sqlConnections is null)
            {
                return null;
            }

            var observation = _sqlAccessProbe is not null
                ? await _sqlAccessProbe(account, cancellationToken)
                : await ProbeSqlAccessAsync(account, cancellationToken);
            var warning = WebAppSqlAccessCheck.ToWarning(WebAppSqlAccessCheck.Classify(observation));
            if (cache is not null)
            {
                cache[account] = warning;
            }

            if (warning is null)
            {
                _loggedSqlAccessWarnings.TryRemove(account, out _);
            }
            else if (IsNewSqlAccessWarning(account, warning.ToStoredString()))
            {
                _logger.LogWarning(
                    "Web app SQL database access warning. AppInstanceId={AppInstanceId}, ArtifactId={ArtifactId}, Warning={Warning}",
                    deployment.AppInstanceId,
                    deployment.ArtifactId,
                    warning.Message);
            }

            return warning?.ToStoredString();
        }
        catch (Exception ex)
        {
            // The check is advisory: a probe failure must not fail a deployment
            // that just succeeded. Record unmeasured so the gap stays visible
            // until the next cycle re-checks it.
            if (IsNewSqlAccessWarning(account ?? deployment.AppInstanceKey, $"{ex.GetType().FullName}: {ex.Message}"))
            {
                _logger.LogWarning(
                    ex,
                    "Web app SQL database access could not be verified. AppInstanceId={AppInstanceId}, ArtifactId={ArtifactId}",
                    deployment.AppInstanceId,
                    deployment.ArtifactId);
            }

            return WebAppSqlAccessCheck.ToWarning(new WebAppSqlAccessFinding(
                account ?? deployment.AppInstanceKey,
                WebAppSqlAccessState.NotReadable,
                "Database access for the web app runtime account could not be verified: the SQL probe failed. "
                    + "Treated as unmeasured, not as ok.",
                WebAppSqlAccessCause.ProbeFailed))?.ToStoredString();
        }
    }

    private bool IsNewSqlAccessWarning(string key, string warning)
    {
        if (_loggedSqlAccessWarnings.TryGetValue(key, out var logged)
            && string.Equals(logged, warning, StringComparison.Ordinal))
        {
            return false;
        }

        _loggedSqlAccessWarnings[key] = warning;
        return true;
    }

    private async Task<WebAppSqlAccessObservation> ProbeSqlAccessAsync(string account, CancellationToken cancellationToken)
    {
        await using var connection = _sqlConnections!.Create();
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(WebAppSqlAccessCheck.ProbeSql, connection);
        command.Parameters.AddWithValue("@runtime_user_name", account);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        var canSeeServerPrincipals = reader.GetInt32(0) == 1;
        var canSeeDatabasePrincipals = reader.GetInt32(2) == 1;
        return new WebAppSqlAccessObservation(
            account,
            canSeeServerPrincipals,
            canSeeServerPrincipals ? !reader.IsDBNull(1) : null,
            canSeeDatabasePrincipals,
            canSeeDatabasePrincipals ? !reader.IsDBNull(3) : null,
            reader.GetInt32(4) == 1,
            reader.GetInt32(5) == 1,
            reader.IsDBNull(6) ? null : reader.GetString(6));
    }

    /// <summary>
    /// True when IIS still hosts the application, or when this host does not manage IIS.
    /// </summary>
    /// <remarks>
    /// A failure to ask IIS answers <c>true</c>. Being unable to read the application list
    /// is not evidence that the application is gone, and treating it as such would
    /// redeploy -- stopping the app pool and rewriting the content root -- every cycle for
    /// as long as the appcmd call kept failing.
    /// </remarks>
    private static bool IisApplicationIsPresentOrNotManaged(HostAgentSettings settings, string iisAppName)
    {
        if (!settings.EnsureIisSite || string.IsNullOrWhiteSpace(iisAppName))
        {
            return true;
        }

        try
        {
            return IisApplicationExists(iisAppName);
        }
        catch (Exception ex) when (IsExpectedDeploymentFailure(ex))
        {
            return true;
        }
    }

    private sealed class OmpAuthValidationResult
    {
        public IReadOnlyList<OmpAuthConfigurationWarning> Warnings { get; init; } = Array.Empty<OmpAuthConfigurationWarning>();
        public string? EffectiveCookieName { get; init; }
        public string? EffectiveApplicationName { get; init; }
        public string? EffectiveDataProtectionKeyPath { get; init; }
    }

    private static OmpAuthValidationResult ValidateOmpAuthConfiguration(
        IReadOnlyList<ArtifactConfigurationFileDescriptor> configurationFiles,
        IReadOnlyDictionary<string, string> configurationVariables,
        string hostDataProtectionKeyPath,
        bool isMultiHost)
    {
        var warnings = new List<OmpAuthConfigurationWarning>();
        string? effectiveCookieName = null;
        string? effectiveApplicationName = null;
        string? effectiveDataProtectionKeyPath = null;

        var appSettingsFile = configurationFiles.FirstOrDefault(file =>
            string.Equals(file.RelativePath, "appsettings.json", StringComparison.OrdinalIgnoreCase));
        if (appSettingsFile is null)
        {
            return new OmpAuthValidationResult { Warnings = warnings };
        }

        // Stored configuration may contain {{Omp.*}} tokens that are only rendered at apply
        // time. Render before comparing so token-based configs are validated by their
        // effective values instead of false-positive mismatches on the raw token text.
        var content = ArtifactConfigurationFileWriter.Render(appSettingsFile.FileContent, configurationVariables);

        JsonNode? ompAuthNode;
        try
        {
            ompAuthNode = JsonNode.Parse(content)?["OmpAuth"];
        }
        catch (JsonException)
        {
            return new OmpAuthValidationResult { Warnings = warnings };
        }

        if (ompAuthNode is null)
        {
            return new OmpAuthValidationResult { Warnings = warnings };
        }

        const string DefaultCookieName = ".OpenModulePlatform.Auth";
        const string DefaultApplicationName = "OpenModulePlatform";

        if (ompAuthNode["CookieName"] is JsonNode cookieNameNode
            && cookieNameNode.GetValueKind() == JsonValueKind.String)
        {
            var cookieName = cookieNameNode.GetValue<string>();
            effectiveCookieName = cookieName;
            if (!string.Equals(cookieName, DefaultCookieName, StringComparison.Ordinal))
            {
                warnings.Add(new OmpAuthConfigurationWarning(
                    OmpAuthConfigurationWarning.CookieNameUnexpectedValueCode,
                    [cookieName, DefaultCookieName],
                    $"OmpAuth:CookieName is '{cookieName}' but the expected OMP default is '{DefaultCookieName}'. " +
                    "Shared auth cookies may break if this value differs across OMP web apps."));
            }
        }

        if (ompAuthNode["ApplicationName"] is JsonNode applicationNameNode
            && applicationNameNode.GetValueKind() == JsonValueKind.String)
        {
            var applicationName = applicationNameNode.GetValue<string>();
            effectiveApplicationName = applicationName;
            if (!string.Equals(applicationName, DefaultApplicationName, StringComparison.Ordinal))
            {
                warnings.Add(new OmpAuthConfigurationWarning(
                    OmpAuthConfigurationWarning.ApplicationNameUnexpectedValueCode,
                    [applicationName, DefaultApplicationName],
                    $"OmpAuth:ApplicationName is '{applicationName}' but the expected OMP default is '{DefaultApplicationName}'. " +
                    "Shared auth cookies may break if this value differs across OMP web apps."));
            }
        }

        if (ompAuthNode["DataProtectionKeyPath"] is JsonNode dataProtectionKeyPathNode
            && dataProtectionKeyPathNode.GetValueKind() == JsonValueKind.String)
        {
            var dataProtectionKeyPath = dataProtectionKeyPathNode.GetValue<string>();
            effectiveDataProtectionKeyPath = dataProtectionKeyPath;
            if (!string.Equals(dataProtectionKeyPath, hostDataProtectionKeyPath, StringComparison.OrdinalIgnoreCase))
            {
                warnings.Add(new OmpAuthConfigurationWarning(
                    OmpAuthConfigurationWarning.DataProtectionKeyPathMismatchCode,
                    [dataProtectionKeyPath, hostDataProtectionKeyPath],
                    $"OmpAuth:DataProtectionKeyPath is '{dataProtectionKeyPath}' but the HostAgent expects '{hostDataProtectionKeyPath}'. " +
                    "Data protection keys must be shared across OMP web apps for auth-cookie compatibility."));
            }

            // A UNC key path is only needed to share auth cookies across multiple enabled hosts.
            // On a single-host installation a local key path is correct, so only advise then.
            if (isMultiHost
                && !string.IsNullOrWhiteSpace(dataProtectionKeyPath)
                && !dataProtectionKeyPath.StartsWith(@"\\", StringComparison.Ordinal))
            {
                warnings.Add(new OmpAuthConfigurationWarning(
                    OmpAuthConfigurationWarning.DataProtectionKeyPathNotUncPathCode,
                    [dataProtectionKeyPath],
                    $"OmpAuth:DataProtectionKeyPath '{dataProtectionKeyPath}' is not a UNC path. " +
                    "A local key path will break auth-cookie sharing in load-balanced scenarios."));
            }
        }

        return new OmpAuthValidationResult
        {
            Warnings = warnings,
            EffectiveCookieName = effectiveCookieName,
            EffectiveApplicationName = effectiveApplicationName,
            EffectiveDataProtectionKeyPath = effectiveDataProtectionKeyPath
        };
    }

    private static string ResolveIisAppName(
        HostAgentSettings settings,
        WebAppDeploymentDescriptor deployment)
    {
        var appPath = ResolveRelativeIisAppPath(deployment);
        return string.IsNullOrWhiteSpace(appPath)
            ? $"{settings.IisSiteName.Trim()}/"
            : $"{settings.IisSiteName.Trim()}/{appPath}";
    }

    private static string ResolveTargetPath(
        HostAgentSettings settings,
        WebAppDeploymentDescriptor deployment)
    {
        if (!string.IsNullOrWhiteSpace(deployment.InstallPath))
        {
            var installPath = deployment.InstallPath.Trim();
            if (Path.IsPathRooted(installPath))
            {
                return Path.GetFullPath(installPath);
            }

            // A relative InstallPath must resolve under the configured web-apps
            // root, not against the Windows service's working directory
            // (C:\Windows\System32). The bare Path.GetFullPath silently mirrored the
            // app into System32 and reported success (R5-D9). Mirror the service-app
            // rule: rooted passes through, relative combines under WebAppsRoot.
            if (string.IsNullOrWhiteSpace(settings.WebAppsRoot))
            {
                throw new InvalidOperationException(
                    $"Web app instance '{deployment.AppInstanceKey}' has a relative InstallPath ('{installPath}') but HostAgent:WebAppsRoot is not configured.");
            }

            return DeploymentPath.CombineUnderRoot(
                settings.WebAppsRoot.Trim(),
                installPath,
                $"Web app instance '{deployment.AppInstanceKey}' InstallPath");
        }

        var appPath = ResolveRelativeIisAppPath(deployment);
        if (string.IsNullOrWhiteSpace(appPath))
        {
            if (string.IsNullOrWhiteSpace(settings.PortalPhysicalPath))
            {
                throw new InvalidOperationException(
                    $"App instance '{deployment.AppInstanceKey}' has no InstallPath and maps to the IIS site root, but HostAgent:PortalPhysicalPath is not configured.");
            }

            return Path.GetFullPath(settings.PortalPhysicalPath.Trim());
        }

        if (string.IsNullOrWhiteSpace(settings.WebAppsRoot))
        {
            throw new InvalidOperationException(
                $"App instance '{deployment.AppInstanceKey}' has no InstallPath, but HostAgent:WebAppsRoot is not configured.");
        }

        var normalized = appPath.Replace('/', Path.DirectorySeparatorChar);
        if (Path.IsPathRooted(normalized) || normalized.Split(Path.DirectorySeparatorChar).Any(part => part == ".."))
        {
            throw new InvalidOperationException(
                $"App instance '{deployment.AppInstanceKey}' has an unsafe RoutePath and cannot be mapped under HostAgent:WebAppsRoot.");
        }

        var webAppsRoot = Path.GetFullPath(settings.WebAppsRoot.Trim());
        return DeploymentPath.CombineUnderRoot(
            webAppsRoot,
            normalized,
            $"App instance '{deployment.AppInstanceKey}' RoutePath");
    }

    private static string ResolveRelativeIisAppPath(WebAppDeploymentDescriptor deployment)
    {
        var route = Clean(deployment.RoutePath);
        if (!string.IsNullOrWhiteSpace(route))
        {
            if (Uri.TryCreate(route, UriKind.Absolute, out _))
            {
                throw new InvalidOperationException(
                    $"App instance '{deployment.AppInstanceKey}' has an absolute RoutePath and cannot be mapped to a local IIS application.");
            }

            return route.Trim().Trim('/', '\\').Replace('\\', '/');
        }

        var installationName = Clean(deployment.InstallationName);
        if (!string.IsNullOrWhiteSpace(installationName)
            && !installationName.Equals("portal", StringComparison.OrdinalIgnoreCase))
        {
            return installationName.Trim().Trim('/', '\\').Replace('\\', '/');
        }

        return string.Empty;
    }

    private static string? Clean(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static bool UseAppCmdAppPoolControl(HostAgentSettings settings)
        => settings.EnsureIisSite
            || (!settings.UseAppOfflineForWebAppDeployment
                && (settings.StopIisAppPoolForWebAppDeployment || settings.StartIisAppPoolAfterWebAppDeployment));

    private async Task EnsureIisApplicationAsync(
        HostAgentSettings settings,
        WebAppDeploymentDescriptor deployment,
        string targetPath,
        string iisAppName,
        string appPoolName,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(targetPath);

        var appPath = ResolveRelativeIisAppPath(deployment);
        var siteRootPath = Path.GetFullPath(settings.PortalPhysicalPath.Trim());
        Directory.CreateDirectory(siteRootPath);

        if (string.IsNullOrWhiteSpace(appPath))
        {
            var identity = await ResolveIisAppPoolIdentityAsync(settings, deployment, appPoolName, cancellationToken);
            EnsureAppPool(
                settings,
                appPoolName,
                identity);
            ApplyAppPoolDirectoryGrants(
                PlanRootApplicationDirectoryGrants(targetPath, appPoolName, identity, settings.WebAppsRoot),
                _logger);
            EnsureIisSite(settings, targetPath, appPoolName);
            return;
        }

        var rootAppPoolName = ResolvePortalAppPoolName(settings);
        var rootIdentity = await ResolveDefaultIisAppPoolIdentityAsync(settings, cancellationToken);
        EnsureAppPool(
            settings,
            rootAppPoolName,
            rootIdentity);
        var childIdentity = await ResolveIisAppPoolIdentityAsync(settings, deployment, appPoolName, cancellationToken);
        EnsureAppPool(
            settings,
            appPoolName,
            childIdentity);
        ApplyAppPoolDirectoryGrants(
            PlanChildApplicationDirectoryGrants(
                siteRootPath,
                rootAppPoolName,
                rootIdentity,
                targetPath,
                appPoolName,
                childIdentity,
                settings.WebAppsRoot),
            _logger);
        EnsureIisSite(settings, siteRootPath, rootAppPoolName);
        EnsureIisChildApplication(settings, iisAppName, appPath, targetPath, appPoolName);
    }

    /// <summary>
    /// Filesystem rights HostAgent ensures for an IIS site-root application. The Portal keeps
    /// its existing Modify on the whole site root; <c>logs\</c> is listed explicitly so the
    /// directory NLog writes to (<c>${basedir}/logs</c>) exists even before the first request.
    /// </summary>
    internal static IReadOnlyList<AppPoolDirectoryGrant> PlanRootApplicationDirectoryGrants(
        string targetPath,
        string appPoolName,
        HostAgentIisAppPoolIdentitySettings identity,
        string webAppsRoot)
    {
        var accountNames = ResolveAppPoolFilesystemAccountNames(appPoolName, identity).ToList();
        var rootPath = ResolveDirectoryGrantRoot(targetPath, webAppsRoot);
        return
        [
            new AppPoolDirectoryGrant(targetPath, appPoolName, accountNames, "M", Required: true, rootPath),
            new AppPoolDirectoryGrant(GetWebAppLogDirectory(targetPath), appPoolName, accountNames, "M", Required: false, rootPath)
        ];
    }

    /// <summary>
    /// Filesystem rights HostAgent ensures for an IIS child application. The child app pool
    /// gets Modify on its own <c>logs\</c> only - never on the rest of the application
    /// directory, which stays read-only for the running site.
    /// </summary>
    internal static IReadOnlyList<AppPoolDirectoryGrant> PlanChildApplicationDirectoryGrants(
        string siteRootPath,
        string rootAppPoolName,
        HostAgentIisAppPoolIdentitySettings rootIdentity,
        string targetPath,
        string appPoolName,
        HostAgentIisAppPoolIdentitySettings identity,
        string webAppsRoot)
    {
        return
        [
            new AppPoolDirectoryGrant(
                siteRootPath,
                rootAppPoolName,
                ResolveAppPoolFilesystemAccountNames(rootAppPoolName, rootIdentity).ToList(),
                "M",
                Required: true,
                ResolveDirectoryGrantRoot(siteRootPath, webAppsRoot)),
            new AppPoolDirectoryGrant(
                GetWebAppLogDirectory(targetPath),
                appPoolName,
                ResolveAppPoolFilesystemAccountNames(appPoolName, identity).ToList(),
                "M",
                Required: false,
                ResolveDirectoryGrantRoot(targetPath, webAppsRoot))
        ];
    }

    private static string GetWebAppLogDirectory(string targetPath)
        => Path.Join(targetPath, "logs");

    private static string ResolveDirectoryGrantRoot(string applicationPath, string webAppsRoot)
    {
        var applicationRoot = Path.GetFullPath(applicationPath);
        if (!string.IsNullOrWhiteSpace(webAppsRoot))
        {
            var configuredRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(webAppsRoot.Trim()));
            if (string.Equals(applicationRoot, configuredRoot, StringComparison.OrdinalIgnoreCase)
                || applicationRoot.StartsWith(
                    Path.EndsInDirectorySeparator(configuredRoot) ? configuredRoot : configuredRoot + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase))
            {
                return configuredRoot;
            }
        }

        // PortalPhysicalPath and absolute InstallPath may live outside WebAppsRoot.
        // In that case the explicitly configured application directory is the boundary.
        return applicationRoot;
    }

    private static void EnsureIisSite(
        HostAgentSettings settings,
        string physicalPath,
        string appPoolName)
    {
        var siteName = settings.IisSiteName.Trim();
        if (!IisObjectExists("list", "site", $"/name:{siteName}"))
        {
            IisAppCmd.Run(
                "add",
                "site",
                $"/name:{siteName}",
                $"/bindings:{CreateIisBinding(settings)}",
                $"/physicalPath:{physicalPath}");
        }
        else
        {
            IisAppCmd.Run("set", "vdir", $"/vdir.name:{siteName}/", $"/physicalPath:{physicalPath}");
        }

        IisAppCmd.Run("set", "app", $"/app.name:{siteName}/", $"/applicationPool:{appPoolName}");
        EnsureIisBindingCertificate(settings);
        EnsureIisAuthentication(siteName, anonymousEnabled: true, windowsEnabled: false);
    }

    private static void EnsureIisChildApplication(
        HostAgentSettings settings,
        string iisAppName,
        string appPath,
        string physicalPath,
        string appPoolName)
    {
        if (!IisApplicationExists(iisAppName))
        {
            IisAppCmd.Run(
                "add",
                "app",
                $"/site.name:{settings.IisSiteName.Trim()}",
                $"/path:/{appPath}",
                $"/physicalPath:{physicalPath}",
                $"/applicationPool:{appPoolName}");
        }
        else
        {
            IisAppCmd.Run("set", "vdir", $"/vdir.name:{iisAppName}/", $"/physicalPath:{physicalPath}");
            IisAppCmd.Run("set", "app", $"/app.name:{iisAppName}", $"/applicationPool:{appPoolName}");
        }

        EnsureIisAuthentication(
            iisAppName,
            anonymousEnabled: true,
            windowsEnabled: IsOmpAuthenticationAppPath(appPath));
    }

    private static void EnsureIisAuthentication(
        string location,
        bool anonymousEnabled,
        bool windowsEnabled)
    {
        using var serverManager = CreateIisServerManager();
        var configuration = GetIisApplicationHostConfiguration(serverManager);
        var anonymousAuthentication = GetIisConfigurationSection(
            configuration,
            "system.webServer/security/authentication/anonymousAuthentication",
            location);
        SetIisConfigurationValue(anonymousAuthentication, "enabled", anonymousEnabled);
        SetIisConfigurationValue(anonymousAuthentication, "userName", string.Empty);
        SetIisConfigurationValue(anonymousAuthentication, "password", string.Empty);

        var windowsAuthentication = GetIisConfigurationSection(
            configuration,
            "system.webServer/security/authentication/windowsAuthentication",
            location);
        SetIisConfigurationValue(windowsAuthentication, "enabled", windowsEnabled);
        CommitIisChanges(serverManager);
    }

    private static bool IsOmpAuthenticationAppPath(string appPath)
        => string.Equals(
            appPath.Trim().Trim('/', '\\').Replace('\\', '/'),
            "auth",
            StringComparison.OrdinalIgnoreCase);

    private static void EnsureAppPool(
        HostAgentSettings settings,
        string appPoolName,
        HostAgentIisAppPoolIdentitySettings identity)
    {
        if (!IisObjectExists("list", "apppool", $"/name:{appPoolName}"))
        {
            IisAppCmd.Run("add", "apppool", $"/name:{appPoolName}");
        }

        IisAppCmd.Run(
            "set",
            "apppool",
            $"/apppool.name:{appPoolName}",
            "/managedRuntimeVersion:",
            "/processModel.loadUserProfile:true");

        ConfigureAppPoolIdentity(appPoolName, identity);
    }

    private static void ConfigureAppPoolIdentity(
        string appPoolName,
        HostAgentIisAppPoolIdentitySettings identity)
    {
        using var serverManager = CreateIisServerManager();
        var appPools = GetPropertyValue(serverManager, "ApplicationPools");
        var appPool = GetIndexedValue(appPools, appPoolName)
            ?? throw new InvalidOperationException($"IIS app pool '{appPoolName}' was not found after creation.");
        var processModel = GetPropertyValue(appPool, "ProcessModel");
        ApplyAppPoolIdentity(processModel, identity);
        CommitIisChanges(serverManager);
    }

    internal static void ApplyAppPoolIdentity(object processModel, HostAgentIisAppPoolIdentitySettings identity)
    {
        var identityType = GetPropertyValue(processModel, "IdentityType").GetType();
        if (string.IsNullOrWhiteSpace(identity.UserName))
        {
            // Reconcile removals too: an existing pool may still hold a specific user's credentials.
            SetPropertyValue(processModel, "IdentityType", Enum.Parse(identityType, "ApplicationPoolIdentity"));
            SetPropertyValue(processModel, "UserName", string.Empty);
            SetPropertyValue(processModel, "Password", string.Empty);
            return;
        }

        SetPropertyValue(processModel, "IdentityType", Enum.Parse(identityType, "SpecificUser"));
        SetPropertyValue(processModel, "UserName", identity.UserName.Trim());
        if (!string.IsNullOrWhiteSpace(identity.Password))
        {
            SetPropertyValue(processModel, "Password", identity.Password);
        }
    }

    private static void ApplyAppPoolDirectoryGrants(
        IEnumerable<AppPoolDirectoryGrant> grants,
        ILogger logger)
    {
        foreach (var grant in grants)
        {
            if (grant.Required)
            {
                EnsureRequiredAppPoolDirectoryGrant(grant, logger);
            }
            else
            {
                TryEnsureAppPoolDirectoryGrant(grant, logger);
            }
        }
    }

    internal static void EnsureRequiredAppPoolDirectoryGrant(
        AppPoolDirectoryGrant grant,
        ILogger logger,
        Func<string, IReadOnlyList<string>, HostAgentProcessResult>? runProcess = null)
    {
        EnsureAppPoolDirectoryGrantPath(grant, "Required web app directory grant");
        Directory.CreateDirectory(grant.Path);
        if (grant.AccountNames.Count == 0)
        {
            return;
        }

        EnsureAppPoolDirectoryGrantPath(grant, "Required web app directory grant");
        if (!TryGrantDirectoryAccess(grant.Path, grant.AccountNames, grant.Permission, out var error, runProcess))
        {
            throw new InvalidOperationException(
                $"Could not grant Modify access to Portal path '{grant.Path}' for IIS app pool '{grant.AppPoolName}'. {error}");
        }

        logger.LogDebug(
            "Ensured Portal filesystem Modify access. Path={Path}, AppPoolName={AppPoolName}",
            grant.Path,
            grant.AppPoolName);
    }

    // A missing log directory must not fail the deployment: the application itself runs
    // without it. It must not be silent either, because NLog drops file targets it cannot
    // create without any visible error, so the failure is logged as a warning.
    internal static void TryEnsureAppPoolDirectoryGrant(
        AppPoolDirectoryGrant grant,
        ILogger logger,
        Func<string, IReadOnlyList<string>, HostAgentProcessResult>? runProcess = null)
    {
        var error = "No app pool identity could be resolved.";
        try
        {
            EnsureAppPoolDirectoryGrantPath(grant, "Web app log directory");
            Directory.CreateDirectory(grant.Path);
            EnsureAppPoolDirectoryGrantPath(grant, "Web app log directory");
            if (grant.AccountNames.Count > 0
                && TryGrantDirectoryAccess(grant.Path, grant.AccountNames, grant.Permission, out error, runProcess))
            {
                logger.LogDebug(
                    "Ensured web app log directory Modify access. Path={Path}, AppPoolName={AppPoolName}",
                    grant.Path,
                    grant.AppPoolName);
                return;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or TimeoutException)
        {
            // Process exceptions can include command arguments containing account names.
            error = $"{ex.GetType().Name} (HRESULT 0x{ex.HResult:X8})";
        }

        logger.LogWarning(
            "Could not ensure Modify access on the web app log directory; the application's file logging may fail silently. Path={Path}, AppPoolName={AppPoolName}, Error={Error}",
            grant.Path,
            grant.AppPoolName,
            error);
    }

    private static void EnsureAppPoolDirectoryGrantPath(AppPoolDirectoryGrant grant, string description)
    {
        // The administrator-configured root and its ancestors are trusted. Only
        // descendants are checked; the shared guard keeps its inclusive-root contract.
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(grant.RootPath));
        var current = Path.TrimEndingDirectorySeparator(Path.GetFullPath(grant.Path));
        var rootPrefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        while (!string.Equals(current, root, StringComparison.OrdinalIgnoreCase))
        {
            if (!current.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
            {
                throw new IOException($"{description} is outside its configured root: '{grant.Path}'.");
            }

            OmpReparsePointGuard.EnsureNotReparsePoint(current, description);
            current = Path.GetDirectoryName(current)!;
        }
    }

    private static bool TryGrantDirectoryAccess(
        string path,
        IReadOnlyCollection<string> accountNames,
        string permission,
        out string error,
        Func<string, IReadOnlyList<string>, HostAgentProcessResult>? runProcess = null)
    {
        var lastError = string.Empty;

        // /L keeps icacls from granting access to a link's target. Success on a link
        // does not establish write access through it. Both required and optional grants
        // reject reparse points strictly below their trusted root before reaching this method.
        // A local principal with directory write/rename rights can still swap a path after
        // the check (TOCTOU). /L limits leaf-link traversal, not ancestor replacement;
        // protect deployment directories with ACLs rather than treating this as an atomic check.
        runProcess ??= static (fileName, arguments) => HostAgentProcessRunner.Run(fileName, arguments);
        var grantResults = accountNames.Select(accountName => runProcess(
            "icacls.exe",
            [path, "/grant", $"{accountName}:(OI)(CI)({permission})", "/L"]));

        foreach (var result in grantResults)
        {
            if (result.ExitCode == 0)
            {
                error = string.Empty;
                return true;
            }

            // icacls output can echo the account being granted access. Keep only the
            // exit code in diagnostics; account candidates are used solely for the ACL.
            lastError = $"icacls failed with exit code {result.ExitCode}.";
        }

        error = string.IsNullOrWhiteSpace(lastError)
            ? $"No configured account could be granted {permission} access."
            : lastError;
        return false;
    }

    private static IEnumerable<string> ResolveAppPoolFilesystemAccountNames(
        string appPoolName,
        HostAgentIisAppPoolIdentitySettings identity)
    {
        if (!string.IsNullOrWhiteSpace(identity.UserName)
            && !IsBuiltInServiceIdentity(identity.UserName))
        {
            foreach (var candidate in ResolveWindowsAccountNameCandidates(identity.UserName))
            {
                yield return candidate;
            }
        }

        if (!string.IsNullOrWhiteSpace(appPoolName))
        {
            yield return $@"IIS AppPool\{appPoolName.Trim()}";
        }
    }

    private static IEnumerable<string> ResolveWindowsAccountNameCandidates(string configuredAccountName)
    {
        var trimmed = configuredAccountName.Trim();

        // A bare or '.\' name is a local account. icacls does not resolve '.\', so the
        // machine name is tried first.
        var localName = trimmed.StartsWith(@".\", StringComparison.Ordinal)
            ? trimmed[2..]
            : trimmed.Contains('\\', StringComparison.Ordinal) || trimmed.Contains('@', StringComparison.Ordinal)
                ? string.Empty
                : trimmed;
        if (localName.Length > 0)
        {
            yield return Environment.MachineName + "\\" + localName;
            yield return trimmed;
            yield break;
        }

        var normalized = TryNormalizeDomainAccountName(trimmed);
        if (!string.IsNullOrWhiteSpace(normalized))
        {
            yield return normalized;
        }

        if (!string.Equals(normalized, trimmed, StringComparison.OrdinalIgnoreCase))
        {
            yield return trimmed;
        }
    }

    private static string TryNormalizeDomainAccountName(string accountName)
    {
        var atIndex = accountName.IndexOf('@', StringComparison.Ordinal);
        if (atIndex > 0 && atIndex < accountName.Length - 1)
        {
            var userName = accountName[..atIndex];
            var domain = NormalizeNetBiosDomainName(accountName[(atIndex + 1)..]);
            return string.IsNullOrWhiteSpace(domain) ? string.Empty : domain + "\\" + userName;
        }

        var slashIndex = accountName.IndexOf('\\', StringComparison.Ordinal);
        if (slashIndex > 0 && slashIndex < accountName.Length - 1)
        {
            var domain = NormalizeNetBiosDomainName(accountName[..slashIndex]);
            return string.IsNullOrWhiteSpace(domain)
                ? string.Empty
                : domain + "\\" + accountName[(slashIndex + 1)..];
        }

        return string.Empty;
    }

    private static string NormalizeNetBiosDomainName(string domainName)
    {
        var trimmed = domainName.Trim();
        if (trimmed.Equals(".", StringComparison.Ordinal))
        {
            return ".";
        }

        var dotIndex = trimmed.IndexOf('.', StringComparison.Ordinal);
        var netBios = dotIndex > 0 ? trimmed[..dotIndex] : trimmed;
        return netBios.ToUpperInvariant();
    }

    private static bool IsBuiltInServiceIdentity(string accountName)
    {
        var normalized = accountName.Trim();
        return normalized.Equals("LocalSystem", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("LocalService", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("NetworkService", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("ApplicationPoolIdentity", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("NT AUTHORITY\\SYSTEM", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("NT AUTHORITY\\LOCAL SERVICE", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("NT AUTHORITY\\NETWORK SERVICE", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<HostAgentIisAppPoolIdentitySettings> ResolveIisAppPoolIdentityAsync(
        HostAgentSettings settings,
        WebAppDeploymentDescriptor deployment,
        string appPoolName,
        CancellationToken cancellationToken)
    {
        var configuredOverride = ResolveIisAppPoolOverrideKeys(deployment, appPoolName)
            .Select(key => TryGetIisAppPoolIdentityOverride(settings, key, out var identity)
                ? identity
                : null)
            .FirstOrDefault(identity => identity is not null && HasConfiguredIisAppPoolIdentity(identity));
        if (configuredOverride is not null)
        {
            return await ResolveStoredIisAppPoolPasswordAsync(configuredOverride, cancellationToken);
        }

        return await ResolveDefaultIisAppPoolIdentityAsync(settings, cancellationToken);
    }

    private static bool HasConfiguredIisAppPoolIdentity(HostAgentIisAppPoolIdentitySettings identity)
        => !string.IsNullOrWhiteSpace(identity.UserName)
            || !string.IsNullOrWhiteSpace(identity.PasswordCredentialKey);

    private Task<HostAgentIisAppPoolIdentitySettings> ResolveDefaultIisAppPoolIdentityAsync(
        HostAgentSettings settings,
        CancellationToken cancellationToken)
        => ResolveStoredIisAppPoolPasswordAsync(new HostAgentIisAppPoolIdentitySettings
        {
            UserName = settings.IisAppPoolUserName,
            Password = settings.IisAppPoolPassword,
            PasswordCredentialKey = settings.IisAppPoolPasswordCredentialKey
        }, cancellationToken);

    private async Task<HostAgentIisAppPoolIdentitySettings> ResolveStoredIisAppPoolPasswordAsync(
        HostAgentIisAppPoolIdentitySettings identity,
        CancellationToken cancellationToken)
    {
        var result = new HostAgentIisAppPoolIdentitySettings
        {
            UserName = identity.UserName,
            Password = identity.Password,
            PasswordCredentialKey = identity.PasswordCredentialKey
        };

        if (string.IsNullOrWhiteSpace(result.PasswordCredentialKey))
        {
            return result;
        }

        HostAgentPlainTextCredential? credential;
        try
        {
            credential = await _credentialStore.TryReadCredentialAsync(result.PasswordCredentialKey, cancellationToken);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or ArgumentException or JsonException)
        {
            throw new InvalidOperationException(
                $"IIS app pool credential '{result.PasswordCredentialKey}' could not be read or decrypted from the HostAgent credential store. Store it again on this host with an account and protection scope the HostAgent service can decrypt.",
                ex);
        }

        if (credential is null)
        {
            throw new InvalidOperationException(
                $"IIS app pool credential '{result.PasswordCredentialKey}' could not be resolved from HostAgent credential store.");
        }

        if (string.IsNullOrWhiteSpace(result.UserName))
        {
            result.UserName = credential.UserName;
        }

        result.Password = credential.Password;
        return result;
    }

    private static IEnumerable<string> ResolveIisAppPoolOverrideKeys(
        WebAppDeploymentDescriptor deployment,
        string appPoolName)
    {
        yield return deployment.AppInstanceKey;

        if (!string.IsNullOrWhiteSpace(deployment.RoutePath))
        {
            yield return deployment.RoutePath.Trim().Trim('/', '\\').Replace('\\', '/');
        }

        yield return appPoolName;
    }

    private static bool TryGetIisAppPoolIdentityOverride(
        HostAgentSettings settings,
        string key,
        out HostAgentIisAppPoolIdentitySettings identity)
    {
        var overrides = settings.IisAppPoolOverrides;
        if (overrides is not { Count: > 0 } || string.IsNullOrWhiteSpace(key))
        {
            identity = new HostAgentIisAppPoolIdentitySettings();
            return false;
        }

        if (overrides.TryGetValue(key, out var configuredIdentity) && configuredIdentity is not null)
        {
            identity = configuredIdentity;
            return true;
        }

        var pair = overrides.FirstOrDefault(pair =>
            pair.Value is not null
            && string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase));
        if (pair.Value is not null)
        {
            identity = pair.Value;
            return true;
        }

        identity = new HostAgentIisAppPoolIdentitySettings();
        return false;
    }

    private static string ResolveIisAppPoolName(
        HostAgentSettings settings,
        WebAppDeploymentDescriptor deployment)
    {
        var appPath = ResolveRelativeIisAppPath(deployment);
        var baseName = string.IsNullOrWhiteSpace(appPath) ? "portal" : deployment.AppInstanceKey;
        if (string.IsNullOrWhiteSpace(baseName))
        {
            baseName = deployment.DisplayName;
        }

        return IisAppCmd.BuildAppPoolName(settings, baseName);
    }

    private static string ResolvePortalAppPoolName(HostAgentSettings settings)
        => IisAppCmd.BuildAppPoolName(settings, "portal");

    private static string CreateIisBinding(HostAgentSettings settings)
    {
        var protocol = settings.IisBindingProtocol.Trim();
        return $"{protocol}/{CreateIisBindingInformation(settings)}";
    }

    private static string CreateIisBindingInformation(HostAgentSettings settings)
    {
        var hostHeader = settings.IisBindingHostHeader?.Trim() ?? string.Empty;
        return $"*:{settings.IisBindingPort}:{hostHeader}";
    }

    internal static void EnsureIisBindingCertificate(
        HostAgentSettings settings,
        Func<string, IReadOnlyList<string>, HostAgentProcessResult>? runProcess = null,
        Func<string, string, bool>? isCertificateInstalled = null)
    {
        runProcess ??= static (fileName, arguments) => HostAgentProcessRunner.Run(fileName, arguments);
        isCertificateInstalled ??= IsBindingCertificateInstalled;

        if (!string.Equals(settings.IisBindingProtocol.Trim(), "https", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var thumbprint = ResolveCertificateThumbprint(settings);
        if (string.IsNullOrWhiteSpace(thumbprint))
        {
            return;
        }

        var storeName = string.IsNullOrWhiteSpace(settings.IisBindingCertificateStoreName)
            ? "My"
            : settings.IisBindingCertificateStoreName.Trim();
        var bindingTarget = CreateNetshSslBindingTarget(settings);

        // IIS appcmd can create the HTTPS site binding, but on some Windows/IIS
        // versions it cannot set certificateHash on the binding collection. The
        // HTTP.sys SSL binding is the authoritative backend binding and works
        // for layered TLS termination where the public certificate lives on a
        // load balancer and IIS uses a node/server certificate.
        //
        // The binding is shared by every app on the port and netsh cannot replace it in
        // place, so it is left alone unless it has to change and the new one can work.
        if (!isCertificateInstalled(storeName, thumbprint))
        {
            throw new InvalidOperationException(
                $"IIS binding certificate '{thumbprint}' was not found with a private key in LocalMachine/{storeName}. The current HTTPS binding was not changed.");
        }

        var shown = runProcess("netsh.exe", ["http", "show", "sslcert", bindingTarget]);
        var current = shown.ExitCode == 0 ? ParseSslCertificateBinding(shown.StdOut) : null;
        if (current is not null
            && string.Equals(current.CertificateHash, thumbprint, StringComparison.OrdinalIgnoreCase)
            && string.Equals(current.StoreName, storeName, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var deleted = runProcess("netsh.exe", ["http", "delete", "sslcert", bindingTarget]);
        if (current is not null)
        {
            ThrowIfNetshFailed(deleted);
        }

        try
        {
            AddSslCertificateBinding(bindingTarget, new(thumbprint, IisSslBindingAppId, storeName), runProcess);
        }
        catch (Exception ex) when (current is not null && IsExpectedDeploymentFailure(ex))
        {
            try
            {
                AddSslCertificateBinding(bindingTarget, current, runProcess);
            }
            catch (Exception restoreFailure) when (IsExpectedDeploymentFailure(restoreFailure))
            {
                throw new InvalidOperationException(
                    $"{ex.Message} The previous HTTPS binding (certificate hash {current.CertificateHash}) could not be restored: {restoreFailure.Message}",
                    ex);
            }

            throw;
        }
    }

    private sealed record SslCertificateBinding(string CertificateHash, string AppId, string StoreName);

    private static void AddSslCertificateBinding(
        string bindingTarget,
        SslCertificateBinding binding,
        Func<string, IReadOnlyList<string>, HostAgentProcessResult> runProcess)
        => ThrowIfNetshFailed(runProcess(
            "netsh.exe",
            [
                "http",
                "add",
                "sslcert",
                bindingTarget,
                $"certhash={binding.CertificateHash}",
                $"appid={binding.AppId}",
                $"certstorename={binding.StoreName}"
            ]));

    // netsh translates its labels, so the values are found by the application id's shape
    // and their fixed order: certificate hash, application id, certificate store name.
    private static SslCertificateBinding? ParseSslCertificateBinding(string output)
    {
        var values = output
            .Split('\n')
            .Select(static line => line.Split(" : ", 2))
            .Where(static parts => parts.Length == 2)
            .Select(static parts => parts[1].Trim())
            .ToList();
        var appIdIndex = values.FindIndex(static value => value.StartsWith('{') && Guid.TryParse(value, out _));
        if (appIdIndex < 1 || values[appIdIndex - 1].Length == 0 || !values[appIdIndex - 1].All(Uri.IsHexDigit))
        {
            return null;
        }

        var storeName = appIdIndex + 1 < values.Count ? values[appIdIndex + 1] : string.Empty;
        return new SslCertificateBinding(
            values[appIdIndex - 1],
            values[appIdIndex],
            storeName.Length == 0 || storeName.StartsWith('(') ? "My" : storeName);
    }

    private static bool IsBindingCertificateInstalled(string storeName, string thumbprint)
    {
        using var store = OpenBindingCertificateStore(storeName);
        return store.Certificates
            .Find(X509FindType.FindByThumbprint, thumbprint, validOnly: false)
            .OfType<X509Certificate2>()
            .Any(static certificate => certificate.HasPrivateKey);
    }

    private static X509Store OpenBindingCertificateStore(string storeName)
    {
        var store = new X509Store(storeName, StoreLocation.LocalMachine);
        try
        {
            store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
            return store;
        }
        catch (CryptographicException ex)
        {
            store.Dispose();
            throw new InvalidOperationException(
                $"IIS binding certificate store LocalMachine/{storeName} could not be opened: {ex.Message}",
                ex);
        }
    }

    private static string ResolveCertificateThumbprint(HostAgentSettings settings)
    {
        if (!string.IsNullOrWhiteSpace(settings.IisBindingCertificateThumbprint))
        {
            return NormalizeCertificateHex(settings.IisBindingCertificateThumbprint);
        }

        if (string.IsNullOrWhiteSpace(settings.IisBindingCertificateSerialNumber))
        {
            return string.Empty;
        }

        var storeName = string.IsNullOrWhiteSpace(settings.IisBindingCertificateStoreName)
            ? "My"
            : settings.IisBindingCertificateStoreName.Trim();
        var expectedSerialNumber = NormalizeCertificateHex(settings.IisBindingCertificateSerialNumber);

        using var store = OpenBindingCertificateStore(storeName);
        var certificate = store.Certificates.OfType<X509Certificate2>().FirstOrDefault(certificate =>
            string.Equals(
                NormalizeCertificateHex(certificate.SerialNumber),
                expectedSerialNumber,
                StringComparison.OrdinalIgnoreCase));
        if (certificate is not null)
        {
            return NormalizeCertificateHex(certificate.Thumbprint);
        }

        throw new InvalidOperationException(
            $"IIS binding certificate with serial number '{settings.IisBindingCertificateSerialNumber}' was not found in LocalMachine/{storeName}.");
    }

    private static string CreateNetshSslBindingTarget(HostAgentSettings settings)
    {
        var hostHeader = settings.IisBindingHostHeader?.Trim() ?? string.Empty;
        return string.IsNullOrWhiteSpace(hostHeader)
            ? $"ipport=0.0.0.0:{settings.IisBindingPort}"
            : $"hostnameport={hostHeader}:{settings.IisBindingPort}";
    }

    private static string NormalizeCertificateHex(string value)
        => new(value
            .Where(Uri.IsHexDigit)
            .Select(static ch => char.ToUpperInvariant(ch))
            .ToArray());

    private static void ThrowIfNetshFailed(HostAgentProcessResult result)
    {
        if (result.ExitCode != 0)
        {
            var message = string.IsNullOrWhiteSpace(result.StdErr) ? result.StdOut : result.StdErr;
            throw new InvalidOperationException(
                $"netsh.exe failed with exit code {result.ExitCode}: {message.Trim()}");
        }
    }

    private static string CreateAppOfflineFile(
        string targetPath,
        WebAppDeploymentDescriptor deployment)
    {
        Directory.CreateDirectory(targetPath);
        var path = Path.Join(targetPath, "app_offline.htm");

        // The web root is application-pool writable by design (Bootstrapper grants
        // Modify (OI)(CI)), so app_offline.htm is a file an unprivileged account can
        // pre-create as a symlink -- and this write runs as LocalSystem, before the
        // mirror and the config writer that are hardened. Pointed at web.config or a
        // HostAgent settings file, it would overwrite it with this maintenance page
        // (R8-P2-8).
        OmpReparsePointGuard.PrepareOwnedFileForWrite(path, targetPath, "app_offline.htm");

        var content = $"""
<!doctype html>
<html lang="en">
<head><meta charset="utf-8"><title>Maintenance</title></head>
<body>OpenModulePlatform HostAgent is updating {deployment.AppInstanceKey}.</body>
</html>
""";
        File.WriteAllText(path, content);
        return path;
    }

    private static string GetIisAppPoolName(string iisAppName)
    {
        var output = IisAppCmd.Run("list", "app", iisAppName);
        var text = string.Join('\n', output);
        const string marker = "applicationPool:";
        var start = text.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (start < 0)
        {
            throw new InvalidOperationException($"IIS application '{iisAppName}' was not found or did not report an application pool.");
        }

        start += marker.Length;
        var end = text.IndexOf(')', start);
        if (end < 0)
        {
            end = text.Length;
        }

        var appPoolName = text[start..end].Trim();
        if (string.IsNullOrWhiteSpace(appPoolName))
        {
            throw new InvalidOperationException($"IIS application '{iisAppName}' has no application pool.");
        }

        return appPoolName;
    }

    private static async Task<bool> StopAppPoolIfRunningAsync(
        string appPoolName,
        int timeoutSeconds,
        string? initialState,
        CancellationToken cancellationToken)
    {
        var state = initialState ?? IisAppCmd.GetAppPoolState(appPoolName);
        if (!string.Equals(state, "Started", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        IisAppCmd.Run("stop", "apppool", $"/apppool.name:{appPoolName}");

        var deadline = DateTimeOffset.UtcNow.AddSeconds(timeoutSeconds);
        while (DateTimeOffset.UtcNow < deadline)
        {
            state = IisAppCmd.GetAppPoolState(appPoolName);
            if (string.Equals(state, "Stopped", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            await Task.Delay(AppPoolStatePollDelay, cancellationToken);
        }

        throw new TimeoutException($"IIS app pool '{appPoolName}' did not stop within {timeoutSeconds} seconds.");
    }

    private static void StartAppPoolIfStopped(string appPoolName)
    {
        var state = IisAppCmd.GetAppPoolState(appPoolName);
        if (string.Equals(state, "Started", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        IisAppCmd.Run("start", "apppool", $"/apppool.name:{appPoolName}");
    }

    private static bool TryStartAppPool(string appPoolName, ILogger logger)
    {
        // The original deployment failure is the actionable error. Restart
        // recovery is best-effort and should not mask that primary failure.
        try
        {
            StartAppPoolIfStopped(appPoolName);
            return true;
        }
        catch (Exception ex) when (IsExpectedRecoveryStartFailure(ex))
        {
            logger.LogDebug(
                ex,
                "Failed to restart IIS app pool after deployment failure. AppPoolName={AppPoolName}",
                appPoolName);
            return false;
        }
    }

    private async Task RecoverInterruptedDeploymentsAsync(string hostKey, CancellationToken cancellationToken)
    {
        var candidates = await _repository.GetWebAppDeploymentRecoveryCandidatesAsync(hostKey, cancellationToken);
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
                        "Deleted stale or unreadable interrupted web app deployment marker. AppInstanceId={AppInstanceId}, AppInstanceKey={AppInstanceKey}, TargetPath={TargetPath}",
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
                        "Web app deployment recovery skipped because the interrupted deployment marker has no runtime name. AppInstanceId={AppInstanceId}, AppInstanceKey={AppInstanceKey}, TargetPath={TargetPath}",
                        candidate.AppInstanceId,
                        candidate.AppInstanceKey,
                        candidate.TargetPath);
                    continue;
                }

                StartAppPoolIfStopped(runtimeName);
                DeploymentRuntimeStopMarker.Delete(candidate.TargetPath);
                _logger.LogInformation(
                    "Recovered IIS app pool after an interrupted web app deployment. AppInstanceId={AppInstanceId}, AppInstanceKey={AppInstanceKey}, AppPoolName={AppPoolName}, TargetPath={TargetPath}",
                    candidate.AppInstanceId,
                    candidate.AppInstanceKey,
                    runtimeName,
                    candidate.TargetPath);
            }
            catch (Exception ex) when (IsExpectedRecoveryStartFailure(ex))
            {
                _logger.LogWarning(
                    ex,
                    "Failed to recover IIS app pool after an interrupted web app deployment. AppInstanceId={AppInstanceId}, AppInstanceKey={AppInstanceKey}, RuntimeName={RuntimeName}, TargetPath={TargetPath}",
                    candidate.AppInstanceId,
                    candidate.AppInstanceKey,
                    candidate.RuntimeName,
                    candidate.TargetPath);
            }
        }
    }

    private static bool IisObjectExists(params string[] arguments)
        => IisAppCmd.RunRaw(arguments, throwOnFailure: false).ExitCode == 0;

    private static bool IisApplicationExists(string iisAppName)
        => IisAppCmd.Run("list", "app")
            .Any(line => line.Contains(
                $"\"{iisAppName}\"",
                StringComparison.OrdinalIgnoreCase));

    private static IDisposable CreateIisServerManager()
    {
        var serverManagerType = LoadMicrosoftWebAdministrationType("Microsoft.Web.Administration.ServerManager");
        return Activator.CreateInstance(serverManagerType) as IDisposable
            ?? throw new InvalidOperationException("Could not create Microsoft.Web.Administration.ServerManager.");
    }

    private static Type LoadMicrosoftWebAdministrationType(string typeName)
    {
        EnsureIisAssemblyResolver();
        var assembly = Assembly.LoadFrom(GetMicrosoftWebAdministrationPath());
        return assembly.GetType(typeName, throwOnError: true)
            ?? throw new InvalidOperationException($"Microsoft.Web.Administration type '{typeName}' was not found.");
    }

    private static void EnsureIisAssemblyResolver()
    {
        if (iisAssemblyResolverRegistered)
        {
            return;
        }

        lock (IisAssemblyResolverLock)
        {
            if (iisAssemblyResolverRegistered)
            {
                return;
            }

            AssemblyLoadContext.Default.Resolving += ResolveIisDependency;
            iisAssemblyResolverRegistered = true;
        }
    }

    private static Assembly? ResolveIisDependency(AssemblyLoadContext context, AssemblyName assemblyName)
    {
        if (!string.Equals(
                assemblyName.Name,
                SystemSecurityPermissionsAssemblyName,
                StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        // Microsoft.Web.Administration is loaded from the IIS folder, but the
        // compatibility assembly it needs is deployed beside the HostAgent.
        var dependencyPath = Path.Join(AppContext.BaseDirectory, SystemSecurityPermissionsAssemblyName + ".dll");
        return File.Exists(dependencyPath)
            ? context.LoadFromAssemblyPath(dependencyPath)
            : null;
    }

    private static string GetMicrosoftWebAdministrationPath()
    {
        var windowsDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var assemblyPath = Path.Join(windowsDirectory, "System32", "inetsrv", "Microsoft.Web.Administration.dll");
        if (!File.Exists(assemblyPath))
        {
            throw new FileNotFoundException(
                $"Microsoft.Web.Administration.dll was not found: '{assemblyPath}'.",
                assemblyPath);
        }

        return assemblyPath;
    }

    private static object GetIisApplicationHostConfiguration(object serverManager)
        => InvokeRequiredMethod(serverManager, "GetApplicationHostConfiguration");

    private static object GetIisConfigurationSection(
        object configuration,
        string sectionPath,
        string location)
    {
        var method = configuration.GetType().GetMethod(
            "GetSection",
            BindingFlags.Public | BindingFlags.Instance,
            binder: null,
            types: [typeof(string), typeof(string)],
            modifiers: null)
            ?? throw new InvalidOperationException("IIS configuration GetSection(path, location) method was not found.");

        return method.Invoke(configuration, [sectionPath, location])
            ?? throw new InvalidOperationException($"IIS configuration section '{sectionPath}' was not found for '{location}'.");
    }

    private static object GetPropertyValue(object target, string propertyName)
    {
        var property = target.GetType().GetProperty(propertyName, BindingFlags.Public | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"Property '{propertyName}' was not found on '{target.GetType().FullName}'.");
        return property.GetValue(target)
            ?? throw new InvalidOperationException($"Property '{propertyName}' on '{target.GetType().FullName}' returned null.");
    }

    private static void SetPropertyValue(object target, string propertyName, object? value)
    {
        var property = target.GetType().GetProperty(propertyName, BindingFlags.Public | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"Property '{propertyName}' was not found on '{target.GetType().FullName}'.");
        property.SetValue(target, value);
    }

    private static object? GetIndexedValue(object target, string key)
    {
        var property = target.GetType()
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .FirstOrDefault(property =>
            {
                var indexes = property.GetIndexParameters();
                return indexes.Length == 1 && indexes[0].ParameterType == typeof(string);
            })
            ?? throw new InvalidOperationException($"String indexer was not found on '{target.GetType().FullName}'.");

        return property.GetValue(target, [key]);
    }

    private static void SetIisConfigurationValue(object section, string propertyName, object value)
    {
        var indexer = section.GetType()
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .FirstOrDefault(property =>
            {
                var indexes = property.GetIndexParameters();
                return indexes.Length == 1 && indexes[0].ParameterType == typeof(string);
            })
            ?? throw new InvalidOperationException($"IIS configuration indexer was not found on '{section.GetType().FullName}'.");

        indexer.SetValue(section, value, [propertyName]);
    }

    private static object InvokeRequiredMethod(object target, string methodName)
    {
        var method = target.GetType().GetMethod(
            methodName,
            BindingFlags.Public | BindingFlags.Instance,
            binder: null,
            types: [],
            modifiers: null)
            ?? throw new InvalidOperationException($"Method '{methodName}' was not found on '{target.GetType().FullName}'.");

        return method.Invoke(target, null)
            ?? throw new InvalidOperationException($"Method '{methodName}' on '{target.GetType().FullName}' returned null.");
    }

    private static void CommitIisChanges(object serverManager)
    {
        var method = serverManager.GetType().GetMethod(
            "CommitChanges",
            BindingFlags.Public | BindingFlags.Instance,
            binder: null,
            types: [],
            modifiers: null)
            ?? throw new InvalidOperationException($"Method 'CommitChanges' was not found on '{serverManager.GetType().FullName}'.");

        method.Invoke(serverManager, null);
    }

    /// <summary>
    /// Deployment faults this service records against the deployment row instead of
    /// letting them abort the whole HostAgent cycle. See <see cref="DeploymentFaults"/>
    /// for the list and the history of the copies it replaced.
    /// </summary>
    private static bool IsExpectedDeploymentFailure(Exception exception)
        => DeploymentFaults.IsRecordable(exception);

    /// <summary>
    /// Faults while restarting a runtime during recovery, recorded rather than allowed to
    /// abort the HostAgent cycle. Same list as deployment (R8-P4-10).
    /// </summary>
    private static bool IsExpectedRecoveryStartFailure(Exception exception)
        => DeploymentFaults.IsRecordable(exception);
}

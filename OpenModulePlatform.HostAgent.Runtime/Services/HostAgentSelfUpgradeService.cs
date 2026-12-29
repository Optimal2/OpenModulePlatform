using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Management;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenModulePlatform.HostAgent.Runtime.Models;
using OpenModulePlatform.Artifacts;

namespace OpenModulePlatform.HostAgent.Runtime.Services;

public sealed class HostAgentSelfUpgradeService
{
    private const string DefaultNLogAppName = "OpenModulePlatform.HostAgent.WindowsService";
    private const string DefaultNLogDirectory = "${basedir}/logs";
    private const int ScServiceAlreadyRunningExitCode = 1056;
    private readonly IOptionsMonitor<HostAgentSettings> _settings;
    private readonly OmpHostArtifactRepository _repository;
    private readonly ArtifactProvisioner _provisioner;
    private readonly HostAgentProcessContext _process;
    private readonly HostAgentCredentialStoreService _credentialStore;
    private readonly ILogger<HostAgentSelfUpgradeService> _logger;

    public HostAgentSelfUpgradeService(
        IOptionsMonitor<HostAgentSettings> settings,
        OmpHostArtifactRepository repository,
        ArtifactProvisioner provisioner,
        HostAgentProcessContext process,
        HostAgentCredentialStoreService credentialStore,
        ILogger<HostAgentSelfUpgradeService> logger)
    {
        _settings = settings;
        _repository = repository;
        _provisioner = provisioner;
        _process = process;
        _credentialStore = credentialStore;
        _logger = logger;
    }

    // (R5-D3) Resolve the desired-upgrade row once per cycle so the lease-takeover
    // check, superseded-service cleanup and upgrade preparation can share it,
    // instead of each issuing its own repository query (and, for cleanup, a full
    // sc.exe enumeration) every steady-state cycle.
    public async Task<HostAgentUpgradeDescriptor?> GetDesiredUpgradeAsync(
        string hostKey,
        CancellationToken cancellationToken)
    {
        if (!_settings.CurrentValue.SelfUpgrade.IsEnabled)
        {
            return null;
        }

        return await _repository.GetDesiredHostAgentUpgradeAsync(hostKey, cancellationToken);
    }

    public async Task CheckAndPrepareUpgradeAsync(
        string hostKey,
        Guid hostId,
        HostAgentUpgradeDescriptor? desired,
        CancellationToken cancellationToken)
    {
        var settings = _settings.CurrentValue;
        if (!settings.SelfUpgrade.IsEnabled)
        {
            return;
        }

        // (R5-D3) Reuse the upgrade row resolved once for this cycle; only re-query
        // when a caller did not pre-resolve it.
        desired ??= await _repository.GetDesiredHostAgentUpgradeAsync(hostKey, cancellationToken);
        if (desired is null)
        {
            return;
        }

        if (IsCurrentVersion(desired))
        {
            // (R5-D3) Superseded-service cleanup for the steady state now runs on a
            // slow timer driven by the engine (or immediately after a takeover via
            // CompleteTakeoverAsync), not on every cycle from here.
            return;
        }

        var provisionResult = await _provisioner.EnsureAsync(desired.ToArtifactDescriptor(), cancellationToken);
        await _repository.PublishResultAsync(desired.ToArtifactDescriptor(), provisionResult, cancellationToken);
        if (!provisionResult.IsSuccess)
        {
            throw new InvalidOperationException(
                $"Desired HostAgent artifact '{desired.ArtifactId}' could not be provisioned: {provisionResult.ErrorMessage}");
        }

        var installPath = ResolveInstallPath(settings, desired);
        var serviceName = ResolveServiceName(settings, desired);
        if (string.Equals(serviceName, _process.ServiceName, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "HostAgent self-upgrade requires a new versioned Windows service name; the resolved service name matches the current service.");
        }

        await _repository.PublishHostAgentRuntimeStateAsync(
            hostId,
            _process,
            _process.RuntimeMode,
            desired.ArtifactId,
            AppContext.BaseDirectory,
            isActive: true,
            $"Preparing HostAgent {desired.Version} as {serviceName}.",
            cancellationToken);

        StopServiceIfRunning(serviceName, settings.SelfUpgrade.TakeoverStopTimeoutSeconds);
        PrepareInstallDirectory(provisionResult.LocalPath, installPath, cancellationToken);
        var executablePath = FindHostAgentExecutable(installPath);
        WriteTakeoverSettings(settings, installPath, desired, serviceName);
        var resolvedSelfUpgradeSettings = await ResolveSelfUpgradeSettingsAsync(settings.SelfUpgrade, cancellationToken);
        EnsureService(
            serviceName,
            executablePath,
            CreateTakeoverArguments(serviceName, _process.ServiceName),
            resolvedSelfUpgradeSettings,
            desired.Version,
            settings.UseDelayedAutoStartForCustomAccounts,
            WindowsServiceQuery.GetServiceState(serviceName) is not null,
            RunScChecked);

        if (settings.SelfUpgrade.StartPreparedService)
        {
            StartServiceIfStopped(serviceName, settings.SelfUpgrade.TakeoverStopTimeoutSeconds);
            await VerifyPreparedServiceStayedRunningAsync(hostId, desired, serviceName, installPath, cancellationToken);
        }

        await _repository.PublishHostAgentRuntimeStateAsync(
            hostId,
            _process,
            _process.RuntimeMode,
            desired.ArtifactId,
            AppContext.BaseDirectory,
            isActive: true,
            $"Prepared HostAgent {desired.Version} as {serviceName}; waiting for takeover.",
            cancellationToken);

        _logger.LogInformation(
            "Prepared HostAgent takeover service. CurrentService={CurrentService}, NewService={NewService}, Version={Version}, InstallPath={InstallPath}",
            _process.ServiceName,
            serviceName,
            desired.Version,
            installPath);
    }

    private async Task VerifyPreparedServiceStayedRunningAsync(
        Guid hostId,
        HostAgentUpgradeDescriptor desired,
        string serviceName,
        string installPath,
        CancellationToken cancellationToken)
    {
        var delay = TimeSpan.FromSeconds(Math.Max(0, _settings.CurrentValue.SelfUpgrade.PreparedServiceStartupVerificationDelaySeconds));
        await Task.Delay(delay, cancellationToken);

        var state = WindowsServiceQuery.GetServiceState(serviceName);
        if (string.Equals(state, "RUNNING", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var status = string.IsNullOrWhiteSpace(state) ? "not found" : state;
        var message =
            $"Prepared HostAgent {desired.Version} as {serviceName}, but the Windows service is {status} shortly after start. Check the Windows Event Log and logs below '{installPath}'.";

        await _repository.PublishHostAgentRuntimeStateAsync(
            hostId,
            _process,
            _process.RuntimeMode,
            desired.ArtifactId,
            AppContext.BaseDirectory,
            isActive: true,
            message,
            cancellationToken);

        throw new InvalidOperationException(message);
    }

    // (R5-D3) Takes the upgrade row already resolved once for this cycle instead of
    // issuing its own repository query.
    public bool ShouldForceLeaseTakeover(HostAgentUpgradeDescriptor? desired)
    {
        if (desired is null)
        {
            return false;
        }

        var settings = _settings.CurrentValue;
        return settings.SelfUpgrade.IsEnabled
            && IsCurrentVersion(desired)
            && string.Equals(ResolveServiceName(settings, desired), _process.ServiceName, StringComparison.OrdinalIgnoreCase);
    }

    public async Task CompleteTakeoverAsync(
        string hostKey,
        Guid hostId,
        CancellationToken cancellationToken)
    {
        var settings = _settings.CurrentValue;
        var previousServiceName = _process.TakeoverFromServiceName;
        if (string.IsNullOrWhiteSpace(previousServiceName)
            || string.Equals(previousServiceName, _process.ServiceName, StringComparison.OrdinalIgnoreCase))
        {
            _process.MarkNormal();
            return;
        }

        try
        {
            await ValidateTakeoverReadinessAsync(settings, cancellationToken);
            // The previous HostAgent may have prepared this service without recovery actions.
            ApplyTakeoverRecoveryBestEffort(_process.ServiceName, RunScChecked, _logger);
        }
        catch (Exception ex) when (IsExpectedTakeoverReadinessFailure(ex))
        {
            await FailTakeoverAsync(
                hostId,
                $"HostAgent takeover failed before retiring '{previousServiceName}': {ex.Message}",
                cancellationToken);
            throw;
        }

        var serviceAccountName = settings.UseDelayedAutoStartForCustomAccounts
            ? WindowsServiceControl.Instance.GetServiceStartName(_process.ServiceName)
            : null;
        var previousExecutablePath = WindowsServiceQuery.TryGetServiceExecutablePath(previousServiceName);

        await RetirePreviousServiceForTakeoverAsync(
            previousServiceName,
            previousExecutablePath,
            _logger,
            ct => _repository.RequestHostAgentQuiesceAsync(
                hostId,
                previousServiceName,
                $"Takeover by {_process.ServiceName}",
                ct),
            () => StopServiceIfRunning(previousServiceName, settings.SelfUpgrade.TakeoverStopTimeoutSeconds),
            ct => _repository.MarkHostAgentQuiescedAsync(hostId, previousServiceName, ct),
            () =>
            {
                if (settings.SelfUpgrade.DeletePreviousServiceAfterTakeover)
                {
                    DeleteServiceIfExists(previousServiceName);
                }
            },
            () => TryDeletePreviousInstallDirectory(previousServiceName, previousExecutablePath, settings, cancellationToken),
            cancellationToken);

        var executablePath = FindHostAgentExecutable(AppContext.BaseDirectory);
        RunScChecked(CreateServiceArguments(
            "config",
            _process.ServiceName,
            executablePath,
            CreateNormalArguments(_process.ServiceName),
            _process.Version,
            serviceAccountName,
            settings.UseDelayedAutoStartForCustomAccounts));
        WriteNormalSettings(AppContext.BaseDirectory, _process.ServiceName);
        _process.MarkNormal();
        var currentDesired = await _repository.GetDesiredHostAgentUpgradeAsync(hostKey, cancellationToken);
        var artifactId = currentDesired is not null && IsCurrentVersion(currentDesired)
            ? currentDesired.ArtifactId
            : (int?)null;

        await _repository.PublishHostAgentRuntimeStateAsync(
            hostId,
            _process,
            HostAgentRuntimeMode.Normal,
            artifactId,
            AppContext.BaseDirectory,
            isActive: true,
            $"HostAgent takeover completed for host '{hostKey}'.",
            cancellationToken);

        await CleanupSupersededHostAgentServicesAsync(hostKey, hostId, currentDesired, cancellationToken);

        _logger.LogInformation(
            "Completed HostAgent takeover. CurrentService={CurrentService}, PreviousService={PreviousService}",
            _process.ServiceName,
            previousServiceName);
    }

    internal static async Task RetirePreviousServiceForTakeoverAsync(
        string previousServiceName,
        string? previousExecutablePath,
        ILogger logger,
        Func<CancellationToken, Task> requestQuiesceAsync,
        Action stopService,
        Func<CancellationToken, Task> markQuiescedAsync,
        Action deleteService,
        Action deleteInstallDirectory,
        CancellationToken cancellationToken)
    {
        if (!HostAgentServiceNames.IsHostAgentWindowsServiceExecutable(previousExecutablePath))
        {
            if (string.IsNullOrWhiteSpace(previousExecutablePath))
            {
                logger.LogWarning(
                    "Leaving previous service alone during takeover because its executable path could not be read. Service={ServiceName}",
                    previousServiceName);
            }
            else
            {
                logger.LogWarning(
                    "Leaving previous service alone during takeover because its executable is not the HostAgent executable. Service={ServiceName}, ExecutablePath={ExecutablePath}",
                    previousServiceName,
                    previousExecutablePath);
            }

            return;
        }

        // Keep repository state changes inside the same guard as the service and directory
        // actions: a service left untouched, or one that no longer exists, was not quiesced.
        await requestQuiesceAsync(cancellationToken);
        stopService();
        await markQuiescedAsync(cancellationToken);
        deleteService();
        deleteInstallDirectory();
    }

    private async Task ValidateTakeoverReadinessAsync(
        HostAgentSettings settings,
        CancellationToken cancellationToken)
    {
        _ = FindHostAgentExecutable(AppContext.BaseDirectory);

        var credentialKeys = GetRequiredCredentialKeys(settings)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (credentialKeys.Length == 0)
        {
            return;
        }

        if (!settings.CredentialStore.IsEnabled())
        {
            throw new InvalidOperationException(
                "HostAgent takeover requires stored credentials, but HostAgent:CredentialStore:AutomationMode is Disabled.");
        }

        foreach (var credentialKey in credentialKeys)
        {
            var credential = await _credentialStore.TryReadCredentialAsync(credentialKey, cancellationToken);
            if (credential is null)
            {
                throw new InvalidOperationException(
                    $"HostAgent takeover credential '{credentialKey}' could not be resolved from the credential store.");
            }
        }
    }

    private async Task FailTakeoverAsync(
        Guid hostId,
        string statusMessage,
        CancellationToken cancellationToken)
    {
        // Quiesced stops this process; the mode then stays Failed so the shutdown publish
        // reports the failed takeover instead of an ordinary stop.
        _process.MarkQuiesced();
        _process.MarkFailed();
        await _repository.PublishHostAgentRuntimeStateAsync(
            hostId,
            _process,
            HostAgentRuntimeMode.Failed,
            artifactId: null,
            AppContext.BaseDirectory,
            isActive: false,
            statusMessage,
            cancellationToken);
        // No token available on the failed-takeover path; the unconditional delete
        // is intentional here (R6-D3).
        await _repository.ReleaseHostAgentLeaseAsync(hostId, _process.ServiceName, leaseToken: null, cancellationToken);

        _logger.LogError(
            "HostAgent takeover failed before the previous service was retired. CurrentService={CurrentService}, StatusMessage={StatusMessage}",
            _process.ServiceName,
            statusMessage);
    }

    internal static IEnumerable<string> GetRequiredCredentialKeys(HostAgentSettings settings)
    {
        if (!string.IsNullOrWhiteSpace(settings.SelfUpgrade.ServiceAccountPasswordCredentialKey))
        {
            yield return settings.SelfUpgrade.ServiceAccountPasswordCredentialKey.Trim();
        }

        if (settings.DeployWebApps)
        {
            if (!string.IsNullOrWhiteSpace(settings.IisAppPoolPasswordCredentialKey))
            {
                yield return settings.IisAppPoolPasswordCredentialKey.Trim();
            }

            foreach (var key in settings.IisAppPoolOverrides.Values
                .Select(static identity => identity.PasswordCredentialKey)
                .Where(static key => !string.IsNullOrWhiteSpace(key)))
            {
                yield return key.Trim();
            }
        }

        if (!settings.DeployServiceApps)
        {
            yield break;
        }

        var serviceAppCredentialKey = string.IsNullOrWhiteSpace(settings.ServiceAppPasswordCredentialKey)
                && ServiceAppDeploymentService.UsesSelfUpgradeAccount(settings)
            ? settings.SelfUpgrade.ServiceAccountPasswordCredentialKey
            : settings.ServiceAppPasswordCredentialKey;
        if (!string.IsNullOrWhiteSpace(serviceAppCredentialKey))
        {
            yield return serviceAppCredentialKey.Trim();
        }

        foreach (var key in settings.ServiceAppIdentityOverrides.Values
            .Select(static identity => identity.PasswordCredentialKey)
            .Where(static key => !string.IsNullOrWhiteSpace(key)))
        {
            yield return key.Trim();
        }
    }

    private static bool IsExpectedTakeoverReadinessFailure(Exception ex)
        => ex is InvalidOperationException
            or IOException
            or UnauthorizedAccessException
            or CryptographicException
            or FormatException;

    public async Task CleanupSupersededHostAgentServicesAsync(
        string hostKey,
        Guid hostId,
        HostAgentUpgradeDescriptor? desired,
        CancellationToken cancellationToken)
    {
        var settings = _settings.CurrentValue;
        HostAgentServiceNames.LogIgnoredLegacyHostAgentPrefixes(_logger, settings);
        if (!settings.SelfUpgrade.IsEnabled)
        {
            return;
        }

        // (R5-D3) Reuse the upgrade row resolved once for this cycle when the caller
        // supplied it; fall back to a query for callers that did not.
        desired ??= await _repository.GetDesiredHostAgentUpgradeAsync(hostKey, cancellationToken);
        if (desired is null || !IsCurrentVersion(desired))
        {
            return;
        }

        var expectedCurrentServiceName = ResolveServiceName(settings, desired);
        if (!string.Equals(expectedCurrentServiceName, _process.ServiceName, StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogWarning(
                "Skipping HostAgent cleanup because the current service name does not match the desired versioned service name. CurrentService={CurrentService}, ExpectedService={ExpectedService}",
                _process.ServiceName,
                expectedCurrentServiceName);
            return;
        }

        var serviceNamePrefix = ResolveServiceNamePrefix(settings, desired);
        foreach (var service in EnumerateSupersededHostAgentServices(settings, serviceNamePrefix))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.Equals(service.Name, _process.ServiceName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            await RemoveSupersededServiceIsolatedAsync(
                _process.ServiceName,
                service.Name,
                async () =>
                {
                    StopServiceIfRunning(service.Name, settings.SelfUpgrade.TakeoverStopTimeoutSeconds);
                    DeleteServiceIfExists(service.Name);
                    TryDeleteSupersededInstallDirectory(service.ExecutablePath, settings, cancellationToken);
                    await _repository.MarkHostAgentRetiredAsync(hostId, service.Name, _process.ServiceName, cancellationToken);
                },
                _logger);
        }

        CleanupOrphanedInstallDirectories(settings, serviceNamePrefix, cancellationToken);
    }

    /// <summary>
    /// Removes one superseded service without letting its failure, a stop timeout included, keep
    /// the remaining services and orphaned directories from being cleaned up.
    /// </summary>
    internal static async Task RemoveSupersededServiceIsolatedAsync(
        string currentServiceName,
        string supersededServiceName,
        Func<Task> removeAsync,
        ILogger logger)
    {
        try
        {
            await removeAsync();

            logger.LogInformation(
                "Removed superseded HostAgent service. CurrentService={CurrentService}, RemovedService={RemovedService}",
                currentServiceName,
                supersededServiceName);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(
                ex,
                "Could not remove superseded HostAgent service. CurrentService={CurrentService}, SupersededService={SupersededService}",
                currentServiceName,
                supersededServiceName);
        }
    }

    private bool IsCurrentVersion(HostAgentUpgradeDescriptor desired)
        => string.Equals(desired.Version, _process.Version, StringComparison.OrdinalIgnoreCase);

    private static string ResolveInstallPath(HostAgentSettings settings, HostAgentUpgradeDescriptor desired)
    {
        var root = ResolveInstallRoot(settings, desired);
        var folderName = "HostAgent-" + SanitizeForPath(desired.Version);
        return DeploymentPath.CombineUnderRoot(Path.GetFullPath(root), folderName, nameof(settings.SelfUpgrade.InstallRoot));
    }

    /// <summary>
    /// Resolves where an upgrade installs, preferring what this host is configured with over what
    /// the database asks for.
    /// </summary>
    /// <remarks>
    /// R8-P2-9. desired.InstallRoot is a database column, and it used to win over both
    /// SelfUpgrade.InstallRoot and ServicesRoot. Anyone able to write that column therefore chose
    /// where this SYSTEM service installed itself -- and the install path is where the upgrade
    /// writes the SQL connection string and copies the credential store, so the column was a
    /// direct route to both. The local configuration now wins; the database value is honoured only
    /// when it resolves inside a configured root, which keeps the per-host override working for
    /// the layouts that use it while removing the escalation.
    /// </remarks>
    private static string ResolveInstallRoot(HostAgentSettings settings, HostAgentUpgradeDescriptor desired)
    {
        var localRoot = new[] { settings.SelfUpgrade.InstallRoot, settings.ServicesRoot }
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))?.Trim();
        var requestedRoot = desired.InstallRoot?.Trim();

        if (!string.IsNullOrWhiteSpace(requestedRoot)
            && !string.IsNullOrWhiteSpace(localRoot)
            && OmpPathContainment.IsSameOrChildPath(localRoot, requestedRoot))
        {
            return requestedRoot;
        }

        if (!string.IsNullOrWhiteSpace(localRoot))
        {
            return localRoot;
        }

        // (R5-D10) No InstallRoot/ServicesRoot is configured, so the install root
        // falls back to the running directory. On web-only hosts the running
        // directory is itself the versioned 'HostAgent-<version>' folder, so
        // nesting the next upgrade inside it would deepen the path on every
        // upgrade. When the current base directory is already a versioned folder,
        // fall back to its PARENT so upgrades install as siblings and self-heal
        // without new required configuration.
        var baseDirectory = Path.GetFullPath(AppContext.BaseDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (Path.GetFileName(baseDirectory).StartsWith("HostAgent-", StringComparison.OrdinalIgnoreCase))
        {
            var parent = Path.GetDirectoryName(baseDirectory);
            if (!string.IsNullOrWhiteSpace(parent))
            {
                return parent;
            }
        }

        return AppContext.BaseDirectory;
    }

    private string ResolveServiceName(HostAgentSettings settings, HostAgentUpgradeDescriptor desired)
    {
        var prefix = ResolveServiceNamePrefix(settings, desired);
        return $"{prefix.Trim().TrimEnd('.')}.{SanitizeForServiceName(desired.Version)}";
    }

    private string ResolveServiceNamePrefix(HostAgentSettings settings, HostAgentUpgradeDescriptor desired)
    {
        var prefix = FirstNonEmpty(desired.ServiceNamePrefix, settings.SelfUpgrade.ServiceNamePrefix);
        if (string.IsNullOrWhiteSpace(prefix))
        {
            prefix = HostAgentServiceNames.TrimTrailingVersion(_process.ServiceName);
        }

        return prefix.Trim().TrimEnd('.');
    }

    private static void PrepareInstallDirectory(
        string sourceLocalPath,
        string installPath,
        CancellationToken cancellationToken)
    {
        var stagingPath = installPath + ".staging-" + Guid.NewGuid().ToString("N");
        try
        {
            if (File.Exists(sourceLocalPath))
            {
                ZipFile.ExtractToDirectory(sourceLocalPath, stagingPath, overwriteFiles: true);
            }
            else if (Directory.Exists(sourceLocalPath))
            {
                ArtifactDirectoryMirror.MirrorDirectory(sourceLocalPath, stagingPath, [], cancellationToken);
            }
            else
            {
                throw new DirectoryNotFoundException($"Provisioned HostAgent artifact path was not found: '{sourceLocalPath}'.");
            }

            // R8-P2-9. This is the most sensitive write in the codebase -- the install path is
            // where WriteTakeoverSettings puts the SQL connection string and where the credential
            // store is copied -- and it had no reparse check anywhere in the file. A junction on
            // the install path or a directory above it redirected a recursive SYSTEM delete and
            // then the credential write. The whole path is walked, not just the leaf.
            OmpReparsePointGuard.EnsureNoReparsePointInPath(
                installPath,
                Path.GetPathRoot(installPath) ?? string.Empty,
                "HostAgent install path");

            if (Directory.Exists(installPath))
            {
                Directory.Delete(installPath, recursive: true);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(installPath)!);
            Directory.Move(stagingPath, installPath);
        }
        finally
        {
            TryDeleteDirectory(stagingPath);
        }
    }

    private void WriteTakeoverSettings(
        HostAgentSettings settings,
        string installPath,
        HostAgentUpgradeDescriptor desired,
        string serviceName)
    {
        var targetSettingsPath = Path.Join(installPath, "appsettings.Production.json");
        var json = LoadCurrentSettingsJson() ?? new JsonObject(SettingsJsonNodeOptions);
        var hostAgent = GetOrCreateObject(json, "HostAgent");
        hostAgent["ServiceName"] = serviceName;
        hostAgent["Version"] = desired.Version;
        hostAgent["RuntimeMode"] = HostAgentRuntimeMode.Takeover;
        hostAgent["TakeoverFromServiceName"] = _process.ServiceName;
        hostAgent["HostKey"] = settings.HostKey;
        hostAgent["HostName"] = settings.HostName;
        hostAgent[nameof(HostAgentSettings.UseDelayedAutoStartForCustomAccounts)] = settings.UseDelayedAutoStartForCustomAccounts;
        hostAgent.Remove("IisAppPoolPassword");
        ScrubPlainTextIisOverridePasswords(hostAgent);
        ScrubReplacedServiceAppPasswords(hostAgent, settings);

        var selfUpgrade = GetOrCreateObject(hostAgent, "SelfUpgrade");
        selfUpgrade["ServiceAccountName"] = settings.SelfUpgrade.ServiceAccountName;
        selfUpgrade["ServiceAccountPasswordCredentialKey"] = settings.SelfUpgrade.ServiceAccountPasswordCredentialKey;
        selfUpgrade.Remove("ServiceAccountPassword");

        var credentialStore = GetOrCreateObject(hostAgent, "CredentialStore");
        var targetCredentialStorePath = Path.Join(installPath, "hostagent.credentials.json");
        TryCopyCredentialStoreFile(
            settings.CredentialStore,
            targetCredentialStorePath,
            settings.SelfUpgrade.ServiceAccountName);
        credentialStore["AutomationMode"] = settings.CredentialStore.AutomationMode;
        credentialStore["FilePath"] = targetCredentialStorePath;
        credentialStore["ProtectionScope"] = settings.CredentialStore.ProtectionScope;
        credentialStore["EntropyPurpose"] = settings.CredentialStore.EntropyPurpose;

        var connectionStrings = GetOrCreateObject(json, "ConnectionStrings");
        connectionStrings["OmpDb"] = _repository.GetConfiguredConnectionString();
        EnsureDefaultLoggingSettings(json);

        // The settings file carries the SQL connection string (R8-P2-9).
        OmpReparsePointGuard.EnsureNotReparsePoint(targetSettingsPath, "HostAgent settings file");
        Directory.CreateDirectory(Path.GetDirectoryName(targetSettingsPath)!);
        File.WriteAllText(
            targetSettingsPath,
            json.ToJsonString(new JsonSerializerOptions { WriteIndented = true }),
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    private static void ScrubPlainTextIisOverridePasswords(JsonObject hostAgent)
    {
        if (hostAgent["IisAppPoolOverrides"] is not JsonObject overrides)
        {
            return;
        }

        // Materialize before removal so the JsonObject collection is not mutated during enumeration.
        foreach (var identity in overrides.ToArray().Select(pair => pair.Value).OfType<JsonObject>())
        {
            identity.Remove("Password");
        }
    }

    /// <summary>
    /// Removes the clear-text service-app passwords that a credential key replaces. Service-app
    /// deployment never reads such a password. One without a key is the only source for its
    /// account and is kept.
    /// </summary>
    internal static void ScrubReplacedServiceAppPasswords(JsonObject hostAgent, HostAgentSettings settings)
    {
        if (!string.IsNullOrWhiteSpace(settings.ServiceAppPasswordCredentialKey)
            || (!string.IsNullOrWhiteSpace(settings.SelfUpgrade.ServiceAccountPasswordCredentialKey)
                && ServiceAppDeploymentService.UsesSelfUpgradeAccount(settings)))
        {
            hostAgent.Remove("ServiceAppPassword");
        }

        if (hostAgent["ServiceAppIdentityOverrides"] is not JsonObject overrides)
        {
            return;
        }

        foreach (var (key, value) in overrides.ToArray())
        {
            if (value is JsonObject identity
                && settings.ServiceAppIdentityOverrides.TryGetValue(key, out var configured)
                && !string.IsNullOrWhiteSpace(configured?.PasswordCredentialKey))
            {
                identity.Remove("Password");
            }
        }
    }

    private async Task<HostAgentUpgradeSettings> ResolveSelfUpgradeSettingsAsync(
        HostAgentUpgradeSettings settings,
        CancellationToken cancellationToken)
    {
        var result = new HostAgentUpgradeSettings
        {
            IsEnabled = settings.IsEnabled,
            InstallRoot = settings.InstallRoot,
            ServiceNamePrefix = settings.ServiceNamePrefix,
            ServiceAccountName = settings.ServiceAccountName,
            ServiceAccountPassword = settings.ServiceAccountPassword,
            ServiceAccountPasswordCredentialKey = settings.ServiceAccountPasswordCredentialKey,
            TakeoverStopTimeoutSeconds = settings.TakeoverStopTimeoutSeconds,
            DeletePreviousServiceAfterTakeover = settings.DeletePreviousServiceAfterTakeover,
            StartPreparedService = settings.StartPreparedService
        };

        if (string.IsNullOrWhiteSpace(result.ServiceAccountPasswordCredentialKey))
        {
            return result;
        }

        var credential = await _credentialStore.TryReadCredentialAsync(
            result.ServiceAccountPasswordCredentialKey,
            cancellationToken);
        if (credential is null)
        {
            throw new InvalidOperationException(
                $"HostAgent self-upgrade credential '{result.ServiceAccountPasswordCredentialKey}' could not be resolved from HostAgent credential store.");
        }

        if (string.IsNullOrWhiteSpace(result.ServiceAccountName))
        {
            result.ServiceAccountName = credential.UserName;
        }

        result.ServiceAccountPassword = credential.Password;
        return result;
    }

    private static string ResolveCredentialStoreFilePath(HostAgentCredentialStoreSettings settings)
        => string.IsNullOrWhiteSpace(settings.FilePath)
            ? Path.Join(AppContext.BaseDirectory, "hostagent.credentials.json")
            : settings.FilePath.Trim();

    private static void TryCopyCredentialStoreFile(
        HostAgentCredentialStoreSettings settings,
        string targetCredentialStorePath,
        string serviceAccountName)
    {
        var sourceCredentialStorePath = ResolveCredentialStoreFilePath(settings);
        if (!File.Exists(sourceCredentialStorePath))
        {
            return;
        }

        // Neither end of a credential-store copy may be a link (R8-P2-9): a link on the source
        // reads someone else's file into the new install, and one on the target writes the store
        // wherever it points.
        OmpReparsePointGuard.EnsureNotReparsePoint(sourceCredentialStorePath, "Credential store source");
        OmpReparsePointGuard.EnsureNotReparsePoint(targetCredentialStorePath, "Credential store target");

        var fullSourcePath = Path.GetFullPath(sourceCredentialStorePath);
        var fullTargetPath = Path.GetFullPath(targetCredentialStorePath);
        if (string.Equals(fullSourcePath, fullTargetPath, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(fullTargetPath)!);
        File.Copy(fullSourcePath, fullTargetPath, overwrite: true);
        // A copy inherits the target directory's ACL, not the source file's (B65).
        HostAgentCredentialStoreFileAcl.Apply(fullTargetPath, serviceAccountName);
    }

    private static void WriteNormalSettings(string installPath, string serviceName)
    {
        var targetSettingsPath = Path.Join(installPath, "appsettings.Production.json");
        if (!File.Exists(targetSettingsPath))
        {
            return;
        }

        var node = JsonNode.Parse(File.ReadAllText(targetSettingsPath), SettingsJsonNodeOptions, LenientSettingsJsonOptions);
        if (node is not JsonObject json)
        {
            return;
        }

        var hostAgent = GetOrCreateObject(json, "HostAgent");
        hostAgent["ServiceName"] = serviceName;
        hostAgent["RuntimeMode"] = HostAgentRuntimeMode.Normal;
        hostAgent["TakeoverFromServiceName"] = string.Empty;

        File.WriteAllText(
            targetSettingsPath,
            json.ToJsonString(new JsonSerializerOptions { WriteIndented = true }),
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    // The .NET configuration loader that actually consumes these files tolerates
    // // comments and trailing commas, so parsing them with default (strict)
    // options threw JsonException on a perfectly working config — and because that
    // happened inside the self-upgrade after the target service was already
    // stopped, the fleet silently never upgraded, logging only a generic cycle
    // failure (R5-D8). Match the loader's leniency.
    private static readonly JsonDocumentOptions LenientSettingsJsonOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    // The configuration provider also compares keys case-insensitively. Apply
    // the same rule when merging packaged defaults with installer-written overrides.
    private static readonly JsonNodeOptions SettingsJsonNodeOptions = new() { PropertyNameCaseInsensitive = true };

    private static JsonObject? LoadCurrentSettingsJson()
    {
        JsonObject? merged = null;
        foreach (var path in new[] { "appsettings.json", "appsettings.Production.json" }
                     .Select(fileName => Path.Join(AppContext.BaseDirectory, fileName))
                     .Where(File.Exists))
        {
            merged = MergeSettingsJson(merged, File.ReadAllText(path));
        }

        return merged;
    }

    internal static JsonObject? MergeSettingsJson(JsonObject? merged, string json)
    {
        if (JsonNode.Parse(json, SettingsJsonNodeOptions, LenientSettingsJsonOptions) is JsonObject source)
        {
            merged ??= new JsonObject(SettingsJsonNodeOptions);
            MergeJsonObject(merged, source);
        }

        return merged;
    }

    private static void MergeJsonObject(JsonObject target, JsonObject source)
    {
        foreach (var (key, value) in source)
        {
            if (value is JsonObject sourceObject && target[key] is JsonObject targetObject)
            {
                MergeJsonObject(targetObject, sourceObject);
                continue;
            }

            target[key] = value?.DeepClone();
        }
    }

    internal static void EnsureDefaultLoggingSettings(JsonObject json)
    {
        if (json["Logging"] is null)
        {
            json["Logging"] = new JsonObject
            {
                ["LogLevel"] = new JsonObject
                {
                    ["Default"] = "Information",
                    ["Microsoft.Hosting.Lifetime"] = "Information"
                }
            };
        }

        if (json["NLog"] is not null)
        {
            return;
        }

        json["NLog"] = new JsonObject
        {
            ["autoReload"] = true,
            ["throwConfigExceptions"] = true,
            ["variables"] = new JsonObject
            {
                ["appName"] = DefaultNLogAppName,
                ["logDirectory"] = DefaultNLogDirectory
            },
            ["targets"] = new JsonObject
            {
                ["logfile"] = new JsonObject
                {
                    ["type"] = "File",
                    ["fileName"] = "${var:logDirectory}/${var:appName}-${shortdate}.log",
                    // The same 14-day limit as the checked-in appsettings.json. Without it
                    // a HostAgent that got its NLog section from here never removes a day file.
                    ["maxArchiveDays"] = 14,
                    ["layout"] = "${longdate}|${uppercase:${level}}|${logger}|${message}${onexception:inner= ${exception:format=tostring}}"
                },
                ["console"] = new JsonObject
                {
                    ["type"] = "Console",
                    ["layout"] = "${longdate}|${uppercase:${level}}|${logger}|${message}${onexception:inner= ${exception:format=tostring}}"
                }
            },
            ["rules"] = new JsonArray
            {
                new JsonObject
                {
                    ["logger"] = "Microsoft.Hosting.Lifetime",
                    ["minLevel"] = "Info",
                    ["writeTo"] = "console,logfile",
                    ["final"] = true
                },
                new JsonObject
                {
                    ["logger"] = "Microsoft.*",
                    ["maxLevel"] = "Info",
                    ["final"] = true
                },
                new JsonObject
                {
                    ["logger"] = "*",
                    ["minLevel"] = "Info",
                    ["writeTo"] = "console,logfile"
                }
            }
        };
    }

    private static JsonObject GetOrCreateObject(JsonObject parent, string propertyName)
    {
        if (parent[propertyName] is JsonObject existing)
        {
            return existing;
        }

        var created = new JsonObject();
        parent[propertyName] = created;
        return created;
    }

    /// <summary>
    /// Locates the HostAgent service executable under a staged upgrade root.
    /// </summary>
    /// <remarks>
    /// R8-P2-16..23. Whatever this returns is registered as the binary of a LocalSystem
    /// Windows service, so it is the single most consequential path resolution in the
    /// codebase. The recursive search followed junctions, which meant a link planted
    /// anywhere under the staged root could point the search -- and then the service --
    /// at an executable outside it. The enumeration now refuses to descend into reparse
    /// points, and the chosen file is checked against the root it was supposed to come
    /// from before it is handed back.
    /// </remarks>
    private static string FindHostAgentExecutable(string root)
    {
        var direct = Path.Join(root, HostAgentServiceNames.HostAgentWindowsServiceExecutableName);
        if (File.Exists(direct) && !OmpReparsePointGuard.IsReparsePoint(direct))
        {
            return direct;
        }

        var matches = Directory.Exists(root)
            ? Directory.EnumerateFiles(
                    root,
                    HostAgentServiceNames.HostAgentWindowsServiceExecutableName,
                    OmpReparsePointGuard.RecursiveNoFollow)
                .Where(path => !OmpReparsePointGuard.IsReparsePoint(path))
                .Where(path => OmpPathContainment.IsSameOrChildPath(root, path))
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToArray()
            : [];

        if (matches.Length == 1)
        {
            return matches[0];
        }

        throw new FileNotFoundException($"HostAgent executable was not found below '{root}'.");
    }

    private static string[] CreateTakeoverArguments(string serviceName, string previousServiceName)
        =>
        [
            $"--service-name={serviceName}",
            $"--runtime-mode={HostAgentRuntimeMode.Takeover}",
            $"--takeover-from={previousServiceName}"
        ];

    private static string[] CreateNormalArguments(string serviceName)
        => [$"--service-name={serviceName}"];

    internal static void EnsureService(
        string serviceName,
        string executablePath,
        IReadOnlyList<string> arguments,
        HostAgentUpgradeSettings upgradeSettings,
        string version,
        bool useDelayedAutoStartForCustomAccounts,
        bool serviceExists,
        Action<string[]> runScChecked)
    {
        var accountName = upgradeSettings.ServiceAccountName;
        if (useDelayedAutoStartForCustomAccounts && serviceExists && string.IsNullOrWhiteSpace(accountName))
        {
            accountName = WindowsServiceControl.Instance.GetServiceStartName(serviceName);
        }

        runScChecked(CreateServiceArguments(
            serviceExists ? "config" : "create",
            serviceName,
            executablePath,
            arguments,
            version,
            accountName,
            useDelayedAutoStartForCustomAccounts));

        if (OperatingSystem.IsWindows())
        {
            ApplyServiceAccountIfConfigured(serviceName, upgradeSettings);
        }

        runScChecked(["description", serviceName, "OpenModulePlatform HostAgent runtime service."]);
        runScChecked(CreateServiceRecoveryArguments(serviceName));
    }

    public static string[] CreateServiceRecoveryArguments(string serviceName)
        => ["failure", serviceName, "reset=", "86400", "actions=", "restart/5000/restart/30000/none/0"];

    internal static void ApplyTakeoverRecoveryBestEffort(
        string serviceName,
        Action<string[]> runScChecked,
        ILogger logger)
    {
        try
        {
            runScChecked(CreateServiceRecoveryArguments(serviceName));
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Could not refresh Windows service recovery actions during HostAgent takeover; continuing takeover. ServiceName={ServiceName}",
                serviceName);
        }
    }

    internal static string[] CreateServiceArguments(
        string verb,
        string serviceName,
        string executablePath,
        IReadOnlyList<string> arguments,
        string? version,
        string? accountName,
        bool useDelayedAutoStartForCustomAccounts)
        =>
        [
            verb,
            serviceName,
            "binPath=",
            CreateBinaryPath(executablePath, arguments),
            "start=",
            ServiceStartModePolicy.Resolve("auto", accountName, useDelayedAutoStartForCustomAccounts),
            "DisplayName=",
            ResolveServiceDisplayName(serviceName, version)
        ];

    private static string ResolveServiceDisplayName(string serviceName, string? version)
    {
        var trimmed = serviceName.Trim();
        if (!string.IsNullOrWhiteSpace(version)
            && trimmed.EndsWith("." + version.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            var prefix = trimmed[..^(version.Trim().Length + 1)];
            var baseDisplayName = prefix.Replace('.', ' ');
            if (!baseDisplayName.StartsWith("OMP", StringComparison.OrdinalIgnoreCase))
            {
                baseDisplayName = "OMP " + baseDisplayName;
            }

            return $"{baseDisplayName} {version.Trim()}";
        }

        return trimmed.StartsWith("OMP", StringComparison.OrdinalIgnoreCase)
            ? trimmed.Replace('.', ' ')
            : $"OMP {trimmed}";
    }

    [SupportedOSPlatform("windows")]
    private static void ApplyServiceAccountIfConfigured(string serviceName, HostAgentUpgradeSettings upgradeSettings)
    {
        if (string.IsNullOrWhiteSpace(upgradeSettings.ServiceAccountName))
        {
            return;
        }

        if (!OperatingSystem.IsWindows())
        {
            throw new InvalidOperationException("Configuring a Windows service account requires Windows.");
        }

        var startName = NormalizeAccountForSc(upgradeSettings.ServiceAccountName.Trim());
        var startPassword = RequiresPassword(startName)
            ? upgradeSettings.ServiceAccountPassword
            : null;

        ChangeServiceStartAccount(serviceName, startName, startPassword);
    }

    [SupportedOSPlatform("windows")]
    private static void ChangeServiceStartAccount(
        string serviceName,
        string startName,
        string? startPassword)
    {
        using var service = GetWindowsServiceManagementObject(serviceName);
        using var parameters = service.GetMethodParameters("Change");
        parameters["StartName"] = startName;
        parameters["StartPassword"] = startPassword;

        using var result = service.InvokeMethod("Change", parameters, null);
        var returnValue = Convert.ToUInt32(result?["ReturnValue"] ?? 0, CultureInfo.InvariantCulture);
        if (returnValue != 0)
        {
            throw new InvalidOperationException(
                $"Win32_Service.Change failed with return value {returnValue} for Windows service '{serviceName}'.");
        }
    }

    [SupportedOSPlatform("windows")]
    private static ManagementObject GetWindowsServiceManagementObject(string serviceName)
    {
        using var searcher = new ManagementObjectSearcher(
            "SELECT * FROM Win32_Service WHERE Name = " + QuoteWqlString(serviceName));

        foreach (ManagementObject service in searcher.Get())
        {
            return service;
        }

        throw new InvalidOperationException($"Windows service '{serviceName}' was not found.");
    }

    private static string QuoteWqlString(string value)
        => "'" + value
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("'", "\\'", StringComparison.Ordinal) + "'";

    private static string NormalizeAccountForSc(string value)
    {
        var normalized = value.Trim();
        if (normalized.Equals("NT AUTHORITY\\SYSTEM", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("LocalSystem", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals(".\\LocalSystem", StringComparison.OrdinalIgnoreCase))
        {
            return "LocalSystem";
        }

        return normalized;
    }

    private static bool RequiresPassword(string userName)
    {
        var normalized = NormalizeAccountForSc(userName);
        return !normalized.Equals("LocalSystem", StringComparison.OrdinalIgnoreCase)
            && !normalized.Equals("NT AUTHORITY\\LocalService", StringComparison.OrdinalIgnoreCase)
            && !normalized.Equals("NT AUTHORITY\\NetworkService", StringComparison.OrdinalIgnoreCase);
    }

    private static string CreateBinaryPath(string executablePath, IReadOnlyList<string> arguments)
    {
        var parts = new List<string> { Quote(executablePath) };
        parts.AddRange(arguments.Select(QuoteIfNeeded));
        return string.Join(" ", parts);
    }

    private static void StopServiceIfRunning(string serviceName, int timeoutSeconds)
    {
        var state = WindowsServiceQuery.GetServiceState(serviceName);
        if (state is null || state.Equals("STOPPED", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var result = WindowsServiceQuery.Run("stop", serviceName);
        if (result.ExitCode == 0)
        {
            WaitForServiceStoppedOrTerminate(serviceName, timeoutSeconds, timeoutSeconds);
            return;
        }

        if (result.IsServiceNotFound())
        {
            return;
        }

        if (result.IsServiceControlTemporarilyUnavailable())
        {
            WaitForServiceStoppedOrTerminate(serviceName, Math.Min(timeoutSeconds, 5), timeoutSeconds);
            return;
        }

        throw new InvalidOperationException($"sc.exe failed with exit code {result.ExitCode}: {result.CombinedOutput.Trim()}");
    }

    private static void WaitForServiceStoppedOrTerminate(string serviceName, int gracefulStopSeconds, int terminateTimeoutSeconds)
    {
        if (TryWaitForServiceState(serviceName, "STOPPED", Math.Max(gracefulStopSeconds, 1)))
        {
            return;
        }

        TerminateServiceProcess(serviceName, terminateTimeoutSeconds);
    }

    private static void StartServiceIfStopped(string serviceName, int timeoutSeconds)
    {
        var state = WindowsServiceQuery.GetServiceState(serviceName);
        if (state is null)
        {
            throw new InvalidOperationException($"Windows service '{serviceName}' was not found.");
        }

        if (!state.Equals("RUNNING", StringComparison.OrdinalIgnoreCase))
        {
            RunScChecked("start", serviceName);
            WaitForServiceState(serviceName, "RUNNING", timeoutSeconds);
        }
    }

    private static void DeleteServiceIfExists(string serviceName)
    {
        if (WindowsServiceQuery.GetServiceState(serviceName) is null)
        {
            return;
        }

        RunScChecked("delete", serviceName);
    }

    private IReadOnlyList<HostAgentServiceCandidate> EnumerateSupersededHostAgentServices(
        HostAgentSettings settings,
        string serviceNamePrefix)
    {
        var prefix = serviceNamePrefix.Trim().TrimEnd('.');
        if (string.IsNullOrWhiteSpace(prefix))
        {
            return [];
        }

        return EnumerateHostAgentServices(settings, prefix)
            .Where(service =>
            {
                if (ShouldRemoveSupersededHostAgentService(service.Name, service.ExecutablePath, settings, prefix))
                {
                    return true;
                }

                if (string.IsNullOrWhiteSpace(service.ExecutablePath))
                {
                    _logger.LogWarning(
                        "Leaving superseded service candidate alone because its executable path could not be read. Service={ServiceName}",
                        service.Name);
                }
                else
                {
                    _logger.LogWarning(
                        "Leaving superseded service candidate alone because its executable is not the HostAgent executable. Service={ServiceName}, ExecutablePath={ExecutablePath}",
                        service.Name,
                        service.ExecutablePath);
                }

                return false;
            })
            .ToArray();
    }

    /// <summary>
    /// Whether both the service name and its executable identify a HostAgent that self-upgrade
    /// may remove. An unreadable or unrelated executable is never sufficient for removal.
    /// </summary>
    internal static bool ShouldRemoveSupersededHostAgentService(
        string serviceName,
        string? executablePath,
        HostAgentSettings settings,
        string serviceNamePrefix)
        => CreateHostAgentServiceFilter(settings, serviceNamePrefix)(serviceName)
            && HostAgentServiceNames.IsHostAgentWindowsServiceExecutable(executablePath);

    /// <summary>
    /// The filter self-upgrade uses to recognise HostAgent services: the built-in
    /// HostAgent prefixes, the configured legacy prefixes and the configured service-name
    /// prefix, never the independent Sentinel service.
    /// </summary>
    internal static Func<string, bool> CreateHostAgentServiceFilter(
        HostAgentSettings settings,
        string serviceNamePrefix)
    {
        var prefixes = HostAgentServiceNames.GetKnownPrefixes(settings, serviceNamePrefix);
        return serviceName => IsHostAgentServiceName(serviceName, prefixes);
    }

    private static IReadOnlyList<HostAgentServiceCandidate> EnumerateHostAgentServices(
        HostAgentSettings settings,
        string serviceNamePrefix)
    {
        var prefix = serviceNamePrefix.Trim().TrimEnd('.');
        if (string.IsNullOrWhiteSpace(prefix))
        {
            return [];
        }

        var result = WindowsServiceQuery.Run("queryex", "type=", "service", "state=", "all");
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"sc.exe failed with exit code {result.ExitCode}: {result.CombinedOutput.Trim()}");
        }

        var isHostAgentService = CreateHostAgentServiceFilter(settings, prefix);
        var serviceNames = result.Output.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Trim())
            .Where(line => line.StartsWith("SERVICE_NAME:", StringComparison.OrdinalIgnoreCase))
            .Select(line => line["SERVICE_NAME:".Length..].Trim())
            .Where(isHostAgentService)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return serviceNames
            .Select(name => new HostAgentServiceCandidate(name, WindowsServiceQuery.TryGetServiceExecutablePath(name)))
            .ToArray();
    }

    private static bool IsHostAgentServiceName(string serviceName, IEnumerable<string> serviceNamePrefixes)
        // The independent alarm service shares the prefix but must never participate
        // in takeover, retirement or superseded-service cleanup.
        => !string.Equals(serviceName, "OMP.HostAgent.Sentinel", StringComparison.OrdinalIgnoreCase)
            && serviceNamePrefixes.Any(prefix =>
            string.Equals(serviceName, prefix, StringComparison.OrdinalIgnoreCase)
            || serviceName.StartsWith(prefix + ".", StringComparison.OrdinalIgnoreCase));

    private void TryDeletePreviousInstallDirectory(
        string previousServiceName,
        string? previousExecutablePath,
        HostAgentSettings settings,
        CancellationToken cancellationToken)
    {
        try
        {
            TryDeleteSupersededInstallDirectory(previousExecutablePath, settings, cancellationToken);
        }
        catch (IOException ex)
        {
            _logger.LogWarning(
                ex,
                "Could not remove previous HostAgent install directory after takeover. CurrentService={CurrentService}, PreviousService={PreviousService}",
                _process.ServiceName,
                previousServiceName);
        }
        catch (UnauthorizedAccessException ex)
        {
            _logger.LogWarning(
                ex,
                "Could not remove previous HostAgent install directory after takeover because access was denied. CurrentService={CurrentService}, PreviousService={PreviousService}",
                _process.ServiceName,
                previousServiceName);
        }
    }

    private static void TryDeleteSupersededInstallDirectory(
        string? executablePath,
        HostAgentSettings settings,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            return;
        }

        var installDirectory = Path.GetDirectoryName(executablePath);
        if (string.IsNullOrWhiteSpace(installDirectory) || !Directory.Exists(installDirectory))
        {
            return;
        }

        var allowedRoot = FirstNonEmpty(settings.SelfUpgrade.InstallRoot, settings.ServicesRoot, AppContext.BaseDirectory);
        var fullAllowedRoot = EnsureTrailingDirectorySeparator(Path.GetFullPath(allowedRoot));
        var fullInstallDirectory = Path.GetFullPath(installDirectory);
        var currentInstallDirectory = Path.GetFullPath(AppContext.BaseDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.Equals(fullInstallDirectory, currentInstallDirectory, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (!fullInstallDirectory.StartsWith(fullAllowedRoot, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var folderName = Path.GetFileName(fullInstallDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (!folderName.StartsWith("HostAgent-", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (IsDirectoryProtectedByCredentialStore(fullInstallDirectory, settings))
        {
            return;
        }

        DirectoryDeletion.DeleteWithRetry(fullInstallDirectory, cancellationToken);
    }

    private void CleanupOrphanedInstallDirectories(
        HostAgentSettings settings,
        string serviceNamePrefix,
        CancellationToken cancellationToken)
    {
        var allowedRoot = FirstNonEmpty(settings.SelfUpgrade.InstallRoot, settings.ServicesRoot, AppContext.BaseDirectory);
        if (!Directory.Exists(allowedRoot))
        {
            return;
        }

        var services = EnumerateHostAgentServices(settings, serviceNamePrefix);
        var protectedDirectories = services
            .Select(service => service.ExecutablePath)
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => Path.GetDirectoryName(path!))
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => Path.GetFullPath(path!))
            .Append(Path.GetFullPath(AppContext.BaseDirectory))
            .Concat(GetCredentialStoreProtectedDirectories(settings))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var directories = Directory
            .EnumerateDirectories(allowedRoot, "HostAgent-*", SearchOption.TopDirectoryOnly)
            .Select(Path.GetFullPath);
        foreach (var fullDirectory in SelectOrphanedInstallDirectoriesForCleanup(
                     services,
                     directories,
                     protectedDirectories,
                     _logger))
        {
            try
            {
                DirectoryDeletion.DeleteWithRetry(fullDirectory, cancellationToken);
            }
            catch (IOException ex)
            {
                _logger.LogDebug(ex, "Could not remove orphaned HostAgent install directory. Directory={Directory}", fullDirectory);
            }
            catch (UnauthorizedAccessException ex)
            {
                _logger.LogDebug(ex, "Could not remove orphaned HostAgent install directory because access was denied. Directory={Directory}", fullDirectory);
            }
        }
    }

    internal static IReadOnlyList<string> SelectOrphanedInstallDirectoriesForCleanup(
        IReadOnlyList<HostAgentServiceCandidate> services,
        IEnumerable<string> directories,
        IReadOnlySet<string> protectedDirectories,
        ILogger logger)
    {
        var unreadableService = services.FirstOrDefault(service => string.IsNullOrWhiteSpace(service.ExecutablePath));
        if (unreadableService is not null)
        {
            logger.LogWarning(
                "Skipping orphaned HostAgent install directory cleanup because a service executable path could not be read and its install directory is unknown. Service={ServiceName}",
                unreadableService.Name);
            return [];
        }

        return directories
            .Where(directory => !protectedDirectories.Contains(directory))
            .ToArray();
    }

    private static string EnsureTrailingDirectorySeparator(string path)
        => path.EndsWith(Path.DirectorySeparatorChar)
            ? path
            : path + Path.DirectorySeparatorChar;

    private static IEnumerable<string> GetCredentialStoreProtectedDirectories(HostAgentSettings settings)
    {
        var credentialStorePath = ResolveCredentialStoreFilePath(settings.CredentialStore);
        if (string.IsNullOrWhiteSpace(credentialStorePath))
        {
            yield break;
        }

        var directory = Path.GetDirectoryName(Path.GetFullPath(credentialStorePath));
        if (!string.IsNullOrWhiteSpace(directory))
        {
            yield return directory;
        }
    }

    private static bool IsDirectoryProtectedByCredentialStore(
        string installDirectory,
        HostAgentSettings settings)
    {
        var credentialStorePath = ResolveCredentialStoreFilePath(settings.CredentialStore);
        if (string.IsNullOrWhiteSpace(credentialStorePath))
        {
            return false;
        }

        var fullInstallDirectory = EnsureTrailingDirectorySeparator(Path.GetFullPath(installDirectory));
        var fullCredentialStorePath = Path.GetFullPath(credentialStorePath);
        return fullCredentialStorePath.StartsWith(fullInstallDirectory, StringComparison.OrdinalIgnoreCase);
    }

    private static void WaitForServiceState(string serviceName, string desiredState, int timeoutSeconds)
    {
        if (TryWaitForServiceState(serviceName, desiredState, timeoutSeconds))
        {
            return;
        }

        throw new TimeoutException($"Windows service '{serviceName}' did not reach state '{desiredState}' within {timeoutSeconds} seconds.");
    }

    private static bool TryWaitForServiceState(string serviceName, string desiredState, int timeoutSeconds)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(timeoutSeconds);
        while (DateTimeOffset.UtcNow < deadline)
        {
            var state = WindowsServiceQuery.GetServiceState(serviceName);
            if (state is null && desiredState.Equals("DELETED", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (state is not null && state.Equals(desiredState, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            Thread.Sleep(250);
        }

        return false;
    }

    private static int? GetServiceProcessId(string serviceName)
    {
        var result = WindowsServiceQuery.Run("queryex", serviceName);
        if (result.ExitCode != 0)
        {
            return result.IsServiceNotFound()
                ? null
                : throw new InvalidOperationException(result.CombinedOutput.Trim());
        }

        foreach (var line in result.Output.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries))
        {
            var pidIndex = line.IndexOf("PID", StringComparison.OrdinalIgnoreCase);
            if (pidIndex < 0)
            {
                continue;
            }

            var separatorIndex = line.IndexOf(':', pidIndex);
            if (separatorIndex < 0)
            {
                continue;
            }

            var value = line[(separatorIndex + 1)..].Trim();
            if (int.TryParse(value, out var processId) && processId > 0)
            {
                return processId;
            }
        }

        return null;
    }

    private static void TerminateServiceProcess(string serviceName, int timeoutSeconds)
    {
        var processId = GetServiceProcessId(serviceName);
        if (processId is null)
        {
            WaitForServiceState(serviceName, "STOPPED", timeoutSeconds);
            return;
        }

        try
        {
            using var process = Process.GetProcessById(processId.Value);
            process.Kill(entireProcessTree: true);
            if (!process.WaitForExit(Math.Max(timeoutSeconds, 1) * 1000))
            {
                throw new TimeoutException($"Windows service process '{serviceName}' with PID {processId.Value} did not exit within {timeoutSeconds} seconds.");
            }
        }
        catch (ArgumentException)
        {
            // The service process exited between queryex and Kill. The SCM state check below confirms completion.
        }

        WaitForServiceState(serviceName, "STOPPED", Math.Max(timeoutSeconds, 5));
    }

    private static void RunScChecked(params string[] arguments)
        => RunScChecked(WindowsServiceQuery.Run, arguments);

    internal static void RunScChecked(Func<string[], ScCommandResult> scRunner, params string[] arguments)
    {
        var result = scRunner(arguments);
        var operation = arguments.Length > 0 ? arguments[0] : string.Empty;
        var serviceAlreadyRunning = operation.Equals("start", StringComparison.OrdinalIgnoreCase)
            && result.ExitCode == ScServiceAlreadyRunningExitCode;
        // Another start request may win the race after the state query. The desired state
        // is already reached, and the caller confirms it by waiting for RUNNING.
        if (result.ExitCode != 0 && !serviceAlreadyRunning)
        {
            throw new InvalidOperationException($"sc.exe failed with exit code {result.ExitCode}: {result.CombinedOutput.Trim()}");
        }
    }

    private static string FirstNonEmpty(params string?[] values)
        => values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))?.Trim()
            ?? throw new InvalidOperationException("A required HostAgent self-upgrade path was not configured.");

    private static string SanitizeForPath(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return new string(value.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray()).Trim('.', ' ');
    }

    private static string SanitizeForServiceName(string value)
    {
        var chars = value.Select(ch => char.IsLetterOrDigit(ch) || ch is '.' or '-' or '_' ? ch : '_').ToArray();
        return new string(chars).Trim('.', ' ');
    }

    private static string Quote(string value)
        => '"' + value.Replace("\"", "\\\"", StringComparison.Ordinal) + '"';

    private static string QuoteIfNeeded(string value)
        => value.Contains(' ', StringComparison.Ordinal) ? Quote(value) : value;

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException)
        {
            // Best-effort staging cleanup: the next upgrade creates a unique staging folder, so locked leftovers are harmless.
        }
        catch (UnauthorizedAccessException)
        {
            // Best-effort staging cleanup: lack of delete permission should not mask the actual self-upgrade result.
        }
    }

    internal sealed record HostAgentServiceCandidate(string Name, string? ExecutablePath);
}

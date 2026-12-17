using System.Data.Common;
using OpenModulePlatform.Artifacts;
using OpenModulePlatform.HostAgent.Runtime.Models;
using OpenModulePlatform.HostAgent.Runtime.Services;

namespace OpenModulePlatform.HostAgent.Runtime.Tests.Services;

public sealed class FakeOmpHostArtifactRepository : IOmpHostArtifactRepository
{
    public Dictionary<string, string?> DeploymentSettings { get; } = [];
    public Exception? DeploymentSettingsException { get; set; }
    public int DeploymentSettingsReads { get; private set; }
    public int AppLeaseCalls { get; private set; }
    public DateTime LeaseNowUtc { get; set; } = DateTime.UtcNow;
    public Dictionary<string, AppDeploymentLeaseResult> AppLeases { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<(string ScopeKey, string? Reason)> ReleasedAppLeases { get; } = [];

    public Task<IReadOnlyDictionary<string, string?>> ReadDeploymentLockSettingsAsync(CancellationToken ct)
    {
        DeploymentSettingsReads++;
        if (DeploymentSettingsException is not null) throw DeploymentSettingsException;
        return Task.FromResult<IReadOnlyDictionary<string, string?>>(DeploymentSettings);
    }

    public Task<AppDeploymentLeaseResult> AcquireAppDeploymentLeaseAsync(
        string scopeKey, Guid hostId, string reason, int leaseSeconds, CancellationToken ct)
    {
        lock (AppLeases)
        {
            AppLeaseCalls++;
            var blocker = AppLeases.FirstOrDefault(pair => pair.Value.HostId != hostId
                && pair.Value.LeaseUntilUtc > LeaseNowUtc
                && (pair.Key == scopeKey || pair.Key == "host:*" || scopeKey == "host:*")).Value;
            if (blocker is not null) return Task.FromResult(blocker with { Acquired = false });
            AppLeases.TryGetValue(scopeKey, out var existing);
            if (existing is not null && existing.HostId != hostId && existing.LeaseUntilUtc > LeaseNowUtc)
                return Task.FromResult(existing with { Acquired = false });
            var lease = new AppDeploymentLeaseResult(true, hostId, hostId.ToString(), Guid.NewGuid(),
                LeaseNowUtc.AddSeconds(leaseSeconds), existing is not null && existing.LeaseUntilUtc <= LeaseNowUtc);
            AppLeases[scopeKey] = lease;
            return Task.FromResult(lease);
        }
    }

    public Task ReleaseAppDeploymentLeaseAsync(string scopeKey, Guid leaseToken, string? reason, CancellationToken ct)
    {
        lock (AppLeases)
        {
            if (AppLeases.TryGetValue(scopeKey, out var lease) && lease.LeaseToken == leaseToken)
            {
                AppLeases.Remove(scopeKey);
                ReleasedAppLeases.Add((scopeKey, reason));
            }
        }
        return Task.CompletedTask;
    }

    public HostDeploymentWorkItem? NextDeployment { get; set; }

    public TemplateMaterializationResult MaterializeResult { get; set; } = new(0, 0);

    public Exception? MaterializeException { get; set; }

    public bool BlockMaterializeUntilCancelled { get; set; }

    public bool RenewLeaseResult { get; set; } = true;

    public Exception? RenewLeaseException { get; set; }

    public int RenewLeaseCallCount { get; private set; }

    public List<CompletedDeployment> CompletedDeployments { get; } = [];

    public string? LastClaimHostKey { get; private set; }

    public string? LastClaimServiceName { get; private set; }

    public int? LastClaimLeaseSeconds { get; private set; }

    public int? LastClaimMaxAttempts { get; private set; }

    public string GetConfiguredConnectionString()
        => "Server=(local);Database=OpenModulePlatform;Integrated Security=true;TrustServerCertificate=true";

    public Task<HostAgentLeaseResult> TryAcquireHostAgentLeaseAsync(
        string hostKey,
        string serviceName,
        string runtimeMode,
        bool forceTakeover,
        int leaseSeconds,
        CancellationToken ct)
    {
        HostAgentLeaseCalls++;
        return Task.FromResult(new HostAgentLeaseResult(true, Guid.NewGuid(), Guid.NewGuid(), serviceName));
    }

    public int HostAgentLeaseCalls { get; private set; }

    public Task ReleaseHostAgentLeaseAsync(Guid hostId, string serviceName, Guid? leaseToken, CancellationToken ct)
        => Task.CompletedTask;

    public Task<bool> RenewHostAgentLeaseAsync(Guid hostId, Guid leaseToken, int leaseSeconds, CancellationToken ct)
        => Task.FromResult(true);

    /// <summary>
    /// Status messages published into the host runtime state, newest last. Used to assert
    /// that an isolated failure still reaches the operator (R12-F4).
    /// </summary>
    public List<string> PublishedRuntimeStatusMessages { get; } = [];

    public Task PublishHostAgentRuntimeStateAsync(
        Guid hostId,
        HostAgentProcessContext process,
        string runtimeMode,
        int? artifactId,
        string? installPath,
        bool isActive,
        string? statusMessage,
        CancellationToken ct,
        bool preserveExistingStatusMessage = false)
    {
        if (statusMessage is not null)
        {
            PublishedRuntimeStatusMessages.Add(statusMessage);
        }

        return Task.CompletedTask;
    }

    public Task MarkHostAgentQuiescedAsync(Guid hostId, string serviceName, CancellationToken ct)
        => Task.CompletedTask;

    public Task TouchHostHeartbeatAsync(string hostKey, CancellationToken ct)
        => Task.CompletedTask;

    public int EnabledHostCount { get; set; } = 1;

    public Exception? EnabledHostCountException { get; set; }

    public Task<int> GetEnabledHostCountAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (EnabledHostCountException is not null) throw EnabledHostCountException;
        return Task.FromResult(EnabledHostCount);
    }

    public async Task<TemplateMaterializationResult> MaterializeTemplatesForHostAsync(
        string hostKey,
        int? hostTemplateId,
        CancellationToken ct)
    {
        if (MaterializeException is not null)
        {
            throw MaterializeException;
        }

        if (BlockMaterializeUntilCancelled)
        {
            var blocker = new TaskCompletionSource();
            using var registration = ct.Register(() => blocker.TrySetCanceled());
            await blocker.Task;
        }

        ct.ThrowIfCancellationRequested();
        return MaterializeResult;
    }

    public Task<IReadOnlyList<ArtifactDescriptor>> GetDesiredArtifactsAsync(
        string hostKey,
        bool includeAppInstanceArtifacts,
        bool includeExplicitRequirements,
        int maxArtifacts,
        CancellationToken ct)
        => Task.FromResult<IReadOnlyList<ArtifactDescriptor>>([]);

    public Task<ArtifactDescriptor?> GetArtifactByIdAsync(
        string hostKey,
        int artifactId,
        string? desiredLocalPath,
        CancellationToken ct)
        => Task.FromResult<ArtifactDescriptor?>(null);

    public Task PublishResultAsync(ArtifactDescriptor artifact, ArtifactProvisioningResult result, CancellationToken ct)
        => Task.CompletedTask;

    public Task<IReadOnlyList<DeploymentRuntimeRecoveryCandidate>> GetWebAppDeploymentRecoveryCandidatesAsync(
        string hostKey,
        CancellationToken ct)
        => Task.FromResult<IReadOnlyList<DeploymentRuntimeRecoveryCandidate>>([]);

    public Task<IReadOnlyList<DeploymentRuntimeRecoveryCandidate>> GetServiceAppDeploymentRecoveryCandidatesAsync(
        string hostKey,
        CancellationToken ct)
        => Task.FromResult<IReadOnlyList<DeploymentRuntimeRecoveryCandidate>>([]);

    public IReadOnlyList<DeploySetConsistencyCheckResult> ConsistencyResults { get; set; } = [];

    public Task<IReadOnlyList<DeploySetConsistencyCheckResult>> GetDeploySetConsistencyResultsAsync(
        string hostKey,
        IReadOnlyList<int> artifactIds,
        CancellationToken ct)
        => Task.FromResult(ConsistencyResults);

    public List<WebAppDeploymentDescriptor> DesiredWebAppDeployments { get; set; } = [];

    public List<WebAppDeploymentResult> PublishedWebAppResults { get; } = [];

    public List<ServiceAppDeploymentDescriptor> DesiredServiceAppDeployments { get; set; } = [];

    public List<DisabledServiceAppServiceDescriptor> DisabledServiceAppServices { get; set; } = [];

    public List<(Guid AppInstanceId, bool Removed)> InactiveServiceResults { get; } = [];

    public Task PublishInactiveServiceAppResultAsync(string hostKey, DisabledServiceAppServiceDescriptor candidate, bool removed, CancellationToken ct)
    {
        InactiveServiceResults.Add((candidate.AppInstanceId, removed));
        return Task.CompletedTask;
    }

    public List<ServiceAppDeploymentResult> PublishedServiceAppResults { get; } = [];

    public Task<IReadOnlyList<WebAppDeploymentDescriptor>> GetDesiredWebAppDeploymentsAsync(
        string hostKey,
        int maxDeployments,
        CancellationToken ct)
        => Task.FromResult<IReadOnlyList<WebAppDeploymentDescriptor>>(DesiredWebAppDeployments);

    public Exception? DesiredServiceAppDeploymentsException { get; set; }

    public List<int> DesiredServiceAppMaxDeploymentsRequests { get; } = [];

    public Task<IReadOnlyList<ServiceAppDeploymentDescriptor>> GetDesiredServiceAppDeploymentsAsync(
        string hostKey,
        int maxDeployments,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (DesiredServiceAppDeploymentsException is not null)
        {
            throw DesiredServiceAppDeploymentsException;
        }

        DesiredServiceAppMaxDeploymentsRequests.Add(maxDeployments);
        return Task.FromResult<IReadOnlyList<ServiceAppDeploymentDescriptor>>(DesiredServiceAppDeployments);
    }

    public List<(string WorkerInstanceKey, int ProcessId)> LocalWorkerProcessTargets { get; set; } = [];

    public Exception? LocalWorkerProcessTargetsException { get; set; }

    public Task<IReadOnlyList<(string WorkerInstanceKey, int ProcessId)>> GetLocalWorkerProcessTargetsAsync(
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (LocalWorkerProcessTargetsException is not null)
        {
            throw LocalWorkerProcessTargetsException;
        }

        return Task.FromResult<IReadOnlyList<(string WorkerInstanceKey, int ProcessId)>>(LocalWorkerProcessTargets);
    }

    public Task<IReadOnlyList<DisabledServiceAppServiceDescriptor>> GetDisabledServiceAppServicesAsync(
        string hostKey,
        int maxDeployments,
        CancellationToken ct)
        => Task.FromResult<IReadOnlyList<DisabledServiceAppServiceDescriptor>>(DisabledServiceAppServices);

    public List<HostRuntimeFootprint> HostRuntimeFootprints { get; set; } = [];

    public Task<IReadOnlyList<HostRuntimeFootprint>> GetHostRuntimeFootprintsAsync(
        string hostKey,
        CancellationToken ct)
        => Task.FromResult<IReadOnlyList<HostRuntimeFootprint>>(HostRuntimeFootprints);

    public List<ArtifactConfigurationFileDescriptor> ArtifactConfigurationFiles { get; set; } = [];

    public Task<IReadOnlyList<ArtifactConfigurationFileDescriptor>> GetArtifactConfigurationFilesAsync(
        int artifactId,
        string hostKey,
        CancellationToken ct)
        => Task.FromResult<IReadOnlyList<ArtifactConfigurationFileDescriptor>>(ArtifactConfigurationFiles);

    public List<ConfigOverlayVersionSkip> VersionSkippedConfigOverlays { get; set; } = [];

    public Task<IReadOnlyList<ConfigOverlayVersionSkip>> GetVersionSkippedConfigOverlaysAsync(
        int artifactId,
        string hostKey,
        CancellationToken ct)
        => Task.FromResult<IReadOnlyList<ConfigOverlayVersionSkip>>(VersionSkippedConfigOverlays);

    public Task<IReadOnlyList<string>> GetRequiredConfigRootSectionsAsync(
        int artifactId,
        CancellationToken ct)
        => Task.FromResult<IReadOnlyList<string>>([]);

    public Task PublishAppDeploymentResultAsync(
        WebAppDeploymentDescriptor deployment,
        AppDeploymentResult result,
        CancellationToken ct)
    {
        PublishedWebAppResults.Add(new WebAppDeploymentResult(deployment, result));
        return Task.CompletedTask;
    }

    public Task PublishAppDeploymentResultAsync(
        ServiceAppDeploymentDescriptor deployment,
        AppDeploymentResult result,
        CancellationToken ct)
    {
        PublishedServiceAppResults.Add(new ServiceAppDeploymentResult(deployment, result));
        return Task.CompletedTask;
    }

    public Task<HostDeploymentWorkItem?> TryClaimNextHostDeploymentAsync(
        string hostKey,
        string serviceName,
        int leaseSeconds,
        int maxAttempts,
        CancellationToken ct)
    {
        LastClaimHostKey = hostKey;
        LastClaimServiceName = serviceName;
        LastClaimLeaseSeconds = leaseSeconds;
        LastClaimMaxAttempts = maxAttempts;
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(NextDeployment);
    }

    public Task<bool> CompleteHostDeploymentAsync(
        long hostDeploymentId,
        Guid leaseToken,
        bool succeeded,
        string outcomeMessage,
        CancellationToken ct)
    {
        CompletedDeployments.Add(new CompletedDeployment(hostDeploymentId, leaseToken, succeeded, outcomeMessage));
        return Task.FromResult(true);
    }

    public Task<bool> RenewHostDeploymentLeaseAsync(
        long hostDeploymentId,
        Guid leaseToken,
        int leaseSeconds,
        CancellationToken ct)
    {
        RenewLeaseCallCount++;
        ct.ThrowIfCancellationRequested();

        if (RenewLeaseException is not null)
        {
            throw RenewLeaseException;
        }

        return Task.FromResult(RenewLeaseResult);
    }

    public List<string> EnqueuedMaintenanceScanHostKeys { get; } = [];

    public List<OrphanHostCandidate> OrphanHostCandidates { get; set; } = [];

    public Task<bool> EnqueueMaintenanceScanJobAsync(
        string hostKey,
        string? requestedBy,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        EnqueuedMaintenanceScanHostKeys.Add(hostKey);
        return Task.FromResult(true);
    }

    public Task<IReadOnlyList<OrphanHostCandidate>> GetOrphanHostCandidatesAsync(
        Guid currentHostId,
        int maxCandidates,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<OrphanHostCandidate>>(OrphanHostCandidates);
    }

    public Func<DateTime> UtcNow { get; set; } = static () => DateTime.UtcNow;

    public List<(Guid HostId, string HealthKey, string Message)> RecordedWebAppHealthActions { get; } = [];

    public List<(Guid HostId, WebAppHealthProbeResult Probe)> UpsertedWebAppHealthStates { get; } = [];

    private readonly Dictionary<(Guid HostId, string HealthKey), DateTime> _webAppHealthLastActionUtc = [];

    public Task<WebAppHealthProbeResult> UpsertWebAppHealthStateAsync(
        Guid hostId,
        WebAppHealthProbeResult probe,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        probe.ConsecutiveFailures = probe.Status == WebAppHealthStatuses.Healthy
            ? 0
            : probe.ConsecutiveFailures + 1;
        if (_webAppHealthLastActionUtc.TryGetValue((hostId, probe.HealthKey), out var lastActionUtc))
        {
            probe.LastActionUtc = lastActionUtc;
        }
        UpsertedWebAppHealthStates.Add((hostId, CloneHealthProbe(probe)));
        return Task.FromResult(probe);
    }

    public List<(Guid HostId, string HealthKey)> DeletedStaleRuntimeHealthKeys { get; } = [];

    public Task<int> DeleteStaleRuntimeHealthStatesAsync(
        Guid hostId,
        IReadOnlyCollection<string> observedHealthKeys,
        IReadOnlyCollection<string> keyPrefixes,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var prefixes = keyPrefixes
            .Where(prefix => !string.IsNullOrWhiteSpace(prefix))
            .ToArray();
        if (prefixes.Length == 0)
        {
            return Task.FromResult(0);
        }

        var observed = new HashSet<string>(observedHealthKeys, StringComparer.OrdinalIgnoreCase);
        var removed = 0;
        for (var i = UpsertedWebAppHealthStates.Count - 1; i >= 0; i--)
        {
            var entry = UpsertedWebAppHealthStates[i];
            if (!entry.HostId.Equals(hostId)
                || !prefixes.Any(prefix => entry.Probe.HealthKey.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                || observed.Contains(entry.Probe.HealthKey))
            {
                continue;
            }

            UpsertedWebAppHealthStates.RemoveAt(i);
            DeletedStaleRuntimeHealthKeys.Add((entry.HostId, entry.Probe.HealthKey));
            removed++;
        }

        return Task.FromResult(removed);
    }

    public Task RecordWebAppHealthActionAsync(
        Guid hostId,
        string healthKey,
        string message,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        RecordedWebAppHealthActions.Add((hostId, healthKey, message));
        _webAppHealthLastActionUtc[(hostId, healthKey)] = UtcNow();
        return Task.CompletedTask;
    }

    private static WebAppHealthProbeResult CloneHealthProbe(WebAppHealthProbeResult probe)
        => new()
        {
            HealthKey = probe.HealthKey,
            AppKey = probe.AppKey,
            DisplayName = probe.DisplayName,
            ProbeUrl = probe.ProbeUrl,
            AppPoolName = probe.AppPoolName,
            Status = probe.Status,
            HttpStatusCode = probe.HttpStatusCode,
            ConsecutiveFailures = probe.ConsecutiveFailures,
            LastActionUtc = probe.LastActionUtc,
            ResponseSummary = probe.ResponseSummary,
            Error = probe.Error,
            RuntimeIntegrityReason = probe.RuntimeIntegrityReason,
            RuntimeIntegrityDirectory = probe.RuntimeIntegrityDirectory,
            RuntimeIntegrityVersion = probe.RuntimeIntegrityVersion
        };

    public sealed record CompletedDeployment(
        long HostDeploymentId,
        Guid LeaseToken,
        bool Succeeded,
        string OutcomeMessage);

    public sealed record WebAppDeploymentResult(
        WebAppDeploymentDescriptor Deployment,
        AppDeploymentResult Result);

    public sealed record ServiceAppDeploymentResult(
        ServiceAppDeploymentDescriptor Deployment,
        AppDeploymentResult Result);
}

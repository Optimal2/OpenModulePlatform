using Microsoft.Extensions.Logging;
using OpenModulePlatform.HostAgent.Runtime.Models;
using OpenModulePlatform.Shared.RuntimeIntegrity;

namespace OpenModulePlatform.HostAgent.Runtime.Services;

public enum RuntimeIntegrityState
{
    Unknown,
    Healthy,
    Unhealthy
}

/// <summary>
/// A process whose loaded .NET shared framework should be verified on the
/// HostAgent health round. <see cref="HealthKey"/> is the key used in
/// <c>omp.WebAppHealthStates</c> so the Portal Host deployments page shows the
/// latest state with the existing columns and no schema change.
/// </summary>
public sealed record RuntimeIntegrityProcessTarget(
    string Kind,
    string Name,
    string HealthKey,
    int? ProcessId);

public sealed record RuntimeIntegrityProcessState(
    RuntimeIntegrityProcessTarget Target,
    RuntimeIntegrityState State,
    string? RuntimeDirectory,
    string? FrameworkVersion,
    string? Reason);

/// <summary>Supplies the processes to verify on each health round.</summary>
public interface IRuntimeProcessTargetProvider
{
    Task<RuntimeIntegrityTargetSnapshot> GetTargetsAsync(CancellationToken cancellationToken);
}

/// <summary>
/// The targets observed on one health round together with per-category
/// completeness. A category whose enumeration failed, threw, or hit its cap is
/// incomplete, and stale rows under that category must be kept, never deleted.
/// <see cref="RetainedHealthKeys"/> holds keys that could not be resolved this
/// round (for example a transient service-control failure) and must be treated
/// as observed (kept) without being probed.
/// </summary>
public sealed record RuntimeIntegrityTargetSnapshot(
    IReadOnlyList<RuntimeIntegrityProcessTarget> Targets,
    IReadOnlyList<string> RetainedHealthKeys,
    bool ManagedServicesComplete,
    bool WorkerManagerServicesComplete,
    bool WorkerProcessesComplete);

/// <summary>Resolves the shared framework directory loaded by this process.</summary>
public interface IRuntimeSelfIntegrityProbe
{
    string? ResolveNetCoreAppDirectory();
}

public sealed class RuntimeSelfIntegrityProbe : IRuntimeSelfIntegrityProbe
{
    public string? ResolveNetCoreAppDirectory()
    {
        var coreLibraryLocation = typeof(object).Assembly.Location;
        return string.IsNullOrWhiteSpace(coreLibraryLocation)
            ? null
            : Path.GetDirectoryName(coreLibraryLocation);
    }
}

/// <summary>
/// Runs the runtime-integrity check as part of HostAgent's existing convergence
/// cycle (no separate timer). Verifies HostAgent's own loaded shared framework,
/// the loaded <c>coreclr.dll</c> directory of each managed service process and
/// worker process, and persists the state into the existing
/// <c>omp.WebAppHealthStates</c> table so the Portal shows one row per process.
/// Events are logged once per process per state change, never once per round.
/// </summary>
public sealed class RuntimeIntegrityHealthMonitor
{
    public const string HostAgentKind = "HostAgent";
    public const string ServiceKind = "Service";
    public const string WorkerKind = "Worker";

    public const string SelfHealthKey = "runtime:hostagent";

    private readonly IOmpHostArtifactRepository _repository;
    private readonly IServiceProcessRuntimeProbe _processRuntimeProbe;
    private readonly IRuntimeSelfIntegrityProbe _selfProbe;
    private readonly IRuntimeProcessTargetProvider _targetProvider;
    private readonly ILogger<RuntimeIntegrityHealthMonitor> _logger;
    private readonly TimeProvider _clock;
    private readonly object _stateLock = new();
    private readonly Dictionary<string, RuntimeIntegrityState> _lastStates = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _unrecoveredKeys = new(StringComparer.OrdinalIgnoreCase);

    public RuntimeIntegrityHealthMonitor(
        IOmpHostArtifactRepository repository,
        IServiceProcessRuntimeProbe processRuntimeProbe,
        IRuntimeSelfIntegrityProbe selfProbe,
        IRuntimeProcessTargetProvider targetProvider,
        ILogger<RuntimeIntegrityHealthMonitor> logger,
        TimeProvider? clock = null)
    {
        _repository = repository;
        _processRuntimeProbe = processRuntimeProbe;
        _selfProbe = selfProbe;
        _targetProvider = targetProvider;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
    }

    public async Task<IReadOnlyList<RuntimeIntegrityProcessState>> RunAsync(Guid hostId, CancellationToken cancellationToken)
    {
        var snapshot = await _targetProvider.GetTargetsAsync(cancellationToken);
        var now = _clock.GetUtcNow();
        var results = new List<RuntimeIntegrityProcessState>(snapshot.Targets.Count);
        var seenHealthKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var target in snapshot.Targets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(target.HealthKey) || !seenHealthKeys.Add(target.HealthKey))
            {
                continue;
            }

            var state = Evaluate(target, now);
            results.Add(state);
            await _repository.UpsertWebAppHealthStateAsync(hostId, BuildHealthRow(state), cancellationToken);
            LogStateChange(state);
        }

        foreach (var retainedHealthKey in snapshot.RetainedHealthKeys)
        {
            if (!string.IsNullOrWhiteSpace(retainedHealthKey))
            {
                seenHealthKeys.Add(retainedHealthKey);
            }
        }

        // A process that no longer exists (stopped service, removed worker)
        // must not keep its last Unhealthy row forever: drop this host's
        // runtime:* rows that no target produced this round, but only within
        // categories whose enumeration was complete. A failed or capped
        // enumeration keeps every row of that category, and a key the
        // provider could not resolve this round counts as observed above.
        // Rows with any other health key are never touched by the repository
        // method.
        await _repository.DeleteStaleRuntimeHealthStatesAsync(
            hostId,
            seenHealthKeys,
            CompleteCleanupPrefixes(snapshot),
            cancellationToken);

        return results;
    }

    private static IReadOnlyCollection<string> CompleteCleanupPrefixes(RuntimeIntegrityTargetSnapshot snapshot)
    {
        // Both managed-service sources share the runtime:service: prefix, so a
        // stale service row may only go when both were fully enumerated.
        var prefixes = new List<string>(capacity: 2);
        if (snapshot.ManagedServicesComplete && snapshot.WorkerManagerServicesComplete)
        {
            prefixes.Add(RuntimeProcessTargetProvider.RuntimeServiceHealthKeyPrefix);
        }

        if (snapshot.WorkerProcessesComplete)
        {
            prefixes.Add(RuntimeProcessTargetProvider.RuntimeWorkerHealthKeyPrefix);
        }

        return prefixes;
    }

    private RuntimeIntegrityProcessState Evaluate(RuntimeIntegrityProcessTarget target, DateTimeOffset now)
    {
        if (string.Equals(target.Kind, HostAgentKind, StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var directory = _selfProbe.ResolveNetCoreAppDirectory();
                // HostAgent is a Windows service / console host, not an ASP.NET Core
                // application, so only Microsoft.NETCore.App is loaded in-process.
                var result = RuntimeIntegrityScanner.Scan(
                    new RuntimeIntegrityCheckInput(directory, AspNetCoreAppDirectory: null),
                    now);
                return new RuntimeIntegrityProcessState(
                    target,
                    result.IsHealthy ? RuntimeIntegrityState.Healthy : RuntimeIntegrityState.Unhealthy,
                    directory,
                    ExtractFrameworkVersion(directory),
                    result.IsHealthy ? null : result.Reason);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                // Inconclusive self inspection is Unknown, never Unhealthy.
                return new RuntimeIntegrityProcessState(target, RuntimeIntegrityState.Unknown, null, null, ex.Message);
            }
        }

        if (target.ProcessId is not int processId || processId <= 0)
        {
            return new RuntimeIntegrityProcessState(target, RuntimeIntegrityState.Unknown, null, null, "The process id is not available.");
        }

        ServiceProcessRuntimeProbeResult probeResult;
        try
        {
            probeResult = _processRuntimeProbe.Probe(processId);
        }
        catch (Exception ex) when (ex is ArgumentException
            or InvalidOperationException
            or UnauthorizedAccessException
            or System.ComponentModel.Win32Exception
            or NotSupportedException)
        {
            // An inconclusive inspection stays Unknown, never Unhealthy.
            return new RuntimeIntegrityProcessState(target, RuntimeIntegrityState.Unknown, null, null, ex.Message);
        }

        var version = ExtractFrameworkVersion(probeResult.RuntimeDirectory);
        return probeResult.Status switch
        {
            ServiceProcessRuntimeStatus.Healthy => new RuntimeIntegrityProcessState(
                target, RuntimeIntegrityState.Healthy, probeResult.RuntimeDirectory, version, null),
            ServiceProcessRuntimeStatus.Missing => new RuntimeIntegrityProcessState(
                target,
                RuntimeIntegrityState.Unhealthy,
                probeResult.RuntimeDirectory,
                version,
                probeResult.Reason ?? $"Microsoft.NETCore.App directory '{probeResult.RuntimeDirectory}' is missing."),
            ServiceProcessRuntimeStatus.Incomplete => new RuntimeIntegrityProcessState(
                target,
                RuntimeIntegrityState.Unhealthy,
                probeResult.RuntimeDirectory,
                version,
                probeResult.Reason ?? $"Microsoft.NETCore.App directory '{probeResult.RuntimeDirectory}' is incomplete."),
            _ => new RuntimeIntegrityProcessState(
                target, RuntimeIntegrityState.Unknown, probeResult.RuntimeDirectory, version, probeResult.Reason)
        };
    }

    private static WebAppHealthProbeResult BuildHealthRow(RuntimeIntegrityProcessState state)
        => new()
        {
            HealthKey = state.Target.HealthKey,
            AppKey = "runtime",
            DisplayName = state.Target.Name,
            ProbeUrl = state.RuntimeDirectory ?? string.Empty,
            AppPoolName = string.Empty,
            Status = state.State switch
            {
                RuntimeIntegrityState.Healthy => WebAppHealthStatuses.Healthy,
                RuntimeIntegrityState.Unhealthy => WebAppHealthStatuses.Unhealthy,
                _ => WebAppHealthStatuses.Unknown
            },
            ResponseSummary = state.FrameworkVersion is null
                ? null
                : $"Microsoft.NETCore.App {state.FrameworkVersion}",
            Error = state.State == RuntimeIntegrityState.Unhealthy ? state.Reason : null
        };

    private void LogStateChange(RuntimeIntegrityProcessState state)
    {
        var key = $"{state.Target.HealthKey}|{state.Target.ProcessId}";
        RuntimeIntegrityState previousState;
        bool wasUnrecovered;
        lock (_stateLock)
        {
            if (!_lastStates.TryGetValue(key, out previousState))
            {
                previousState = RuntimeIntegrityState.Unknown;
            }

            if (previousState == state.State)
            {
                return;
            }

            // A process that was unhealthy has not recovered until it is seen
            // healthy again, even when it passes through Unknown first.
            wasUnrecovered = _unrecoveredKeys.Contains(key);
            if (state.State == RuntimeIntegrityState.Unhealthy)
            {
                _unrecoveredKeys.Add(key);
            }
            else if (state.State == RuntimeIntegrityState.Healthy)
            {
                _unrecoveredKeys.Remove(key);
            }

            _lastStates[key] = state.State;
        }

        if (state.State == RuntimeIntegrityState.Unhealthy)
        {
            _logger.LogError(
                "Runtime integrity unhealthy. Process={Process}, Kind={Kind}, ProcessId={ProcessId}, FrameworkDirectory={FrameworkDirectory}, FrameworkVersion={FrameworkVersion}, Reason={Reason}",
                state.Target.Name,
                state.Target.Kind,
                state.Target.ProcessId,
                state.RuntimeDirectory ?? "<unknown>",
                state.FrameworkVersion ?? "<unknown>",
                state.Reason ?? "<unknown>");
        }
        else if (state.State == RuntimeIntegrityState.Healthy && wasUnrecovered)
        {
            _logger.LogInformation(
                "Runtime integrity recovered. Process={Process}, Kind={Kind}, ProcessId={ProcessId}, State={State}, FrameworkDirectory={FrameworkDirectory}, FrameworkVersion={FrameworkVersion}",
                state.Target.Name,
                state.Target.Kind,
                state.Target.ProcessId,
                state.State,
                state.RuntimeDirectory ?? "<unknown>",
                state.FrameworkVersion ?? "<unknown>");
        }
        else if (previousState == RuntimeIntegrityState.Unhealthy
            && state.State == RuntimeIntegrityState.Unknown)
        {
            // The process did not come back healthy; it can no longer be
            // inspected at all (exited, access denied). That is a different
            // transition than a recovery and is logged as such, still once
            // per state change.
            _logger.LogInformation(
                "Runtime integrity no longer inspectable. Process={Process}, Kind={Kind}, ProcessId={ProcessId}, State={State}, FrameworkDirectory={FrameworkDirectory}, FrameworkVersion={FrameworkVersion}, Reason={Reason}",
                state.Target.Name,
                state.Target.Kind,
                state.Target.ProcessId,
                state.State,
                state.RuntimeDirectory ?? "<unknown>",
                state.FrameworkVersion ?? "<unknown>",
                state.Reason ?? "<unknown>");
        }
    }

    private static string? ExtractFrameworkVersion(string? frameworkDirectory)
    {
        if (string.IsNullOrWhiteSpace(frameworkDirectory))
        {
            return null;
        }

        // Parse both '\' and '/' explicitly so Windows runtime paths report the
        // same version on a Linux test runner.
        var trimmed = frameworkDirectory.Trim().TrimEnd('/', '\\');
        var lastSeparator = trimmed.LastIndexOfAny(['/', '\\']);
        var name = lastSeparator >= 0 ? trimmed[(lastSeparator + 1)..] : trimmed;
        return string.IsNullOrWhiteSpace(name) ? null : name;
    }
}

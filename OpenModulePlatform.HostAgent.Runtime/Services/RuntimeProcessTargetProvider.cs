using System.Management;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenModulePlatform.HostAgent.Runtime.Models;

namespace OpenModulePlatform.HostAgent.Runtime.Services;

/// <summary>
/// Enumerates the processes whose loaded .NET shared framework is verified on
/// each HostAgent health round: HostAgent itself, each running managed service
/// app (which includes WorkerManager) and each worker process WorkerManager has
/// reported in <c>omp.WorkerInstanceRuntimeStates</c>.
/// </summary>
public sealed class RuntimeProcessTargetProvider : IRuntimeProcessTargetProvider
{
    public const string RuntimeServiceHealthKeyPrefix = "runtime:service:";
    public const string RuntimeWorkerHealthKeyPrefix = "runtime:worker:";

    private readonly IOptionsMonitor<HostAgentSettings> _settings;
    private readonly IOmpHostArtifactRepository _repository;
    private readonly IWindowsServiceControl _serviceControl;
    private readonly ILogger<RuntimeProcessTargetProvider> _logger;

    public RuntimeProcessTargetProvider(
        IOptionsMonitor<HostAgentSettings> settings,
        IOmpHostArtifactRepository repository,
        IWindowsServiceControl serviceControl,
        ILogger<RuntimeProcessTargetProvider> logger)
    {
        _settings = settings;
        _repository = repository;
        _serviceControl = serviceControl;
        _logger = logger;
    }

    public async Task<RuntimeIntegrityTargetSnapshot> GetTargetsAsync(CancellationToken cancellationToken)
    {
        var settings = _settings.CurrentValue;
        var targets = new List<RuntimeIntegrityProcessTarget>();
        var retainedHealthKeys = new List<string>();
        var seenHealthKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        targets.Add(new RuntimeIntegrityProcessTarget(
            RuntimeIntegrityHealthMonitor.HostAgentKind,
            string.IsNullOrWhiteSpace(settings.ServiceName) ? "HostAgent" : settings.ServiceName,
            RuntimeIntegrityHealthMonitor.SelfHealthKey,
            Environment.ProcessId));
        seenHealthKeys.Add(RuntimeIntegrityHealthMonitor.SelfHealthKey);

        var managedServicesComplete = await AddManagedServiceTargetsAsync(
            settings, targets, retainedHealthKeys, seenHealthKeys, cancellationToken);
        var workerManagerServicesComplete = AddRunningWorkerManagerServiceTargets(targets, seenHealthKeys);
        var workerProcessesComplete = await AddWorkerProcessTargetsAsync(targets, seenHealthKeys, cancellationToken);

        return new RuntimeIntegrityTargetSnapshot(
            targets,
            retainedHealthKeys,
            managedServicesComplete,
            workerManagerServicesComplete,
            workerProcessesComplete);
    }

    private async Task<bool> AddManagedServiceTargetsAsync(
        HostAgentSettings settings,
        List<RuntimeIntegrityProcessTarget> targets,
        List<string> retainedHealthKeys,
        HashSet<string> seenHealthKeys,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<ServiceAppDeploymentDescriptor> deployments;
        var effectiveCap = Math.Max(1, settings.MaxArtifactsPerCycle);
        try
        {
            // Ask for one row more than the cap: a full page proves the
            // enumeration was truncated, in which case no service row may be
            // cleaned up as stale.
            var pageSize = effectiveCap == int.MaxValue ? effectiveCap : effectiveCap + 1;
            deployments = await _repository.GetDesiredServiceAppDeploymentsAsync(
                settings.ResolveHostKey(),
                pageSize,
                cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Could not enumerate managed service apps for runtime integrity checks.");
            return false;
        }

        var complete = deployments.Count <= effectiveCap;
        foreach (var deployment in deployments.Take(effectiveCap))
        {
            var serviceName = deployment.DeployedRuntimeName;
            if (string.IsNullOrWhiteSpace(serviceName))
            {
                continue;
            }

            var healthKey = $"{RuntimeServiceHealthKeyPrefix}{NormalizeKey(serviceName)}";
            if (!seenHealthKeys.Add(healthKey))
            {
                continue;
            }

            switch (ResolveServiceTarget(serviceName))
            {
                case (ServiceTargetResolution.Running, var processId):
                    targets.Add(new RuntimeIntegrityProcessTarget(
                        RuntimeIntegrityHealthMonitor.ServiceKind,
                        $"Service {serviceName}",
                        healthKey,
                        processId));
                    break;
                case (ServiceTargetResolution.Unknown, _):
                    // A transient service-control failure must not look like a
                    // vanished service: keep the row, but there is no process
                    // id to probe this round.
                    retainedHealthKeys.Add(healthKey);
                    break;
                case (ServiceTargetResolution.NotRunning, _):
                    break;
            }
        }

        return complete;
    }

    /// <summary>
    /// The filter that picks WorkerManager services out of the running-service listing:
    /// the built-in WorkerManager prefixes plus the configured legacy ones.
    /// </summary>
    internal static Func<string, bool> CreateWorkerManagerServiceFilter(HostAgentSettings settings)
    {
        var prefixes = HostAgentServiceNames.GetWorkerManagerPrefixes(settings);
        return serviceName => !string.IsNullOrWhiteSpace(serviceName)
            && HostAgentJobProcessor.IsServiceNameWithKnownPrefix(serviceName, prefixes);
    }

    private bool AddRunningWorkerManagerServiceTargets(
        List<RuntimeIntegrityProcessTarget> targets,
        HashSet<string> seenHealthKeys)
    {
        if (!OperatingSystem.IsWindows())
        {
            // WorkerManager services only exist on Windows; nothing to miss.
            return true;
        }

        var complete = true;
        var currentSettings = _settings.CurrentValue;
        HostAgentServiceNames.LogIgnoredLegacyPrefixes(
            _logger,
            currentSettings.LegacyWorkerManagerServiceNamePrefixes,
            nameof(HostAgentSettings.LegacyWorkerManagerServiceNamePrefixes));
        var isWorkerManagerService = CreateWorkerManagerServiceFilter(currentSettings);
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT Name, ProcessId, State FROM Win32_Service WHERE State = 'Running'");
            foreach (ManagementObject service in searcher.Get())
            {
                try
                {
                    var serviceName = service["Name"]?.ToString() ?? string.Empty;
                    if (!isWorkerManagerService(serviceName))
                    {
                        continue;
                    }

                    var processId = service["ProcessId"] is null
                        ? 0
                        : Convert.ToInt32(service["ProcessId"], System.Globalization.CultureInfo.InvariantCulture);
                    if (processId <= 0)
                    {
                        continue;
                    }

                    var healthKey = $"{RuntimeServiceHealthKeyPrefix}{NormalizeKey(serviceName)}";
                    if (!seenHealthKeys.Add(healthKey))
                    {
                        continue;
                    }

                    targets.Add(new RuntimeIntegrityProcessTarget(
                        RuntimeIntegrityHealthMonitor.ServiceKind,
                        $"Service {serviceName}",
                        healthKey,
                        processId));
                }
                catch (Exception ex) when (ex is ManagementException
                    or UnauthorizedAccessException
                    or System.ComponentModel.Win32Exception
                    or InvalidOperationException
                    or FormatException)
                {
                    // One unreadable service row must not discard the rest of
                    // the enumeration; the category is incomplete instead.
                    complete = false;
                    _logger.LogDebug(ex, "Could not read a WorkerManager service for runtime integrity checks.");
                }
                finally
                {
                    service.Dispose();
                }
            }
        }
        catch (Exception ex) when (ex is ManagementException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            _logger.LogDebug(ex, "Could not enumerate WorkerManager services for runtime integrity checks.");
            return false;
        }

        return complete;
    }

    private async Task<bool> AddWorkerProcessTargetsAsync(
        List<RuntimeIntegrityProcessTarget> targets,
        HashSet<string> seenHealthKeys,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<(string WorkerInstanceKey, int ProcessId)> workers;
        try
        {
            workers = await _repository.GetLocalWorkerProcessTargetsAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Could not enumerate worker processes for runtime integrity checks.");
            return false;
        }

        foreach (var (workerInstanceKey, processId) in workers)
        {
            if (!HostResourceCollector.IsLocalWorkerHostProcess(processId))
            {
                continue;
            }

            var healthKey = $"{RuntimeWorkerHealthKeyPrefix}{NormalizeKey(workerInstanceKey)}";
            if (!seenHealthKeys.Add(healthKey))
            {
                continue;
            }

            targets.Add(new RuntimeIntegrityProcessTarget(
                RuntimeIntegrityHealthMonitor.WorkerKind,
                $"Worker {workerInstanceKey}",
                healthKey,
                processId));
        }

        return true;
    }

    private enum ServiceTargetResolution
    {
        NotRunning,
        Running,
        Unknown
    }

    private (ServiceTargetResolution Resolution, int ProcessId) ResolveServiceTarget(string serviceName)
    {
        bool running;
        try
        {
            running = _serviceControl.IsServiceRunning(serviceName);
        }
        catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            _logger.LogDebug(ex, "Could not read state of managed service {ServiceName}.", serviceName);
            return (ServiceTargetResolution.Unknown, 0);
        }

        if (!running)
        {
            return (ServiceTargetResolution.NotRunning, 0);
        }

        int? pid;
        try
        {
            pid = _serviceControl.GetServiceProcessId(serviceName);
        }
        catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            _logger.LogDebug(ex, "Could not read process id of managed service {ServiceName}.", serviceName);
            return (ServiceTargetResolution.Unknown, 0);
        }

        // A null or non-positive process id is inconclusive by contract, never
        // proof that the service is gone.
        if (pid is not int processId || processId <= 0)
        {
            return (ServiceTargetResolution.Unknown, 0);
        }

        return (ServiceTargetResolution.Running, processId);
    }

    private static string NormalizeKey(string value)
    {
        var normalized = new string(value
            .Trim()
            .Select(static ch => char.IsLetterOrDigit(ch) || ch is '.' or '-' or '_' ? ch : '_')
            .ToArray());
        return normalized.Trim('_');
    }
}

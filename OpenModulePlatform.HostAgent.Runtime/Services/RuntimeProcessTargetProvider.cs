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
    private readonly OmpHostArtifactRepository _repository;
    private readonly IWindowsServiceControl _serviceControl;
    private readonly ILogger<RuntimeProcessTargetProvider> _logger;

    public RuntimeProcessTargetProvider(
        IOptionsMonitor<HostAgentSettings> settings,
        OmpHostArtifactRepository repository,
        IWindowsServiceControl serviceControl,
        ILogger<RuntimeProcessTargetProvider> logger)
    {
        _settings = settings;
        _repository = repository;
        _serviceControl = serviceControl;
        _logger = logger;
    }

    public async Task<IReadOnlyList<RuntimeIntegrityProcessTarget>> GetTargetsAsync(CancellationToken cancellationToken)
    {
        var settings = _settings.CurrentValue;
        var targets = new List<RuntimeIntegrityProcessTarget>();
        var seenHealthKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        targets.Add(new RuntimeIntegrityProcessTarget(
            RuntimeIntegrityHealthMonitor.HostAgentKind,
            string.IsNullOrWhiteSpace(settings.ServiceName) ? "HostAgent" : settings.ServiceName,
            RuntimeIntegrityHealthMonitor.SelfHealthKey,
            Environment.ProcessId));
        seenHealthKeys.Add(RuntimeIntegrityHealthMonitor.SelfHealthKey);

        await AddManagedServiceTargetsAsync(settings, targets, seenHealthKeys, cancellationToken);
        AddRunningWorkerManagerServiceTargets(targets, seenHealthKeys);
        await AddWorkerProcessTargetsAsync(targets, seenHealthKeys, cancellationToken);

        return targets;
    }

    private async Task AddManagedServiceTargetsAsync(
        HostAgentSettings settings,
        List<RuntimeIntegrityProcessTarget> targets,
        HashSet<string> seenHealthKeys,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<ServiceAppDeploymentDescriptor> deployments;
        try
        {
            deployments = await _repository.GetDesiredServiceAppDeploymentsAsync(
                settings.ResolveHostKey(),
                Math.Max(1, settings.MaxArtifactsPerCycle),
                cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Could not enumerate managed service apps for runtime integrity checks.");
            return;
        }

        foreach (var deployment in deployments)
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

            if (!TryGetRunningServiceProcessId(serviceName, out var processId))
            {
                continue;
            }

            targets.Add(new RuntimeIntegrityProcessTarget(
                RuntimeIntegrityHealthMonitor.ServiceKind,
                $"Service {serviceName}",
                healthKey,
                processId));
        }
    }

    private void AddRunningWorkerManagerServiceTargets(
        List<RuntimeIntegrityProcessTarget> targets,
        HashSet<string> seenHealthKeys)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT Name, ProcessId, State FROM Win32_Service WHERE State = 'Running'");
            foreach (ManagementObject service in searcher.Get())
            {
                try
                {
                    var serviceName = service["Name"]?.ToString() ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(serviceName)
                        || !HostAgentJobProcessor.IsServiceNameWithKnownPrefix(
                            serviceName,
                            HostAgentJobProcessor.KnownWorkerManagerServiceNamePrefixes))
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
                finally
                {
                    service.Dispose();
                }
            }
        }
        catch (Exception ex) when (ex is ManagementException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            _logger.LogDebug(ex, "Could not enumerate WorkerManager services for runtime integrity checks.");
        }
    }

    private async Task AddWorkerProcessTargetsAsync(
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
            return;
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
    }

    private bool TryGetRunningServiceProcessId(string serviceName, out int processId)
    {
        processId = 0;
        try
        {
            if (!_serviceControl.IsServiceRunning(serviceName))
            {
                return false;
            }

            var pid = _serviceControl.GetServiceProcessId(serviceName);
            if (pid is not int value || value <= 0)
            {
                return false;
            }

            processId = value;
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            _logger.LogDebug(ex, "Could not read process id of managed service {ServiceName}.", serviceName);
            return false;
        }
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

// File: OpenModulePlatform.Service.ExampleServiceAppModule/Services/ExampleServiceAppModuleWorkerEngine.cs
using OpenModulePlatform.Service.ExampleServiceAppModule.Models;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using System.Text.Json;

namespace OpenModulePlatform.Service.ExampleServiceAppModule.Services;

/// <summary>
/// Main orchestration loop for the example service-backed module.
/// </summary>
/// <remarks>
/// <para>
/// The worker loop demonstrates how a future OMP-hosted service can resolve its desired
/// state from <c>omp.AppInstances</c>, refresh module-owned configuration, publish heartbeat,
/// and process jobs only when the current runtime identity matches the configured policy.
/// </para>
/// <para>
/// This is intentionally simple example orchestration rather than a full HostAgent.
/// </para>
/// </remarks>
public sealed class ExampleServiceAppModuleWorkerEngine
{
    private readonly ILogger<ExampleServiceAppModuleWorkerEngine> _log;
    private readonly IOptionsMonitor<WorkerSettings> _workerSettings;
    private readonly AppInstanceRepository _appInstances;
    private readonly ExampleServiceAppModuleConfigService _configService;
    private readonly ExampleServiceAppModuleJobRepository _jobs;
    private readonly ExampleServiceAppModuleJobProcessor _processor;

    private DateTime _nextHeartbeatUtc = DateTime.MinValue;
    private DateTime _nextConfigRefreshUtc = DateTime.MinValue;
    private ExampleServiceAppModuleOptions? _config;
    private AppInstanceRepository.AppInstanceRuntime? _runtime;

    public ExampleServiceAppModuleWorkerEngine(
        ILogger<ExampleServiceAppModuleWorkerEngine> log,
        IOptionsMonitor<WorkerSettings> workerSettings,
        AppInstanceRepository appInstances,
        ExampleServiceAppModuleConfigService configService,
        ExampleServiceAppModuleJobRepository jobs,
        ExampleServiceAppModuleJobProcessor processor)
    {
        _log = log;
        _workerSettings = workerSettings;
        _appInstances = appInstances;
        _configService = configService;
        _jobs = jobs;
        _processor = processor;
    }

    public async Task ExecuteLoopAsync(CancellationToken stoppingToken)
    {
        var settings = _workerSettings.CurrentValue;
        var appInstanceId = settings.AppInstanceId;

        _log.LogInformation("Started. AppInstanceId={AppInstanceId}", appInstanceId);

        AppInstanceRepository.ObservedIdentity? observed = null;

        while (!stoppingToken.IsCancellationRequested)
        {
            settings = _workerSettings.CurrentValue;

            try
            {
                var now = DateTime.UtcNow;

                if (now >= _nextHeartbeatUtc)
                {
                    observed = await _appInstances.HeartbeatAsync(appInstanceId, stoppingToken);
                    _nextHeartbeatUtc = now.AddSeconds(Math.Max(1, settings.HeartbeatSeconds));
                }

                if (now >= _nextConfigRefreshUtc)
                {
                    ExampleServiceAppModuleConfigService.RefreshResult refresh;
                    try
                    {
                        refresh = await _configService.RefreshAsync(appInstanceId, stoppingToken);
                    }
                    catch (JsonException ex)
                    {
                        // ConfigJson is free text edited by an administrator. Stay inactive and
                        // read it again on the next refresh, so a correction needs no restart.
                        _log.LogError(
                            ex,
                            "The assigned configuration is not valid JSON for this service app. AppInstanceId={AppInstanceId}",
                            appInstanceId);
                        refresh = new ExampleServiceAppModuleConfigService.RefreshResult(null, null, "config_invalid");
                    }

                    _runtime = refresh.Runtime;
                    _config = refresh.Config;
                    _nextConfigRefreshUtc = now.AddSeconds(
                        Math.Max(1, settings.ConfigRefreshSeconds));

                    if (_runtime is null || _config is null)
                    {
                        _log.LogInformation(
                            "Service app inactive for current cycle. Reason={Reason}",
                            refresh.StateReason);
                    }
                }

                if (_runtime is null || _config is null || observed is null)
                {
                    await Task.Delay(
                        TimeSpan.FromSeconds(Math.Max(1, settings.PollSeconds)),
                        stoppingToken);
                    continue;
                }

                if (!IsExpectedIdentityMatch(_runtime, observed, out var mismatchReason))
                {
                    _log.LogError(
                        "App instance identity mismatch. AppInstanceId={AppInstanceId} " +
                        "ExpectedLogin={ExpectedLogin} ObservedLogin={ObservedLogin} Reason={Reason}",
                        appInstanceId,
                        _runtime.ExpectedLogin,
                        observed.Login,
                        mismatchReason);

                    await Task.Delay(
                        TimeSpan.FromSeconds(Math.Max(1, settings.PollSeconds)),
                        stoppingToken);
                    continue;
                }

                var processedAny = false;
                var batchSize = Math.Max(1, _config.ScanBatchSize);

                for (var i = 0; i < batchSize && !stoppingToken.IsCancellationRequested; i++)
                {
                    var job = await _jobs.TryClaimNextAsync(appInstanceId, stoppingToken);
                    if (job is null)
                    {
                        break;
                    }

                    processedAny = true;
                    await _processor.ProcessOneAsync(
                        appInstanceId,
                        _config,
                        job,
                        stoppingToken);
                }

                if (!processedAny)
                {
                    await Task.Delay(
                        TimeSpan.FromSeconds(Math.Max(1, settings.PollSeconds)),
                        stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (SqlException ex)
            {
                _log.LogError(ex, "Loop error caused by a database operation.");
                await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
            }
            catch (InvalidOperationException ex)
            {
                _log.LogError(ex, "Loop error caused by an invalid worker state.");
                await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
            }
            catch (IOException ex)
            {
                _log.LogError(ex, "Loop error caused by an I/O operation.");
                await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
            }
        }
    }

    /// <summary>
    /// Compares the observed runtime identity with the app-instance policy.
    /// </summary>
    private static bool IsExpectedIdentityMatch(
        AppInstanceRepository.AppInstanceRuntime runtime,
        AppInstanceRepository.ObservedIdentity observed,
        out string reason)
    {
        reason = string.Empty;

        if (!string.IsNullOrWhiteSpace(runtime.ExpectedLogin) &&
            !string.Equals(
                runtime.ExpectedLogin,
                observed.Login,
                StringComparison.OrdinalIgnoreCase))
        {
            reason = "login";
            return false;
        }

        if (!string.IsNullOrWhiteSpace(runtime.ExpectedClientHostName) &&
            !string.Equals(
                runtime.ExpectedClientHostName,
                observed.HostName,
                StringComparison.OrdinalIgnoreCase))
        {
            reason = "client_host_name";
            return false;
        }

        if (!string.IsNullOrWhiteSpace(runtime.ExpectedClientIp) &&
            !string.Equals(
                runtime.ExpectedClientIp,
                observed.ClientIp,
                StringComparison.OrdinalIgnoreCase))
        {
            reason = "client_ip";
            return false;
        }

        return true;
    }
}

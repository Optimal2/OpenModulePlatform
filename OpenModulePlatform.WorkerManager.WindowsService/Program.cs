// File: OpenModulePlatform.WorkerManager.WindowsService/Program.cs
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NLog.Extensions.Hosting;
using OpenModulePlatform.WorkerManager.WindowsService.Contracts;
using OpenModulePlatform.WorkerManager.WindowsService.Models;
using OpenModulePlatform.WorkerManager.WindowsService.Services;

var builder = Host.CreateDefaultBuilder(args)
    .UseWindowsService(options =>
    {
        options.ServiceName = "OMP.WorkerManager";
    })
    .ConfigureLogging(logging =>
    {
        logging.ClearProviders();
        logging.SetMinimumLevel(LogLevel.Information);
    })
    .UseNLog()
    .ConfigureServices((context, services) =>
    {
        services.AddWorkerManagerSettings(context.Configuration);
        services.AddSingleton<SqlConnectionFactory>();
        services.AddSingleton<OmpWorkerRuntimeRepository>();
        services.AddSingleton<ConfiguredWorkerInstanceCatalog>();
        services.AddSingleton<OmpDatabaseWorkerInstanceCatalog>();
        services.AddSingleton<HostAgentRpcClient>();
        services.AddSingleton<IWorkerInstanceCatalog, WorkerInstanceCatalog>();
        services.AddHostedService<WorkerManagerHostedService>();
    });

var host = builder.Build();
// The system log follows the binary, not the generated settings file.
SystemLogNLogTarget.Attach(host.Services.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>(), "OpenModulePlatform.WorkerManager.WindowsService");
await host.RunAsync();

namespace OpenModulePlatform.WorkerManager.WindowsService.Services
{
    internal static class WorkerManagerSettingsRegistration
    {
        internal static IServiceCollection AddWorkerManagerSettings(
            this IServiceCollection services,
            IConfiguration configuration)
        {
            services.AddSingleton<IValidateOptions<WorkerManagerSettings>, WorkerManagerSettingsValidator>();
            services.AddOptions<WorkerManagerSettings>()
                .Bind(configuration.GetSection(WorkerManagerSettings.SectionName))
                .ValidateOnStart();
            services.AddSingleton<IOptionsMonitor<WorkerManagerSettings>>(provider =>
                new LastValidWorkerManagerSettingsMonitor(
                    new OptionsMonitor<WorkerManagerSettings>(
                        provider.GetRequiredService<IOptionsFactory<WorkerManagerSettings>>(),
                        provider.GetServices<IOptionsChangeTokenSource<WorkerManagerSettings>>(),
                        provider.GetRequiredService<IOptionsMonitorCache<WorkerManagerSettings>>()),
                    provider.GetRequiredService<ILogger<LastValidWorkerManagerSettingsMonitor>>()));
            return services;
        }
    }

    /// <summary>
    /// Keeps serving the last valid settings when a configuration reload yields invalid ones.
    /// </summary>
    /// <remarks>
    /// The settings file is reloaded while the service runs, and every reader validates again.
    /// An invalid edit must not end the reconcile loop, because the workers are owned by this
    /// process and stop with it. Settings that are invalid at startup are still rejected: there
    /// is no valid value to fall back to then.
    /// </remarks>
    internal sealed class LastValidWorkerManagerSettingsMonitor : IOptionsMonitor<WorkerManagerSettings>, IDisposable
    {
        private readonly OptionsMonitor<WorkerManagerSettings> _inner;
        private readonly ILogger<LastValidWorkerManagerSettingsMonitor> _logger;
        private volatile WorkerManagerSettings? _lastValid;
        private string? _reportedFailure;

        public LastValidWorkerManagerSettingsMonitor(
            OptionsMonitor<WorkerManagerSettings> inner,
            ILogger<LastValidWorkerManagerSettingsMonitor> logger)
        {
            _inner = inner;
            _logger = logger;
        }

        public WorkerManagerSettings CurrentValue => Get(Microsoft.Extensions.Options.Options.DefaultName);

        public WorkerManagerSettings Get(string? name)
        {
            if (!string.IsNullOrEmpty(name))
            {
                return _inner.Get(name);
            }

            var lastValid = _lastValid;
            try
            {
                var current = _inner.Get(name);
                _lastValid = current;
                Interlocked.Exchange(ref _reportedFailure, null);
                return current;
            }
            catch (Exception ex) when (lastValid is not null && ex is OptionsValidationException or InvalidOperationException)
            {
                // Every reader hits the same failure until the file is corrected; log it once.
                if (!string.Equals(Interlocked.Exchange(ref _reportedFailure, ex.Message), ex.Message, StringComparison.Ordinal))
                {
                    _logger.LogError(ex, "The changed WorkerManager settings are invalid. The last valid settings stay in use until the configuration is corrected.");
                }

                return lastValid;
            }
        }

        public IDisposable? OnChange(Action<WorkerManagerSettings, string?> listener)
            => _inner.OnChange(listener);

        public void Dispose() => _inner.Dispose();
    }
}

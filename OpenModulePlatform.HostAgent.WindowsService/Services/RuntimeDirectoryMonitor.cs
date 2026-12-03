using Microsoft.Extensions.Hosting;
using OpenModulePlatform.HostAgent.Runtime.Services;

namespace OpenModulePlatform.HostAgent.WindowsService.Services;

internal sealed class RuntimeDirectoryMonitor(RuntimeDirectoryWatchdog watchdog) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Convergence can take longer than the default refresh interval.
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            watchdog.Check();
        }
    }
}

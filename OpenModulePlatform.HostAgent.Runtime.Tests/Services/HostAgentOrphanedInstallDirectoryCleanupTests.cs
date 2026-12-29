using Microsoft.Extensions.Logging;
using OpenModulePlatform.HostAgent.Runtime.Services;

namespace OpenModulePlatform.HostAgent.Runtime.Tests.Services;

public sealed class HostAgentOrphanedInstallDirectoryCleanupTests
{
    private const string UnreadableServiceName = "OMP.HostAgent.Unreadable";

    [Fact]
    public void UnreadableServiceExecutableSkipsWholeCleanupPass()
    {
        var orphan = Path.GetFullPath(@"C:\Services\HostAgent-Orphan");
        var logger = new ListLogger();
        var services = new[]
        {
            new HostAgentSelfUpgradeService.HostAgentServiceCandidate(
                "OMP.HostAgent.Current",
                @"C:\Services\HostAgent-Current\OpenModulePlatform.HostAgent.WindowsService.exe"),
            new HostAgentSelfUpgradeService.HostAgentServiceCandidate(UnreadableServiceName, null)
        };

        var selected = HostAgentSelfUpgradeService.SelectOrphanedInstallDirectoriesForCleanup(
            services,
            [orphan],
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            logger);

        Assert.Empty(selected);
        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Contains(UnreadableServiceName, entry.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ReadableServiceExecutablesAllowNormalOrphanCleanup()
    {
        var currentDirectory = Path.GetFullPath(@"C:\Services\HostAgent-Current");
        var orphan = Path.GetFullPath(@"C:\Services\HostAgent-Orphan");
        var services = new[]
        {
            new HostAgentSelfUpgradeService.HostAgentServiceCandidate(
                "OMP.HostAgent.Current",
                Path.Join(currentDirectory, HostAgentServiceNames.HostAgentWindowsServiceExecutableName))
        };

        var selected = HostAgentSelfUpgradeService.SelectOrphanedInstallDirectoriesForCleanup(
            services,
            [currentDirectory, orphan],
            new HashSet<string>([currentDirectory], StringComparer.OrdinalIgnoreCase),
            new ListLogger());

        Assert.Equal([orphan], selected);
    }

    private sealed class ListLogger : ILogger
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, formatter(state, exception)));
    }
}

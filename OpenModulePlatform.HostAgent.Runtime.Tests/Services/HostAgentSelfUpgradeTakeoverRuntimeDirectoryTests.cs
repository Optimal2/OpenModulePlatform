using Microsoft.Extensions.Logging;
using OpenModulePlatform.HostAgent.Runtime.Services;

namespace OpenModulePlatform.HostAgent.Runtime.Tests.Services;

public sealed class HostAgentSelfUpgradeTakeoverRuntimeDirectoryTests
{
    private const string ServiceName = "Contoso.HostAgent.1.2.3";

    [Fact]
    public void StartAcceptsServiceAlreadyRunning()
    {
        var exception = Record.Exception(() => HostAgentSelfUpgradeService.RunScChecked(
            _ => new ScCommandResult(1056, "An instance of the service is already running.", string.Empty),
            "start",
            ServiceName));

        Assert.Null(exception);
    }

    [Theory]
    [InlineData("stop", 1056)]
    [InlineData("start", 5)]
    public void RunScCheckedRejectsOtherFailures(string verb, int exitCode)
    {
        Assert.Throws<InvalidOperationException>(() => HostAgentSelfUpgradeService.RunScChecked(
            _ => new ScCommandResult(exitCode, "Simulated sc.exe failure.", string.Empty),
            verb,
            ServiceName));
    }

    [Fact]
    public void TakeoverRefreshesServiceRecoveryActions()
    {
        string[]? appliedArguments = null;

        HostAgentSelfUpgradeService.ApplyTakeoverRecoveryBestEffort(
            ServiceName,
            arguments => appliedArguments = arguments,
            new ListLogger());

        Assert.Equal(HostAgentSelfUpgradeService.CreateServiceRecoveryArguments(ServiceName), appliedArguments);
    }

    [Fact]
    public void TakeoverRecoveryFailureLogsWarningAndContinues()
    {
        var logger = new ListLogger();
        var failure = new InvalidOperationException("Simulated transient sc.exe failure.");

        var exception = Record.Exception(() => HostAgentSelfUpgradeService.ApplyTakeoverRecoveryBestEffort(
            ServiceName,
            _ => throw failure,
            logger));

        Assert.Null(exception);
        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Same(failure, entry.Exception);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(@"C:\Services\Previous\OtherService.exe")]
    public async Task TakeoverLeavesPreviousServiceAloneWithoutHostAgentExecutable(string? executablePath)
    {
        var actions = new List<string>();
        var logger = new ListLogger();

        await RetirePreviousService(executablePath, actions, logger);

        Assert.Empty(actions);
        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Contains(ServiceName, entry.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task TakeoverRetiresPreviousServiceWithHostAgentExecutable()
    {
        var actions = new List<string>();

        await RetirePreviousService(
            Path.Join(@"C:\Services\Previous", HostAgentServiceNames.HostAgentWindowsServiceExecutableName),
            actions,
            new ListLogger());

        Assert.Equal(["quiesce-requested", "stopped", "quiesced", "deleted", "directory-removed"], actions);
    }

    private static async Task RetirePreviousService(
        string? executablePath,
        List<string> actions,
        ILogger logger)
        => await HostAgentSelfUpgradeService.RetirePreviousServiceForTakeoverAsync(
            ServiceName,
            executablePath,
            logger,
            _ =>
            {
                actions.Add("quiesce-requested");
                return Task.CompletedTask;
            },
            () => actions.Add("stopped"),
            _ =>
            {
                actions.Add("quiesced");
                return Task.CompletedTask;
            },
            () => actions.Add("deleted"),
            () => actions.Add("directory-removed"),
            CancellationToken.None);

    private sealed class ListLogger : ILogger
    {
        public List<(LogLevel Level, Exception? Exception, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, exception, formatter(state, exception)));
    }
}

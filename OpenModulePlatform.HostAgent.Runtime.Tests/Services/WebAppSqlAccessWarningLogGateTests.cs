using Microsoft.Extensions.Logging;
using OpenModulePlatform.HostAgent.Runtime.Models;
using OpenModulePlatform.HostAgent.Runtime.Services;

namespace OpenModulePlatform.HostAgent.Runtime.Tests.Services;

public sealed class WebAppSqlAccessWarningLogGateTests
{
    private readonly WebAppSqlAccessWarningLogGate _gate = new();
    private readonly Recorder _log = new();
    private readonly WebAppDeploymentDescriptor _app = new() { AppInstanceId = Guid.NewGuid() };
    private readonly WebAppSqlAccessWarning _missing = new(WebAppSqlAccessWarning.UserMissingCode, ["account", "hint"], "Missing user");

    [Fact]
    public void RepeatedCyclesKeepStoredLineAndLogOnlyChangesPerApp()
    {
        for (var cycle = 0; cycle < 4; cycle++)
        {
            Assert.Equal(_missing.ToStoredString(), _gate.Observe(_log, _app, _missing with { Parameters = ["account", "hint"] }));
        }
        Assert.Single(_log.Rows);
        _gate.Observe(_log, new WebAppDeploymentDescriptor { AppInstanceId = Guid.NewGuid() }, _missing);
        _gate.Observe(_log, _app, _missing with { Parameters = ["other", "hint"] });
        _gate.Observe(_log, _app, _missing);
        _gate.Observe(_log, _app, _missing with { Message = "Changed" });
        _gate.Observe(_log, _app, _missing with { Message = "Changed", Code = WebAppSqlAccessWarning.LoginMissingCode });
        Assert.Equal(6, _log.Rows.Count);
        Assert.All(_log.Rows, row => Assert.Equal(LogLevel.Warning, row.Level));
    }

    [Fact]
    public void ClearLogsOnceAndAllowsRecurrence()
    {
        _gate.Observe(_log, _app, null);
        _gate.Observe(_log, _app, _missing);
        Assert.Null(_gate.Observe(_log, _app, null));
        _gate.Observe(_log, _app, null);
        _gate.Observe(_log, _app, _missing);
        Assert.Equal(new[] { LogLevel.Warning, LogLevel.Information, LogLevel.Warning }, _log.Rows.Select(row => row.Level));
        Assert.Contains("cleared", _log.Rows[1].Text, StringComparison.Ordinal);
    }

    [Fact]
    public void UnmeasuredIsInformationOncePerCause()
    {
        var result = new WebAppSqlAccessWarning(WebAppSqlAccessWarning.UnmeasuredCode, ["account", "ProbeFailed"], "Unknown");
        _gate.Observe(_log, _app, result);
        _gate.Observe(_log, _app, result);
        _gate.Observe(_log, _app, result with { Parameters = ["account", "IdentityNotResolved"] });
        Assert.Equal(new[] { LogLevel.Information, LogLevel.Information }, _log.Rows.Select(row => row.Level));
    }

    private sealed class Recorder : ILogger
    {
        public List<(LogLevel Level, string Text)> Rows { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Rows.Add((logLevel, formatter(state, exception)));
    }
}

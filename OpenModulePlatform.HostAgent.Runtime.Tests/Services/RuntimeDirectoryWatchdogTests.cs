using OpenModulePlatform.HostAgent.Runtime.Services;

namespace OpenModulePlatform.HostAgent.Runtime.Tests.Services;

public sealed class RuntimeDirectoryWatchdogTests
{
    private const string RuntimeDirectory = @"C:\dotnet\shared\Microsoft.NETCore.App\10.0.11";
    private readonly List<string> _errors = [];
    private readonly FakeProbe _probe = new();
    private int _restartRequests;

    [Fact]
    public void MissingRuntimeLogsOneErrorAndRequestsRestartInTheSameCheck()
    {
        var watchdog = CreateWatchdog();
        Assert.True(watchdog.Check());

        _probe.MissingDirectory = RuntimeDirectory;

        Assert.False(watchdog.Check());
        Assert.Equal(1, _restartRequests);
        Assert.Contains(RuntimeDirectory, Assert.Single(_errors));
        Assert.Contains(Environment.Version.ToString(), _errors[0]);
        Assert.False(watchdog.Check());
        Assert.Equal(1, _restartRequests);
        Assert.Single(_errors);
    }

    [Fact]
    public void HealthyRuntimeDoesNotLogOrRequestRestart()
    {
        var watchdog = CreateWatchdog();

        Assert.True(watchdog.Check());
        Assert.Empty(_errors);
        Assert.Equal(0, _restartRequests);
    }

    [Fact]
    public void RuntimeMissingAtStartupLogsOnceAndDoesNotRestart()
    {
        var watchdog = CreateWatchdog();
        _probe.MissingDirectory = RuntimeDirectory;

        Assert.False(watchdog.Check());
        Assert.False(watchdog.Check());
        Assert.Single(_errors);
        Assert.Equal(0, _restartRequests);
    }

    private RuntimeDirectoryWatchdog CreateWatchdog() => new(_probe, _errors.Add, () =>
    {
        Assert.Single(_errors);
        _restartRequests++;
    });

    private sealed class FakeProbe : IRuntimeDirectoryProbe
    {
        public string? MissingDirectory { get; set; }

        public string? GetMissingDirectory() => MissingDirectory;
    }
}

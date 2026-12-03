using OpenModulePlatform.HostAgent.Runtime.Services;

namespace OpenModulePlatform.HostAgent.Runtime.Tests.Services;

public sealed class WindowsServiceControlTests
{
    [Fact]
    public void GetServiceProcessId_QueryexOutput_ReturnsPid()
    {
        const string serviceName = "Contoso.ServiceApp";
        var control = new WindowsServiceControl(arguments =>
        {
            Assert.Equal(["queryex", serviceName], arguments);
            return new ScCommandResult(
                0,
                "\r\n        STATE              : 4  RUNNING\r\n        PID                : 4242\r\n",
                string.Empty);
        });

        Assert.Equal(4242, control.GetServiceProcessId(serviceName));
    }

    [Fact]
    public void StartService_AlreadyRunningExitCode_IsSuccess()
    {
        const string serviceName = "Contoso.ServiceApp";
        var state = "STOPPED";
        var startAttempts = 0;
        var control = new WindowsServiceControl(arguments =>
        {
            if (arguments.SequenceEqual(["query", serviceName]))
            {
                return QueryResult(state);
            }

            if (arguments.SequenceEqual(["start", serviceName]))
            {
                startAttempts++;
                state = "RUNNING";
                return new ScCommandResult(
                    1056,
                    "[SC] StartService FAILED 1056:\r\n\r\nAn instance of the service is already running.\r\n",
                    string.Empty);
            }

            throw new InvalidOperationException($"Unexpected sc.exe arguments: {string.Join(' ', arguments)}");
        });

        var exception = Record.Exception(() => control.StartServiceIfStopped(serviceName, timeoutSeconds: 1));

        Assert.Null(exception);
        Assert.Equal(1, startAttempts);
        Assert.True(control.IsServiceRunning(serviceName));
    }

    private static ScCommandResult QueryResult(string state)
        => new(
            0,
            $"\r\n        STATE              : {(state == "RUNNING" ? "4" : "1")}  {state}\r\n",
            string.Empty);
}

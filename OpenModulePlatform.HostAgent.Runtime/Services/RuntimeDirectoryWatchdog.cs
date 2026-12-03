using System.Runtime.InteropServices;

namespace OpenModulePlatform.HostAgent.Runtime.Services;

public sealed class RuntimeDirectoryWatchdog(
    IRuntimeDirectoryProbe probe,
    Action<string> logError,
    Action requestRestart)
{
    private readonly object _checkLock = new();
    private readonly string _framework = RuntimeInformation.FrameworkDescription;
    private bool _observedHealthyRuntime;
    private bool _reportedMissingRuntime;
    private bool _restartRequested;

    public bool Check()
    {
        lock (_checkLock)
        {
            if (_restartRequested)
            {
                return false;
            }

            var missingDirectory = probe.GetMissingDirectory();
            if (missingDirectory is null)
            {
                _observedHealthyRuntime = true;
                _reportedMissingRuntime = false;
                return true;
            }

            if (_reportedMissingRuntime)
            {
                return false;
            }

            _reportedMissingRuntime = true;
            // A process that never saw a healthy runtime waits for it instead of crash-looping.
            _restartRequested = _observedHealthyRuntime;
            var action = _restartRequested ? "Requesting service restart." : "Waiting for the runtime to become available.";
            logError($"HostAgent runtime directory '{missingDirectory}' is missing or no longer contains its core library. Running runtime: {_framework}. {action}");
            if (!_restartRequested)
            {
                return false;
            }
        }

        requestRestart();
        return false;
    }
}

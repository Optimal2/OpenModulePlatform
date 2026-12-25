namespace OpenModulePlatform.HostAgent.Runtime.Services;

/// <summary>
/// Thin abstraction over Windows service-control operations so that
/// <see cref="ServiceAppDeploymentService"/> can be unit-tested without
/// calling sc.exe or WMI.
/// </summary>
public interface IWindowsServiceControl
{
    string? GetServiceState(string serviceName);

    /// <summary>
    /// Returns the executable path the service is registered with (from
    /// <c>sc.exe qc</c> BINARY_PATH_NAME, stripped of quotes and arguments), or
    /// <see langword="null"/> when the service is missing or the path cannot be
    /// determined.
    /// </summary>
    string? GetServiceExecutablePath(string serviceName);

    bool IsServiceRunning(string serviceName);

    /// <summary>
    /// Returns the service process id from sc.exe queryex, or null when it cannot be
    /// determined. A null value must be treated as an inconclusive process probe.
    /// </summary>
    int? GetServiceProcessId(string serviceName) => null;

    void StartServiceIfStopped(string serviceName, int timeoutSeconds);

    bool StopServiceIfRunning(string serviceName, int timeoutSeconds);

    void EnsureServiceConfigured(
        string serviceName,
        string executablePath,
        string displayName,
        string description);

    void EnsureServiceConfigured(
        string serviceName,
        string executablePath,
        string displayName,
        string description,
        bool useDelayedAutoStartForCustomAccounts)
        => EnsureServiceConfigured(serviceName, executablePath, displayName, description);

    /// <summary>
    /// Stops the service if it is running and deletes it via sc.exe.
    /// Does nothing if the service is already absent.
    /// Throws <see cref="InvalidOperationException"/> if deletion fails.
    /// </summary>
    void DeleteService(string serviceName);
    /// <summary>
    /// Returns the logon account the service is registered with (sc.exe qc
    /// SERVICE_START_NAME), or <see langword="null"/> when the service is missing.
    /// </summary>
    string? GetServiceStartName(string serviceName);

    /// <summary>
    /// Changes the service logon account (Win32_Service.Change). The change is made while
    /// the service may still be running and Windows applies it at the next start, so the
    /// caller restarts a running service afterwards.
    /// </summary>
    void ChangeServiceStartAccount(string serviceName, string startName, string? startPassword);

    void ChangeServiceStartAccount(
        string serviceName,
        string startName,
        string? startPassword,
        bool useDelayedAutoStartForCustomAccounts)
        => ChangeServiceStartAccount(serviceName, startName, startPassword);
}

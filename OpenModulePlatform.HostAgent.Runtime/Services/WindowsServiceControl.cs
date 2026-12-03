using System.Globalization;
using System.Management;
using System.Runtime.Versioning;

namespace OpenModulePlatform.HostAgent.Runtime.Services;

/// <summary>
/// Default Windows service-control implementation that shells out to sc.exe.
/// This is intentionally stateless; all lifecycle state lives in the Windows
/// Service Control Manager.
/// </summary>
public sealed class WindowsServiceControl : IWindowsServiceControl
{
    private const int ScAccessDeniedExitCode = 5;
    private const int ScServiceAlreadyRunningExitCode = 1056;
    private readonly Func<string[], ScCommandResult>? _scRunner;

    public WindowsServiceControl()
    {
    }

    internal WindowsServiceControl(Func<string[], ScCommandResult> scRunner)
        => _scRunner = scRunner;

    public static WindowsServiceControl Instance { get; } = new();

    public string? GetServiceState(string serviceName)
    {
        var result = RunSc("query", serviceName);
        if (result.ExitCode != 0)
        {
            if (result.IsServiceNotFound())
            {
                return null;
            }

            throw new InvalidOperationException(CreateScFailureMessage(
                result.ExitCode,
                result.Output,
                result.Error,
                "query",
                serviceName));
        }

        return WindowsServiceQuery.ParseServiceState(result.Output);
    }

    public bool IsServiceRunning(string serviceName)
        => string.Equals(GetServiceState(serviceName), "RUNNING", StringComparison.OrdinalIgnoreCase);

    public int? GetServiceProcessId(string serviceName)
    {
        var result = RunSc("queryex", serviceName);
        if (result.ExitCode != 0)
        {
            return null;
        }

        foreach (var line in result.Output.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries))
        {
            var separatorIndex = line.IndexOf(':');
            if (separatorIndex < 0
                || !line[..separatorIndex].Trim().Equals("PID", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var value = line[(separatorIndex + 1)..].Trim();
            return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var processId)
                && processId > 0
                    ? processId
                    : null;
        }

        return null;
    }

    public string? GetServiceExecutablePath(string serviceName)
    {
        var result = RunSc("qc", serviceName);
        return result.ExitCode != 0 ? null : WindowsServiceQuery.ParseServiceExecutablePath(result.Output);
    }

    public void StartServiceIfStopped(string serviceName, int timeoutSeconds)
    {
        var state = GetServiceState(serviceName);
        if (state is null)
        {
            throw new InvalidOperationException($"Windows service '{serviceName}' was not found.");
        }

        if (string.Equals(state, "RUNNING", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        RunScChecked("start", serviceName);
        WaitForServiceState(serviceName, "RUNNING", timeoutSeconds);
    }

    public bool StopServiceIfRunning(string serviceName, int timeoutSeconds)
    {
        var state = GetServiceState(serviceName);
        if (state is null)
        {
            return false;
        }

        if (string.Equals(state, "STOPPED", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        RunScChecked("stop", serviceName);
        WaitForServiceState(serviceName, "STOPPED", timeoutSeconds);
        return true;
    }

    public void EnsureServiceConfigured(
        string serviceName,
        string executablePath,
        string displayName,
        string description)
        => EnsureServiceConfigured(serviceName, executablePath, displayName, description, useDelayedAutoStartForCustomAccounts: true);

    public void EnsureServiceConfigured(
        string serviceName,
        string executablePath,
        string displayName,
        string description,
        bool useDelayedAutoStartForCustomAccounts)
    {
        var binaryPath = Quote(executablePath);

        if (GetServiceState(serviceName) is null)
        {
            // The new service starts out as LocalSystem. Credential automation
            // applies the approved account and its start mode before starting it.
            RunScChecked(CreateServiceArguments(
                "create", serviceName, binaryPath, displayName, null, useDelayedAutoStartForCustomAccounts));
            RunScChecked("description", serviceName, description);
            return;
        }

        // Only rewrite configuration when it actually drifted. sc config + sc
        // description previously ran every convergence cycle for every service app
        // — an SCM registry write and several sc.exe spawns per service per 30 s
        // even when nothing changed (R5-D4). If the current sc qc output already
        // matches, skip both. Any parse uncertainty falls through to reconfigure,
        // so the worst case is exactly the old behavior.
        var result = RunSc("qc", serviceName);
        var matches = ServiceConfigMatches(result.Output, binaryPath, displayName,
            useDelayedAutoStartForCustomAccounts, out var accountName);
        if (result.ExitCode == 0 && matches)
        {
            return;
        }

        RunScChecked(CreateServiceArguments(
            "config", serviceName, binaryPath, displayName, accountName, useDelayedAutoStartForCustomAccounts));

        RunScChecked("description", serviceName, description);
    }

    internal static string[] CreateServiceArguments(
        string verb,
        string serviceName,
        string quotedBinaryPath,
        string displayName,
        string? accountName,
        bool useDelayedAutoStartForCustomAccounts)
        =>
        [
            verb,
            serviceName,
            "binPath=",
            quotedBinaryPath,
            "start=",
            ServiceStartModePolicy.Resolve("auto", accountName, useDelayedAutoStartForCustomAccounts),
            "DisplayName=",
            displayName
        ];

    internal static bool ServiceConfigMatches(
        string output,
        string quotedBinaryPath,
        string displayName,
        bool useDelayedAutoStartForCustomAccounts,
        out string? accountName)
    {
        accountName = null;
        string? binPath = null;
        string? startType = null;
        string? display = null;
        foreach (var line in output.Split('\n'))
        {
            var separatorIndex = line.IndexOf(':');
            if (separatorIndex < 0)
            {
                continue;
            }

            var key = line[..separatorIndex].Trim();
            var value = line[(separatorIndex + 1)..].Trim();
            if (key.Equals("BINARY_PATH_NAME", StringComparison.OrdinalIgnoreCase))
            {
                binPath = value;
            }
            else if (key.Equals("START_TYPE", StringComparison.OrdinalIgnoreCase))
            {
                startType = value;
            }
            else if (key.Equals("DISPLAY_NAME", StringComparison.OrdinalIgnoreCase))
            {
                display = value;
            }
            else if (key.Equals("SERVICE_START_NAME", StringComparison.OrdinalIgnoreCase))
            {
                accountName = value;
            }
        }

        var startMode = ServiceStartModePolicy.Resolve("auto", accountName, useDelayedAutoStartForCustomAccounts);
        return binPath is not null
            && string.Equals(binPath, quotedBinaryPath, StringComparison.OrdinalIgnoreCase)
            && startType is not null
            && startType.Contains("AUTO_START", StringComparison.OrdinalIgnoreCase)
            && (!useDelayedAutoStartForCustomAccounts
                || startType.Contains("(DELAYED)", StringComparison.OrdinalIgnoreCase) == (startMode == "delayed-auto"))
            && string.Equals(display, displayName, StringComparison.Ordinal);
    }

    public void DeleteService(string serviceName)
    {
        if (GetServiceState(serviceName) is null)
        {
            return;
        }

        StopServiceIfRunning(serviceName, timeoutSeconds: 30);

        var result = RunSc("delete", serviceName);
        if (result.ExitCode == 0 || result.IsServiceNotFound() || result.IsServiceMarkedForDeletion())
        {
            return;
        }

        throw new InvalidOperationException(CreateScFailureMessage(
            result.ExitCode,
            result.Output,
            result.Error,
            "delete",
            serviceName));
    }

    public string? GetServiceStartName(string serviceName)
    {
        var result = RunSc("qc", serviceName);
        if (result.ExitCode != 0)
        {
            if (result.IsServiceNotFound())
            {
                return null;
            }

            throw new InvalidOperationException(CreateScFailureMessage(
                result.ExitCode,
                result.Output,
                result.Error,
                "query configuration for",
                serviceName));
        }

        return ParseServiceStartName(serviceName, result.Output);
    }

    [SupportedOSPlatform("windows")]
    public void ChangeServiceStartAccount(string serviceName, string startName, string? startPassword)
    {
        using var service = GetWindowsServiceManagementObject(serviceName);
        using var parameters = service.GetMethodParameters("Change");
        parameters["StartName"] = startName;
        parameters["StartPassword"] = startPassword;

        using var result = service.InvokeMethod("Change", parameters, null);
        var returnValue = Convert.ToUInt32(result?["ReturnValue"] ?? 0, CultureInfo.InvariantCulture);
        if (returnValue != 0)
        {
            throw new InvalidOperationException(
                $"Win32_Service.Change failed with return value {returnValue} for Windows service '{serviceName}'.");
        }
    }

    [SupportedOSPlatform("windows")]
    public void ChangeServiceStartAccount(
        string serviceName,
        string startName,
        string? startPassword,
        bool useDelayedAutoStartForCustomAccounts)
    {
        ChangeServiceStartAccount(serviceName, startName, startPassword);

        var arguments = CreateAccountChangeStartModeArguments(serviceName, startName, useDelayedAutoStartForCustomAccounts);
        if (arguments is not null)
        {
            RunScChecked(arguments);
        }
    }

    internal static string[]? CreateAccountChangeStartModeArguments(
        string serviceName, string startName, bool useDelayedAutoStartForCustomAccounts)
        => useDelayedAutoStartForCustomAccounts
            ? ["config", serviceName, "start=", ServiceStartModePolicy.Resolve("auto", startName, useDelayedAutoStartForCustomAccounts)]
            : null;

    [SupportedOSPlatform("windows")]
    private static ManagementObject GetWindowsServiceManagementObject(string serviceName)
    {
        using var searcher = new ManagementObjectSearcher(
            "SELECT * FROM Win32_Service WHERE Name = " + QuoteWqlString(serviceName));

        foreach (ManagementObject service in searcher.Get())
        {
            return service;
        }

        throw new InvalidOperationException($"Windows service '{serviceName}' was not found.");
    }

    private static string QuoteWqlString(string value)
        => "'" + value
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("'", "\\'", StringComparison.Ordinal) + "'";

    private static string ParseServiceStartName(string serviceName, string output)
    {
        foreach (var line in output.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries))
        {
            var nameIndex = line.IndexOf("SERVICE_START_NAME", StringComparison.OrdinalIgnoreCase);
            if (nameIndex < 0)
            {
                continue;
            }

            var separatorIndex = line.IndexOf(':', nameIndex);
            if (separatorIndex < 0)
            {
                continue;
            }

            var startName = line[(separatorIndex + 1)..].Trim();
            if (!string.IsNullOrWhiteSpace(startName))
            {
                return startName;
            }
        }

        throw new InvalidOperationException(
            $"Could not determine logon account for Windows service '{serviceName}'. sc.exe did not return SERVICE_START_NAME.");
    }
    private void WaitForServiceState(string serviceName, string desiredState, int timeoutSeconds)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(timeoutSeconds);
        while (DateTimeOffset.UtcNow < deadline)
        {
            var state = GetServiceState(serviceName);
            if (string.Equals(state, desiredState, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            Thread.Sleep(250);
        }

        throw new TimeoutException($"Windows service '{serviceName}' did not reach state '{desiredState}' within {timeoutSeconds} seconds.");
    }

    private ScCommandResult RunSc(params string[] arguments)
    {
        if (_scRunner is not null)
        {
            return _scRunner(arguments);
        }

        var result = HostAgentProcessRunner.Run(GetScPath(), arguments);
        return new ScCommandResult(result.ExitCode, result.StdOut, result.StdErr);
    }

    private void RunScChecked(params string[] arguments)
    {
        var result = RunSc(arguments);
        var operation = arguments.Length > 0 ? arguments[0] : "unknown";
        // Another start request may win the race after the state query. ERROR_SERVICE_ALREADY_RUNNING
        // means the desired state has already been reached; WaitForServiceState confirms it below.
        if (result.ExitCode != 0
            && !(operation.Equals("start", StringComparison.OrdinalIgnoreCase)
                && result.ExitCode == ScServiceAlreadyRunningExitCode))
        {
            var serviceName = arguments.Length > 1 ? arguments[1] : null;
            throw new InvalidOperationException(CreateScFailureMessage(
                result.ExitCode,
                result.Output,
                result.Error,
                operation,
                serviceName));
        }
    }

    private static string CreateScFailureMessage(
        int exitCode,
        string output,
        string error,
        string operation,
        string? serviceName)
    {
        var message = string.IsNullOrWhiteSpace(error) ? output : error;
        var trimmed = message.Trim();
        var result = $"sc.exe failed with exit code {exitCode}";
        if (!string.IsNullOrWhiteSpace(operation))
        {
            result += $" while trying to {operation} Windows service";
        }

        if (!string.IsNullOrWhiteSpace(serviceName))
        {
            result += $" '{serviceName}'";
        }

        result += $": {trimmed}";

        if (exitCode == ScAccessDeniedExitCode
            || trimmed.Contains("Access is denied", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("OpenSCManager", StringComparison.OrdinalIgnoreCase))
        {
            result += " HostAgent cannot safely deploy service apps without Windows service-control rights. Run the HostAgent service as an account with permission to query, stop, configure, and start the target service before retrying.";
        }

        return result;
    }

    private static string GetScPath()
    {
        var windowsDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var scPath = Path.Join(windowsDirectory, "System32", "sc.exe");
        if (!File.Exists(scPath))
        {
            throw new FileNotFoundException($"Windows sc.exe was not found: '{scPath}'.", scPath);
        }

        return scPath;
    }

    private static string Quote(string value)
        => '"' + value.Replace("\"", "\\\"", StringComparison.Ordinal) + '\"';
}

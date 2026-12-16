using System.ComponentModel;
using System.Diagnostics;
using OpenModulePlatform.Shared.RuntimeIntegrity;

namespace OpenModulePlatform.HostAgent.Runtime.Services;

public enum ServiceProcessRuntimeStatus
{
    Unknown,
    Healthy,
    Missing,
    Incomplete
}

public sealed record ServiceProcessRuntimeProbeResult(
    ServiceProcessRuntimeStatus Status,
    string? RuntimeDirectory,
    string? Reason = null)
{
    /// <summary>
    /// True when the process's loaded shared framework directory is missing or
    /// fails the shared completeness check. An inconclusive probe (<see cref="Unknown"/>)
    /// is never unhealthy.
    /// </summary>
    public bool IsUnhealthy
        => Status is ServiceProcessRuntimeStatus.Missing or ServiceProcessRuntimeStatus.Incomplete;

    public static ServiceProcessRuntimeProbeResult Unknown()
        => new(ServiceProcessRuntimeStatus.Unknown, null);

    public static ServiceProcessRuntimeProbeResult Healthy(string runtimeDirectory)
        => new(ServiceProcessRuntimeStatus.Healthy, runtimeDirectory);

    public static ServiceProcessRuntimeProbeResult Missing(string runtimeDirectory, string? reason = null)
        => new(ServiceProcessRuntimeStatus.Missing, runtimeDirectory, reason);

    public static ServiceProcessRuntimeProbeResult Incomplete(string runtimeDirectory, string reason)
        => new(ServiceProcessRuntimeStatus.Incomplete, runtimeDirectory, reason);
}

/// <summary>
/// Inspects only a specifically identified, HostAgent-managed service process.
/// Unknown is returned when the process cannot be inspected safely; callers must not
/// treat an inconclusive probe as a runtime fault.
/// </summary>
public interface IServiceProcessRuntimeProbe
{
    ServiceProcessRuntimeProbeResult Probe(int processId);
}

public sealed class ServiceProcessRuntimeProbe : IServiceProcessRuntimeProbe
{
    public static ServiceProcessRuntimeProbe Instance { get; } = new();

    public ServiceProcessRuntimeProbeResult Probe(int processId)
    {
        if (!OperatingSystem.IsWindows() || processId <= 0)
        {
            return ServiceProcessRuntimeProbeResult.Unknown();
        }

        try
        {
            using var process = Process.GetProcessById(processId);
            foreach (ProcessModule module in process.Modules)
            {
                if (!string.Equals(module.ModuleName, "coreclr.dll", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var modulePath = module.FileName;
                var runtimeDirectory = Path.GetDirectoryName(modulePath);
                if (string.IsNullOrWhiteSpace(runtimeDirectory))
                {
                    return ServiceProcessRuntimeProbeResult.Unknown();
                }

                if (!Directory.Exists(runtimeDirectory) || !File.Exists(modulePath))
                {
                    return ServiceProcessRuntimeProbeResult.Missing(
                        runtimeDirectory,
                        $"Microsoft.NETCore.App directory '{runtimeDirectory}' is missing.");
                }

                // Same completeness check as the in-process readiness probe: every
                // runtime file listed in the framework's .deps.json must still be on
                // disk. A partly removed version directory is as unhealthy as a missing
                // one even though coreclr.dll itself is still present.
                RuntimeIntegrityCheckResult integrity;
                try
                {
                    integrity = RuntimeIntegrityScanner.Scan(
                        new RuntimeIntegrityCheckInput(runtimeDirectory, AspNetCoreAppDirectory: null),
                        DateTimeOffset.UtcNow);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // The directory could not be enumerated between the existence check
                    // and the deps.json scan. That is inconclusive, not proof of a fault.
                    return ServiceProcessRuntimeProbeResult.Unknown();
                }

                return integrity.IsHealthy
                    ? ServiceProcessRuntimeProbeResult.Healthy(runtimeDirectory)
                    : ServiceProcessRuntimeProbeResult.Incomplete(
                        runtimeDirectory,
                        integrity.Reason ?? $"Microsoft.NETCore.App directory '{runtimeDirectory}' is incomplete.");
            }
        }
        catch (Exception ex) when (ex is ArgumentException
            or InvalidOperationException
            or UnauthorizedAccessException
            or Win32Exception
            or NotSupportedException)
        {
            // The process exited, access was denied, or module enumeration is not
            // available. None of those conditions proves that its runtime is missing.
        }

        return ServiceProcessRuntimeProbeResult.Unknown();
    }
}

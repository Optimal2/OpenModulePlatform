using System.ComponentModel;
using System.Diagnostics;

namespace OpenModulePlatform.HostAgent.Runtime.Services;

public enum ServiceProcessRuntimeStatus
{
    Unknown,
    Healthy,
    Missing
}

public sealed record ServiceProcessRuntimeProbeResult(
    ServiceProcessRuntimeStatus Status,
    string? RuntimeDirectory)
{
    public static ServiceProcessRuntimeProbeResult Unknown()
        => new(ServiceProcessRuntimeStatus.Unknown, null);

    public static ServiceProcessRuntimeProbeResult Healthy(string runtimeDirectory)
        => new(ServiceProcessRuntimeStatus.Healthy, runtimeDirectory);

    public static ServiceProcessRuntimeProbeResult Missing(string runtimeDirectory)
        => new(ServiceProcessRuntimeStatus.Missing, runtimeDirectory);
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

                return Directory.Exists(runtimeDirectory) && File.Exists(modulePath)
                    ? ServiceProcessRuntimeProbeResult.Healthy(runtimeDirectory)
                    : ServiceProcessRuntimeProbeResult.Missing(runtimeDirectory);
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

// File: OpenModulePlatform.Web.Shared/Runtime/OmpRuntimeIntegrityChecker.cs
using OpenModulePlatform.Shared.RuntimeIntegrity;

namespace OpenModulePlatform.Web.Shared.Runtime;

/// <summary>
/// Result of a single readiness scan reported through the DI service. The
/// <see cref="Reason"/> field is non-null only when <see cref="IsHealthy"/>
/// is false; it names the framework, the directory and the first few missing
/// files plus a count so an operator can see at a glance why the process
/// is being reported unhealthy.
/// </summary>
public sealed record OmpRuntimeIntegrityReport(
    bool IsHealthy,
    string? Reason,
    DateTimeOffset CheckedUtc);

/// <summary>
/// DI-friendly wrapper around <see cref="RuntimeIntegrityCheck"/>. The wrapper
/// resolves the loaded framework directories through <see cref="IOmpRuntimeIntegrityProbe"/>
/// once and then reuses the shared core's cache for subsequent calls.
/// </summary>
public sealed class OmpRuntimeIntegrityChecker
{
    private readonly IOmpRuntimeIntegrityProbe _probe;
    private readonly RuntimeIntegrityCheck _check;

    public OmpRuntimeIntegrityChecker(IOmpRuntimeIntegrityProbe probe, TimeProvider clock)
    {
        _probe = probe ?? throw new ArgumentNullException(nameof(probe));
        _check = new RuntimeIntegrityCheck(clock ?? throw new ArgumentNullException(nameof(clock)));
    }

    /// <summary>
    /// Test seam: callers may construct a checker with a pre-built
    /// <see cref="RuntimeIntegrityCheck"/> (e.g. one configured with a custom
    /// cache duration). Production code uses the constructor above.
    /// </summary>
    internal OmpRuntimeIntegrityChecker(IOmpRuntimeIntegrityProbe probe, RuntimeIntegrityCheck check)
    {
        _probe = probe ?? throw new ArgumentNullException(nameof(probe));
        _check = check ?? throw new ArgumentNullException(nameof(check));
    }

    public OmpRuntimeIntegrityReport Check()
    {
        // The probe reads process state (AppDomain.CurrentDomain.GetAssemblies())
        // every call. The framework directories themselves are stable for the
        // lifetime of the process, but we deliberately re-resolve so a host
        // that somehow swapped its shared framework at runtime still gets an
        // accurate probe. The downstream scan is cached by the core, so the
        // cost is one assembly lookup per call.
        var input = _probe.Resolve();
        var result = _check.Check(input);
        return new OmpRuntimeIntegrityReport(result.IsHealthy, result.Reason, DateTimeOffset.UtcNow);
    }
}

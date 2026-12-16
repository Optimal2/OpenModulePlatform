// File: OpenModulePlatform.Web.Shared/Runtime/OmpRuntimeIntegrityProbe.cs
using System.Reflection;
using OpenModulePlatform.Shared.RuntimeIntegrity;

namespace OpenModulePlatform.Web.Shared.Runtime;

/// <summary>
/// Resolves the directory of the .NET runtime the current process loaded so
/// <see cref="RuntimeIntegrityCheck"/> can verify the directory is still on
/// disk. The interface is the test seam; the default implementation reads
/// <see cref="Assembly.Location"/> on assemblies that are certainly loaded
/// by an ASP.NET Core hosting process.
/// </summary>
public interface IOmpRuntimeIntegrityProbe
{
    RuntimeIntegrityCheckInput Resolve();
}

/// <summary>
/// Default <see cref="IOmpRuntimeIntegrityProbe"/>. Reads the location of
/// <c>System.Private.CoreLib.dll</c> for the .NET runtime directory and
/// the location of <c>Microsoft.AspNetCore.dll</c> (which defines
/// <c>HttpContext</c>) for the ASP.NET Core shared framework directory.
/// </summary>
/// <remarks>
/// <para>
/// Both assemblies are loaded by ASP.NET Core hosting well before the
/// readiness endpoint runs. <c>HttpContext</c> lives in
/// <c>Microsoft.AspNetCore.dll</c>; the framework loaded <c>HttpContext</c>
/// the first time a request entered the pipeline. A web application that
/// never serves a request cannot answer readiness either, so the probe
/// always finds it after the first request.
/// </para>
/// <para>
/// A self-contained deployment (where the runtime is bundled with the
/// application) returns <c>null</c> for both directories. The check then
/// short-circuits to healthy: a self-contained deployment has no shared
/// framework directory that can disappear out from under the process.
/// </para>
/// </remarks>
public sealed class OmpRuntimeIntegrityProbe : IOmpRuntimeIntegrityProbe
{
    public RuntimeIntegrityCheckInput Resolve()
    {
        var netCoreDir = ResolveFrameworkDirectory(RuntimeIntegrityScanner.CoreLibraryFileName);
        var aspNetCoreDir = ResolveFrameworkDirectory(RuntimeIntegrityScanner.AspNetCoreLibraryFileName);
        return new RuntimeIntegrityCheckInput(netCoreDir, aspNetCoreDir);
    }

    private static string? ResolveFrameworkDirectory(string assemblyFileName)
    {
        // Search the loaded assemblies for the named one. We avoid
        // Assembly.Load here on purpose: that would risk loading an
        // assembly that is not yet loaded, which is exactly what the
        // contract forbids.
        var loaded = FindLoadedAssembly(assemblyFileName);
        if (loaded is null)
        {
            return null;
        }

        var location = loaded.Location;
        if (string.IsNullOrEmpty(location))
        {
            // A bundled (single-file) assembly has no on-disk Location.
            // Treat that as "no shared framework directory to check".
            return null;
        }

        var directory = Path.GetDirectoryName(location);
        return string.IsNullOrEmpty(directory) ? null : directory;
    }

    private static Assembly? FindLoadedAssembly(string assemblyFileName)
    {
        // We name the file with .dll; the simple name is the file name without
        // the extension. The runtime normalises the simple name internally,
        // so a case-insensitive ordinal comparison is enough.
        var simpleName = Path.GetFileNameWithoutExtension(assemblyFileName);

        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            var name = assembly.GetName().Name;
            if (string.Equals(name, simpleName, StringComparison.OrdinalIgnoreCase))
            {
                return assembly;
            }
        }

        return null;
    }
}

using OpenModulePlatform.Shared.RuntimeIntegrity;

namespace OpenModulePlatform.HostAgent.Runtime.Services;

/// <summary>
/// Describes whether the machine currently has at least one complete .NET 10
/// shared framework pair on disk, which is the precondition for recycling an
/// OMP application pool after a runtime-integrity failure.
/// </summary>
public sealed record DotNetSharedFrameworkAvailability(
    bool HasCompleteDotNet10Framework,
    string? NetCoreAppVersion,
    string? AspNetCoreAppVersion)
{
    public static DotNetSharedFrameworkAvailability None { get; } = new(false, null, null);
}

public interface IDotNetSharedFrameworkInspector
{
    DotNetSharedFrameworkAvailability Inspect();
}

/// <summary>
/// Inspects <c>&lt;dotnet root&gt;\shared\Microsoft.NETCore.App</c> and
/// <c>&lt;dotnet root&gt;\shared\Microsoft.AspNetCore.App</c> for a 10.x version
/// directory whose contents pass the same deps.json completeness check as the
/// process and readiness probes. The dotnet root is resolved from
/// <c>DOTNET_ROOT</c> when set, otherwise <c>%ProgramFiles%\dotnet</c>, and is
/// injected explicitly by tests.
/// </summary>
public sealed class DotNetSharedFrameworkInspector : IDotNetSharedFrameworkInspector
{
    private readonly string? _dotnetRoot;
    private readonly TimeProvider _clock;

    public DotNetSharedFrameworkInspector()
        : this(dotnetRoot: null, TimeProvider.System)
    {
    }

    public DotNetSharedFrameworkInspector(string? dotnetRoot)
        : this(dotnetRoot, TimeProvider.System)
    {
    }

    internal DotNetSharedFrameworkInspector(string? dotnetRoot, TimeProvider clock)
    {
        _dotnetRoot = dotnetRoot;
        _clock = clock ?? TimeProvider.System;
    }

    public DotNetSharedFrameworkAvailability Inspect()
    {
        var root = ResolveDotNetRoot();
        if (string.IsNullOrWhiteSpace(root))
        {
            return DotNetSharedFrameworkAvailability.None;
        }

        var sharedDirectory = Path.Combine(root, "shared");
        if (!Directory.Exists(sharedDirectory))
        {
            return DotNetSharedFrameworkAvailability.None;
        }

        var netCoreVersion = FindCompleteDotNet10Version(sharedDirectory, "Microsoft.NETCore.App", isAspNetCore: false);
        var aspNetCoreVersion = FindCompleteDotNet10Version(sharedDirectory, "Microsoft.AspNetCore.App", isAspNetCore: true);

        return new DotNetSharedFrameworkAvailability(
            netCoreVersion is not null && aspNetCoreVersion is not null,
            netCoreVersion,
            aspNetCoreVersion);
    }

    private string? ResolveDotNetRoot()
    {
        if (!string.IsNullOrWhiteSpace(_dotnetRoot))
        {
            return _dotnetRoot.Trim();
        }

        var configured = Environment.GetEnvironmentVariable("DOTNET_ROOT");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return configured.Trim();
        }

        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        return string.IsNullOrWhiteSpace(programFiles)
            ? null
            : Path.Combine(programFiles, "dotnet");
    }

    private string? FindCompleteDotNet10Version(string sharedDirectory, string frameworkName, bool isAspNetCore)
    {
        var frameworkDirectory = Path.Combine(sharedDirectory, frameworkName);
        if (!Directory.Exists(frameworkDirectory))
        {
            return null;
        }

        string[] versionDirectories;
        try
        {
            versionDirectories = Directory.GetDirectories(frameworkDirectory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        var candidates = new List<(string Name, Version Version, string Path)>();
        foreach (var directory in versionDirectories)
        {
            var name = Path.GetFileName(directory);
            if (!Version.TryParse(name, out var version) || version.Major != 10)
            {
                continue;
            }

            candidates.Add((name, version, directory));
        }

        foreach (var candidate in candidates.OrderByDescending(static entry => entry.Version))
        {
            var input = isAspNetCore
                ? new RuntimeIntegrityCheckInput(NetCoreAppDirectory: null, AspNetCoreAppDirectory: candidate.Path)
                : new RuntimeIntegrityCheckInput(NetCoreAppDirectory: candidate.Path, AspNetCoreAppDirectory: null);

            var result = RuntimeIntegrityScanner.Scan(input, _clock.GetUtcNow());
            if (result.IsHealthy)
            {
                return candidate.Name;
            }
        }

        return null;
    }
}

using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace OpenModulePlatform.Bootstrapper;

/// <summary>
/// Resolves the canonical OpenModulePlatform root for the Bootstrapper selective
/// dotnet publish, mirroring <c>scripts/omp/build-repository-objects.ps1</c>
/// (<c>Find-OmpRepositoryRoot</c> plus the self-build suppression).
/// </summary>
/// <remarks>
/// Selective publish has no explicit script override. It checks
/// <c>OMP_PLATFORM_ROOT</c>, then <c>OpenModulePlatformRoot</c>, then the component
/// source root itself, then the sibling <c>OpenModulePlatform</c> checkout,
/// then the developer source root as a fallback. A
/// candidate only counts when it contains the script marker
/// <c>scripts/deployment/new-omp-artifact-package.ps1</c>. The Bootstrapper's
/// <c>IsDeveloperSourceRoot</c> check is intentionally NOT reused here: it requires
/// the solution and packaging entry script, while the publish argument needs the
/// checkout the deployment script resolves MSBuild properties against, which is
/// what the marker file proves.
/// </remarks>
internal static class SelectivePublishPlatformRoot
{
    internal const string OmpPlatformRootEnvironmentVariable = "OMP_PLATFORM_ROOT";
    internal const string LegacyPlatformRootEnvironmentVariable = "OpenModulePlatformRoot";

    private const string SiblingPlatformDirectoryName = "OpenModulePlatform";
    private const int MaxLinkHops = 10;

    /// <summary>
    /// Returns the canonical platform root to pass as
    /// <c>-p:OpenModulePlatformRoot</c>, or <c>null</c> when the argument must be
    /// omitted: no candidate proves it is a platform checkout, or the winning
    /// candidate is the component source root itself (the platform building
    /// itself, like the script's <c>$publishPlatformRoot</c> suppression).
    /// </summary>
    internal static string? ResolvePublishPlatformRoot(string componentSourceRoot, string? developerSourceRoot = null)
    {
        if (string.IsNullOrWhiteSpace(componentSourceRoot))
        {
            return null;
        }

        string consumerRoot;
        try
        {
            consumerRoot = CanonicalizeDirectoryPath(componentSourceRoot);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }

        foreach (var candidate in EnumerateCandidates(componentSourceRoot, developerSourceRoot))
        {
            var anchored = AnchorCandidate(candidate, componentSourceRoot);
            if (anchored is null || !IsPlatformRoot(anchored))
            {
                continue;
            }

            string canonical;
            try
            {
                canonical = CanonicalizeDirectoryPath(anchored);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                continue;
            }

            // First candidate with the marker wins; when it is the component
            // source root itself the argument is suppressed, not re-resolved.
            if (string.Equals(canonical, consumerRoot, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            return canonical;
        }

        return null;
    }

    /// <summary>
    /// Builds the deterministic <c>dotnet publish</c> arguments for one selective
    /// component build. Resolve the platform here so callers cannot accidentally
    /// pass the discovered developer checkout directly to MSBuild.
    /// </summary>
    internal static string[] BuildDeterministicDotNetPublishArguments(
        Program.ManifestComponent component,
        string projectFile,
        string publishRoot,
        string? developerSourceRoot)
    {
        var sourceRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(component.SourceRoot));
        if (string.IsNullOrWhiteSpace(sourceRoot))
        {
            throw new InvalidOperationException("Component source root could not be resolved for deterministic publish.");
        }

        var pathMapRoot = "/_/" + SanitizeMsBuildPathMapSegment(component.RepositoryKey);

        var arguments = new List<string>
        {
            "publish",
            projectFile,
            "-c",
            "Release",
            "-o",
            publishRoot,
            "--nologo",
            "--verbosity",
            "minimal",
            "-p:ContinuousIntegrationBuild=true",
            "-p:Deterministic=true",
            $"-p:PathMap={sourceRoot}={pathMapRoot}"
        };
        var platformRoot = ResolvePublishPlatformRoot(sourceRoot, developerSourceRoot);
        if (!string.IsNullOrWhiteSpace(platformRoot))
        {
            arguments.Add($"-p:OpenModulePlatformRoot={platformRoot}");
        }

        return [.. arguments];
    }

    private static string SanitizeMsBuildPathMapSegment(string value)
    {
        var chars = value.Trim()
            .Select(static ch => char.IsLetterOrDigit(ch) || ch is '.' or '_' or '-' ? ch : '-')
            .ToArray();
        var sanitized = new string(chars).Trim('-');
        return string.IsNullOrWhiteSpace(sanitized) ? "repository" : sanitized;
    }

    internal static string CanonicalizeDirectoryPath(string path)
    {
        var full = Path.GetFullPath(path);
        for (var hop = 0; hop < MaxLinkHops; hop++)
        {
            string? target = null;
            try
            {
                if (Directory.Exists(full))
                {
                    target = new DirectoryInfo(full).LinkTarget;
                }
                else if (File.Exists(full))
                {
                    target = new FileInfo(full).LinkTarget;
                }
                else
                {
                    break;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                break;
            }

            if (string.IsNullOrWhiteSpace(target))
            {
                break;
            }

            try
            {
                full = Path.GetFullPath(
                    Path.IsPathFullyQualified(target)
                        ? target
                        : Path.Join(Path.GetDirectoryName(full) ?? full, target));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                break;
            }
        }

        // LinkTarget only covers the last segment. A directory handle also
        // resolves junctions in parent directories and expands short names.
        if (OperatingSystem.IsWindows() && Directory.Exists(full))
        {
            full = TryGetFinalDirectoryPath(full) ?? full;
        }

        var root = Path.GetPathRoot(full);
        if (!string.IsNullOrEmpty(root) && full.Length > root.Length)
        {
            full = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        return full;
    }

    private static string? TryGetFinalDirectoryPath(string path)
    {
        const uint fileFlagBackupSemantics = 0x02000000;
        using var handle = CreateFileW(path, 0, FileShare.ReadWrite | FileShare.Delete,
            IntPtr.Zero, FileMode.Open, fileFlagBackupSemantics, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            return null;
        }

        var buffer = new StringBuilder(32768);
        var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
        if (length == 0 || length >= buffer.Capacity)
        {
            return null;
        }

        var final = buffer.ToString();
        if (final.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
        {
            return @"\\" + final[8..];
        }

        return final.StartsWith(@"\\?\", StringComparison.Ordinal) ? final[4..] : final;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share,
        IntPtr securityAttributes, FileMode creationDisposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path,
        uint capacity, uint flags);

    private static IEnumerable<string> EnumerateCandidates(string componentSourceRoot, string? developerSourceRoot)
    {
        var ompPlatformRoot = Environment.GetEnvironmentVariable(OmpPlatformRootEnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(ompPlatformRoot))
        {
            yield return ompPlatformRoot;
        }

        var legacyPlatformRoot = Environment.GetEnvironmentVariable(LegacyPlatformRootEnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(legacyPlatformRoot))
        {
            yield return legacyPlatformRoot;
        }

        yield return componentSourceRoot;

        string? parent = null;
        try
        {
            parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(componentSourceRoot)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // No sibling candidate when the source root has no usable parent.
        }

        if (!string.IsNullOrWhiteSpace(parent))
        {
            yield return Path.Join(parent, SiblingPlatformDirectoryName);
        }

        if (!string.IsNullOrWhiteSpace(developerSourceRoot))
        {
            yield return developerSourceRoot;
        }
    }

    private static string? AnchorCandidate(string candidate, string componentSourceRoot)
    {
        var trimmed = candidate.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return null;
        }

        try
        {
            // Fully qualified paths resolve as-is (Resolve-PathFromBase). Anything
            // else anchors at the consumer root (Get-OmpPlatformFullPath); unlike
            // the script, drive-relative (C:dir) and root-relative (\dir) spellings
            // anchor instead of throwing, so the result never depends on process
            // drive state. The marker check below still decides.
            return Path.IsPathFullyQualified(trimmed)
                ? Path.GetFullPath(trimmed)
                : Path.GetFullPath(Path.Join(Path.GetFullPath(componentSourceRoot), trimmed));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static bool IsPlatformRoot(string anchoredCandidate)
        => File.Exists(Path.Join(
            anchoredCandidate,
            "scripts",
            "deployment",
            "new-omp-artifact-package.ps1"));
}

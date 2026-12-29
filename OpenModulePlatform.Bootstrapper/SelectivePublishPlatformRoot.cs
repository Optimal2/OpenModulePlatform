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
/// Selective publish has no explicit script override. The component source root
/// itself comes first, then <c>OMP_PLATFORM_ROOT</c>, <c>OpenModulePlatformRoot</c>
/// and the sibling <c>OpenModulePlatform</c> checkout, as in the script. The
/// developer source root is an extra last fallback. A named root that cannot be
/// used is an error, never skipped. A checkout only counts when it contains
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

    private static readonly string PackagingScript =
        Path.Join("scripts", "deployment", "new-omp-artifact-package.ps1");

    /// <summary>
    /// Returns the canonical platform root to pass as
    /// <c>-p:OpenModulePlatformRoot</c>, or <c>null</c> when the component source
    /// root is the platform itself and the argument must be omitted (like the
    /// script's <c>$publishPlatformRoot</c> suppression).
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// A named root is not a usable platform checkout, the two environment variables
    /// name different checkouts, or no platform checkout was found. Publishing anyway
    /// would build against a checkout nobody chose.
    /// </exception>
    internal static string? ResolvePublishPlatformRoot(string componentSourceRoot, string? developerSourceRoot = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(componentSourceRoot);

        var consumerRoot = CanonicalizeDirectoryPath(componentSourceRoot);
        if (IsPlatformRoot(consumerRoot))
        {
            return null;
        }

        // Anchor at the path as given, not at its link target, as in the script.
        var namedRoot = ResolveNamedRoot(Path.GetFullPath(componentSourceRoot));
        if (namedRoot is not null)
        {
            return namedRoot;
        }

        var parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(componentSourceRoot)));
        var sibling = string.IsNullOrWhiteSpace(parent) ? null : Path.Join(parent, SiblingPlatformDirectoryName);
        foreach (var candidate in new[] { sibling, developerSourceRoot })
        {
            if (!string.IsNullOrWhiteSpace(candidate) && IsPlatformRoot(candidate))
            {
                return CanonicalizeDirectoryPath(candidate);
            }
        }

        throw new InvalidOperationException(
            $"No OpenModulePlatform checkout with {PackagingScript} was found for '{componentSourceRoot}'. "
            + $"Set {OmpPlatformRootEnvironmentVariable} to the checkout, or place it beside the component's repository.");
    }

    private static string? ResolveNamedRoot(string consumerRoot)
    {
        string? resolved = null;
        string? resolvedSource = null;
        foreach (var source in new[] { OmpPlatformRootEnvironmentVariable, LegacyPlatformRootEnvironmentVariable })
        {
            var value = Environment.GetEnvironmentVariable(source);
            if (string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            string root;
            try
            {
                root = CanonicalizeDirectoryPath(AnchorNamedRoot(value.Trim(), consumerRoot));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                throw new InvalidOperationException(
                    $"The OpenModulePlatform root named by {source} cannot be used: {ex.Message}", ex);
            }

            if (resolved is not null)
            {
                if (!string.Equals(resolved, root, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException(
                        $"{resolvedSource} and {source} name different platform checkouts. "
                        + $"{resolvedSource}='{resolved}'; {source}='{root}'. Set both to the same checkout, or clear one.");
                }

                continue;
            }

            resolved = root;
            resolvedSource = source;
        }

        if (resolved is not null && !IsPlatformRoot(resolved))
        {
            throw new InvalidOperationException(
                $"The OpenModulePlatform root named by {resolvedSource} is not a platform checkout: "
                + $"'{resolved}' does not contain {PackagingScript}.");
        }

        return resolved;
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

    /// <param name="resolveFinalPath">Replaces the Windows lookup in tests.</param>
    internal static string CanonicalizeDirectoryPath(string path, Func<string, string?>? resolveFinalPath = null)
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
            // Falling back to the unresolved spelling would make a checkout behind
            // a junction look like another checkout, without any signal.
            full = (resolveFinalPath ?? TryGetFinalDirectoryPath)(full)
                ?? throw new IOException($"Could not resolve the final path of directory '{full}'.");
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

    /// <summary>
    /// Anchors a relative root at the component's repository. Drive-relative
    /// (<c>C:dir</c>) and root-relative (<c>\dir</c>) values depend on the process
    /// drive state and are refused, as in the script's <c>Get-OmpPlatformFullPath</c>.
    /// </summary>
    private static string AnchorNamedRoot(string value, string consumerRoot)
    {
        if (Path.IsPathFullyQualified(value))
        {
            return Path.GetFullPath(value);
        }

        if (Path.IsPathRooted(value))
        {
            throw new ArgumentException(
                $"'{value}' is drive-relative or root-relative. Use a fully qualified path "
                + "or a path relative to the component's repository.");
        }

        return Path.GetFullPath(Path.Join(consumerRoot, value));
    }

    private static bool IsPlatformRoot(string directory)
        => File.Exists(Path.Join(directory, PackagingScript));
}

namespace OpenModulePlatform.Bootstrapper;

/// <summary>
/// Resolves the canonical OpenModulePlatform root for the Bootstrapper selective
/// dotnet publish, mirroring <c>scripts/omp/build-repository-objects.ps1</c>
/// (<c>Find-OmpRepositoryRoot</c> plus the self-build suppression).
/// </summary>
/// <remarks>
/// Precedence matches the script: explicit configured root, then
/// <c>OMP_PLATFORM_ROOT</c>, then <c>OpenModulePlatformRoot</c>, then the component
/// source root itself, then the sibling <c>OpenModulePlatform</c> checkout. A
/// candidate only counts when it contains the script marker
/// <c>scripts/deployment/new-omp-artifact-package.ps1</c>. The Bootstrapper's
/// <c>IsDeveloperSourceRoot</c> check is intentionally NOT reused here: it requires
/// the solution and packaging entry script, while the publish argument needs the
/// checkout the deployment script resolves MSBuild properties against, which is
/// what the marker file proves. The primary developer source root is passed in as
/// the explicit configured candidate, the analog of the script's
/// <c>-ConfiguredRoot</c> parameter.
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
    internal static string? ResolvePublishPlatformRoot(string componentSourceRoot, string? configuredPlatformRoot = null)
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

        foreach (var candidate in EnumerateCandidates(componentSourceRoot, configuredPlatformRoot))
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
    /// component build. Moved here from the installer form so tests can call it
    /// without running dotnet; the emitted arguments are unchanged except for the
    /// optional trailing <c>-p:OpenModulePlatformRoot</c>.
    /// </summary>
    internal static string[] BuildDeterministicDotNetPublishArguments(
        Program.ManifestComponent component,
        string projectFile,
        string publishRoot,
        string? platformRoot = null)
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

        var root = Path.GetPathRoot(full);
        if (!string.IsNullOrEmpty(root) && full.Length > root.Length)
        {
            full = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        return full;
    }

    private static IEnumerable<string> EnumerateCandidates(string componentSourceRoot, string? configuredPlatformRoot)
    {
        if (!string.IsNullOrWhiteSpace(configuredPlatformRoot))
        {
            yield return configuredPlatformRoot;
        }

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

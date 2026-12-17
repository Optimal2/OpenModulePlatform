using System.Text.Json;
using System.Text.Json.Nodes;
using OpenModulePlatform.Installation;
using static OpenModulePlatform.Installation.InstallationEngine;

namespace OpenModulePlatform.Bootstrapper;

/// <summary>
/// Leaves retired artifacts out of the global universal package.
/// </summary>
/// <remarks>
/// The object archive can hold an artifact package for an app or target name
/// the module definition no longer lists. Every import of such a package then
/// fails with "Artifact version ... is not compatible with module definition".
/// This filter compares each artifact candidate with the module definition
/// that ships in the SAME package and leaves out artifacts whose identity
/// (module key, app key, package type, target name) matches no entry in that
/// definition. The version range is deliberately ignored here: a version
/// outside compatibleArtifacts min/max is a different fault with its own
/// import-time message, and this filter must not hide it.
/// The object archive itself is never modified; leaving out means the file is
/// not copied/staged into the package.
/// </remarks>
internal static partial class Program
{
    /// <summary>An artifact package candidate with its parsed file-name identity.</summary>
    internal sealed record RetiredArtifactFilterInput(
        UniversalPackageCandidate Candidate,
        ArtifactPackageIdentity Identity);

    /// <summary>
    /// A module definition file that ships in the same package. ReadError is
    /// null for a readable definition; an unreadable file keeps ModuleKey only
    /// when the key itself could still be read, otherwise null.
    /// </summary>
    internal sealed record RetiredArtifactModuleDefinition(
        string? ModuleKey,
        string DefinitionVersion,
        IReadOnlyList<ModuleDefinitionCompatibilityEntry> CompatibleArtifacts,
        string FileName,
        string? ReadError);

    /// <summary>An artifact that stays in the package. KeptReason is null when
    /// the artifact matched a definition entry, otherwise it names the
    /// missing/unreadable-definition outcome.</summary>
    internal sealed record KeptRetiredArtifactCandidate(
        RetiredArtifactFilterInput Artifact,
        string? KeptReason);

    /// <summary>An artifact left out of the package with the definition version
    /// it was compared with.</summary>
    internal sealed record LeftOutRetiredArtifactPackage(
        RetiredArtifactFilterInput Artifact,
        string DefinitionVersion);

    /// <summary>Outcome of <see cref="EvaluateRetiredArtifactPackages"/>.</summary>
    internal sealed record RetiredArtifactPackageFilterResult(
        IReadOnlyList<KeptRetiredArtifactCandidate> Kept,
        IReadOnlyList<LeftOutRetiredArtifactPackage> LeftOut);

    /// <summary>
    /// Pure selection: splits artifact identities into kept and left-out by
    /// comparing each identity (module key, app key, package type, target
    /// name) with the parsed module definitions that go into the same
    /// package. The artifact version is never consulted.
    /// </summary>
    internal static RetiredArtifactPackageFilterResult EvaluateRetiredArtifactPackages(
        IReadOnlyList<RetiredArtifactFilterInput> artifacts,
        IReadOnlyList<RetiredArtifactModuleDefinition> definitions)
    {
        ArgumentNullException.ThrowIfNull(artifacts);
        ArgumentNullException.ThrowIfNull(definitions);

        var kept = new List<KeptRetiredArtifactCandidate>();
        var leftOut = new List<LeftOutRetiredArtifactPackage>();

        foreach (var artifact in artifacts)
        {
            var moduleDefinitions = definitions
                .Where(definition => string.Equals(
                    definition.ModuleKey,
                    artifact.Identity.ModuleKey,
                    StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (moduleDefinitions.Length == 0)
            {
                kept.Add(new KeptRetiredArtifactCandidate(
                    artifact,
                    $"module definition for module '{artifact.Identity.ModuleKey}' is not part of the package"));
                continue;
            }

            var readable = moduleDefinitions
                .Where(definition => definition.ReadError is null)
                .ToArray();
            if (readable.Length == 0)
            {
                kept.Add(new KeptRetiredArtifactCandidate(
                    artifact,
                    $"module definition for module '{artifact.Identity.ModuleKey}' could not be read "
                    + $"({moduleDefinitions[0].FileName}: {moduleDefinitions[0].ReadError})"));
                continue;
            }

            if (readable.Any(definition => definition.CompatibleArtifacts.Any(
                    entry => HasMatchingDefinitionEntry(artifact.Identity, entry))))
            {
                kept.Add(new KeptRetiredArtifactCandidate(artifact, KeptReason: null));
                continue;
            }

            leftOut.Add(new LeftOutRetiredArtifactPackage(
                artifact,
                NewestDefinitionVersion(readable)));
        }

        return new RetiredArtifactPackageFilterResult(kept, leftOut);
    }

    /// <summary>
    /// Identity match for one compatibleArtifacts entry, using the same rule
    /// the host agent import applies except for the version range: app key,
    /// package type and target name must match (an entry without targetName
    /// matches only an empty target name). The version is ignored on purpose.
    /// </summary>
    internal static bool HasMatchingDefinitionEntry(
        ArtifactPackageIdentity identity,
        ModuleDefinitionCompatibilityEntry entry)
        => entry.AppKey.Equals(identity.AppKey, StringComparison.OrdinalIgnoreCase)
            && entry.PackageType.Equals(identity.PackageType, StringComparison.OrdinalIgnoreCase)
            && string.Equals(
                entry.TargetName ?? string.Empty,
                identity.TargetName,
                StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// One log line per left-out artifact plus a summary count line. Empty when
    /// nothing was left out, so a clean package adds no noise.
    /// </summary>
    internal static IReadOnlyList<string> DescribeRetiredArtifactPackages(
        RetiredArtifactPackageFilterResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (result.LeftOut.Count == 0)
        {
            return [];
        }

        var lines = new List<string>(result.LeftOut.Count + 1);
        foreach (var left in result.LeftOut
                     .OrderBy(static item => item.Artifact.Candidate.PackagePath, StringComparer.OrdinalIgnoreCase))
        {
            var identity = left.Artifact.Identity;
            lines.Add(
                $"Left out retired artifact '{left.Artifact.Candidate.PackagePath}': module '{identity.ModuleKey}' "
                + $"app '{identity.AppKey}' package type '{identity.PackageType}' target '{identity.TargetName}' "
                + $"has no entry in module definition version {left.DefinitionVersion}.");
        }

        lines.Add(
            $"Left out {result.LeftOut.Count} retired artifact package(s) with no matching module-definition entry.");
        return lines;
    }

    /// <summary>
    /// The shared collect/filter step for the refresh-and-stage core: collects
    /// the global candidates, keeps the latest version per slot, then leaves
    /// out retired artifacts. Definitions are read from the same candidate set
    /// that goes into the package.
    /// </summary>
    internal static async Task<IReadOnlyList<UniversalPackageCandidate>> CollectGlobalPackageCandidatesAsync(
        string payloadRoot,
        Action<string>? report)
    {
        var candidates = FilterLatestUniversalPackageVersionedObjects(
            CollectUniversalPackageCandidates(
                payloadRoot,
                hostChoice: null,
                includeGlobal: true,
                includeHostSpecific: false));
        return await FilterRetiredArtifactPackagesAsync(candidates, report);
    }

    /// <summary>
    /// Smallest seam for tests: runs the real selection and returns the kept
    /// candidates in their original order. Non-artifact candidates and
    /// artifacts whose file name carries no parseable identity pass through
    /// untouched, exactly as the package build does today.
    /// </summary>
    internal static async Task<IReadOnlyList<UniversalPackageCandidate>> FilterRetiredArtifactPackagesAsync(
        IReadOnlyList<UniversalPackageCandidate> candidates,
        Action<string>? report,
        Func<string, Task<RetiredArtifactModuleDefinition>>? readDefinition = null)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        readDefinition ??= ReadRetiredArtifactModuleDefinitionAsync;

        var inputs = new List<RetiredArtifactFilterInput>();
        foreach (var candidate in candidates)
        {
            if (TryParseUniversalPackageArtifactIdentity(candidate, out var identity))
            {
                inputs.Add(new RetiredArtifactFilterInput(candidate, identity));
            }
        }

        if (inputs.Count == 0)
        {
            return candidates;
        }

        var definitions = new List<RetiredArtifactModuleDefinition>();
        foreach (var candidate in candidates
                     .Where(static item => item.Kind.Equals("module-definition", StringComparison.OrdinalIgnoreCase))
                     .OrderBy(static item => item.PackagePath, StringComparer.OrdinalIgnoreCase))
        {
            definitions.Add(await readDefinition(candidate.SourcePath));
        }

        var result = EvaluateRetiredArtifactPackages(inputs, definitions);
        foreach (var line in DescribeRetiredArtifactPackages(result))
        {
            report?.Invoke(line);
        }

        if (result.LeftOut.Count == 0)
        {
            return candidates;
        }

        var leftOutPaths = result.LeftOut
            .Select(static item => item.Artifact.Candidate.PackagePath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return candidates
            .Where(candidate => !leftOutPaths.Contains(candidate.PackagePath))
            .ToArray();
    }

    /// <summary>
    /// Reads one module-definition file from the package library into the
    /// filter input. A file that cannot be read keeps its module key when the
    /// key itself is still readable, so artifacts of that module stay in the
    /// package instead of being judged against nothing.
    /// </summary>
    internal static async Task<RetiredArtifactModuleDefinition> ReadRetiredArtifactModuleDefinitionAsync(
        string sourcePath)
    {
        var fileName = Path.GetFileName(sourcePath);
        try
        {
            var document = await ReadModuleDefinitionAsync(sourcePath);
            return new RetiredArtifactModuleDefinition(
                document.ModuleKey,
                document.DefinitionVersion,
                document.CompatibleArtifacts,
                fileName,
                ReadError: null);
        }
        catch (Exception ex) when (ex is IOException
            or UnauthorizedAccessException
            or JsonException
            or InvalidOperationException
            or ArgumentException
            or NotSupportedException)
        {
            return new RetiredArtifactModuleDefinition(
                TryReadModuleKeyLeniently(sourcePath),
                DefinitionVersion: string.Empty,
                CompatibleArtifacts: [],
                fileName,
                ex.Message);
        }
    }

    private static string? TryReadModuleKeyLeniently(string sourcePath)
    {
        try
        {
            if (JsonNode.Parse(File.ReadAllText(sourcePath, System.Text.Encoding.UTF8)) is not JsonNode node)
            {
                return null;
            }

            var moduleKey = GetJsonStringProperty(node, "moduleKey");
            return string.IsNullOrWhiteSpace(moduleKey) ? null : moduleKey;
        }
        catch (Exception ex) when (ex is IOException
            or UnauthorizedAccessException
            or JsonException
            or ArgumentException
            or NotSupportedException)
        {
            return null;
        }
    }

    private static string NewestDefinitionVersion(
        IReadOnlyList<RetiredArtifactModuleDefinition> readable)
    {
        var newest = readable[0].DefinitionVersion;
        foreach (var definition in readable.Skip(1))
        {
            if (CompareVersionText(definition.DefinitionVersion, newest) > 0)
            {
                newest = definition.DefinitionVersion;
            }
        }

        return newest;
    }
}

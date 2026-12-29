using OpenModulePlatform.Installation;
using static OpenModulePlatform.Installation.InstallationEngine;

namespace OpenModulePlatform.Bootstrapper;

// Payload-metadata merge for --refresh-installer-package: the generated package
// knows every artifact it was built from, but a host profile may carry extra
// artifact entries (customer or host-specific payloads) that must survive.
internal static partial class Program
{
    /// <summary>
    /// The merged artifacts array with its two SQL version-override maps.
    /// </summary>
    internal sealed record MergedPayloadMetadata(
        List<ArtifactPayloadOptions> Artifacts,
        Dictionary<string, string> ArtifactVersionOverrides,
        Dictionary<string, Dictionary<string, string>> ArtifactVersionVariableOverrides);

    // Component identity rule for one artifact entry.
    //
    // An entry is identified by the four slot parts encoded in its Source package
    // file name - module key, app key, package type and target name - with the
    // version excluded. The packaging script writes that name as
    // "module__app__packageType__target__version.zip" (Get-ArtifactPackageFileName
    // in scripts/deployment/package-hostagent-first.ps1); InstallationEngine
    // reads it back with ParseConfiguredArtifactIdentity and compares slots with
    // IsSameArtifactSlot (InstallationEngine.Artifacts.cs), the same rule the
    // latest-available-package selection and the artifact metadata registration
    // use. An entry whose Source file name does not follow that convention has
    // no comparable identity: it is matched by exact Source comparison only and
    // is otherwise always kept, never silently dropped.
    //
    // The two SQL maps need no artifact identity of their own. Their keys are
    // SQL script paths matched by ResolveArtifactVersionOverride /
    // ResolveArtifactVersionVariableOverrides (InstallationEngine.Sql.cs),
    // which compare on normalized full path, path suffix, or file name - not
    // on artifact identity. The generated package therefore owns the override
    // keys for every SQL script it ships: a profile-only key survives only
    // when it resolves (under that same matching rule) to neither a shipped
    // script nor a generated key, so no stale version can come back through a
    // file-name twin or a dropped generated key. Keys are compared after
    // NormalizePathForMatch, so slash/case variants collapse to one entry
    // with the generated value winning.
    internal static MergedPayloadMetadata MergePayloadMetadata(
        IReadOnlyList<ArtifactPayloadOptions> profileArtifacts,
        IReadOnlyDictionary<string, string> profileOverrides,
        IReadOnlyDictionary<string, Dictionary<string, string>> profileVariableOverrides,
        BootstrapConfig generatedConfig,
        IReadOnlySet<string> packageSourceModuleKeys,
        Action<string> logLine,
        IReadOnlySet<string>? generatedPackageSqlScripts = null)
    {
        var generatedSlots = new List<ConfiguredArtifactIdentity>();
        var generatedSources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var generatedTargets = generatedConfig.Artifacts
            .Where(static entry => !string.IsNullOrWhiteSpace(entry.Target))
            .Select(static entry => NormalizePathForMatch(entry.Target))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in generatedConfig.Artifacts)
        {
            if (!string.IsNullOrWhiteSpace(entry.Source))
            {
                generatedSources.Add(entry.Source);
                var slot = ParseConfiguredArtifactIdentity(entry.Source);
                if (slot is not null)
                {
                    generatedSlots.Add(slot);
                }
            }
        }

        // Generated entries keep their order and values; profile-only entries are
        // appended in profile order.
        var mergedArtifacts = new List<ArtifactPayloadOptions>(generatedConfig.Artifacts);
        foreach (var entry in profileArtifacts)
        {
            if (IsSupersededByGeneratedEntry(entry, generatedSlots, generatedSources))
            {
                continue;
            }

            // The last entry prepared for a target overwrites the earlier ones, so a
            // kept entry with a generated target would replace the new artifact.
            if (!string.IsNullOrWhiteSpace(entry.Target)
                && generatedTargets.Contains(NormalizePathForMatch(entry.Target)))
            {
                logLine(
                    $"Dropped profile artifact entry '{entry.Source}': the generated package already carries target '{entry.Target}'.");
                continue;
            }

            mergedArtifacts.Add(entry);
            logLine($"Kept profile-only artifact entry: source '{entry.Source}', target '{entry.Target}'.");
            var identity = string.IsNullOrWhiteSpace(entry.Source)
                ? null
                : ParseConfiguredArtifactIdentity(entry.Source);
            if (identity is null)
            {
                logLine(
                    $"Artifact entry '{entry.Source}' has no module__app__type__target__version name, "
                    + "so it was compared with the generated entries by source and target only.");
            }

            if (identity is not null && !packageSourceModuleKeys.Contains(identity.ModuleKey))
            {
                logLine(
                    $"WARNING: Kept artifact entry '{entry.Source}' belongs to module '{identity.ModuleKey}', "
                    + "which is missing from the package sources; the entry was kept unchanged.");
            }
        }

        // The generated package owns the override keys for every SQL script it
        // ships. Generated seed keys win on every shared key (compared after
        // NormalizePathForMatch, so slash/case variants collapse to one
        // entry); a profile-only key survives only when it resolves - under
        // the consumer's own OverrideKeyMatchesScript rule - to neither a
        // shipped script nor a generated key. Anything else is dropped and
        // logged by name, so a stale version cannot come back for a script
        // the generator stopped writing an override for.
        var shippedScripts = generatedPackageSqlScripts
            ?? (IReadOnlySet<string>)new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var mergedOverrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        MergeProfileOverrideMap(
            mergedOverrides,
            generatedConfig.Sql.ArtifactVersionOverrides,
            profileOverrides,
            shippedScripts,
            logLine);

        var mergedVariableOverrides = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        MergeProfileOverrideMap(
            mergedVariableOverrides,
            generatedConfig.Sql.ArtifactVersionVariableOverrides,
            profileVariableOverrides,
            shippedScripts,
            logLine);

        return new MergedPayloadMetadata(mergedArtifacts, mergedOverrides, mergedVariableOverrides);
    }

    private static void MergeProfileOverrideMap<TValue>(
        Dictionary<string, TValue> merged,
        IReadOnlyDictionary<string, TValue> generatedMap,
        IReadOnlyDictionary<string, TValue> profileMap,
        IReadOnlySet<string> shippedScripts,
        Action<string> logLine)
    {
        var generatedKeys = generatedMap.Keys.Select(NormalizePathForMatch).ToList();
        foreach (var (generatedKey, value) in generatedMap)
        {
            merged[NormalizePathForMatch(generatedKey)] = value;
        }

        foreach (var (key, value) in profileMap)
        {
            var normalizedKey = NormalizePathForMatch(key);
            if (generatedKeys.Any(generatedKey => OverrideKeyMatchesScript(generatedKey, normalizedKey)))
            {
                logLine($"Dropped profile override key '{key}': the generated package already carries that key.");
                continue;
            }

            if (shippedScripts.Any(shipped => OverrideKeyMatchesScript(shipped, normalizedKey)))
            {
                logLine($"Dropped profile override key '{key}': the package ships that script.");
                continue;
            }

            if (merged.ContainsKey(normalizedKey))
            {
                logLine($"Dropped duplicate profile override key '{key}': it names the same script.");
                continue;
            }

            merged[normalizedKey] = value;
            logLine($"Kept profile-only override key '{key}'.");
        }
    }

    private static bool IsSupersededByGeneratedEntry(
        ArtifactPayloadOptions entry,
        IReadOnlyList<ConfiguredArtifactIdentity> generatedSlots,
        IReadOnlySet<string> generatedSources)
    {
        if (!string.IsNullOrWhiteSpace(entry.Source))
        {
            var identity = ParseConfiguredArtifactIdentity(entry.Source);
            if (identity is not null)
            {
                return generatedSlots.Any(slot => IsSameArtifactSlot(slot, identity));
            }

            return generatedSources.Contains(entry.Source);
        }

        return false;
    }

    /// <summary>
    /// Collects the SQL scripts the generated package ships, as paths relative
    /// to its SQL root (data/global/sql), normalized with the consumer's
    /// NormalizePathForMatch rule. The refresh merge uses this set to decide
    /// which profile-only override keys must go: a key that resolves to a
    /// shipped script under the consumer's own matching rule would otherwise
    /// reintroduce an old version for that script.
    /// </summary>
    internal static HashSet<string> CollectGeneratedPackageSqlScriptKeys(
        string generatedPackageRoot,
        Action<string>? logLine = null)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sqlRoot = Path.Join(generatedPackageRoot, "data", "global", "sql");
        if (!Directory.Exists(sqlRoot))
        {
            (logLine ?? Console.WriteLine)(
                $"WARNING: The generated package has no '{sqlRoot}' folder, so version overrides in the "
                + "profile could not be compared with the delivered SQL scripts and may be stale.");
            return keys;
        }

        foreach (var file in Directory.EnumerateFiles(sqlRoot, "*.sql", SearchOption.AllDirectories))
        {
            keys.Add(NormalizePathForMatch(Path.GetRelativePath(sqlRoot, file)));
        }

        return keys;
    }

    /// <summary>
    /// Collects the module keys the package sources know about: the artifact
    /// packages shipped in the generated package plus the modules of its
    /// generated artifacts. A kept profile entry whose module is in neither set
    /// no longer exists upstream.
    /// </summary>
    internal static HashSet<string> CollectPackageSourceModuleKeys(
        string generatedPackageRoot,
        BootstrapConfig generatedConfig)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var package in DiscoverAvailableArtifactPackages(generatedPackageRoot))
        {
            keys.Add(package.Identity.ModuleKey);
        }

        foreach (var key in ResolveConfiguredModuleKeys(generatedConfig))
        {
            keys.Add(key);
        }

        return keys;
    }
}

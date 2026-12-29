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
    // The two SQL maps need no identity of their own. Their keys are SQL script
    // paths matched by ResolveArtifactVersionOverride /
    // ResolveArtifactVersionVariableOverrides (InstallationEngine.Sql.cs), not
    // artifact identities, so a stale version can only come back through a key
    // the generated maps also carry. The merge therefore lets the generated maps
    // win on every shared key and keeps profile-only keys untouched.
    internal static MergedPayloadMetadata MergePayloadMetadata(
        IReadOnlyList<ArtifactPayloadOptions> profileArtifacts,
        IReadOnlyDictionary<string, string> profileOverrides,
        IReadOnlyDictionary<string, Dictionary<string, string>> profileVariableOverrides,
        BootstrapConfig generatedConfig,
        IReadOnlySet<string> packageSourceModuleKeys,
        Action<string> logLine)
    {
        var generatedSlots = new List<ConfiguredArtifactIdentity>();
        var generatedSources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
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

            mergedArtifacts.Add(entry);
            logLine($"Kept profile-only artifact entry: source '{entry.Source}', target '{entry.Target}'.");
            var identity = string.IsNullOrWhiteSpace(entry.Source)
                ? null
                : ParseConfiguredArtifactIdentity(entry.Source);
            if (identity is not null && !packageSourceModuleKeys.Contains(identity.ModuleKey))
            {
                logLine(
                    $"WARNING: Kept artifact entry '{entry.Source}' belongs to module '{identity.ModuleKey}', "
                    + "which is missing from the package sources; the entry was kept unchanged.");
            }
        }

        // Generated values win on shared keys, so no old version comes back for a
        // replaced entry; keys only the profile carries survive untouched. Key
        // comparison is case-insensitive, matching the override consumers.
        var mergedOverrides = new Dictionary<string, string>(
            generatedConfig.Sql.ArtifactVersionOverrides,
            StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in profileOverrides)
        {
            if (!mergedOverrides.ContainsKey(key))
            {
                mergedOverrides[key] = value;
            }
        }

        var mergedVariableOverrides = new Dictionary<string, Dictionary<string, string>>(
            generatedConfig.Sql.ArtifactVersionVariableOverrides,
            StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in profileVariableOverrides)
        {
            if (!mergedVariableOverrides.ContainsKey(key))
            {
                mergedVariableOverrides[key] = value;
            }
        }

        return new MergedPayloadMetadata(mergedArtifacts, mergedOverrides, mergedVariableOverrides);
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

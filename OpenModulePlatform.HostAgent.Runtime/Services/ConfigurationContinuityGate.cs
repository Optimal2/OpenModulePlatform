using System.Text.Json;
using System.Text.Json.Nodes;
using OpenModulePlatform.HostAgent.Runtime.Models;

namespace OpenModulePlatform.HostAgent.Runtime.Services;

/// <summary>
/// Continuity gate for web app deployments: when the previously deployed
/// appsettings.json on disk carries configuration the new artifact resolution no
/// longer provides, the deployment must fail loudly instead of silently falling
/// back to the built-in default.
///
/// The comparison is disk-based on purpose: HostAppDeploymentStates is
/// overwritten by failed attempts, so it cannot reliably carry "the last
/// SUCCESSFUL deploy". The file the previous deploy actually wrote is the only
/// durable evidence of what the instance was running with.
/// </summary>
internal static class ConfigurationContinuityGate
{
    private const string AppSettingsRelativePath = "appsettings.json";
    internal const string RetiredKeysRelativePath = "appsettings.retired-keys.json";

    private const string InvalidRetiredKeysFileViolation =
        "the artifact configuration file " + RetiredKeysRelativePath +
        " is invalid; expected a JSON object with formatVersion 1 and a retiredKeys array of one- or two-segment paths. " +
        "Correct the file and retry the deployment.";

    /// <summary>
    /// The tolerance of the ASP.NET Core JSON configuration provider: an
    /// appsettings.json with comments or trailing commas runs, and operators edit the
    /// deployed file by hand, so the gate must read it the same way.
    /// </summary>
    private static readonly JsonDocumentOptions AppSettingsDocumentOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    /// <summary>
    /// Top-level appsettings.json keys the host owns rather than the module. A
    /// module may drop them from its packaged configuration on purpose. Host-owned
    /// means the value on the host holds: when the new resolution leaves such a key
    /// out, <see cref="CarryOverHostOwnedKeys"/> copies the previously deployed
    /// value into the new file, so an operator's restrictive AllowedHosts is never
    /// removed silently. When the artifact or an overlay sets the key, the new
    /// resolution wins. Because the value is carried rather than lost, the gate
    /// never fails on these keys - neither the key itself nor anything below it.
    /// Only exact top-level names match (case-insensitively); a module section such
    /// as "LoggingSettings", or a nested key with the same name, is module
    /// configuration. Documented in docs/VERSIONING_AND_IDENTITIES.md.
    /// </summary>
    internal static readonly IReadOnlySet<string> HostOwnedTopLevelKeys =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "AllowedHosts", "Logging" };

    /// <summary>
    /// Returns the effective files with every host-owned top-level key that the
    /// previously deployed appsettings.json has, and the new appsettings.json
    /// resolution does not set (compared case-insensitively), copied over from the
    /// previous file. <paramref name="carriedKeys"/> names the keys that were
    /// carried. The files are returned unchanged when nothing is carried, when
    /// there is no readable previous file, or when either side is not a JSON object;
    /// <see cref="EvaluateViolation"/> then stops a deployment over an unreadable
    /// previous file.
    /// </summary>
    public static IReadOnlyList<ArtifactConfigurationFileDescriptor> CarryOverHostOwnedKeys(
        string targetPath,
        IReadOnlyList<ArtifactConfigurationFileDescriptor> effectiveFiles,
        out IReadOnlyList<string> carriedKeys)
    {
        carriedKeys = [];

        var newFileIndex = -1;
        for (var i = 0; i < effectiveFiles.Count; i++)
        {
            if (string.Equals(effectiveFiles[i].RelativePath, AppSettingsRelativePath, StringComparison.OrdinalIgnoreCase))
            {
                newFileIndex = i;
                break;
            }
        }

        var previousPath = Path.Join(targetPath, AppSettingsRelativePath);
        if (newFileIndex < 0 || !File.Exists(previousPath))
        {
            return effectiveFiles;
        }

        JsonObject? next;
        var carried = new List<string>();
        try
        {
            next = ParseAppSettings(effectiveFiles[newFileIndex].FileContent) as JsonObject;
            if (ParseAppSettings(File.ReadAllText(previousPath)) is not JsonObject previous || next is null)
            {
                return effectiveFiles;
            }

            // nextKeys.Add both checks and records case-insensitive membership beside
            // the copy: explicit new values win, and a carried name is registered
            // immediately. JsonObject's default exact-key duplicate rejection does not
            // reject distinct-case names, so OrdinalIgnoreCase membership remains meaningful.
            var nextKeys = next.Select(property => property.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var property in previous)
            {
                if (HostOwnedTopLevelKeys.Contains(property.Key) && nextKeys.Add(property.Key))
                {
                    next[property.Key] = property.Value?.DeepClone();
                    carried.Add(property.Key);
                }
            }
        }
        // ArgumentException: JsonObject rejects duplicate property names when it is
        // first enumerated. No reliable evidence either way: carry nothing.
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            return effectiveFiles;
        }

        if (carried.Count == 0)
        {
            return effectiveFiles;
        }

        carriedKeys = carried;
        var newFile = effectiveFiles[newFileIndex];
        var result = effectiveFiles.ToArray();
        result[newFileIndex] = new ArtifactConfigurationFileDescriptor
        {
            ArtifactConfigurationFileId = newFile.ArtifactConfigurationFileId,
            ArtifactId = newFile.ArtifactId,
            RelativePath = newFile.RelativePath,
            FileContent = next.ToJsonString(new JsonSerializerOptions { WriteIndented = true })
        };
        return result;
    }

    /// <summary>
    /// Returns a human-readable violation message naming every lost top-level
    /// section (and every lost second-level key below an object section, e.g.
    /// "OmpAuth:Oidc") that the artifact did not declare retired, or null when the
    /// deployment may proceed. Keys compare as .NET configuration reads them: letter case
    /// is ignored, and a flat "Section:Key" name equals the nested form.
    /// An invalid retirement declaration fails even on first deploy. With a valid or absent
    /// declaration, an absent previous file and an invalid new appsettings file (reported
    /// by other validation) both yield null.
    /// An unreadable or non-object previous file fails closed.
    /// </summary>
    public static string? EvaluateViolation(
        string targetPath,
        IReadOnlyList<ArtifactConfigurationFileDescriptor> effectiveFiles,
        IReadOnlyDictionary<string, string> variables,
        ArtifactConfigurationFileDescriptor? retiredKeysFile = null)
    {
        var retired = retiredKeysFile is null ? null : ReadRetiredKeys(retiredKeysFile.FileContent);
        if (retiredKeysFile is not null && retired is null)
        {
            return InvalidRetiredKeysFileViolation;
        }

        var previousPath = Path.Join(targetPath, AppSettingsRelativePath);
        if (!File.Exists(previousPath))
        {
            return null;
        }

        JsonDocument previous;
        try
        {
            previous = JsonDocument.Parse(WithoutByteOrderMark(File.ReadAllText(previousPath)), AppSettingsDocumentOptions);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return UnreadablePreviousFileViolation(previousPath, "could not be read");
        }
        catch (JsonException)
        {
            // Never include the exception message or the content: the file may
            // hold secrets.
            return UnreadablePreviousFileViolation(previousPath, "is not valid JSON (comments and trailing commas are accepted)");
        }

        using (previous)
        {
            if (previous.RootElement.ValueKind != JsonValueKind.Object)
            {
                return UnreadablePreviousFileViolation(previousPath, "is not valid JSON configuration (the root must be a JSON object)");
            }

            var newFile = effectiveFiles.FirstOrDefault(
                file => string.Equals(file.RelativePath, AppSettingsRelativePath, StringComparison.OrdinalIgnoreCase));
            if (newFile is null)
            {
                return
                    "the previous deploy wrote appsettings.json, but the new artifact resolution provides no " +
                    "appsettings.json; refusing to silently fall back to the built-in default configuration";
            }

            JsonDocument next;
            try
            {
                next = JsonDocument.Parse(
                    WithoutByteOrderMark(ArtifactConfigurationFileWriter.Render(newFile.FileContent, variables)),
                    AppSettingsDocumentOptions);
            }
            catch (JsonException)
            {
                return null;
            }

            using (next)
            {
                if (next.RootElement.ValueKind != JsonValueKind.Object)
                {
                    return null;
                }

                var nextKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var nextSections = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                CollectKeyPaths(next.RootElement, string.Empty, nextKeys, nextSections);

                var missing = new List<string>();
                foreach (var section in previous.RootElement.EnumerateObject()
                             .Where(section => !HostOwnedTopLevelKeys.Contains(section.Name)
                                 && !IsRetired(retired, section.Name)))
                {
                    if (!nextKeys.Contains(section.Name))
                    {
                        missing.Add(section.Name);
                        continue;
                    }

                    if (section.Value.ValueKind == JsonValueKind.Object
                        && nextSections.Contains(section.Name))
                    {
                        missing.AddRange(section.Value.EnumerateObject()
                            .Select(child => section.Name + ":" + child.Name)
                            .Where(path => !nextKeys.Contains(path) && !IsRetired(retired, path)));
                    }
                }

                if (missing.Count == 0)
                {
                    return null;
                }

                // Undeclared losses require an explicit operator decision. The deployed
                // file remains the evidence until the operator supplies or removes the settings.
                var previousFile = Path.Join(targetPath, AppSettingsRelativePath);
                return
                    "the previous deploy had configuration the new artifact resolution no longer provides: " +
                    string.Join(", ", missing) +
                    "; refusing to silently fall back to the built-in default configuration. " +
                    "The currently deployed version keeps running. To continue, do one of: " +
                    "(1) if the app still needs those settings, add them to a config overlay (or the artifact " +
                    "configuration file) for this app instance so the new resolution provides them, then retry; " +
                    "(2) if the removal is intended, delete those sections from " + previousFile +
                    " on this host and retry the deployment";
            }
        }
    }

    /// <summary>
    /// Collects every key path below <paramref name="element"/> the way .NET configuration
    /// names it: a ':' inside a property name separates segments, so the flat
    /// "ConnectionStrings:OmpDb" and the nested form give the same paths.
    /// <paramref name="sections"/> receives the paths that have keys of their own.
    /// </summary>
    private static void CollectKeyPaths(
        JsonElement element,
        string prefix,
        HashSet<string> keys,
        HashSet<string> sections)
    {
        foreach (var property in element.EnumerateObject())
        {
            var path = prefix.Length == 0 ? property.Name : prefix + ":" + property.Name;
            for (var i = path.IndexOf(':', prefix.Length == 0 ? 0 : prefix.Length + 1);
                 i >= 0;
                 i = path.IndexOf(':', i + 1))
            {
                keys.Add(path[..i]);
                sections.Add(path[..i]);
            }

            keys.Add(path);
            if (property.Value.ValueKind == JsonValueKind.Object)
            {
                sections.Add(path);
                CollectKeyPaths(property.Value, path, keys, sections);
            }
        }
    }

    // A retired path covers its section or second-level key, including everything below it.
    private static bool IsRetired((HashSet<string> Sections, HashSet<string> ChildPaths)? retired, string path)
    {
        if (retired is not { } declared)
        {
            return false;
        }

        var segments = path.Split(':');
        return declared.Sections.Contains(segments[0])
            || (segments.Length > 1 && declared.ChildPaths.Contains(segments[0] + ":" + segments[1]));
    }

    private static (HashSet<string> Sections, HashSet<string> ChildPaths)? ReadRetiredKeys(string content)
    {
        try
        {
            using var document = JsonDocument.Parse(
                WithoutByteOrderMark(content), new JsonDocumentOptions { AllowDuplicateProperties = false });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("formatVersion", out var version)
                || version.ValueKind != JsonValueKind.Number
                || !version.TryGetInt32(out var versionNumber) || versionNumber != 1
                || !root.TryGetProperty("retiredKeys", out var keys)
                || keys.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var sections = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var childPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var key in keys.EnumerateArray())
            {
                if (key.ValueKind != JsonValueKind.String)
                {
                    return null;
                }

                var path = key.GetString()!;
                var segments = path.Split(':');
                if (segments.Length > 2 || segments.Any(string.IsNullOrWhiteSpace))
                {
                    return null;
                }

                (segments.Length == 1 ? sections : childPaths).Add(path);
            }

            return (sections, childPaths);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            // JSON parser diagnostics can expose the declaration's content.
            return null;
        }
    }

    private static JsonNode? ParseAppSettings(string content)
        => JsonNode.Parse(WithoutByteOrderMark(content), documentOptions: AppSettingsDocumentOptions);

    // File.ReadAllText already drops a UTF-8 BOM; configuration content from other
    // sources may still start with one, which the JSON reader rejects on a string.
    private static string WithoutByteOrderMark(string content)
        => content.StartsWith('\uFEFF') ? content[1..] : content;

    private static string UnreadablePreviousFileViolation(string previousPath, string reason)
        => "the deployed configuration file " + previousPath + " " + reason +
           ", so it is unknown what configuration this host runs with; refusing to overwrite it with the new artifact resolution. " +
           "The currently deployed version keeps running. To continue, do one of: " +
           "(1) correct " + previousPath + " so HostAgent can read it as a JSON object, then retry; " +
           "(2) if the artifact configuration or a config overlay provides every setting this app instance " +
           "needs, delete " + previousPath + " on this host and retry the deployment";
}

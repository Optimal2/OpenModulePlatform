using Microsoft.Extensions.Logging;
using OpenModulePlatform.HostAgent.Runtime.Models;

namespace OpenModulePlatform.HostAgent.Runtime.Services;

/// <summary>
/// Service-name rules shared by the job processor, self-upgrade, service-app cleanup and
/// the installation engine.
/// </summary>
/// <remarks>
/// The built-in lists name only the platform's own prefixes. Services installed under an
/// older prefix are recognised through configuration
/// (<see cref="HostAgentSettings.LegacyHostAgentServiceNamePrefixes"/> and
/// <see cref="HostAgentSettings.LegacyWorkerManagerServiceNamePrefixes"/>), so every reader
/// takes the configured extras alongside the built-in list.
/// </remarks>
public static class HostAgentServiceNames
{
    /// <summary>Built-in HostAgent service-name prefixes.</summary>
    public static IReadOnlyList<string> BuiltInHostAgentServiceNamePrefixes { get; } =
    [
        "OMP.HostAgent",
        "OpenModulePlatform.HostAgent"
    ];

    /// <summary>Built-in WorkerManager service-name prefixes.</summary>
    public static IReadOnlyList<string> BuiltInWorkerManagerServiceNamePrefixes { get; } =
    [
        "OMP.WorkerManager",
        "OpenModulePlatform.WorkerManager"
    ];

    /// <summary>
    /// The built-in HostAgent prefixes plus the configured legacy ones.
    /// </summary>
    public static IReadOnlySet<string> GetHostAgentPrefixes(IEnumerable<string>? legacyPrefixes)
        => Combine(BuiltInHostAgentServiceNamePrefixes, legacyPrefixes);

    /// <summary>
    /// The built-in HostAgent prefixes plus the legacy ones configured in
    /// <paramref name="settings"/>.
    /// </summary>
    public static IReadOnlySet<string> GetHostAgentPrefixes(HostAgentSettings settings)
        => GetHostAgentPrefixes(settings.LegacyHostAgentServiceNamePrefixes);

    /// <summary>
    /// The built-in WorkerManager prefixes plus the configured legacy ones.
    /// </summary>
    public static IReadOnlySet<string> GetWorkerManagerPrefixes(IEnumerable<string>? legacyPrefixes)
        => Combine(BuiltInWorkerManagerServiceNamePrefixes, legacyPrefixes);

    /// <summary>
    /// The built-in WorkerManager prefixes plus the legacy ones configured in
    /// <paramref name="settings"/>.
    /// </summary>
    public static IReadOnlySet<string> GetWorkerManagerPrefixes(HostAgentSettings settings)
        => GetWorkerManagerPrefixes(settings.LegacyWorkerManagerServiceNamePrefixes);

    /// <summary>
    /// The known HostAgent prefixes (built-in plus configured legacy ones) plus the
    /// configured service-name prefix, for matching installed service names.
    /// </summary>
    public static IReadOnlySet<string> GetKnownPrefixes(
        string serviceNamePrefix,
        IEnumerable<string>? legacyPrefixes)
    {
        var prefixes = new HashSet<string>(GetHostAgentPrefixes(legacyPrefixes), StringComparer.OrdinalIgnoreCase);
        var prefix = NormalizePrefix(serviceNamePrefix);
        if (prefix.Length > 0)
        {
            prefixes.Add(prefix);
        }

        return prefixes;
    }

    /// <summary>
    /// Strips a trailing dotted numeric version ("OMP.HostAgent.1.2.3" becomes
    /// "OMP.HostAgent") so a versioned service name yields its prefix.
    /// </summary>
    public static string TrimTrailingVersion(string serviceName)
    {
        var trimmed = serviceName.Trim();
        var parts = trimmed.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length < 2)
        {
            return trimmed;
        }

        var suffixStart = parts.Length;
        while (suffixStart > 0 && parts[suffixStart - 1].All(char.IsDigit))
        {
            suffixStart--;
        }

        return suffixStart == parts.Length
            ? trimmed
            : string.Join('.', parts.Take(Math.Max(1, suffixStart)));
    }

    /// <summary>
    /// Trimmed, de-duplicated, non-empty prefixes from a configured list, in order.
    /// A configured legacy prefix must carry at least two non-empty dot-separated
    /// segments ("Legacy.HostAgent"): a single-segment entry ("Legacy") would match
    /// every service below it ("Legacy.Finance") and is ignored.
    /// </summary>
    public static string[] NormalizePrefixes(IEnumerable<string?>? prefixes)
        => (prefixes ?? [])
            .Select(static prefix => NormalizePrefix(prefix))
            .Where(static prefix => prefix.Length > 0 && HasMultipleSegments(prefix))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    /// <summary>
    /// Configured values that <see cref="NormalizePrefixes"/> ignores: trimmed and
    /// non-empty, but with fewer than two dot-separated segments. Callers name them
    /// in a warning so a typo does not silently widen service matching.
    /// </summary>
    public static string[] GetIgnoredLegacyPrefixes(IEnumerable<string?>? prefixes)
        => (prefixes ?? [])
            .Select(static prefix => NormalizePrefix(prefix))
            .Where(static prefix => prefix.Length > 0 && !HasMultipleSegments(prefix))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    /// <summary>
    /// Warns once about the configured legacy prefixes that
    /// <see cref="NormalizePrefixes"/> ignores. No warning when every value is usable.
    /// </summary>
    public static void LogIgnoredLegacyPrefixes(ILogger logger, IEnumerable<string?>? legacyPrefixes, string settingName)
    {
        var ignored = GetIgnoredLegacyPrefixes(legacyPrefixes);
        if (ignored.Length == 0)
        {
            return;
        }

        logger.LogWarning(
            "Ignoring {Count} {SettingName} value(s) with fewer than two dot-separated segments: {Ignored}. A legacy prefix must look like 'Legacy.HostAgent'.",
            ignored.Length,
            settingName,
            string.Join(", ", ignored));
    }

    private static string NormalizePrefix(string? prefix)
        => (prefix ?? string.Empty).Trim().TrimEnd('.').Trim();

    private static bool HasMultipleSegments(string normalizedPrefix)
        => normalizedPrefix
            .Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Length >= 2;

    private static HashSet<string> Combine(IEnumerable<string> builtIn, IEnumerable<string>? legacyPrefixes)
    {
        var prefixes = new HashSet<string>(builtIn, StringComparer.OrdinalIgnoreCase);
        prefixes.UnionWith(NormalizePrefixes(legacyPrefixes));
        return prefixes;
    }
}

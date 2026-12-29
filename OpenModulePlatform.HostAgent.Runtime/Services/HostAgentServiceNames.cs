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
    /// <summary>The executable file name used by the HostAgent Windows service.</summary>
    public const string HostAgentWindowsServiceExecutableName = "OpenModulePlatform.HostAgent.WindowsService.exe";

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
        => Combine(BuiltInHostAgentServiceNamePrefixes, GetUsableLegacyHostAgentPrefixes(settings));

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
    /// configured service-name prefix, for matching installed service names. Legacy
    /// prefixes that overlap WorkerManager names are included; callers that hold
    /// <see cref="HostAgentSettings"/> must use <c>GetKnownPrefixes</c>, which excludes them.
    /// </summary>
    public static IReadOnlySet<string> GetKnownPrefixesIncludingOverlaps(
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
    /// The known HostAgent prefixes for <paramref name="settings"/>, including the configured
    /// service-name prefix but excluding legacy prefixes that overlap WorkerManager names.
    /// </summary>
    public static IReadOnlySet<string> GetKnownPrefixes(
        HostAgentSettings settings,
        string serviceNamePrefix)
    {
        var prefixes = new HashSet<string>(GetHostAgentPrefixes(settings), StringComparer.OrdinalIgnoreCase);
        var prefix = NormalizePrefix(serviceNamePrefix);
        if (prefix.Length > 0)
        {
            prefixes.Add(prefix);
        }

        return prefixes;
    }

    /// <summary>
    /// Whether the executable path names the HostAgent Windows service executable.
    /// </summary>
    public static bool IsHostAgentWindowsServiceExecutable(string? executablePath)
        => !string.IsNullOrWhiteSpace(executablePath)
            && string.Equals(
                Path.GetFileName(executablePath.Trim()),
                HostAgentWindowsServiceExecutableName,
                StringComparison.OrdinalIgnoreCase);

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
    /// Configured legacy HostAgent prefixes that would also match WorkerManager service names.
    /// </summary>
    public static string[] GetOverlappingLegacyHostAgentPrefixes(HostAgentSettings settings)
    {
        var workerManagerPrefixes = GetWorkerManagerPrefixes(settings);
        return NormalizePrefixes(settings.LegacyHostAgentServiceNamePrefixes)
            .Where(hostAgentPrefix => workerManagerPrefixes.Any(workerManagerPrefix =>
                IsSameOrDottedPrefix(hostAgentPrefix, workerManagerPrefix)
                || IsSameOrDottedPrefix(workerManagerPrefix, hostAgentPrefix)))
            .ToArray();
    }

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

    /// <summary>
    /// Logs every configured legacy HostAgent prefix that service matching ignores.
    /// </summary>
    public static void LogIgnoredLegacyHostAgentPrefixes(ILogger logger, HostAgentSettings settings)
    {
        LogIgnoredLegacyPrefixes(
            logger,
            settings.LegacyHostAgentServiceNamePrefixes,
            nameof(HostAgentSettings.LegacyHostAgentServiceNamePrefixes));
        var overlapping = GetOverlappingLegacyHostAgentPrefixes(settings);
        if (overlapping.Length == 0)
        {
            return;
        }

        logger.LogWarning(
            "Ignoring {Count} {SettingName} value(s) that overlap WorkerManager service-name prefixes: {Ignored}. Equal prefixes and dotted prefixes of one another are not allowed.",
            overlapping.Length,
            nameof(HostAgentSettings.LegacyHostAgentServiceNamePrefixes),
            string.Join(", ", overlapping));
    }

    private static string[] GetUsableLegacyHostAgentPrefixes(HostAgentSettings settings)
    {
        var overlapping = new HashSet<string>(GetOverlappingLegacyHostAgentPrefixes(settings), StringComparer.OrdinalIgnoreCase);
        return NormalizePrefixes(settings.LegacyHostAgentServiceNamePrefixes)
            .Where(prefix => !overlapping.Contains(prefix))
            .ToArray();
    }

    private static bool IsSameOrDottedPrefix(string prefix, string otherPrefix)
        => string.Equals(prefix, otherPrefix, StringComparison.OrdinalIgnoreCase)
            || prefix.StartsWith(otherPrefix + ".", StringComparison.OrdinalIgnoreCase);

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

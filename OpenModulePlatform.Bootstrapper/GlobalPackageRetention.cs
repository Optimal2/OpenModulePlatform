using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using OpenModulePlatform.Installation;

namespace OpenModulePlatform.Bootstrapper;

/// <summary>
/// Keeps the newest automatic global packages without treating the exports folder as
/// a general-purpose cleanup target. All ordering comes from the package file name.
/// </summary>
internal static class GlobalPackageRetention
{
    internal const string KeepPropertyName = "KeepGlobalUniversalPackages";
    internal const int DefaultKeepCount = 3;

    private const string TimestampFormat = "yyyyMMdd-HHmm";
    private const string InFlightSuffix = ".inflight";
    private static readonly Regex AutomaticPackageName = new(
        @"\Aomp-universal__global__(?<timestamp>[0-9]{8}-[0-9]{4})(?<extension>\.zip|\.innehall\.txt)\z",
        RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture);

    internal sealed record FileEntry(string FileName, long Length, bool IsInFlight = false);

    internal sealed record PackageRemoval(FileEntry Package, FileEntry? ContentList);

    internal sealed record RetentionPlan(
        IReadOnlyList<PackageRemoval> PackagesToRemove,
        IReadOnlyList<FileEntry> OrphanContentListsToRemove,
        int KeptPackageCount);

    internal sealed record RetentionResult(
        int RemovedPackageCount,
        int RemovedContentListCount,
        long FreedBytes);

    private sealed record ParsedEntry(FileEntry File, DateTime Timestamp, bool IsContentList);

    /// <summary>
    /// Marks a package before it is written. The marker is deliberately removed only
    /// after staging succeeds; a failed or interrupted build therefore stays outside
    /// retention. Marker failures are best-effort and never fail the build or stage.
    /// </summary>
    internal static void MarkPackageInFlight(string outputPath, Action<string> log)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        ArgumentNullException.ThrowIfNull(log);
        try
        {
            using var marker = new FileStream(
                InFlightMarkerPath(outputPath),
                FileMode.Create,
                FileAccess.Write,
                FileShare.Read);
        }
        catch (Exception ex) when (IsFileSystemFailure(ex))
        {
            ReportMarkerWarning(log, outputPath, ex);
        }
    }

    internal static void MarkPackageStaged(string outputPath, Action<string> log)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        ArgumentNullException.ThrowIfNull(log);
        try
        {
            File.Delete(InFlightMarkerPath(outputPath));
        }
        catch (Exception ex) when (IsFileSystemFailure(ex))
        {
            ReportMarkerWarning(log, outputPath, ex);
        }
    }

    /// <summary>
    /// Reads the top-level host-profile value. BootstrapConfig deliberately preserves
    /// fields it does not own in ExtensionData, so this installer-only setting needs no
    /// change to the shared installation configuration schema.
    /// </summary>
    internal static bool TryResolveKeepCount(
        BootstrapConfig config,
        out int keepCount,
        out string? error)
    {
        ArgumentNullException.ThrowIfNull(config);
        keepCount = DefaultKeepCount;
        error = null;

        var setting = config.ExtensionData.FirstOrDefault(pair =>
            string.Equals(pair.Key, KeepPropertyName, StringComparison.OrdinalIgnoreCase));
        if (setting.Key is null || setting.Value.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (setting.Value.ValueKind != JsonValueKind.Number
            || !setting.Value.TryGetInt32(out keepCount)
            || keepCount < 0)
        {
            keepCount = DefaultKeepCount;
            error = $"{KeepPropertyName} must be a non-negative integer (0 disables pruning; absent keeps {DefaultKeepCount}).";
            return false;
        }

        return true;
    }

    /// <summary>
    /// Pure selection logic. A content list paired with a removed package is executed
    /// with that package; an orphan list is removed only when it predates the oldest
    /// package that remains. With no packages there is no safe retention boundary.
    /// </summary>
    internal static RetentionPlan Plan(IEnumerable<FileEntry> files, int keepCount)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentOutOfRangeException.ThrowIfNegative(keepCount);

        var parsed = files
            .Select(Parse)
            .Where(static entry => entry is not null)
            .Select(static entry => entry!)
            .ToArray();
        var allPackages = parsed
            .Where(static entry => !entry.IsContentList)
            .OrderByDescending(static entry => entry.Timestamp)
            .ToArray();
        var packages = allPackages
            .Where(static entry => !entry.File.IsInFlight)
            .ToArray();
        if (keepCount == 0 || packages.Length == 0)
        {
            return new RetentionPlan([], [], packages.Length);
        }

        var kept = packages.Take(keepCount).ToArray();
        var oldestKept = kept[^1].Timestamp;
        var keptNames = kept.Select(entry => entry.File.FileName).ToHashSet(StringComparer.Ordinal);
        var listsByTimestamp = parsed
            .Where(static entry => entry.IsContentList)
            .ToDictionary(static entry => entry.Timestamp);
        var removals = new List<PackageRemoval>();
        foreach (var package in packages.Where(entry => !keptNames.Contains(entry.File.FileName)))
        {
            listsByTimestamp.TryGetValue(package.Timestamp, out var list);
            removals.Add(new PackageRemoval(package.File, list?.File));
        }

        var pairedListNames = removals
            .Where(static removal => removal.ContentList is not null)
            .Select(static removal => removal.ContentList!.FileName)
            .ToHashSet(StringComparer.Ordinal);
        var inFlightTimestamps = allPackages
            .Where(static entry => entry.File.IsInFlight)
            .Select(static entry => entry.Timestamp)
            .ToHashSet();
        var orphanLists = parsed
            .Where(entry => entry.IsContentList
                && entry.Timestamp < oldestKept
                && !pairedListNames.Contains(entry.File.FileName)
                && !inFlightTimestamps.Contains(entry.Timestamp))
            .OrderBy(static entry => entry.Timestamp)
            .Select(static entry => entry.File)
            .ToArray();

        return new RetentionPlan(removals, orphanLists, kept.Length);
    }

    /// <summary>
    /// Executes a plan against direct files only. Every filesystem failure is a warning:
    /// retention is best-effort and must never change a completed build/stage exit code.
    /// </summary>
    internal static RetentionResult Execute(string exportsRoot, int keepCount, Action<string> log)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(exportsRoot);
        ArgumentNullException.ThrowIfNull(log);
        ArgumentOutOfRangeException.ThrowIfNegative(keepCount);

        if (keepCount == 0)
        {
            log("Global package retention: disabled by KeepGlobalUniversalPackages=0.");
            return new RetentionResult(0, 0, 0);
        }

        List<FileEntry> files;
        try
        {
            if (!Directory.Exists(exportsRoot))
            {
                return new RetentionResult(0, 0, 0);
            }

            if ((File.GetAttributes(exportsRoot) & FileAttributes.ReparsePoint) != 0)
            {
                log($"WARN: Global package retention skipped reparse-point folder: {exportsRoot}");
                return new RetentionResult(0, 0, 0);
            }

            files = [];
            foreach (var path in Directory.EnumerateFiles(exportsRoot))
            {
                var name = Path.GetFileName(path);
                if (ParseName(name) is null)
                {
                    continue;
                }

                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                {
                    log($"WARN: Global package retention skipped reparse-point file: {name}");
                    continue;
                }

                var isInFlight = name.EndsWith(".zip", StringComparison.Ordinal)
                    && File.Exists(InFlightMarkerPath(path));
                files.Add(new FileEntry(name, new FileInfo(path).Length, isInFlight));
            }
        }
        catch (Exception ex) when (IsFileSystemFailure(ex))
        {
            log($"WARN: Global package retention could not inspect {exportsRoot}: {ex.Message}");
            return new RetentionResult(0, 0, 0);
        }

        var plan = Plan(files, keepCount);
        var removedPackages = 0;
        var removedLists = 0;
        long freedBytes = 0;
        foreach (var removal in plan.PackagesToRemove)
        {
            if (!TryDelete(exportsRoot, removal.Package, log, out var packageBytes, guardInFlight: true))
            {
                // Keep the list with a package that could not actually be removed.
                continue;
            }

            removedPackages++;
            freedBytes += packageBytes;
            if (removal.ContentList is not null
                && TryDelete(exportsRoot, removal.ContentList, log, out var listBytes))
            {
                removedLists++;
                freedBytes += listBytes;
            }
        }

        foreach (var list in plan.OrphanContentListsToRemove)
        {
            if (TryDelete(exportsRoot, list, log, out var listBytes))
            {
                removedLists++;
                freedBytes += listBytes;
            }
        }

        log(
            $"Global package retention: removed {removedPackages} package(s) and {removedLists} content list(s), "
            + $"freed {freedBytes} byte(s); keep limit {keepCount}.");
        return new RetentionResult(removedPackages, removedLists, freedBytes);
    }

    private static bool TryDelete(
        string exportsRoot,
        FileEntry file,
        Action<string> log,
        out long freedBytes,
        bool guardInFlight = false)
    {
        freedBytes = 0;
        var path = Path.Join(exportsRoot, file.FileName);
        try
        {
            if (guardInFlight && File.Exists(InFlightMarkerPath(path)))
            {
                log($"Global package retention: kept in-flight package {file.FileName}.");
                return false;
            }

            // Recheck immediately before deletion so a replacement with a reparse point
            // after enumeration is not followed or removed.
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            {
                log($"WARN: Global package retention skipped reparse-point file: {file.FileName}");
                return false;
            }

            File.Delete(path);
            freedBytes = file.Length;
            log($"Global package retention: removed {file.FileName} ({file.Length} byte(s)).");
            return true;
        }
        catch (Exception ex) when (IsFileSystemFailure(ex))
        {
            log($"WARN: Global package retention could not remove {file.FileName}: {ex.Message}");
            return false;
        }
    }

    private static ParsedEntry? Parse(FileEntry file)
    {
        if (ParseName(file.FileName) is not { } match
            || !DateTime.TryParseExact(
                match.Groups["timestamp"].Value,
                TimestampFormat,
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var timestamp))
        {
            return null;
        }

        return new ParsedEntry(
            file,
            timestamp,
            string.Equals(match.Groups["extension"].Value, ".innehall.txt", StringComparison.Ordinal));
    }

    private static Match? ParseName(string fileName)
    {
        var match = AutomaticPackageName.Match(fileName);
        return match.Success ? match : null;
    }

    private static string InFlightMarkerPath(string outputPath) => outputPath + InFlightSuffix;

    private static void ReportMarkerWarning(Action<string> log, string outputPath, Exception error)
    {
        try
        {
            log($"WARN: Global package retention could not update the in-flight marker for {outputPath}: {error.Message}");
        }
        catch (Exception logError)
        {
            System.Diagnostics.Debug.WriteLine(logError);
        }
    }

    private static bool IsFileSystemFailure(Exception ex)
        => ex is IOException or UnauthorizedAccessException or System.Security.SecurityException;
}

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

    // A package write should take minutes, not a full day. Waiting 24 hours also
    // protects work that is still running or was interrupted during the same day.
    private static readonly TimeSpan AbandonedInFlightAge = TimeSpan.FromHours(24);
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
    /// Marks a package before it is written. A failed or interrupted automatic build
    /// stays outside normal retention until its marker is old enough to be abandoned.
    /// Marker failures are best-effort and never fail the build or stage.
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

    internal static void ClearPackageInFlight(string outputPath, Action<string> log)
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
    /// Writes a manually built package. A package with an automatic global name is
    /// marked while it is written. The marker stays when the write failed and left its
    /// empty claim file behind, so retention never counts that file as a finished
    /// package. A file with content is always a package that another build published.
    /// </summary>
    internal static T WriteManualPackage<T>(string outputPath, Func<T> write, Action<string> log)
    {
        ArgumentNullException.ThrowIfNull(write);
        // A file that is already there belongs to another build. A marker left by a
        // failed write would get it deleted as abandoned.
        if (!IsAutomaticGlobalPackage(outputPath) || File.Exists(outputPath))
        {
            return write();
        }

        MarkPackageInFlight(outputPath, log);
        var clearMarker = false;
        try
        {
            var result = write();
            clearMarker = true;
            return result;
        }
        catch (OutputFileExistsException)
        {
            // Another build claimed the name after the check above.
            clearMarker = true;
            throw;
        }
        finally
        {
            if (clearMarker || new FileInfo(outputPath) is not { Exists: true, Length: 0 })
            {
                ClearPackageInFlight(outputPath, log);
            }
        }
    }

    internal static bool IsAutomaticGlobalPackage(string outputPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        return ParseName(Path.GetFileName(outputPath)) is { } match
            && string.Equals(match.Groups["extension"].Value, ".zip", StringComparison.Ordinal);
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

        var abandonedResult = new RetentionResult(0, 0, 0);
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

            abandonedResult = RemoveAbandonedInFlightPackages(exportsRoot, log);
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
            return abandonedResult;
        }

        var plan = Plan(files, keepCount);
        var removedPackages = abandonedResult.RemovedPackageCount;
        var removedLists = abandonedResult.RemovedContentListCount;
        var freedBytes = abandonedResult.FreedBytes;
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

    private static RetentionResult RemoveAbandonedInFlightPackages(string exportsRoot, Action<string> log)
    {
        var removedPackages = 0;
        var removedLists = 0;
        long freedBytes = 0;
        var abandonedBeforeUtc = DateTime.UtcNow - AbandonedInFlightAge;
        try
        {
            foreach (var markerPath in Directory.EnumerateFiles(
                exportsRoot,
                "*" + InFlightSuffix,
                SearchOption.TopDirectoryOnly))
            {
                var markerName = Path.GetFileName(markerPath);
                var packageName = markerName[..^InFlightSuffix.Length];
                if (!IsAutomaticGlobalPackage(packageName))
                {
                    continue;
                }

                try
                {
                    if ((File.GetAttributes(markerPath) & FileAttributes.ReparsePoint) != 0)
                    {
                        log($"WARN: Global package retention skipped reparse-point file: {markerName}");
                        continue;
                    }

                    if (File.GetLastWriteTimeUtc(markerPath) > abandonedBeforeUtc)
                    {
                        continue;
                    }

                    if (File.Exists(Path.Join(exportsRoot, packageName)))
                    {
                        var package = new FileEntry(
                            packageName,
                            new FileInfo(Path.Join(exportsRoot, packageName)).Length);
                        if (!TryDeleteAbandonedFile(
                            exportsRoot,
                            package,
                            markerPath,
                            abandonedBeforeUtc,
                            log,
                            out var packageBytes))
                        {
                            continue;
                        }

                        removedPackages++;
                        freedBytes += packageBytes;
                    }

                    var listName = packageName[..^".zip".Length] + ".innehall.txt";
                    if (File.Exists(Path.Join(exportsRoot, listName)))
                    {
                        var list = new FileEntry(listName, new FileInfo(Path.Join(exportsRoot, listName)).Length);
                        if (!TryDeleteAbandonedFile(
                            exportsRoot,
                            list,
                            markerPath,
                            abandonedBeforeUtc,
                            log,
                            out var listBytes))
                        {
                            // Keep the marker so a later pass retries the content list.
                            continue;
                        }

                        removedLists++;
                        freedBytes += listBytes;
                    }

                    var marker = new FileEntry(markerName, new FileInfo(markerPath).Length);
                    if (TryDeleteAbandonedFile(
                        exportsRoot,
                        marker,
                        markerPath,
                        abandonedBeforeUtc,
                        log,
                        out var markerBytes))
                    {
                        freedBytes += markerBytes;
                    }
                }
                catch (Exception ex) when (IsFileSystemFailure(ex))
                {
                    log($"WARN: Global package retention could not remove abandoned files for {markerName}: {ex.Message}");
                }
            }
        }
        catch (Exception ex) when (IsFileSystemFailure(ex))
        {
            log($"WARN: Global package retention could not inspect in-flight markers in {exportsRoot}: {ex.Message}");
        }

        return new RetentionResult(removedPackages, removedLists, freedBytes);
    }

    private static bool TryDeleteAbandonedFile(
        string exportsRoot,
        FileEntry file,
        string markerPath,
        DateTime abandonedBeforeUtc,
        Action<string> log,
        out long freedBytes)
    {
        freedBytes = 0;
        try
        {
            if (!File.Exists(markerPath))
            {
                return false;
            }

            if (File.GetLastWriteTimeUtc(markerPath) > abandonedBeforeUtc)
            {
                log($"Global package retention: kept in-flight package {Path.GetFileName(markerPath)[..^InFlightSuffix.Length]}.");
                return false;
            }
        }
        catch (Exception ex) when (IsFileSystemFailure(ex))
        {
            log($"WARN: Global package retention could not recheck {Path.GetFileName(markerPath)}: {ex.Message}");
            return false;
        }

        return TryDelete(exportsRoot, file, log, out freedBytes);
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

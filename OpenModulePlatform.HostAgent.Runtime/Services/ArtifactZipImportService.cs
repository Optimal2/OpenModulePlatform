using OpenModulePlatform.ModuleDefinitions;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenModulePlatform.Artifacts;
using OpenModulePlatform.HostAgent.Runtime.Models;

namespace OpenModulePlatform.HostAgent.Runtime.Services;

public sealed class ArtifactZipImportService
{
    private const int MaxModuleDefinitionBytes = 1024 * 1024 * 5;

    // Shared message prefixes. Kept as constants so the identical-content and
    // version-conflict wording has exactly one construction site each; package-level
    // classification itself is structural (IsIdenticalSkip / IsVersionConflict on the
    // item result), not string matching.
    private const string IdenticalContentMessagePrefix = "The same artifact identity and content already exists";
    private const string VersionConflictMessagePrefix = "The artifact content has changed under the same version";

    private static readonly Regex MetadataTokenPattern = new(
        "^[A-Za-z0-9][A-Za-z0-9._+-]*$",
        RegexOptions.Compiled);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    // R12-F12. Six hours: the catalog only changes when something is imported, and an import
    // forces an out-of-band audit anyway, so a shorter period would only repeat an unchanged
    // number in every host's log. MinValue makes the first cycle after a restart report the
    // baseline immediately.
    private static readonly TimeSpan ArtifactContentHashAuditInterval = TimeSpan.FromHours(6);

    private readonly IOptionsMonitor<HostAgentSettings> _settings;
    private readonly IArtifactZipImportRepository _repository;
    private readonly ILogger<ArtifactZipImportService> _logger;
    private readonly TimeProvider _timeProvider;
    private readonly Dictionary<string, ImportObservation> _importObservations = new(StringComparer.OrdinalIgnoreCase);
    private DateTimeOffset _nextArtifactContentHashAuditUtc = DateTimeOffset.MinValue;

    public ArtifactZipImportService(
        IOptionsMonitor<HostAgentSettings> settings,
        OmpHostArtifactRepository repository,
        ILogger<ArtifactZipImportService> logger,
        TimeProvider? timeProvider = null)
        : this(settings, (IArtifactZipImportRepository)repository, logger, timeProvider)
    {
    }

    // The container only sees public constructors, so production keeps resolving the concrete
    // repository above; tests reach the import gates through this one with a fake.
    internal ArtifactZipImportService(
        IOptionsMonitor<HostAgentSettings> settings,
        IArtifactZipImportRepository repository,
        ILogger<ArtifactZipImportService> logger,
        TimeProvider? timeProvider = null)
    {
        _settings = settings;
        _repository = repository;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task ImportPendingAsync(CancellationToken cancellationToken)
    {
        var settings = _settings.CurrentValue;
        var importSettings = settings.ArtifactZipImport;

        // Deliberately ahead of the IsEnabled gate: the artifact catalog is shared by every
        // host, and whether THIS host happens to accept import files says nothing about how
        // many artifacts in that catalog are missing a content hash (R12-F12).
        await AuditArtifactContentHashGapAsync(force: false, cancellationToken);

        if (!importSettings.IsEnabled)
        {
            _importObservations.Clear();
            return;
        }

        if (await ImportFilesAsync(settings, cancellationToken))
        {
            await AuditArtifactContentHashGapAsync(force: true, cancellationToken);
        }
    }

    // Kept separate from the database audit so folder readiness can be verified without SQL.
    internal async Task<bool> ImportFilesAsync(HostAgentSettings settings, CancellationToken cancellationToken)
    {
        var importSettings = settings.ArtifactZipImport;

        var importPath = Path.GetFullPath(importSettings.ImportPath.Trim());
        var processedPath = Path.GetFullPath(importSettings.ResolveProcessedPath());
        var failedPath = Path.GetFullPath(importSettings.ResolveFailedPath());

        // R7-S3 hardened the housekeeping sweep that DELETES inside these roots but not the
        // path that WRITES into them. Both default to subdirectories of the same
        // operator-writable import folder, and creating a junction needs no privilege, so a
        // junctioned failed\ let an attacker-controlled file be written through it as
        // LocalSystem (R8-P2-2).
        EnsureNotReparsePoint(importPath, "HostAgent import folder");
        EnsureNotReparsePoint(processedPath, "HostAgent processed archive");
        EnsureNotReparsePoint(failedPath, "HostAgent failed archive");

        Directory.CreateDirectory(importPath);
        Directory.CreateDirectory(processedPath);
        Directory.CreateDirectory(failedPath);

        PruneImportArchivesAndStaging(settings, importSettings, processedPath, failedPath);

        var importPaths = Directory.EnumerateFiles(importPath, "*", SearchOption.TopDirectoryOnly)
            .Where(IsImportFileName)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var pendingPaths = importPaths.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var stalePath in _importObservations.Keys.Where(path => !pendingPaths.Contains(path)).ToArray())
        {
            _importObservations.Remove(stalePath);
        }

        var completed = 0;
        foreach (var path in importPaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await ImportOneAsync(settings, importSettings, path, processedPath, failedPath, cancellationToken);
            // Waiting files must not consume the cycle budget and starve ready packages.
            if (!File.Exists(path) && ++completed >= importSettings.MaxFilesPerCycle)
            {
                break;
            }
        }

        return completed > 0;
    }

    internal static bool IsImportFileName(string path)
        => !Path.GetFileName(path).StartsWith('~') && path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Counts, on a recurring schedule, how many enabled artifacts carry no content hash and
    /// how many of those are still wired to something that would provision them.
    /// </summary>
    /// <remarks>
    /// R12-F12. HostAgent:RequireArtifactHash defaults to false and has no value in the
    /// running configuration, and the only signal about the artifacts keeping it off was a
    /// per-artifact line in ArtifactProvisioner written only while that artifact is being
    /// provisioned -- so an artifact this host never provisions was completely invisible,
    /// and the gap was a number nobody could see, let alone drive to zero. On 2026-08-16,
    /// an audit on a development host found that 29 of 372 enabled artifacts had no SHA-256 hash.
    /// None of the 29 was referenced by an enabled app instance, worker instance, or host
    /// artifact requirement, so hash enforcement could be enabled on that host.
    /// That is exactly the conclusion this audit is meant to make reachable without a
    /// hand-written query against the production database.
    ///
    /// No new flag governs it (operator directive): the audit is a read-only COUNT run at most
    /// once every six hours per host, which is not a cost worth a switch.
    /// </remarks>
    private async Task AuditArtifactContentHashGapAsync(bool force, CancellationToken cancellationToken)
    {
        var nowUtc = DateTimeOffset.UtcNow;
        if (!force && nowUtc < _nextArtifactContentHashAuditUtc)
        {
            return;
        }

        // Schedule the next audit before running this one, so a database that keeps failing
        // the query cannot turn a reporting step into a per-cycle retry storm.
        _nextArtifactContentHashAuditUtc = nowUtc.Add(ArtifactContentHashAuditInterval);

        ArtifactContentHashGap gap;
        try
        {
            gap = await _repository.GetArtifactContentHashGapAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Broadest filter on purpose (metod 4.9): this is a reporting step bolted onto
            // the front of the import cycle, and no failure of it may cost an import. R12-F4
            // isolates the whole import step from the cycle, but an exception escaping here
            // would be published as "artifact import failed" -- a false alarm about a step
            // that never ran.
            _logger.LogWarning(ex, "HostAgent could not measure the artifact content hash gap; imports and deployments are unaffected.");
            return;
        }

        if (gap.MissingHashCount == 0)
        {
            _logger.LogInformation(
                "Artifact content hash audit: all {EnabledCount} enabled artifact(s) carry a Sha256. HostAgent:RequireArtifactHash can be enabled.",
                gap.EnabledArtifactCount);
            return;
        }

        var samples = gap.MissingHashSamples.Count > 0
            ? string.Join("; ", gap.MissingHashSamples)
            : "(none listed)";

        if (gap.MissingHashStillReferencedCount == 0)
        {
            _logger.LogWarning(
                "Artifact content hash audit: {MissingCount} of {EnabledCount} enabled artifact(s) carry no Sha256, so their content cannot be integrity checked. None of them is referenced by an enabled app instance, worker instance or host artifact requirement, so HostAgent:RequireArtifactHash can be enabled without refusing any provisioning; clear or disable the rows to drive the count to 0. Examples: {Examples}",
                gap.MissingHashCount,
                gap.EnabledArtifactCount,
                samples);
            return;
        }

        _logger.LogWarning(
            "Artifact content hash audit: {MissingCount} of {EnabledCount} enabled artifact(s) carry no Sha256, and {ReferencedCount} of those are still referenced by an enabled app instance, worker instance or host artifact requirement. Enabling HostAgent:RequireArtifactHash now would refuse to provision them; re-import those artifacts to record a hash first. Examples: {Examples}",
            gap.MissingHashCount,
            gap.EnabledArtifactCount,
            gap.MissingHashStillReferencedCount,
            samples);
    }

    // Best-effort housekeeping run once per import cycle. Both classes of leftover
    // grew without bound: archived processed/failed import files (D15) and import
    // staging trees orphaned when a self-upgrade takeover hard-killed an agent
    // mid-import (D6). Multi-GB universal packages made either one fill the store
    // volume over time, eventually failing imports with disk-full errors.
    private void PruneImportArchivesAndStaging(
        HostAgentSettings settings,
        HostAgentArtifactZipImportSettings importSettings,
        string processedPath,
        string failedPath)
    {
        var nowUtc = DateTime.UtcNow;

        // R12-F13: age and size, not age alone. Both roots are swept even when only one of
        // the two limits is configured, because the size cap has to be able to run on an
        // installation that deliberately keeps archives forever (ProcessedRetentionDays = 0).
        DateTime? retentionCutoff = importSettings.ProcessedRetentionDays > 0
            ? nowUtc.AddDays(-importSettings.ProcessedRetentionDays)
            : null;
        if (retentionCutoff is not null || importSettings.ProcessedRetentionMaxBytes > 0)
        {
            SweepImportArchive(processedPath, "processed", retentionCutoff, importSettings);
            SweepImportArchive(failedPath, "failed", retentionCutoff, importSettings);
        }

        // In-flight staging entries are seconds to minutes old, so a 24 h floor
        // never touches live work — only trees a crash left behind.
        var stagingCutoff = nowUtc.AddHours(-24);
        if (!string.IsNullOrWhiteSpace(settings.CentralArtifactRoot))
        {
            SweepEntriesOlderThan(
                Path.Join(Path.GetFullPath(settings.CentralArtifactRoot.Trim()), ".hostagent-import-staging"),
                stagingCutoff,
                includeDirectories: true);
        }

        if (!string.IsNullOrWhiteSpace(settings.LocalArtifactCacheRoot))
        {
            SweepEntriesOlderThan(
                Path.Join(Path.GetFullPath(settings.LocalArtifactCacheRoot.Trim()), ".staging"),
                stagingCutoff,
                includeDirectories: true);
        }
    }

    /// <summary>
    /// Prunes one import archive root by age and by total size, and says out loud what it
    /// removed and what is left.
    /// </summary>
    /// <remarks>
    /// R12-F13. The sweep used to be time-only and silent: it deleted at Debug level, which
    /// is off in production, so an operator who found the archive smaller than expected had
    /// no way to tell housekeeping from "the imports never happened". Anything this sweep
    /// actually deletes is now reported at Information together with the size the archive
    /// ended up at, so a pruned archive and an empty one cannot be confused.
    /// </remarks>
    private void SweepImportArchive(
        string root,
        string description,
        DateTime? ageCutoffUtc,
        HostAgentArtifactZipImportSettings importSettings)
    {
        if (!Directory.Exists(root) || !IsSweepableRoot(root))
        {
            return;
        }

        List<RetentionSweepEntry> entries;
        try
        {
            entries = Directory.EnumerateFiles(root, "*", SearchOption.TopDirectoryOnly)
                .Select(static path => new FileInfo(path))
                .Select(static info => new RetentionSweepEntry(info.FullName, info.Length, info.LastWriteTimeUtc))
                .ToList();
        }
        catch (IOException ex)
        {
            _logger.LogDebug(ex, "HostAgent import housekeeping could not enumerate '{Root}'.", root);
            return;
        }
        catch (UnauthorizedAccessException ex)
        {
            _logger.LogDebug(ex, "HostAgent import housekeeping could not enumerate '{Root}'.", root);
            return;
        }

        var plan = PlanImportArchiveSweep(entries, ageCutoffUtc, importSettings.ProcessedRetentionMaxBytes);
        if (plan.AgedOut.Count == 0 && plan.OverSizeCap.Count == 0)
        {
            return;
        }

        var deletedNames = new List<string>();
        var agedOutDeleted = 0;
        var overSizeCapDeleted = 0;
        long freedBytes = 0;

        foreach (var entry in plan.AgedOut.Concat(plan.OverSizeCap).Concat(ExtendSweepWithOrphanedReceipts(plan, entries)))
        {
            if (!TryDeleteArchiveEntry(entry.Path))
            {
                continue;
            }

            if (!plan.OverSizeCap.Contains(entry))
            {
                agedOutDeleted++;
            }
            else
            {
                overSizeCapDeleted++;
            }

            freedBytes += entry.LengthBytes;
            deletedNames.Add(Path.GetFileName(entry.Path));
        }

        if (deletedNames.Count == 0)
        {
            return;
        }

        const int NamedFileLimit = 10;
        var namedFiles = string.Join(", ", deletedNames.Take(NamedFileLimit));
        if (deletedNames.Count > NamedFileLimit)
        {
            namedFiles = $"{namedFiles} (and {deletedNames.Count - NamedFileLimit} more)";
        }

        _logger.LogInformation(
            "HostAgent pruned the {Archive} import archive. Root={Root}, Deleted={DeletedCount} file(s) freeing {FreedMegabytes} MB (AgedOut={AgedOutCount}, OverSizeCap={OverSizeCapCount}), Remaining={RemainingCount} file(s) using {RemainingMegabytes} MB. RetentionDays={RetentionDays}, MaxMegabytes={MaxMegabytes}. DeletedFiles={DeletedFiles}",
            description,
            root,
            deletedNames.Count,
            ToMegabytes(freedBytes),
            agedOutDeleted,
            overSizeCapDeleted,
            entries.Count - deletedNames.Count,
            ToMegabytes(plan.TotalBytesBefore - freedBytes),
            importSettings.ProcessedRetentionDays,
            ToMegabytes(importSettings.ProcessedRetentionMaxBytes),
            namedFiles);
    }

    private static long ToMegabytes(long bytes) => bytes / (1024 * 1024);

    private bool TryDeleteArchiveEntry(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (IOException ex)
        {
            _logger.LogWarning(ex, "HostAgent import housekeeping could not delete archived import file '{Path}'; it will be retried on the next cycle.", path);
            return false;
        }
        catch (UnauthorizedAccessException ex)
        {
            _logger.LogWarning(ex, "HostAgent import housekeeping could not delete archived import file '{Path}'; it will be retried on the next cycle.", path);
            return false;
        }
    }

    /// <summary>
    /// Decides which archived import files a sweep removes: the shared retention rule
    /// (<see cref="RetentionSweepPlanner"/>) with the import archive's sidecars. Both
    /// the error file and the import receipt are sidecars: neither ever becomes the
    /// protected newest entry, and both are protected with the entry they belong to.
    /// </summary>
    internal static RetentionSweepPlan PlanImportArchiveSweep(
        IReadOnlyList<RetentionSweepEntry> entries,
        DateTime? ageCutoffUtc,
        long maxTotalBytes)
        => RetentionSweepPlanner.Plan(entries, ageCutoffUtc, maxTotalBytes, IsArchiveSidecar);

    private static bool IsArchiveSidecar(string path)
        => IsArchiveErrorSidecar(path) || IsArchiveReceiptSidecar(path);

    private static bool IsArchiveErrorSidecar(string path)
        => path.EndsWith(".error.txt", StringComparison.OrdinalIgnoreCase);

    internal static bool IsArchiveReceiptSidecar(string path)
        => path.EndsWith(".receipt.json", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The archive file a receipt belongs to: the receipt path without the suffix.
    /// </summary>
    internal static string ReceiptBasePath(string receiptPath)
        => receiptPath.Substring(0, receiptPath.Length - ".receipt.json".Length);

    /// <summary>
    /// Receipts the age/size plan would leave behind alone: a receipt prunes with
    /// its package, never survives it. The planner treats every entry on its own
    /// timestamp, so a receipt newer than its package's cutoff would otherwise stay
    /// while the package it explains is gone.
    /// </summary>
    internal static IReadOnlyList<RetentionSweepEntry> ExtendSweepWithOrphanedReceipts(
        RetentionSweepPlan plan,
        IReadOnlyList<RetentionSweepEntry> entries)
    {
        var doomed = new HashSet<string>(
            plan.AgedOut.Concat(plan.OverSizeCap).Select(static entry => entry.Path),
            StringComparer.OrdinalIgnoreCase);
        if (doomed.Count == 0)
        {
            return [];
        }

        return entries
            .Where(entry => IsArchiveReceiptSidecar(entry.Path)
                && !doomed.Contains(entry.Path)
                && doomed.Contains(ReceiptBasePath(entry.Path)))
            .ToList();
    }

    /// <summary>
    /// Delegates to the shared guard so this service and every other writer enforce one rule.
    /// </summary>
    /// <remarks>
    /// This method used to be the implementation, private to this file, which is exactly why the
    /// protection never spread: no other file could call it (R8-P2).
    /// </remarks>
    private static void EnsureNotReparsePoint(string path, string description)
        => OmpReparsePointGuard.EnsureNotReparsePoint(path, description);

    /// <summary>
    /// False when the root must not be swept: it is a reparse point, or its link status
    /// could not be read.
    /// </summary>
    /// <remarks>
    /// EnumerateFiles traverses a junction AT THE ROOT transparently, and the sweeps then
    /// File.Delete everything past their limits -- as SYSTEM. The processed/failed roots
    /// default to subdirectories of the operator-writable import folder, so replacing one
    /// with a junction to System32 turned housekeeping into arbitrary file deletion
    /// (R7-S3). Skip a linked root entirely rather than deleting through it. Shared by both
    /// sweeps so the size-capped archive sweep added for R12-F13 cannot be the copy that
    /// forgets the check (metod 4.1).
    /// </remarks>
    private bool IsSweepableRoot(string root)
    {
        try
        {
            if (!OmpReparsePointGuard.IsReparsePoint(root))
            {
                return true;
            }

            _logger.LogWarning(
                "HostAgent import housekeeping skipped '{Root}' because it is a reparse point (junction/symlink); refusing to delete through it.",
                root);
            return false;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private void SweepEntriesOlderThan(string root, DateTime cutoffUtc, bool includeDirectories)
    {
        if (!Directory.Exists(root) || !IsSweepableRoot(root))
        {
            return;
        }

        try
        {
            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.TopDirectoryOnly))
            {
                TryDeleteAgedEntry(file, cutoffUtc, isDirectory: false);
            }

            if (includeDirectories)
            {
                foreach (var directory in Directory.EnumerateDirectories(root, "*", SearchOption.TopDirectoryOnly))
                {
                    TryDeleteAgedEntry(directory, cutoffUtc, isDirectory: true);
                }
            }
        }
        catch (IOException ex)
        {
            _logger.LogDebug(ex, "HostAgent import housekeeping could not enumerate '{Root}'.", root);
        }
        catch (UnauthorizedAccessException ex)
        {
            _logger.LogDebug(ex, "HostAgent import housekeeping could not enumerate '{Root}'.", root);
        }
    }

    private void TryDeleteAgedEntry(string path, DateTime cutoffUtc, bool isDirectory)
    {
        try
        {
            var lastWriteUtc = isDirectory
                ? Directory.GetLastWriteTimeUtc(path)
                : File.GetLastWriteTimeUtc(path);
            if (lastWriteUtc >= cutoffUtc)
            {
                return;
            }

            if (isDirectory)
            {
                Directory.Delete(path, recursive: true);
            }
            else
            {
                File.Delete(path);
            }
        }
        catch (IOException ex)
        {
            _logger.LogDebug(ex, "HostAgent import housekeeping could not delete aged entry '{Path}'.", path);
        }
        catch (UnauthorizedAccessException ex)
        {
            _logger.LogDebug(ex, "HostAgent import housekeeping could not delete aged entry '{Path}'.", path);
        }
    }

    private async Task ImportOneAsync(
        HostAgentSettings settings,
        HostAgentArtifactZipImportSettings importSettings,
        string importPath,
        string processedPath,
        string failedPath,
        CancellationToken cancellationToken)
    {
        var storeRoot = Path.GetFullPath(settings.CentralArtifactRoot.Trim());
        var tempRoot = Path.Join(storeRoot, ".hostagent-import-staging");
        // The staging root has a fixed, predictable name inside a tree the installer
        // grants the IIS app-pool identities Modify on, and Directory.CreateDirectory
        // is a silent no-op when the name is already a junction. A compromised
        // app-pool account could therefore point it at, say, System32 and have this
        // SYSTEM service extract attacker-chosen files through it. Containment here
        // was purely lexical (Path.GetFullPath does not resolve reparse points), so
        // the R5S-D1 hardening of the mirror/config writer never covered the import
        // path (R7-S2).
        EnsureNotReparsePoint(tempRoot, "HostAgent import staging root");
        Directory.CreateDirectory(tempRoot);

        var tempImportPath = Path.Join(tempRoot, $"{Guid.NewGuid():N}{Path.GetExtension(importPath)}");
        var stagingPath = Path.Join(tempRoot, $"import-{Guid.NewGuid():N}");

        // Declared outside the try so the outer catch blocks can write the
        // receipt with the items and moves known so far when the import throws
        // after writes: the package stays null when extraction never produced
        // one, and the backup stays null when the notice was never read.
        PortableUniversalModulePackage? package = null;
        DatabaseBackupStatus? backup = null;
        // Every committed artifact-pointer move lands here, in commit order, with
        // the old value read atomically by the UPDATE itself. A throw below --
        // including cancellation -- still leaves the earlier moves on record.
        var pointerMoves = new List<ArtifactPointerMove>();
        var completedItems = new List<UniversalHostAgentImportItemResult>();
        var writeTracker = new ImportWriteTracker();

        try
        {
            if (!await TryCopyReadyFileAsync(importSettings, importPath, tempImportPath, cancellationToken))
            {
                return;
            }

            var extension = Path.GetExtension(importPath);
            if (extension.Equals(".zip", StringComparison.OrdinalIgnoreCase)
                && UniversalModulePackageReader.IsUniversalPackage(tempImportPath))
            {
                var universalRoot = Path.Join(stagingPath, "universal-module-package");
                package = new UniversalModulePackageReader(BuildUniversalExtractionLimits(importSettings))
                    .ExtractToDirectory(tempImportPath, universalRoot);

                // The backup notice and the preflight both run before the first write:
                // neither may block, fail, or change the import on its own.
                backup = await ReadBackupNoticeAsync(cancellationToken);
                ReportBackupNotice(importPath, backup);

                if (await BlockOnPreflightAsync(settings, importSettings, package, stagingPath, importPath, tempImportPath, failedPath, cancellationToken))
                {
                    return;
                }

                UniversalHostAgentImportResult result;
                try
                {
                    result = await ImportUniversalModulePackageZipAsync(
                        settings,
                        importSettings,
                        package,
                        universalRoot,
                        pointerMoves,
                        completedItems,
                        writeTracker,
                        cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    // The package stays in the import folder and is imported again, so
                    // the moves already made must not go silent: name them in the log.
                    // The receipt cannot carry them -- it is only written beside an
                    // archived package -- so this log line is the record.
                    if (pointerMoves.Count > 0)
                    {
                        _logger.LogWarning(
                            "HostAgent import cancelled after {MoveCount} committed artifact-pointer move(s), which the retry will see as already applied. File={ImportPath}, Moves={Moves}",
                            pointerMoves.Count,
                            importPath,
                            string.Join("; ", pointerMoves.Select(static move => DescribePointerMove(move))));
                    }

                    throw;
                }

                _logger.LogInformation(
                    "Imported universal module package from HostAgent import folder. File={ImportPath}, Package={PackageKey}, Version={PackageVersion}, Imported={Imported}, Skipped={Skipped}, SkippedIdentical={SkippedIdentical}, Conflicts={Conflicts}, Failed={Failed}, SkippedInvalidWidgets={SkippedInvalidWidgets}",
                    importPath,
                    result.PackageKey ?? Path.GetFileName(importPath),
                    result.PackageVersion,
                    result.ImportedCount,
                    result.SkippedCount,
                    result.SkippedIdenticalCount,
                    result.ConflictCount,
                    result.FailedCount,
                    result.SkippedInvalidWidgetCount);

                // A package whose items ALL failed used to be archived to processed\
                // just like a clean one, because FailedCount was only logged. Every
                // downstream success signal keys on that move -- including the
                // installer CLI's --wait-for-import, which then reported a successful
                // deploy for an installation that received nothing (R7-G1). Route a
                // package with failed items to failed\ with the reasons attached.
                // Identical-content skips are NOT failures: a package whose items
                // were all imported or skipped stays a success and goes to processed\.
                if (result.FailedCount > 0)
                {
                    var failureDetail = string.Join(
                        Environment.NewLine,
                        result.Items
                            .Where(static item => item.Status == "Failed")
                            .Select(static item => $"{item.Kind} {item.Path}: {item.Message}"));
                    var archived = MoveImportFile(
                        importPath,
                        tempImportPath,
                        failedPath,
                        $"{result.FailedCount} of {result.Items.Count} package item(s) failed to import. " +
                        $"{BuildPackageImportSummary(result)}{Environment.NewLine}{failureDetail}");
                    WriteImportReceiptIfNeeded(archived, package.PackageKey, package.PackageVersion, result.Items, pointerMoves, backup, writeTracker.WroteSomething);
                    return;
                }

                var processed = MoveImportFile(importPath, tempImportPath, processedPath, null);
                WriteImportReceiptIfNeeded(processed, package.PackageKey, package.PackageVersion, result.Items, pointerMoves, backup, writeTracker.WroteSomething);
            }
            else
            {
                throw new InvalidOperationException(
                    "Unsupported HostAgent import file. HostAgent import now accepts only universal module package .zip files containing omp-universal-package.json.");
            }
        }
        catch (Exception ex) when (IsExpectedImportFailure(ex))
        {
            var archived = MoveImportFile(importPath, tempImportPath, failedPath, ex.Message);
            WriteImportReceiptIfNeeded(archived, package?.PackageKey, package?.PackageVersion, completedItems, pointerMoves, backup, writeTracker.WroteSomething);
            _logger.LogWarning(ex, "HostAgent import failed. File={ImportPath}", importPath);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // R12-F4, per-file half. This is the boundary around ONE externally supplied
            // file, so it takes the broadest filter (metod §4.9): an exception type
            // IsExpectedImportFailure does not list used to escape the whole import pass,
            // which meant every other file waiting in the folder was skipped as well and
            // the file itself stayed in the import folder to do it again on the next cycle
            // -- a single malformed package could hold up every import indefinitely. The
            // file goes to failed\ with the reason, exactly as a classified failure does,
            // and the remaining files are still imported. Cancellation is not a file
            // failure and still propagates.
            var archived = MoveImportFile(importPath, tempImportPath, failedPath, ex.Message);
            WriteImportReceiptIfNeeded(archived, package?.PackageKey, package?.PackageVersion, completedItems, pointerMoves, backup, writeTracker.WroteSomething);
            _logger.LogError(
                ex,
                "HostAgent import failed with an unexpected error and the file was moved to the failed archive. File={ImportPath}",
                importPath);
        }
        finally
        {
            TryDeleteImportScratch(tempImportPath);
            TryDeleteImportScratch(stagingPath);
            if (!File.Exists(importPath))
            {
                _importObservations.Remove(importPath);
            }
        }
    }

    /// <summary>
    /// One predicted import failure from the read-only preflight. The import would
    /// report the same item as Failed; what it would report as Skipped (compatibility
    /// skips, identical content, missing registered hash) is never a finding.
    /// </summary>
    internal sealed record PreflightFinding(string Kind, string Path, string Message);

    private static string ResolvePreflightMode(string? configured)
        => HostAgentImportPreflightModes.TryParse(configured, out var mode)
            ? mode
            : HostAgentImportPreflightModes.Block;

    /// <summary>
    /// Runs the read-only pre-import check. Returns true when the caller must stop
    /// without importing (Block with at least one finding). Warn only logs.
    /// </summary>
    private async Task<bool> BlockOnPreflightAsync(
        HostAgentSettings settings,
        HostAgentArtifactZipImportSettings importSettings,
        PortableUniversalModulePackage package,
        string stagingPath,
        string importPath,
        string tempImportPath,
        string failedPath,
        CancellationToken cancellationToken)
    {
        var mode = ResolvePreflightMode(importSettings.PreflightMode);
        if (string.Equals(mode, HostAgentImportPreflightModes.Off, StringComparison.Ordinal))
        {
            return false;
        }

        var isBlock = string.Equals(mode, HostAgentImportPreflightModes.Block, StringComparison.Ordinal);
        IReadOnlyList<PreflightFinding> findings;
        try
        {
            findings = await RunPreflightAsync(settings, package, stagingPath, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // A preflight that cannot complete must never silently pass in Block, and
            // must never stop a good package in Warn: Block fails closed, Warn logs
            // and imports exactly as without the pass.
            if (!isBlock)
            {
                _logger.LogWarning(ex, "HostAgent pre-import check failed; importing as usual. File={ImportPath}", importPath);
                return false;
            }

            findings = [new PreflightFinding("package", package.SourceName, $"The pre-import check could not complete: {ex.Message}")];
        }

        if (findings.Count == 0)
        {
            return false;
        }

        var detail = string.Join(Environment.NewLine, findings.Select(static finding => $"{finding.Kind} {finding.Path}: {finding.Message}"));
        if (isBlock)
        {
            MoveImportFile(
                importPath,
                tempImportPath,
                failedPath,
                $"The pre-import check (HostAgent:ArtifactZipImport:PreflightMode=Block) stops this package before any write. " +
                $"{findings.Count} predicted failure(s):{Environment.NewLine}{detail}");
            _logger.LogWarning(
                "HostAgent pre-import check blocked a package with {FindingCount} predicted failure(s); nothing was written. File={ImportPath}, Findings={Findings}",
                findings.Count,
                importPath,
                detail);
            return true;
        }

        _logger.LogWarning(
            "HostAgent pre-import check predicts {FindingCount} failure(s); importing as usual (HostAgent:ArtifactZipImport:PreflightMode=Warn). File={ImportPath}, Findings={Findings}",
            findings.Count,
            importPath,
            detail);
        return false;
    }

    /// <summary>
    /// Read-only pass over every item of an extracted universal package. It predicts
    /// what the import would report as Failed, reusing the import's own comparison
    /// code (hash match, version conflict message, requirement checks, filename
    /// parsing, compatibility plans), so the two cannot drift. Nothing is saved,
    /// registered, or copied to the artifact store; per-artifact scratch lives under
    /// the import staging directory and is cleaned with it.
    /// </summary>
    internal async Task<IReadOnlyList<PreflightFinding>> RunPreflightAsync(
        HostAgentSettings settings,
        PortableUniversalModulePackage package,
        string stagingPath,
        CancellationToken cancellationToken)
    {
        var findings = new List<PreflightFinding>();
        var storeRoot = Path.GetFullPath(settings.CentralArtifactRoot.Trim());
        var preflightRoot = Path.Join(stagingPath, $".preflight-{Guid.NewGuid():N}");
        var samePackageWorkerHostVersions = CollectSamePackageWorkerHostVersions(package);
        var packageDefinitions = new Dictionary<string, ModuleDefinitionImportDocument>(StringComparer.OrdinalIgnoreCase);

        var moduleDefinitionItems = package.Items
            .Where(static item => item.Kind == UniversalModulePackageItemKind.ModuleDefinition)
            .OrderBy(static item => ModuleDefinitionApplyOrder.GetApplyRankForPath(item.Path))
            .ThenBy(static item => item.Path, StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var item in moduleDefinitionItems)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ModuleDefinitionImportDocument definition;
            try
            {
                definition = await ReadModuleDefinitionAsync(
                    item.ExtractedPath,
                    item.SourceName,
                    cancellationToken,
                    package.ExtractionRoot);
            }
            catch (Exception ex) when (IsExpectedImportFailure(ex))
            {
                findings.Add(new PreflightFinding("module-definition", item.Path, ex.Message));
                continue;
            }

            if (!packageDefinitions.ContainsKey(definition.ModuleKey))
            {
                packageDefinitions[definition.ModuleKey] = definition;
            }

            var storedSha = await _repository.FindModuleDefinitionDocumentShaAsync(
                definition.ModuleKey,
                definition.DefinitionVersion,
                cancellationToken);
            if (OmpHostArtifactRepository.IsSameVersionContentConflict(storedSha, definition.DefinitionSha256))
            {
                findings.Add(new PreflightFinding(
                    "module-definition",
                    item.Path,
                    OmpHostArtifactRepository.BuildModuleDefinitionVersionConflictMessage()));
            }
        }

        var artifactItems = package.Items
            .Where(static item => item.Kind == UniversalModulePackageItemKind.ArtifactPackage)
            .ToArray();
        var processedArtifactPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in SelectWorkerHostArtifactsWithoutPackageDefinition(
                     artifactItems,
                     static item => item.ExtractedPath,
                     moduleDefinitionItems.Select(static item => item.Path)))
        {
            findings.AddRange(await PredictStandaloneArtifactItemAsync(
                settings,
                item,
                preflightRoot,
                storeRoot,
                samePackageWorkerHostVersions,
                packageDefinitions,
                cancellationToken));
            processedArtifactPaths.Add(item.ExtractedPath);
        }

        foreach (var item in moduleDefinitionItems)
        {
            if (!packageDefinitions.TryGetValue(ModuleDefinitionKeyForPath(item.Path), out var definition))
            {
                continue;
            }

            var matchingArtifactItems = artifactItems
                .Where(artifactItem => !processedArtifactPaths.Contains(artifactItem.ExtractedPath)
                    && TryParseFilenameMetadata(Path.GetFileName(artifactItem.ExtractedPath)) is { } metadata
                    && metadata.ModuleKey.Equals(definition.ModuleKey, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            var plans = CreateModulePackageArtifactPlans(
                definition,
                OrderWorkerHostArtifactsFirst(matchingArtifactItems, static artifactItem => artifactItem.ExtractedPath)
                    .Select(static artifactItem => artifactItem.ExtractedPath)
                    .ToArray());
            foreach (var plan in plans)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!string.IsNullOrWhiteSpace(plan.FailureMessage))
                {
                    // The import reports this verbatim as Failed (plan failures are never
                    // the compatibility message, which only RequireCompatibleArtifactSlotAsync raises).
                    findings.Add(new PreflightFinding("artifact-package", Path.GetFileName(plan.Path), plan.FailureMessage));
                    continue;
                }

                if (plan.Metadata is null || !string.IsNullOrWhiteSpace(plan.SkipMessage))
                {
                    continue;
                }

                var finding = await PredictArtifactImportAsync(
                    settings,
                    plan.Metadata,
                    plan.Path,
                    preflightRoot,
                    storeRoot,
                    samePackageWorkerHostVersions,
                    packageDefinitions,
                    cancellationToken);
                if (finding is not null)
                {
                    findings.Add(finding);
                }
            }

            foreach (var artifactItem in matchingArtifactItems)
            {
                processedArtifactPaths.Add(artifactItem.ExtractedPath);
            }
        }

        foreach (var item in OrderWorkerHostArtifactsFirst(
                     artifactItems.Where(item => !processedArtifactPaths.Contains(item.ExtractedPath)),
                     static item => item.ExtractedPath))
        {
            findings.AddRange(await PredictStandaloneArtifactItemAsync(
                settings,
                item,
                preflightRoot,
                storeRoot,
                samePackageWorkerHostVersions,
                packageDefinitions,
                cancellationToken));
        }

        foreach (var item in package.Items.Where(static item => item.Kind == UniversalModulePackageItemKind.HostConfiguration))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var reader = new ConfigOverlayPackageReader();
                var hostConfiguration = await reader.ReadHostConfigurationAsync(
                    item.ExtractedPath,
                    item.SourceName,
                    cancellationToken);
                var storedSha = await _repository.FindHostConfigurationDocumentShaAsync(
                    hostConfiguration.HostKey,
                    hostConfiguration.ConfigurationVersion,
                    cancellationToken);
                if (OmpHostArtifactRepository.IsSameVersionContentConflict(storedSha, hostConfiguration.ConfigurationSha256))
                {
                    findings.Add(new PreflightFinding(
                        "host-configuration",
                        item.Path,
                        OmpHostArtifactRepository.BuildHostConfigurationVersionConflictMessage()));
                }
            }
            catch (Exception ex) when (IsExpectedImportFailure(ex))
            {
                findings.Add(new PreflightFinding("host-configuration", item.Path, ex.Message));
            }
        }

        foreach (var item in package.Items.Where(static item => item.Kind == UniversalModulePackageItemKind.ConfigOverlay))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var reader = new ConfigOverlayPackageReader();
                var overlay = await reader.ReadConfigOverlayAsync(
                    item.ExtractedPath,
                    item.SourceName,
                    cancellationToken);
                var storedSha = await _repository.FindConfigOverlayDocumentShaAsync(
                    overlay.OverlayKey,
                    overlay.HostKey,
                    overlay.OverlayVersion,
                    cancellationToken);
                if (OmpHostArtifactRepository.IsSameVersionContentConflict(storedSha, overlay.OverlaySha256))
                {
                    findings.Add(new PreflightFinding(
                        "config-overlay",
                        item.Path,
                        OmpHostArtifactRepository.BuildConfigOverlayVersionConflictMessage()));
                }
            }
            catch (Exception ex) when (IsExpectedImportFailure(ex))
            {
                findings.Add(new PreflightFinding("config-overlay", item.Path, ex.Message));
            }
        }

        foreach (var item in package.Items.Where(static item => item.Kind == UniversalModulePackageItemKind.DashboardWidget))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await using var stream = File.OpenRead(item.ExtractedPath);
                var reader = new DashboardWidgetPackageReader(_logger);
                await reader.ReadAsync(stream, item.SourceName, cancellationToken);
            }
            catch (Exception ex) when (IsExpectedImportFailure(ex))
            {
                findings.Add(new PreflightFinding("dashboard-widget", item.Path, ex.Message));
            }
        }

        foreach (var item in package.Items.Where(static item => item.Kind == UniversalModulePackageItemKind.WidgetRuntimeData))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                new WidgetRuntimeDataPackageReader().Read(item.ExtractedPath);
            }
            catch (Exception ex) when (IsExpectedImportFailure(ex))
            {
                findings.Add(new PreflightFinding("widget-data", item.Path, ex.Message));
            }
        }

        return findings;
    }

    private async Task<IReadOnlyList<PreflightFinding>> PredictStandaloneArtifactItemAsync(
        HostAgentSettings settings,
        PortableUniversalModulePackageItem item,
        string preflightRoot,
        string storeRoot,
        ISet<string> samePackageWorkerHostVersions,
        Dictionary<string, ModuleDefinitionImportDocument> packageDefinitions,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var metadata = TryParseFilenameMetadata(Path.GetFileName(item.ExtractedPath));
        if (metadata is null)
        {
            return [new PreflightFinding(
                "artifact-package",
                item.Path,
                "The artifact package filename does not follow the standard module__app__packageType__target__version.zip format.")];
        }

        var finding = await PredictArtifactImportAsync(
            settings,
            metadata,
            item.ExtractedPath,
            preflightRoot,
            storeRoot,
            samePackageWorkerHostVersions,
            packageDefinitions,
            cancellationToken);
        return finding is null ? [] : [finding];
    }

    /// <summary>
    /// Predicts one artifact item: null when the import would import or skip it, a
    /// finding when the import would report it as Failed. Every check reuses the
    /// import's own code, and every check the import would merely skip on (slot
    /// absence, identical content, legacy hash ordering, missing registered hash,
    /// an app the package definition still creates) is skipped here too.
    /// </summary>
    private async Task<PreflightFinding?> PredictArtifactImportAsync(
        HostAgentSettings settings,
        FilenameMetadata metadata,
        string extractedPath,
        string preflightRoot,
        string storeRoot,
        ISet<string> samePackageWorkerHostVersions,
        Dictionary<string, ModuleDefinitionImportDocument> packageDefinitions,
        CancellationToken cancellationToken)
    {
        var displayPath = Path.GetFileName(extractedPath);
        try
        {
            var app = await _repository.ResolveArtifactZipImportAppAsync(
                metadata.ModuleKey,
                metadata.AppKey,
                cancellationToken);
            // The import measures the requirement against the applied definition,
            // which already includes the package definition when the package one
            // will be applied (the definition is saved and applied before its
            // artifacts). Measure against the package definition's slots when the
            // package brings one and it is not older than the installed
            // (applied) one; otherwise measure against the installed one.
            ModuleDefinitionImportDocument? effectiveDefinition = null;
            if (packageDefinitions.TryGetValue(metadata.ModuleKey, out var packageDefinition))
            {
                var appliedVersion = await _repository.GetAppliedModuleDefinitionVersionAsync(
                    metadata.ModuleKey,
                    cancellationToken);
                if (string.IsNullOrWhiteSpace(appliedVersion)
                    || ArtifactVersionComparer.Compare(packageDefinition.DefinitionVersion, appliedVersion) >= 0)
                {
                    effectiveDefinition = packageDefinition;
                }
            }

            ArtifactCompatibilitySlot slot;
            if (effectiveDefinition is not null)
            {
                var plan = CreateModulePackageArtifactPlans(effectiveDefinition, [extractedPath]).Single();
                if (!string.IsNullOrWhiteSpace(plan.FailureMessage))
                {
                    // The import reports this verbatim as Failed (plan failures are never
                    // the compatibility message, which only RequireCompatibleArtifactSlotAsync raises).
                    return new PreflightFinding("artifact-package", displayPath, plan.FailureMessage);
                }

                if (plan.Metadata is null || !string.IsNullOrWhiteSpace(plan.SkipMessage))
                {
                    return null;
                }

                var entry = effectiveDefinition.CompatibleArtifacts.FirstOrDefault(candidate =>
                    candidate.AppKey.Equals(metadata.AppKey, StringComparison.OrdinalIgnoreCase)
                    && candidate.PackageType.Equals(metadata.PackageType, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(candidate.TargetName ?? string.Empty, metadata.TargetName, StringComparison.OrdinalIgnoreCase)
                    && IsVersionInRange(metadata.Version, candidate.MinArtifactVersion, candidate.MaxArtifactVersion));
                if (entry is null)
                {
                    // Unreachable when the plan above passed; skip rather than fail.
                    return null;
                }

                slot = new ArtifactCompatibilitySlot(
                    effectiveDefinition.ModuleKey,
                    effectiveDefinition.DefinitionVersion,
                    entry.AppKey,
                    entry.PackageType,
                    entry.TargetName,
                    entry.RelativePathTemplate,
                    entry.MinArtifactVersion,
                    entry.MaxArtifactVersion);
            }
            else
            {
                if (app is null)
                {
                    return new PreflightFinding("artifact-package", displayPath, BuildMissingAppMessage(metadata.ModuleKey, metadata.AppKey));
                }

                slot = await _repository.RequireCompatibleArtifactSlotAsync(
                    app.AppId,
                    metadata.Version,
                    metadata.PackageType,
                    metadata.TargetName,
                    cancellationToken);
            }

            var appKey = app?.AppKey ?? metadata.AppKey;

            // Everything below needs no app, so it runs for a new module too,
            // measured against the package definition's slot above.
            Directory.CreateDirectory(preflightRoot);
            var extractDir = Path.Join(preflightRoot, Guid.NewGuid().ToString("N"));
            try
            {
                var package = new ArtifactPackageExtractor(
                        ValidateArtifactEntryIsNotRuntimeConfiguration,
                        BuildArtifactExtractionLimits(settings.ArtifactZipImport))
                    .Extract(extractedPath, extractDir);

                ValidateModuleDefinitionRequirement(package, slot);
                await ValidateWorkerHostRequirementAsync(
                    package,
                    metadata.PackageType,
                    settings.ResolveHostKey(),
                    samePackageWorkerHostVersions.ToArray(),
                    cancellationToken);

                var contentHash = await ComputeDirectorySha256Async(package.ArtifactContentPath, cancellationToken);

                if (app is not null)
                {
                    var existingIdentity = await _repository.FindImportedArtifactByIdentityAsync(
                        app.AppId,
                        metadata.Version,
                        metadata.PackageType,
                        metadata.TargetName,
                        cancellationToken);
                    if (existingIdentity is not null)
                    {
                        var matches = await MatchesRegisteredContentHashAsync(
                            package.ArtifactContentPath,
                            contentHash,
                            existingIdentity,
                            cancellationToken);
                        var missingHash = string.IsNullOrWhiteSpace(existingIdentity.Sha256);
                        if (!matches && !missingHash)
                        {
                            return new PreflightFinding(
                                "artifact-package",
                                displayPath,
                                BuildVersionConflictMessage(
                                    existingIdentity.AppKey,
                                    existingIdentity.Version,
                                    existingIdentity.PackageType,
                                    existingIdentity.TargetName,
                                    existingIdentity.Sha256,
                                    contentHash));
                        }

                        // Identical content (or a missing registered hash the import would
                        // complete) is a skip, never a failure.
                        return null;
                    }
                }

                var relativePath = BuildRelativePath(
                    slot,
                    metadata.TargetName,
                    metadata.PackageType,
                    metadata.Version);
                var finalPath = ResolveUnderRoot(storeRoot, relativePath);
                if (File.Exists(finalPath))
                {
                    return new PreflightFinding("artifact-package", displayPath, BuildArtifactStoreFileConflictMessage(relativePath));
                }

                if (Directory.Exists(finalPath))
                {
                    var existingContentHash = await ComputeDirectorySha256Async(finalPath, cancellationToken);
                    if (!string.Equals(existingContentHash, contentHash, StringComparison.OrdinalIgnoreCase))
                    {
                        return new PreflightFinding(
                            "artifact-package",
                            displayPath,
                            BuildArtifactStoreContentMismatchMessage(
                                appKey,
                                metadata.Version,
                                metadata.PackageType,
                                metadata.TargetName,
                                relativePath,
                                existingContentHash,
                                contentHash));
                    }

                    // The import adopts identical store content and skips the
                    // identical-content-under-another-component check in that case
                    // (adoptedExistingContent), so the preflight must skip it too:
                    // identical content here is never a finding.
                    return null;
                }

                if (app is not null)
                {
                    var duplicate = await _repository.FindImportedArtifactBySha256Async(
                        contentHash,
                        app.AppId,
                        metadata.PackageType,
                        cancellationToken);
                    if (duplicate is not null)
                    {
                        var sameComponent = duplicate.AppId == app.AppId
                            && string.Equals(duplicate.PackageType, metadata.PackageType, StringComparison.OrdinalIgnoreCase);
                        if (!sameComponent)
                        {
                            return new PreflightFinding(
                                "artifact-package",
                                displayPath,
                                BuildIdenticalContentDuplicateMessage(duplicate.AppKey, duplicate.Version, duplicate.PackageType));
                        }
                    }
                }

                return null;
            }
            finally
            {
                // Each extracted package is deleted as soon as it has been
                // checked: a multi-GB package otherwise needs that space twice
                // (once here, once in the import's own staging) until the whole
                // import is over.
                TryDeleteImportScratch(extractDir);
            }
        }
        catch (Exception ex) when (IsExpectedImportFailure(ex))
        {
            // The import reports slot absence ("does not allow artifacts") as Skipped;
            // everything else it reports as Failed, and so does the preflight.
            if (IsArtifactCompatibilityFailure(ex))
            {
                return null;
            }

            return new PreflightFinding("artifact-package", displayPath, ex.Message);
        }
    }

    /// <summary>
    /// A definition's module key is its file name by construction (see
    /// <see cref="ModuleDefinitionApplyOrder.GetApplyRankForPath"/>).
    /// </summary>
    private static string ModuleDefinitionKeyForPath(string path)
    {
        const string definitionSuffix = ".module-definition.json";
        var fileName = Path.GetFileName(path.Replace('\\', '/'));
        return fileName.EndsWith(definitionSuffix, StringComparison.OrdinalIgnoreCase)
            ? fileName[..^definitionSuffix.Length]
            : fileName;
    }

    private static HashSet<string> CollectSamePackageWorkerHostVersions(PortableUniversalModulePackage package)
    {
        var versions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in package.Items.Where(static item => item.Kind == UniversalModulePackageItemKind.ArtifactPackage))
        {
            if (TryParseFilenameMetadata(Path.GetFileName(item.ExtractedPath)) is { } metadata
                && IsWorkerProcessHostArtifact(metadata))
            {
                versions.Add(metadata.Version);
            }
        }

        return versions;
    }

    /// <summary>
    /// Reads the backup notice before the first write: the finish time of the latest
    /// FULL backup of the current database. Never throws and never blocks: an
    /// unreadable history is reported as not readable.
    /// </summary>
    private async Task<DatabaseBackupStatus> ReadBackupNoticeAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await _repository.GetLatestFullDatabaseBackupStatusAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new DatabaseBackupStatus(
                WasReadable: false, LatestFinish: null, AgeHours: null, ReasonType: ex.GetType().Name);
        }
    }

    /// <summary>
    /// Warns when the latest FULL backup is older than 24 hours or missing, so the
    /// import never runs silently on an unrestorable installation. An unreadable
    /// history is recorded as "not measured" in the receipt and logged once per
    /// import with the reason type. The notice never blocks and never fails the import.
    /// </summary>
    private void ReportBackupNotice(string importPath, DatabaseBackupStatus backup)
    {
        if (!backup.WasReadable)
        {
            _logger.LogWarning(
                "HostAgent import starting without a readable FULL backup history (not measured). ReasonType={ReasonType}. Back up the database and the central artifact store before importing. File={ImportPath}",
                backup.ReasonType ?? "unknown",
                importPath);
            return;
        }

        if (backup.LatestFinish is null || (backup.AgeHours ?? double.MaxValue) > 24)
        {
            _logger.LogWarning(
                "HostAgent import starting with a FULL database backup older than 24 hours (or missing). LatestFullBackup={LatestFullBackup}, AgeHours={AgeHours}. Back up the database and the central artifact store before importing. File={ImportPath}",
                backup.LatestFinish?.ToString("o", System.Globalization.CultureInfo.InvariantCulture) ?? "<none>",
                backup.AgeHours,
                importPath);
        }
    }

    private static string BackupStatusText(DatabaseBackupStatus backup)
    {
        if (!backup.WasReadable)
        {
            return "not measured";
        }

        if (backup.LatestFinish is null)
        {
            return "missing";
        }

        return (backup.AgeHours ?? 0) > 24 ? "stale" : "ok";
    }

    internal static string DescribePointerMove(ArtifactPointerMove move)
        => $"{move.Table} {move.RowId}: {(move.OldArtifactId?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "null")} -> {move.NewArtifactId}";

    /// <summary>
    /// Tracks explicitly whether the import wrote anything (database rows,
    /// artifact store content, desired-state moves). Status guessing cannot do
    /// this: a module definition that was saved or applied and whose SQL then
    /// failed is reported as Failed although the save did write.
    /// </summary>
    internal sealed class ImportWriteTracker
    {
        public bool WroteSomething { get; private set; }

        public void MarkWrote() => WroteSomething = true;
    }

    /// <summary>
    /// Writes the import receipt beside the archived package, for processed and
    /// failed archives alike. A package that wrote nothing gets no receipt --
    /// neither a package where every item was refused before any write nor a
    /// package stopped by Block. A receipt that cannot be written is logged and
    /// never changes the outcome. The receipt holds identifiers, versions and
    /// statuses only: no database access details and no configuration content.
    /// </summary>
    private void WriteImportReceiptIfNeeded(
        string? archivedPath,
        string? packageKey,
        string? packageVersion,
        IReadOnlyList<UniversalHostAgentImportItemResult> items,
        List<ArtifactPointerMove> pointerMoves,
        DatabaseBackupStatus? backup,
        bool wroteSomething)
    {
        if (string.IsNullOrWhiteSpace(archivedPath)
            || backup is null)
        {
            return;
        }

        if (!wroteSomething && pointerMoves.Count == 0)
        {
            return;
        }

        TryWriteImportReceipt(archivedPath + ".receipt.json", BuildImportReceiptJson(archivedPath, packageKey, packageVersion, items, pointerMoves, backup), _logger);
    }

    private static string BuildImportReceiptJson(
        string archivedPath,
        string? packageKey,
        string? packageVersion,
        IReadOnlyList<UniversalHostAgentImportItemResult> items,
        List<ArtifactPointerMove> pointerMoves,
        DatabaseBackupStatus backup)
    {
        var receipt = new
        {
            formatVersion = 1,
            importedUtc = DateTimeOffset.UtcNow,
            packageFile = Path.GetFileName(archivedPath),
            packageKey,
            packageVersion,
            backup = new
            {
                status = BackupStatusText(backup),
                latestFinish = backup.LatestFinish,
                ageHours = backup.AgeHours
            },
            items = items
                .Select(static item => new { kind = item.Kind, path = item.Path, status = item.Status })
                .ToArray(),
            pointerMoves = pointerMoves
                .Select(static move => new
                {
                    table = move.Table,
                    rowId = move.RowId,
                    oldArtifactId = move.OldArtifactId,
                    oldVersion = move.OldVersion,
                    newArtifactId = move.NewArtifactId,
                    newVersion = move.NewVersion
                })
                .ToArray()
        };
        return JsonSerializer.Serialize(receipt, JsonOptions);
    }

    /// <summary>
    /// Best-effort receipt write: false (and a log line) instead of an exception, so
    /// an unwritable receipt can never change the import outcome.
    /// </summary>
    internal static bool TryWriteImportReceipt(string receiptPath, string receiptJson, ILogger<ArtifactZipImportService> logger)
    {
        try
        {
            File.WriteAllText(receiptPath, receiptJson, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            return true;
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException))
        {
            logger.LogWarning(ex, "HostAgent could not write the import receipt; the import outcome is unchanged. Receipt={ReceiptPath}", receiptPath);
            return false;
        }
    }

    private async Task<bool> TryCopyReadyFileAsync(
        HostAgentArtifactZipImportSettings settings,
        string importPath,
        string tempImportPath,
        CancellationToken cancellationToken)
    {
        try
        {
            var info = new FileInfo(importPath);
            var observation = Observe(importPath, info.Length, info.LastWriteTimeUtc);
            if (!HasSettled(importPath, observation, settings))
            {
                return false;
            }

            await using var source = new FileStream(importPath, FileMode.Open, FileAccess.Read, FileShare.None);
            // Recheck under the exclusive handle: a writer may have changed it after stat.
            observation = Observe(importPath, source.Length, File.GetLastWriteTimeUtc(importPath));
            if (!HasSettled(importPath, observation, settings))
            {
                return false;
            }

            await using (var target = new FileStream(tempImportPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await source.CopyToAsync(target, cancellationToken);
            }

            try
            {
                ImportZipStructureValidator.Validate(tempImportPath, cancellationToken);
            }
            catch (InvalidDataException)
            {
                if (_timeProvider.GetUtcNow() - observation.UnchangedSince >= TimeSpan.FromMinutes(settings.NotReadyTimeoutMinutes))
                {
                    throw new InvalidOperationException($"incomplete or corrupt zip, unchanged for {settings.NotReadyTimeoutMinutes} minutes");
                }

                LogReadiness(importPath, "incomplete or corrupt zip; waiting for completion");
                return false;
            }

            LogReadiness(importPath, "ready");
            return true;
        }
        catch (IOException)
        {
            LogReadiness(importPath, "locked or temporarily unreadable; retrying next cycle");
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            LogReadiness(importPath, "access denied; retrying next cycle (verify NTFS permissions if persistent)");
            return false;
        }
    }

    private ImportObservation Observe(string path, long length, DateTime lastWriteUtc)
    {
        if (!_importObservations.TryGetValue(path, out var observation))
        {
            observation = new ImportObservation();
            _importObservations.Add(path, observation);
        }

        if (observation.Length != length || observation.LastWriteUtc != lastWriteUtc)
        {
            observation.Length = length;
            observation.LastWriteUtc = lastWriteUtc;
            observation.UnchangedSince = _timeProvider.GetUtcNow();
        }

        return observation;
    }

    private bool HasSettled(string path, ImportObservation observation, HostAgentArtifactZipImportSettings settings)
    {
        var now = _timeProvider.GetUtcNow();
        if (now - observation.LastWriteUtc < TimeSpan.FromSeconds(settings.MinFileAgeSeconds))
        {
            LogReadiness(path, "too young; waiting for minimum file age");
            return false;
        }

        if (now - observation.UnchangedSince < TimeSpan.FromSeconds(settings.StableSizeSeconds))
        {
            LogReadiness(path, "size or last-write time not yet stable");
            return false;
        }

        return true;
    }

    private void LogReadiness(string path, string state)
    {
        if (!_importObservations.TryGetValue(path, out var observation))
        {
            observation = new ImportObservation();
            _importObservations.Add(path, observation);
        }

        if (observation.State != state)
        {
            observation.State = state;
            _logger.LogInformation("HostAgent import readiness: {State}. File={ImportPath}", state, path);
        }
    }

    private sealed class ImportObservation
    {
        public long Length { get; set; } = -1;
        public DateTime LastWriteUtc { get; set; }
        public DateTimeOffset UnchangedSince { get; set; }
        public string? State { get; set; }
    }

    private async Task<UniversalHostAgentImportResult> ImportUniversalModulePackageZipAsync(
        HostAgentSettings settings,
        HostAgentArtifactZipImportSettings importSettings,
        PortableUniversalModulePackage package,
        string extractionRoot,
        List<ArtifactPointerMove> pointerMoves,
        List<UniversalHostAgentImportItemResult> itemResults,
        ImportWriteTracker writeTracker,
        CancellationToken cancellationToken)
    {
        // itemResults is the caller's collection: the receipt in the outer catch
        // blocks reports the items known so far when this method throws.
        var processedArtifactPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // WorkerProcessHost versions this package registered; their worker plugins may be
        // imported before the next HostAgent cycle provisions the host (see
        // ValidateWorkerHostRequirement).
        var samePackageWorkerHostVersions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var artifactItems = package.Items
            .Where(static item => item.Kind == UniversalModulePackageItemKind.ArtifactPackage)
            .ToArray();

        // Platform core first: its setup adds the columns other modules' initialize
        // scripts write to. Package order is zip order and put omp_auth first.
        var moduleDefinitionItems = package.Items
            .Where(static item => item.Kind == UniversalModulePackageItemKind.ModuleDefinition)
            .OrderBy(static item => ModuleDefinitionApplyOrder.GetApplyRankForPath(item.Path))
            .ThenBy(static item => item.Path, StringComparer.OrdinalIgnoreCase)
            .ToList();

        // Worker-host artifacts whose module definition is not in this package would
        // otherwise fall through to the loop after every module batch -- after the worker
        // plugins that need them. Import them before any module batch. A host whose
        // definition IS in the package is imported first within that batch, and omp_core
        // (the host's own module) is applied before every other module.
        foreach (var item in SelectWorkerHostArtifactsWithoutPackageDefinition(
                     artifactItems,
                     static item => item.ExtractedPath,
                     moduleDefinitionItems.Select(static item => item.Path)))
        {
            itemResults.Add(await ImportUniversalArtifactItemAsync(
                settings,
                importSettings,
                item,
                extractionRoot,
                samePackageWorkerHostVersions,
                pointerMoves,
                writeTracker,
                cancellationToken));
            processedArtifactPaths.Add(item.ExtractedPath);
        }

        foreach (var item in moduleDefinitionItems)
        {
            ModuleDefinitionImportContext definitionContext;
            try
            {
                var definition = await ReadModuleDefinitionAsync(
                    item.ExtractedPath,
                    item.SourceName,
                    cancellationToken,
                    package.ExtractionRoot);
                definitionContext = await SaveAndApplyModuleDefinitionAsync(definition, writeTracker, cancellationToken);
            }
            catch (Exception ex) when (IsExpectedImportFailure(ex))
            {
                itemResults.Add(new UniversalHostAgentImportItemResult(
                    "module-definition",
                    item.Path,
                    "Failed",
                    ex.Message));
                continue;
            }

            var matchingArtifactItems = artifactItems
                .Where(artifactItem => !processedArtifactPaths.Contains(artifactItem.ExtractedPath)
                    && TryParseFilenameMetadata(Path.GetFileName(artifactItem.ExtractedPath)) is { } metadata
                    && metadata.ModuleKey.Equals(definitionContext.Definition.ModuleKey, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            var artifactResults = await ImportUniversalModuleArtifactsAsync(
                settings,
                importSettings,
                definitionContext.Definition,
                matchingArtifactItems,
                extractionRoot,
                samePackageWorkerHostVersions,
                pointerMoves,
                writeTracker,
                cancellationToken);

            foreach (var artifactItem in matchingArtifactItems)
            {
                processedArtifactPaths.Add(artifactItem.ExtractedPath);
            }

            // The module's own SQL runs AFTER this package's artifact rows are
            // registered. Seed scripts discover "the latest artifact version" from
            // omp.Artifacts (a module seed script's @Version probe), and script execution is
            // version-gated, so a seed that ran before the registration recorded the
            // PREVIOUS import's version and never re-ran to correct it (measured on
            // a development host 2026-08-25: ChannelTypeVersions one import behind).
            //
            // The same version gate is why a FAILED artifact item defers the SQL
            // entirely: running it now would record a Succeeded execution over the
            // pre-failure artifact state, and re-importing the repaired artifact under
            // the unchanged definition would never re-run it. Deferring records no
            // execution, so the next clean import runs the scripts.
            var failedArtifactCount = artifactResults.Count(static result => result.Status == "Failed");
            if (failedArtifactCount > 0 && !definitionContext.RequiresPreApplySqlRepairs)
            {
                itemResults.Add(new UniversalHostAgentImportItemResult(
                    "module-definition",
                    item.Path,
                    definitionContext.Applied ? "Applied" : "Stored",
                    $"Module {definitionContext.Definition.ModuleKey} {definitionContext.Definition.DefinitionVersion}; artifacts: {artifactResults.Count}. " +
                    $"Definition SQL deferred: {failedArtifactCount} artifact package(s) failed to import; the SQL scripts run on the next import once every artifact imports cleanly."));
            }
            else
            {
                try
                {
                    var (definitionResult, stillMissing) = await ExecuteModuleDefinitionSqlAsync(definitionContext, writeTracker, cancellationToken);

                    // CLOSES AN ORDERING GAP, not a bug in auto-apply.
                    //
                    // Auto-apply fires while the artifacts above are registered, and it UPDATES
                    // rows -- it never creates them. The definition SQL runs after that (which is
                    // deliberate, see the long comment further up) and is where a module's app
                    // instances and instance-template rows are CREATED. Those rows therefore miss
                    // the pass that was supposed to point them at an artifact, and their pointer
                    // stays NULL.
                    //
                    // The consumer modules hid this by seeding the pointers from their own SQL.
                    // The ownership guard forbids that -- "artifact selection is owned by artifact
                    // auto-apply" -- and it is right to, but the sentence was only true for rows
                    // that already existed. Re-applying here makes it true for the rows the
                    // definition just created, so the guard and the runtime finally agree.
                    //
                    // Cheap and idempotent: it only touches rows whose pointer differs from the
                    // newest hash-bearing artifact, so a second import changes nothing.
                    // The SQL phase above has already committed. A failure here must not
                    // relabel a succeeded definition as Failed: the pointers heal on the
                    // next import, so report it on the item and carry on.
                    var reappliedNote = string.Empty;
                    try
                    {
                        var reapplied = await _repository.ApplyLatestModuleArtifactsWithMovesAsync(
                            definitionResult.ModuleKey,
                            cancellationToken,
                            pointerMoves);
                        if (reapplied.ConfigurationRowsCarried > 0)
                        {
                            // Carried configuration rows are a write even when no pointer moved.
                            writeTracker.MarkWrote();
                        }

                        if (reapplied.TemplateAppRowsUpdated + reapplied.AppInstanceRowsUpdated + reapplied.WorkerInstanceRowsUpdated > 0)
                        {
                            reappliedNote = $" Artifact pointers filled after SQL: {reapplied.TemplateAppRowsUpdated} template, "
                                + $"{reapplied.AppInstanceRowsUpdated} app instance, {reapplied.WorkerInstanceRowsUpdated} worker.";

                            // Only Failed items are logged below, so without this line the
                            // fill would be invisible outside the item text nobody reads.
                            _logger.LogInformation(
                                "Artifact pointers filled after module-definition SQL. Module={ModuleKey}, Template={Template}, AppInstance={AppInstance}, Worker={Worker}",
                                definitionResult.ModuleKey,
                                reapplied.TemplateAppRowsUpdated,
                                reapplied.AppInstanceRowsUpdated,
                                reapplied.WorkerInstanceRowsUpdated);
                        }

                        if (!string.IsNullOrWhiteSpace(reapplied.ConfigurationCarryMessage))
                        {
                            reappliedNote += " " + reapplied.ConfigurationCarryMessage;
                            _logger.LogInformation(
                                "Configuration rows carried onto module artifacts before pointer moves. Module={ModuleKey}, RowsCarried={RowsCarried}, Detail={Detail}",
                                definitionResult.ModuleKey,
                                reapplied.ConfigurationRowsCarried,
                                reapplied.ConfigurationCarryMessage);
                        }
                    }
                    catch (Exception ex) when (IsExpectedImportFailure(ex))
                    {
                        // The configuration carry commits before the pointers move, so a
                        // failure here may still have written.
                        writeTracker.MarkWrote();
                        reappliedNote = $" Artifact pointer re-apply after SQL failed: {ex.Message} The next import repeats it.";
                        _logger.LogWarning(
                            ex,
                            "Artifact pointer re-apply failed after module-definition SQL; the definition SQL itself succeeded. Module={ModuleKey}",
                            definitionResult.ModuleKey);
                    }

                    var status = definitionResult.Applied ? "Applied" : "Stored";
                    var incompleteNote = string.Empty;
                    if (stillMissing.Count > 0)
                    {
                        // A module's validation script may probe the pointers filled just above.
                        stillMissing = await GetMissingRequiredObjectsAsync(definitionContext.Definition, cancellationToken);
                    }

                    if (stillMissing.Count > 0)
                    {
                        incompleteNote = $" Schema repair INCOMPLETE: still missing after the SQL scripts ran: {string.Join(", ", stillMissing)}.";
                        if (IsIncompleteRepairFailure(definitionResult.Applied, stillMissing))
                        {
                            status = "Failed";
                        }
                    }

                    itemResults.Add(new UniversalHostAgentImportItemResult(
                        "module-definition",
                        item.Path,
                        status,
                        $"Module {definitionResult.ModuleKey} {definitionResult.DefinitionVersion}; artifacts: {artifactResults.Count}; definition SQL scripts executed: {definitionResult.SqlRepairCount}.{reappliedNote}{incompleteNote}"));
                }
                catch (Exception ex) when (IsExpectedImportFailure(ex))
                {
                    itemResults.Add(new UniversalHostAgentImportItemResult(
                        "module-definition",
                        item.Path,
                        "Failed",
                        ex.Message));
                }
            }

            itemResults.AddRange(artifactResults);
        }

        foreach (var item in OrderWorkerHostArtifactsFirst(
                     artifactItems.Where(item => !processedArtifactPaths.Contains(item.ExtractedPath)),
                     static item => item.ExtractedPath))
        {
            itemResults.Add(await ImportUniversalArtifactItemAsync(
                settings,
                importSettings,
                item,
                extractionRoot,
                samePackageWorkerHostVersions,
                pointerMoves,
                writeTracker,
                cancellationToken));
        }

        foreach (var item in package.Items.Where(static item => item.Kind == UniversalModulePackageItemKind.HostConfiguration))
        {
            itemResults.Add(await ImportUniversalHostConfigurationItemAsync(item, writeTracker, cancellationToken));
        }

        foreach (var item in package.Items.Where(static item => item.Kind == UniversalModulePackageItemKind.ConfigOverlay))
        {
            itemResults.Add(await ImportUniversalConfigOverlayItemAsync(item, writeTracker, cancellationToken));
        }

        foreach (var item in package.Items.Where(static item => item.Kind == UniversalModulePackageItemKind.DashboardWidget))
        {
            itemResults.Add(await ImportUniversalDashboardWidgetItemAsync(
                item, cancellationToken, package.PackageKey ?? package.SourceName, writeTracker));
        }

        foreach (var item in package.Items.Where(static item => item.Kind == UniversalModulePackageItemKind.WidgetRuntimeData))
        {
            itemResults.Add(await ImportUniversalWidgetRuntimeDataItemAsync(item, writeTracker, cancellationToken));
        }

        foreach (var item in package.Items.Where(static item => item.Kind == UniversalModulePackageItemKind.Unknown))
        {
            itemResults.Add(new UniversalHostAgentImportItemResult(
                "unknown",
                item.Path,
                "Skipped",
                "The item kind is not supported."));
        }

        foreach (var failed in itemResults.Where(static item => item.Status == "Failed"))
        {
            _logger.LogWarning(
                "Universal module package item import failed. Kind={Kind}, Path={Path}, Message={Message}",
                failed.Kind,
                failed.Path,
                failed.Message);
        }

        return new UniversalHostAgentImportResult(
            package.PackageKey,
            package.PackageVersion,
            itemResults);
    }

    private async Task<IReadOnlyList<UniversalHostAgentImportItemResult>> ImportUniversalModuleArtifactsAsync(
        HostAgentSettings settings,
        HostAgentArtifactZipImportSettings importSettings,
        ModuleDefinitionImportDocument definition,
        IReadOnlyList<PortableUniversalModulePackageItem> artifactItems,
        string extractionRoot,
        ISet<string> samePackageWorkerHostVersions,
        List<ArtifactPointerMove> pointerMoves,
        ImportWriteTracker writeTracker,
        CancellationToken cancellationToken)
    {
        var plans = CreateModulePackageArtifactPlans(
            definition,
            OrderWorkerHostArtifactsFirst(artifactItems, static item => item.ExtractedPath)
                .Select(static item => item.ExtractedPath)
                .ToArray());
        var activationKeys = SelectLatestActivationKeys(plans);
        var results = new List<UniversalHostAgentImportItemResult>();

        foreach (var plan in plans)
        {
            if (!string.IsNullOrWhiteSpace(plan.FailureMessage))
            {
                results.Add(new UniversalHostAgentImportItemResult(
                    "artifact-package",
                    Path.GetFileName(plan.Path),
                    IsArtifactCompatibilityMessage(plan.FailureMessage) ? "Skipped" : "Failed",
                    plan.FailureMessage));
                continue;
            }

            if (plan.Metadata is null || !string.IsNullOrWhiteSpace(plan.SkipMessage))
            {
                results.Add(new UniversalHostAgentImportItemResult(
                    "artifact-package",
                    Path.GetFileName(plan.Path),
                    "Skipped",
                    plan.SkipMessage ?? "The artifact package filename does not follow the standard module__app__packageType__target__version.zip format."));
                continue;
            }

            var activateArtifact = activationKeys.Contains(BuildArtifactActivationKey(plan.Metadata));
            try
            {
                var artifact = await ImportArtifactPackageAsync(
                    settings,
                    importSettings,
                    plan.Metadata,
                    plan.Path,
                    Path.Join(extractionRoot, ".artifact-staging", Guid.NewGuid().ToString("N")),
                    pointerMoves,
                    cancellationToken,
                    allowExistingIdentical: true,
                    applyToMatchingApplications: activateArtifact,
                    samePackageWorkerHostVersions: samePackageWorkerHostVersions,
                    writeTracker: writeTracker);
                if (activateArtifact)
                {
                    RecordSamePackageWorkerHost(plan.Metadata, samePackageWorkerHostVersions);
                }

                var message = artifact.Message;
                if (!activateArtifact && artifact.Status is "Imported" or "Replaced" or "Skipped")
                {
                    message = AppendWarning(
                        message ?? string.Empty,
                        "The artifact was kept as a historical package and was not selected because a newer compatible artifact for the same app slot exists in this universal package.");
                }

                results.Add(new UniversalHostAgentImportItemResult(
                    "artifact-package",
                    Path.GetFileName(plan.Path),
                    artifact.Status,
                    message)
                {
                    IsIdenticalSkip = artifact.Status == "Skipped" && artifact.AdoptedExistingContent
                });
            }
            catch (Exception ex) when (IsExpectedImportFailure(ex))
            {
                results.Add(new UniversalHostAgentImportItemResult(
                    "artifact-package",
                    Path.GetFileName(plan.Path),
                    IsArtifactCompatibilityFailure(ex) ? "Skipped" : "Failed",
                    ex.Message)
                {
                    IsVersionConflict = ex is ArtifactVersionConflictException
                });
            }
        }

        return results;
    }

    private async Task<UniversalHostAgentImportItemResult> ImportUniversalArtifactItemAsync(
        HostAgentSettings settings,
        HostAgentArtifactZipImportSettings importSettings,
        PortableUniversalModulePackageItem item,
        string extractionRoot,
        ISet<string> samePackageWorkerHostVersions,
        List<ArtifactPointerMove> pointerMoves,
        ImportWriteTracker writeTracker,
        CancellationToken cancellationToken)
    {
        try
        {
            var metadata = TryParseFilenameMetadata(Path.GetFileName(item.ExtractedPath));
            if (metadata is null)
            {
                return new UniversalHostAgentImportItemResult(
                    "artifact-package",
                    item.Path,
                    "Failed",
                    "The artifact package filename does not follow the standard module__app__packageType__target__version.zip format.");
            }

            var result = await ImportArtifactPackageAsync(
                settings,
                importSettings,
                metadata,
                item.ExtractedPath,
                Path.Join(extractionRoot, ".artifact-staging", Guid.NewGuid().ToString("N")),
                pointerMoves,
                cancellationToken,
                allowExistingIdentical: true,
                applyToMatchingApplications: true,
                samePackageWorkerHostVersions: samePackageWorkerHostVersions,
                writeTracker: writeTracker);
            RecordSamePackageWorkerHost(metadata, samePackageWorkerHostVersions);
            return new UniversalHostAgentImportItemResult(
                "artifact-package",
                item.Path,
                result.Status,
                result.Message)
            {
                IsIdenticalSkip = result.Status == "Skipped" && result.AdoptedExistingContent
            };
        }
        catch (Exception ex) when (IsExpectedImportFailure(ex))
        {
            return new UniversalHostAgentImportItemResult(
                "artifact-package",
                item.Path,
                IsArtifactCompatibilityFailure(ex) ? "Skipped" : "Failed",
                ex.Message)
            {
                IsVersionConflict = ex is ArtifactVersionConflictException
            };
        }
    }

    private async Task<UniversalHostAgentImportItemResult> ImportUniversalHostConfigurationItemAsync(
        PortableUniversalModulePackageItem item,
        ImportWriteTracker writeTracker,
        CancellationToken cancellationToken)
    {
        try
        {
            var reader = new ConfigOverlayPackageReader();
            var hostConfiguration = await reader.ReadHostConfigurationAsync(
                item.ExtractedPath,
                item.SourceName,
                cancellationToken);
            var result = await _repository.SaveImportedHostConfigurationAsync(
                hostConfiguration,
                replaceExisting: false,
                cancellationToken);
            if (!result.WasIdentical)
            {
                writeTracker.MarkWrote();
            }
            return new UniversalHostAgentImportItemResult(
                "host-configuration",
                item.Path,
                result.WasIdentical ? "Skipped" : result.Replaced ? "Replaced" : result.Created ? "Imported" : "Updated",
                $"Host {hostConfiguration.HostKey} {hostConfiguration.ConfigurationVersion}.");
        }
        catch (Exception ex) when (IsExpectedImportFailure(ex))
        {
            return new UniversalHostAgentImportItemResult("host-configuration", item.Path, "Failed", ex.Message);
        }
    }

    private async Task<UniversalHostAgentImportItemResult> ImportUniversalConfigOverlayItemAsync(
        PortableUniversalModulePackageItem item,
        ImportWriteTracker writeTracker,
        CancellationToken cancellationToken)
    {
        try
        {
            var reader = new ConfigOverlayPackageReader();
            var overlay = await reader.ReadConfigOverlayAsync(
                item.ExtractedPath,
                item.SourceName,
                cancellationToken);
            var result = await _repository.SaveImportedConfigOverlayAsync(
                overlay,
                replaceExisting: false,
                cancellationToken);
            if (!result.WasIdentical)
            {
                writeTracker.MarkWrote();
            }
            var message = $"Overlay {overlay.HostKey}/{overlay.OverlayKey} {overlay.OverlayVersion}; configuration files: {overlay.ConfigurationFiles.Count}.";
            if (overlay.SqlScriptCount > 0)
            {
                message = AppendWarning(message, ConfigOverlayPackageReader.ConfigOverlaySqlScriptsWarning);
            }

            return new UniversalHostAgentImportItemResult(
                "config-overlay",
                item.Path,
                result.WasIdentical ? "Skipped" : result.Replaced ? "Replaced" : result.Created ? "Imported" : "Updated",
                message);
        }
        catch (Exception ex) when (IsExpectedImportFailure(ex))
        {
            return new UniversalHostAgentImportItemResult("config-overlay", item.Path, "Failed", ex.Message);
        }
    }

    // Internal so the skipped-widget tests can drive one widget file through the import,
    // the findings write and the item result without building a whole package zip.
    internal async Task<UniversalHostAgentImportItemResult> ImportUniversalDashboardWidgetItemAsync(
        PortableUniversalModulePackageItem item,
        CancellationToken cancellationToken,
        string? packageIdentity = null,
        ImportWriteTracker? writeTracker = null)
    {
        try
        {
            await using var stream = File.OpenRead(item.ExtractedPath);
            var reader = new DashboardWidgetPackageReader(_logger);
            var widgets = await reader.ReadAsync(stream, item.SourceName, cancellationToken);
            var result = await _repository.SaveImportedDashboardWidgetsAsync(widgets, cancellationToken);
            if (result.CreatedCount + result.UpdatedCount > 0)
            {
                writeTracker?.MarkWrote();
            }
            // Package keys survive version upgrades; extraction paths and package versions do not.
            // Keep the full relative path so equal basenames in separate folders stay separate.
            var sourceName = JsonSerializer.Serialize(new[] { packageIdentity, item.Path.Replace('\\', '/') });
            await RecordDashboardWidgetImportFindingsAsync(widgets, sourceName, cancellationToken, writeTracker);
            return new UniversalHostAgentImportItemResult(
                "dashboard-widget",
                item.Path,
                result.CreatedCount + result.UpdatedCount > 0 ? "Imported" : "Skipped",
                BuildDashboardWidgetImportMessage(result, widgets.SkippedWidgets))
            {
                SkippedInvalidWidgetCount = widgets.SkippedWidgets.Count
            };
        }
        catch (Exception ex) when (IsExpectedImportFailure(ex))
        {
            return new UniversalHostAgentImportItemResult("dashboard-widget", item.Path, "Failed", ex.Message);
        }
    }

    /// <summary>
    /// Keeps the Maintenance page in step with this widget file. The widgets are already
    /// stored at this point, so a failure here is logged and never fails the import item.
    /// </summary>
    private async Task RecordDashboardWidgetImportFindingsAsync(
        PortableDashboardWidgetPackage widgets,
        string sourceName,
        CancellationToken cancellationToken,
        ImportWriteTracker? writeTracker = null)
    {
        try
        {
            if (await _repository.RecordDashboardWidgetImportFindingsAsync(
                widgets.Widgets.Select(static widget => widget.WidgetKey).ToArray(),
                widgets.SkippedWidgets,
                sourceName,
                cancellationToken) > 0)
            {
                writeTracker?.MarkWrote();
            }
        }
        catch (Exception ex) when (IsExpectedImportFailure(ex))
        {
            _logger.LogWarning(
                ex,
                "Could not record skipped dashboard widgets as maintenance findings. Source={SourceName}, Skipped={SkippedCount}",
                sourceName,
                widgets.SkippedWidgets.Count);
        }
    }

    /// <summary>
    /// Counts widgets the reader skipped as invalid next to the stored outcomes, and names
    /// each one with its reason, so a skipped widget is visible in the import result and
    /// not only as a log line.
    /// </summary>
    internal static string BuildDashboardWidgetImportMessage(
        (int CreatedCount, int UpdatedCount, int SkippedCount, int PermissionRowCount) result,
        IReadOnlyList<PortableDashboardWidgetSkip> skippedWidgets)
    {
        var message = $"Created: {result.CreatedCount}; updated: {result.UpdatedCount}; skipped: {result.SkippedCount}; " +
                      $"skipped (invalid): {skippedWidgets.Count}; permission rows: {result.PermissionRowCount}.";
        if (skippedWidgets.Count == 0)
        {
            return message;
        }

        var details = skippedWidgets.Select(static skip =>
            $"{(string.IsNullOrWhiteSpace(skip.WidgetKey) ? "(missing widgetKey)" : skip.WidgetKey)}: {skip.Reason}");
        return $"{message} Skipped widgets: {string.Join(" | ", details)}";
    }

    private async Task<UniversalHostAgentImportItemResult> ImportUniversalWidgetRuntimeDataItemAsync(
        PortableUniversalModulePackageItem item,
        ImportWriteTracker writeTracker,
        CancellationToken cancellationToken)
    {
        try
        {
            var reader = new WidgetRuntimeDataPackageReader();
            var package = reader.Read(item.ExtractedPath);
            var result = await _repository.SaveImportedWidgetRuntimeDataAsync(package, cancellationToken);
            // A reused binary with an unchanged enabled state changes nothing: the
            // UPDATE guard (is_enabled <> @is_enabled) matches zero rows. Data
            // documents always upsert (MERGE refreshes updated_at), inserts always
            // write, and a flipped enabled state writes, so only those mark.
            if (result.DataDocumentCount + result.InsertedBinaryDataCount + result.EnabledStateUpdatedCount > 0)
            {
                writeTracker.MarkWrote();
            }
            return new UniversalHostAgentImportItemResult(
                "widget-data",
                item.Path,
                "Imported",
                $"Data documents: {result.DataDocumentCount}; binary rows inserted: {result.InsertedBinaryDataCount}; binary rows reused: {result.ReusedBinaryDataCount}.");
        }
        catch (Exception ex) when (IsExpectedImportFailure(ex))
        {
            return new UniversalHostAgentImportItemResult("widget-data", item.Path, "Failed", ex.Message);
        }
    }

    // Internal so the stale-schema heal tests can drive one definition through both
    // phases directly instead of locating this method by reflection.
    internal async Task<ModuleDefinitionImportResult> ImportModuleDefinitionAsync(
        ModuleDefinitionImportDocument definition,
        CancellationToken cancellationToken,
        ImportWriteTracker? writeTracker = null)
    {
        writeTracker ??= new ImportWriteTracker();
        var context = await SaveAndApplyModuleDefinitionAsync(definition, writeTracker, cancellationToken);
        return (await ExecuteModuleDefinitionSqlAsync(context, writeTracker, cancellationToken)).Result;
    }

    /// <summary>
    /// What <see cref="SaveAndApplyModuleDefinitionAsync"/> did, carried to
    /// <see cref="ExecuteModuleDefinitionSqlAsync"/> so the SQL phase can run after the
    /// package's artifact rows are registered.
    /// </summary>
    private sealed record ModuleDefinitionImportContext(
        ModuleDefinitionImportDocument Definition,
        int ModuleDefinitionDocumentId,
        bool Applied,
        bool RequiresPreApplySqlRepairs,
        int PreApplySqlRepairCount);

    /// <summary>
    /// First half of a module-definition import: stores the document (with its
    /// compatibility slots) and applies module/app structure, so this package's artifact
    /// items can resolve their app and compatibility slot. For platform core the embedded
    /// SQL also runs here, because the core schema is what artifact registration itself
    /// writes to.
    /// </summary>
    private async Task<ModuleDefinitionImportContext> SaveAndApplyModuleDefinitionAsync(
        ModuleDefinitionImportDocument definition,
        ImportWriteTracker writeTracker,
        CancellationToken cancellationToken)
    {
        var saveResult = await _repository.SaveImportedModuleDefinitionAsync(
            definition,
            replaceExisting: false,
            cancellationToken);
        if (!saveResult.WasIdentical)
        {
            writeTracker.MarkWrote();
        }
        var appliedVersion = await _repository.GetAppliedModuleDefinitionVersionAsync(
            definition.ModuleKey,
            cancellationToken);
        var installedVersionIsStrictlyNewer = !string.IsNullOrWhiteSpace(appliedVersion)
            && ArtifactVersionComparer.Compare(appliedVersion, definition.DefinitionVersion) > 0;

        var requiresPreApplySqlRepairs = RequiresPreApplySqlRepairs(definition);
        var preApplySqlRepairs = 0;

        // Platform-core schema repairs must run even when the installed definition
        // version is newer than the package version, so old installations can bridge
        // schema gaps such as newly introduced columns.
        if (requiresPreApplySqlRepairs)
        {
            try
            {
                preApplySqlRepairs = await _repository.ExecuteImportedModuleDefinitionSqlRepairsAsync(
                    saveResult.ModuleDefinitionDocumentId,
                    cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // R1: repairs run in committed batches, so a failure after an
                // identical save may still have written. The mark must survive it.
                writeTracker.MarkWrote();
                throw;
            }

            if (preApplySqlRepairs > 0)
            {
                writeTracker.MarkWrote();
            }
        }

        var applied = false;
        if (!installedVersionIsStrictlyNewer)
        {
            applied = await _repository.ApplyImportedModuleDefinitionAsync(
                saveResult.ModuleDefinitionDocumentId,
                cancellationToken);
            if (applied)
            {
                writeTracker.MarkWrote();
            }
        }

        return new ModuleDefinitionImportContext(
            definition,
            saveResult.ModuleDefinitionDocumentId,
            applied,
            requiresPreApplySqlRepairs,
            preApplySqlRepairs);
    }

    /// <summary>
    /// Second half of a module-definition import: the definition's own SQL. Runs after the
    /// package's artifact rows are registered, so seed scripts that read omp.Artifacts see
    /// the versions this package carries rather than the previous import's. <c>StillMissing</c>
    /// describes the required objects a repair did not create.
    /// </summary>
    private async Task<(ModuleDefinitionImportResult Result, IReadOnlyList<string> StillMissing)> ExecuteModuleDefinitionSqlAsync(
        ModuleDefinitionImportContext context,
        ImportWriteTracker writeTracker,
        CancellationToken cancellationToken)
    {
        var definition = context.Definition;
        var repairs = context.PreApplySqlRepairCount;
        var healedScripts = new List<string>();
        var healedCount = 0;
        IReadOnlyList<string> missingBefore = [];
        IReadOnlyList<string> stillMissing = [];

        await using (var repairScope = await _repository.BeginModuleDefinitionSqlRepairAsync(cancellationToken))
        {
            // For non-core modules, verify the physical schema against everything the definition
            // declares -- schemas, tables, columns, indexes, constraints and triggers -- plus the
            // module's own embedded validation probe, and re-run only the idempotent scripts whose
            // declared objects are missing. This heals stale schema even when the version gate
            // would otherwise skip or ignore the definition.
            //
            // R12-G3. Until 2026-08-16 the witness could see schemas and TABLES only, and answered
            // "present" for any declaration kind it did not recognise. A migration that added a
            // column, an index or a unique constraint to an existing table was therefore invisible
            // to it: the import reported a green "skipped, package version is not newer", and the
            // gap surfaced later as a raw SqlException in a worker. That is how R4-B1's unique
            // index sat in the repository for four days, booked as fixed, while no database had it.
            if (!context.RequiresPreApplySqlRepairs)
            {
                var missingByScript = await _repository.GetMissingRequiredObjectsByScriptKeyAsync(
                    definition.DefinitionJson,
                    cancellationToken);
                if (missingByScript.Count > 0)
                {
                    var scriptKeys = missingByScript.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
                    try
                    {
                        healedCount = await _repository.ExecuteImportedModuleDefinitionSqlRepairsAsync(
                            context.ModuleDefinitionDocumentId,
                            scriptKeys,
                            cancellationToken, repairScope.Connection);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // R1: repairs run in committed batches, so a failure after an
                        // identical save may still have written. Mark and rethrow.
                        writeTracker.MarkWrote();
                        throw;
                    }

                    repairs += healedCount;
                    healedScripts.AddRange(missingByScript.Keys);
                    missingBefore = missingByScript.SelectMany(static item => item.Value).ToArray();
                }
            }

            // On HostAgent the apply step always marks the document applied when the
            // version gate passes, so context.Applied covers both a newer package
            // version and an equal-version re-import. The strictly-newer-installed
            // gate stays: an older package version never runs its scripts here.
            if (context.Applied && !context.RequiresPreApplySqlRepairs)
            {
                // Row-only initialization is invisible to the object witness. Run
                // the remaining current hashes without repeating the schema heal.
                var healed = healedScripts.ToHashSet(StringComparer.OrdinalIgnoreCase);
                var pending = (await _repository.GetPendingDefinitionScriptsAsync(
                        context.ModuleDefinitionDocumentId, repairScope.Connection,
                        cancellationToken))
                    .Where(key => !healed.Contains(key))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (pending.Count > 0)
                {
                    try
                    {
                        repairs += await _repository.ExecuteImportedModuleDefinitionSqlRepairsAsync(
                            context.ModuleDefinitionDocumentId,
                            pending,
                            cancellationToken, repairScope.Connection);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // R1: as above, a mid-repair failure may still have written.
                        writeTracker.MarkWrote();
                        throw;
                    }
                }
            }

            // Measure again before claiming it healed. The comment above describes
            // exactly this failure - an object booked as fixed while no database had
            // it - and the code then reported success without checking. The pending
            // scripts have run by now, so an object one of them creates counts.
            if (missingBefore.Count > 0)
            {
                stillMissing = await GetMissingRequiredObjectsAsync(definition, cancellationToken);
                if (stillMissing.Count == 0)
                {
                    _logger.LogWarning(
                        "Schema drift healed for module '{ModuleKey}' during import. Re-executed {HealedCount} script(s). Objects that were missing and are now present: {MissingObjects}.",
                        definition.ModuleKey,
                        healedCount,
                        string.Join(", ", missingBefore));
                }
                else
                {
                    _logger.LogError(
                        "Schema repair INCOMPLETE for module '{ModuleKey}' during import. Re-executed {HealedCount} script(s), but {StillMissingCount} required object(s) are STILL missing: {StillMissing}. The import is recorded, but this module's storage is not in the state its definition declares.",
                        definition.ModuleKey,
                        healedCount,
                        stillMissing.Count,
                        string.Join(", ", stillMissing));
                }
            }

            // An applied document must never leave a declared script without a
            // successful execution for its current content. Failing the import
            // here keeps a future skip path from repeating that silence.
            await ModuleDefinitionSqlCompletion.VerifyAsync(repairScope.Connection,
                context.ModuleDefinitionDocumentId, definition.ModuleKey, definition.DefinitionVersion,
                await _repository.GetPendingDefinitionScriptsAsync(context.ModuleDefinitionDocumentId, repairScope.Connection, cancellationToken),
                _logger, cancellationToken);
        }

        // Initialization SQL can create app instances after the last Portal definition
        // import. Reconcile here for every module, including skipped older definitions,
        // so either import order works without resetting administrator customisations.
        int? attemptedPortalEntries = null;
        try
        {
            var addedPortalEntries = await _repository.InsertMissingPortalAppEntriesAsync(
                cancellationToken, count => attemptedPortalEntries = count);
            if (addedPortalEntries > 0)
            {
                writeTracker.MarkWrote();
                _logger.LogInformation(
                    "Added {Count} missing Portal app home entries after importing module '{ModuleKey}'.",
                    addedPortalEntries, definition.ModuleKey);
            }
        }
        catch (Exception ex) when (IsExpectedImportFailure(ex))
        {
            // Definition SQL already committed. Keep the import successful and let
            // the caller fill artifact pointers even if this reconciliation failed.
            // No mark here: the sync runs its probe, count and MERGE in one
            // transaction (PortalAppEntrySync.InsertMissingAsync), so a throw rolls
            // everything back and nothing was committed.
            _logger.LogWarning(
                ex,
                "Portal entry sync failed after module-definition SQL; the definition SQL itself succeeded. Module={ModuleKey}, AttemptedEntries={AttemptedEntries}. The next import retries it.",
                definition.ModuleKey, attemptedPortalEntries);
        }

        if (repairs > context.PreApplySqlRepairCount)
        {
            writeTracker.MarkWrote();
        }

        var result = new ModuleDefinitionImportResult(
            definition.ModuleKey,
            definition.DefinitionVersion,
            context.ModuleDefinitionDocumentId,
            context.Applied,
            repairs)
        {
            HealedScripts = healedScripts
        };
        return (result, stillMissing);
    }

    private async Task<IReadOnlyList<string>> GetMissingRequiredObjectsAsync(
        ModuleDefinitionImportDocument definition,
        CancellationToken cancellationToken)
        => (await _repository.GetMissingRequiredObjectsByScriptKeyAsync(definition.DefinitionJson, cancellationToken))
            .SelectMany(static item => item.Value)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

    /// <summary>
    /// An incomplete repair fails the import item only when this definition is the applied one:
    /// an older package may declare objects a newer installed version removed on purpose. A
    /// declaration this platform version cannot probe is reported but never fails the item,
    /// because module packages and HostAgent are deployed independently.
    /// </summary>
    private static bool IsIncompleteRepairFailure(bool applied, IReadOnlyList<string> stillMissing)
        => applied && stillMissing.Any(static item => !item.StartsWith("unverifiable ", StringComparison.Ordinal));

    /// <summary>
    /// Fails when the given module definition document is marked applied while
    /// any of its declared non-validation scripts lacks a successful execution
    /// for its current content hash. Internal so the witness tests can drive a
    /// stuck document directly instead of locating this method by reflection.
    /// </summary>
    internal async Task VerifyAppliedDefinitionScriptsExecutedAsync(
        int moduleDefinitionDocumentId,
        ModuleDefinitionImportDocument definition,
        CancellationToken cancellationToken)
    {
        await using var scope = await _repository.BeginModuleDefinitionSqlRepairAsync(cancellationToken);
        await ModuleDefinitionSqlCompletion.VerifyAsync(scope.Connection, moduleDefinitionDocumentId,
            definition.ModuleKey, definition.DefinitionVersion,
            await _repository.GetPendingDefinitionScriptsAsync(moduleDefinitionDocumentId, scope.Connection, cancellationToken),
            _logger, cancellationToken);
    }

    private static bool RequiresPreApplySqlRepairs(ModuleDefinitionImportDocument definition)
    {
        // Platform core schema changes may be required by the apply step itself.
        // Run embedded idempotent repairs before applying that definition so old
        // installations can bridge schema gaps such as newly introduced columns.
        return string.Equals(definition.ModuleKey, "omp_core", StringComparison.OrdinalIgnoreCase);
    }

    internal async Task<ArtifactZipImportResult> ImportArtifactPackageAsync(
        HostAgentSettings settings,
        HostAgentArtifactZipImportSettings importSettings,
        FilenameMetadata metadata,
        string packagePath,
        string stagingPath,
        List<ArtifactPointerMove> pointerMoves,
        CancellationToken cancellationToken,
        bool allowExistingIdentical = false,
        bool applyToMatchingApplications = true,
        ISet<string>? samePackageWorkerHostVersions = null,
        ImportWriteTracker? writeTracker = null)
    {
        var storeRoot = Path.GetFullPath(settings.CentralArtifactRoot.Trim());
        string? finalPath = null;
        var adoptedExistingContent = false;

        try
        {
            var app = await _repository.ResolveArtifactZipImportAppAsync(
                metadata.ModuleKey,
                metadata.AppKey,
                cancellationToken)
                ?? throw new InvalidOperationException(
                    BuildMissingAppMessage(metadata.ModuleKey, metadata.AppKey));

            var compatibility = await _repository.RequireCompatibleArtifactSlotAsync(
                app.AppId,
                metadata.Version,
                metadata.PackageType,
                metadata.TargetName,
                cancellationToken);

            var relativePath = BuildRelativePath(
                compatibility,
                metadata.TargetName,
                metadata.PackageType,
                metadata.Version);

            finalPath = ResolveUnderRoot(storeRoot, relativePath);
            var package = new ArtifactPackageExtractor(
                    ValidateArtifactEntryIsNotRuntimeConfiguration,
                    BuildArtifactExtractionLimits(importSettings))
                .Extract(packagePath, stagingPath);
            ValidateModuleDefinitionRequirement(package, compatibility);
            await ValidateWorkerHostRequirementAsync(
                package,
                metadata.PackageType,
                settings.ResolveHostKey(),
                samePackageWorkerHostVersions?.ToArray(),
                cancellationToken);
            var contentHash = await ComputeDirectorySha256Async(package.ArtifactContentPath, cancellationToken);

            var existingIdentity = await _repository.FindImportedArtifactByIdentityAsync(
                app.AppId,
                metadata.Version,
                metadata.PackageType,
                metadata.TargetName,
                cancellationToken);
            if (existingIdentity is not null)
            {
                // The registered hash may predate the ordinal path ordering; unchanged content
                // registered that way is identical content, not a version conflict.
                var existingMetadataHashMatches = await MatchesRegisteredContentHashAsync(
                    package.ArtifactContentPath,
                    contentHash,
                    existingIdentity,
                    cancellationToken);
                var existingMetadataHashMissing = string.IsNullOrWhiteSpace(existingIdentity.Sha256);
                if ((allowExistingIdentical || package.ConfigurationFiles.Count > 0 || existingMetadataHashMissing)
                    && (existingMetadataHashMatches || existingMetadataHashMissing))
                {
                    var existingRelativePath = existingIdentity.RelativePath ?? relativePath;
                    var existingFinalPath = ResolveUnderRoot(storeRoot, existingRelativePath);
                    var restoredMissingContent = await RestoreMissingImportedArtifactContentAsync(
                        package.ArtifactContentPath,
                        existingFinalPath,
                        existingRelativePath,
                        contentHash,
                        existingMetadataHashMissing,
                        app.AppKey,
                        metadata.Version,
                        metadata.PackageType,
                        metadata.TargetName,
                        cancellationToken,
                        writeTracker);

                    // These flags drive the import status and message below; keep
                    // them separate from the content/config file counters.
                    var completedMissingMetadata = false;
                    if (existingMetadataHashMissing)
                    {
                        await _repository.UpdateImportedArtifactMetadataAsync(
                            existingIdentity.ArtifactId,
                            existingRelativePath,
                            contentHash,
                            cancellationToken);
                        completedMissingMetadata = true;
                        writeTracker?.MarkWrote();
                    }

                    var updatedConfigurationFiles = 0;
                    string? resumedCarryForwardMessage = null;
                    string? resumedContinuityCopyMessage = null;
                    if (package.ConfigurationFiles.Count > 0)
                    {
                        var (replacedCount, resumedCarryForward) = await _repository.ReplaceArtifactConfigurationFilesResumingCarryForwardAsync(
                            existingIdentity.ArtifactId,
                            package.ConfigurationFiles,
                            cancellationToken);
                        updatedConfigurationFiles = replacedCount;
                        if (replacedCount > 0)
                        {
                            writeTracker?.MarkWrote();
                        }

                        resumedCarryForwardMessage = resumedCarryForward.BuildImportMessage();
                        // Only a resumed carry-forward has a source version. Without one the
                        // message describes this re-import and nothing was interrupted.
                        if (resumedCarryForwardMessage is not null
                            && !string.IsNullOrWhiteSpace(resumedCarryForward.SourceVersion))
                        {
                            resumedCarryForwardMessage =
                                $"Resumed an interrupted configuration carry-forward: {resumedCarryForwardMessage}";
                        }
                    }
                    else if (importSettings.CopyConfigurationFilesFromPreviousVersion)
                    {
                        // A previous import committed this identity and died before the
                        // continuity copy ran; the retry resumes it when no rows exist yet.
                        var resumedCopy = await _repository.CopyConfigurationFilesFromContinuitySourceIfEmptyAsync(
                            existingIdentity.ArtifactId,
                            cancellationToken);
                        if (resumedCopy is { CopiedCount: > 0 })
                        {
                            updatedConfigurationFiles = resumedCopy.CopiedCount;
                            writeTracker?.MarkWrote();
                            resumedContinuityCopyMessage =
                                $"Copied {resumedCopy.CopiedCount} configuration file row(s)" +
                                (resumedCopy.SourceVersion is null
                                    ? "."
                                    : $" from version {resumedCopy.SourceVersion}.");
                        }
                    }

                    var existingApplication = new ArtifactPointerMoveBatch(0, 0, 0, 0, null, []);
                    if (applyToMatchingApplications)
                    {
                        try
                        {
                            existingApplication = await _repository.ApplyImportedArtifactToMatchingApplicationsWithMovesAsync(
                                existingIdentity.ArtifactId,
                                cancellationToken,
                                pointerMoves);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            // The configuration carry commits before the pointers move, so a
                            // failure here may still have written. Mark and rethrow.
                            writeTracker?.MarkWrote();
                            throw;
                        }

                        if (existingApplication.ConfigurationRowsCarried > 0)
                        {
                            // Carried configuration rows are a write even when no pointer moved.
                            writeTracker?.MarkWrote();
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(existingApplication.ConfigurationCarryMessage))
                    {
                        _logger.LogInformation(
                            "Configuration rows carried onto the artifact before application pointer moves. ArtifactId={ArtifactId}, RowsCarried={RowsCarried}, Detail={Detail}",
                            existingIdentity.ArtifactId,
                            existingApplication.ConfigurationRowsCarried,
                            existingApplication.ConfigurationCarryMessage);
                    }
                    var existingHostAgentDesiredRows = 0;
                    if (applyToMatchingApplications
                        && string.Equals(metadata.PackageType, "host-agent", StringComparison.OrdinalIgnoreCase))
                    {
                        var existingHostAgent = await _repository.ApplyImportedHostAgentArtifactToCurrentHostWithMovesAsync(
                            existingIdentity.ArtifactId,
                            settings.ResolveHostKey(),
                            settings.SelfUpgrade.ServiceNamePrefix,
                            settings.SelfUpgrade.InstallRoot,
                            cancellationToken,
                            pointerMoves);
                        existingHostAgentDesiredRows = existingHostAgent.TemplateAppRowsUpdated;
                        if (existingHostAgent.TemplateAppRowsUpdated > 0)
                        {
                            // R3: a prefix, install root or IsEnabled-only change writes
                            // without moving a pointer, but it is a write all the same.
                            writeTracker?.MarkWrote();
                        }
                    }

                    var status = updatedConfigurationFiles > 0 || restoredMissingContent || completedMissingMetadata
                        ? "Updated"
                        : "Skipped";
                    var message = updatedConfigurationFiles > 0
                        ? $"{IdenticalContentMessagePrefix}. Updated {updatedConfigurationFiles} configuration file row(s)."
                        : completedMissingMetadata
                            ? "The artifact identity already existed without a stored content hash. Completed its metadata from this package."
                            : $"{IdenticalContentMessagePrefix}.";
                    if (restoredMissingContent)
                    {
                        message = $"{message} Restored missing artifact files below the artifact store path: {existingRelativePath}.";
                    }

                    if (resumedCarryForwardMessage is not null)
                    {
                        message = $"{message} {resumedCarryForwardMessage}";
                    }

                    if (resumedContinuityCopyMessage is not null)
                    {
                        message = $"{message} Resumed an interrupted configuration copy: {resumedContinuityCopyMessage}";
                    }

                    return new ArtifactZipImportResult(
                        existingIdentity.ArtifactId,
                        existingIdentity.Version,
                        existingRelativePath,
                        updatedConfigurationFiles,
                        existingApplication.TemplateAppRowsUpdated,
                        existingApplication.AppInstanceRowsUpdated,
                        existingApplication.WorkerInstanceRowsUpdated,
                        existingHostAgentDesiredRows,
                        AdoptedExistingContent: true,
                        Status: status,
                        Message: message);
                }

                throw new ArtifactVersionConflictException(
                    BuildVersionConflictMessage(
                        existingIdentity.AppKey,
                        existingIdentity.Version,
                        existingIdentity.PackageType,
                        existingIdentity.TargetName,
                        existingIdentity.Sha256,
                        contentHash),
                    existingIdentity.Sha256,
                    contentHash);
            }

            if (Directory.Exists(finalPath) || File.Exists(finalPath))
            {
                if (File.Exists(finalPath))
                {
                    throw new InvalidOperationException(
                        BuildArtifactStoreFileConflictMessage(relativePath));
                }

                var existingContentHash = await ComputeDirectorySha256Async(finalPath, cancellationToken);
                if (!string.Equals(existingContentHash, contentHash, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException(
                        BuildArtifactStoreContentMismatchMessage(
                            app.AppKey,
                            metadata.Version,
                            metadata.PackageType,
                            metadata.TargetName,
                            relativePath,
                            existingContentHash,
                            contentHash));
                }

                adoptedExistingContent = true;
            }

            string? emptyDiffDuplicateNote = null;
            if (!adoptedExistingContent)
            {
                var duplicate = await _repository.FindImportedArtifactBySha256Async(
                    contentHash,
                    app.AppId,
                    metadata.PackageType,
                    cancellationToken);
                if (duplicate is not null)
                {
                    // Deterministic builds plus lockstep consumer bumps legitimately produce a NEW
                    // version of the SAME component whose extracted content is byte-identical to an
                    // already-imported version (an empty-diff bump: the version moved, the output did
                    // not). Rejecting those splits module deploy-sets — the parts of a module with
                    // real changes import under the new version while the empty-diff parts stay on
                    // the old one, and every artifact in a set must share one version. Importing the
                    // new version normally keeps the inventory in phase with the source manifests.
                    // Identical content under a DIFFERENT component is still a repackaging mistake
                    // and remains an error.
                    var sameComponent =
                        duplicate.AppId == app.AppId &&
                        string.Equals(duplicate.PackageType, metadata.PackageType, StringComparison.OrdinalIgnoreCase);
                    if (!sameComponent)
                    {
                        throw new InvalidOperationException(
                            BuildIdenticalContentDuplicateMessage(duplicate.AppKey, duplicate.Version, duplicate.PackageType));
                    }

                    emptyDiffDuplicateNote =
                        $"Content is identical to already-imported {duplicate.AppKey} {duplicate.Version} ({duplicate.PackageType}); accepted as an empty-diff version bump.";
                }

                // R7-S2 guarded the staging root and left the destination in the same method
                // unguarded. ResolveUnderRoot is correct but purely lexical -- it does not
                // resolve reparse points -- and BuildDefaultRelativePath is deterministic from
                // the package file name, so the path is predictable. A junction on the parent
                // or on the target itself lands this Move inside another application's install
                // directory as LocalSystem, which the mirror then copies out to the web root
                // (R8-P2-1).
                var finalParent = Path.GetDirectoryName(finalPath)!;
                EnsureNotReparsePoint(finalParent, "artifact store target parent");
                Directory.CreateDirectory(finalParent);
                EnsureNotReparsePoint(finalPath, "artifact store target");
                try
                {
                    MoveDirectory(package.ArtifactContentPath, finalPath);
                    // R1: the store move committed. A registration failure below must
                    // still leave a receipt, so the mark cannot wait for the register.
                    writeTracker?.MarkWrote();
                }
                catch (IOException moveEx)
                {
                    if (Directory.Exists(finalPath))
                    {
                        var existingContentHash = await ComputeDirectorySha256Async(finalPath, cancellationToken);
                        if (!string.Equals(existingContentHash, contentHash, StringComparison.OrdinalIgnoreCase))
                        {
                            throw new InvalidOperationException(
                                $"The target artifact path was created concurrently with different content. " +
                                $"Artifact: {app.AppKey} {metadata.Version} ({metadata.PackageType}, {metadata.TargetName}). " +
                                $"Path: {relativePath}. " +
                                $"Existing SHA-256: {existingContentHash}. Incoming SHA-256: {contentHash}. " +
                                $"Bump the component version, rebuild the universal package, and re-import.",
                                moveEx);
                        }

                        adoptedExistingContent = true;
                    }
                    else
                    {
                        throw;
                    }
                }
            }

            // Registration and its configuration rows (package files plus carry-forward, or
            // the continuity copy) commit in ONE transaction. A crash between them used to
            // leave the identity registered without the carried rows, and the retry took the
            // existing-identity path above, which never carries forward (R4-D4 closed the gap
            // between replace and carry-forward, not the one before them).
            ImportedArtifactRegistration? registration;
            try
            {
                registration = await _repository.RegisterImportedArtifactWithConfigurationAsync(
                    app.AppId,
                    metadata.Version,
                    metadata.PackageType,
                    metadata.TargetName,
                    relativePath,
                    contentHash,
                    package.ConfigurationFiles,
                    importSettings.CopyConfigurationFilesFromPreviousVersion,
                    cancellationToken);
            }
            catch (SqlException ex) when (ex.Number is 2601 or 2627)
            {
                // Defense in depth: the unique index
                // UX_omp_Artifacts_App_Version_Package_Target rejected a
                // concurrent duplicate identity.
                registration = null;
            }

            if (registration is null)
            {
                // A concurrent import won the race between the identity check
                // above and the atomic register. Re-read the winner's row and
                // apply the same three-way outcome as the early check: identical
                // content is a no-op skip, different content is a version conflict.
                var racedIdentity = await _repository.FindImportedArtifactByIdentityAsync(
                    app.AppId,
                    metadata.Version,
                    metadata.PackageType,
                    metadata.TargetName,
                    cancellationToken);
                if (racedIdentity is not null
                    && !string.IsNullOrWhiteSpace(racedIdentity.Sha256)
                    && await MatchesRegisteredContentHashAsync(
                        Directory.Exists(package.ArtifactContentPath) ? package.ArtifactContentPath : finalPath,
                        contentHash,
                        racedIdentity,
                        cancellationToken))
                {
                    return new ArtifactZipImportResult(
                        racedIdentity.ArtifactId,
                        racedIdentity.Version,
                        racedIdentity.RelativePath ?? relativePath,
                        CopiedConfigurationFileCount: 0,
                        TemplateAppRowsUpdated: 0,
                        AppInstanceRowsUpdated: 0,
                        WorkerInstanceRowsUpdated: 0,
                        HostAgentDesiredRowsUpdated: 0,
                        AdoptedExistingContent: true,
                        Status: "Skipped",
                        Message: $"{IdenticalContentMessagePrefix}. The identical import was already completed by a concurrent import.");
                }

                throw new ArtifactVersionConflictException(
                    BuildVersionConflictMessage(
                        racedIdentity?.AppKey ?? app.AppKey,
                        metadata.Version,
                        metadata.PackageType,
                        metadata.TargetName,
                        racedIdentity?.Sha256,
                        contentHash),
                    racedIdentity?.Sha256,
                    contentHash);
            }

            var artifactId = registration.ArtifactId;
            writeTracker?.MarkWrote();

            var copiedConfigurationFiles = registration.ConfigurationFileCount;
            string? configurationCarryForwardMessage = null;
            if (package.ConfigurationFiles.Count > 0)
            {
                configurationCarryForwardMessage = registration.CarryForward.BuildImportMessage();
            }
            else if (registration.ContinuityCopy is { } continuityCopy
                && continuityCopy.CopiedCount > 0)
            {
                // The source is the artifact the slot's pointers referenced
                // before this import -- not whichever sibling was created most
                // recently -- with a per-path operator-delta fallback when no
                // pointer names a source.
                _logger.LogInformation(
                    "Copied {Count} configuration file row(s) onto the new artifact from its continuity source. ArtifactId={ArtifactId}, SourceArtifactId={SourceArtifactId}, SourceVersion={SourceVersion}",
                    continuityCopy.CopiedCount,
                    artifactId,
                    continuityCopy.SourceArtifactId,
                    continuityCopy.SourceVersion ?? "(per-path fallback)");
            }

            var application = applyToMatchingApplications
                ? await _repository.ApplyImportedArtifactToMatchingApplicationsWithMovesAsync(
                    artifactId,
                    cancellationToken,
                    pointerMoves)
                : new ArtifactPointerMoveBatch(0, 0, 0, 0, null, []);
            if (!string.IsNullOrWhiteSpace(application.ConfigurationCarryMessage))
            {
                _logger.LogInformation(
                    "Configuration rows carried onto the new artifact before application pointer moves. ArtifactId={ArtifactId}, RowsCarried={RowsCarried}, Detail={Detail}",
                    artifactId,
                    application.ConfigurationRowsCarried,
                    application.ConfigurationCarryMessage);
            }

            var hostAgentDesiredRows = 0;
            if (applyToMatchingApplications
                && string.Equals(metadata.PackageType, "host-agent", StringComparison.OrdinalIgnoreCase))
            {
                var hostAgentApplied = await _repository.ApplyImportedHostAgentArtifactToCurrentHostWithMovesAsync(
                    artifactId,
                    settings.ResolveHostKey(),
                    settings.SelfUpgrade.ServiceNamePrefix,
                    settings.SelfUpgrade.InstallRoot,
                    cancellationToken,
                    pointerMoves);
                hostAgentDesiredRows = hostAgentApplied.TemplateAppRowsUpdated;
                if (hostAgentApplied.TemplateAppRowsUpdated > 0)
                {
                    // R3: as above, a desired-state-only change still counts as a write.
                    writeTracker?.MarkWrote();
                }
            }

            var combinedMessage = configurationCarryForwardMessage is null
                ? application.ConfigurationCarryMessage
                : application.ConfigurationCarryMessage is null
                    ? configurationCarryForwardMessage
                    : configurationCarryForwardMessage + " " + application.ConfigurationCarryMessage;

            return new ArtifactZipImportResult(
                artifactId,
                metadata.Version,
                relativePath,
                copiedConfigurationFiles,
                application.TemplateAppRowsUpdated,
                application.AppInstanceRowsUpdated,
                application.WorkerInstanceRowsUpdated,
                hostAgentDesiredRows,
                adoptedExistingContent,
                Message: combinedMessage is null
                    ? emptyDiffDuplicateNote
                    : emptyDiffDuplicateNote is null
                        ? combinedMessage
                        : combinedMessage + " " + emptyDiffDuplicateNote);
        }
        catch
        {
            // Do not delete content below the central artifact store on failure.
            // The path may have been created by a concurrent import, may belong to
            // an already-registered artifact identity, or may be re-adopted by a
            // later retry. Staging directories are cleaned separately.
            throw;
        }
    }

    private static void ValidateArtifactEntryIsNotRuntimeConfiguration(string normalizedEntryName)
    {
        var fileName = normalizedEntryName.Split('/').LastOrDefault() ?? string.Empty;
        if (RuntimeConfigurationFiles.IsRuntimeConfigurationFileName(fileName))
        {
            throw new InvalidOperationException(
                $"The artifact zip contains runtime configuration file '{normalizedEntryName}'. Store runtime configuration in artifact configuration file rows instead.");
        }
    }

    // One hash definition for the artifact tree: ArtifactHash refuses a linked root and
    // never descends into a reparse point, so the import side measures the same bytes as
    // provisioning and packaging do.
    internal static Task<string> ComputeDirectorySha256Async(string path, CancellationToken cancellationToken)
        => ArtifactHash.ComputeSha256Async(path, cancellationToken);

    /// <summary>
    /// True when the content at <paramref name="contentPath"/>, whose canonical hash is
    /// <paramref name="contentHash"/>, is the content registered for
    /// <paramref name="registered"/> -- under the canonical directory hash or the legacy
    /// path ordering that older omp.Artifacts.Sha256 values were computed with.
    /// </summary>
    internal async Task<bool> MatchesRegisteredContentHashAsync(
        string contentPath,
        string contentHash,
        ArtifactZipImportDuplicateInfo registered,
        CancellationToken cancellationToken)
    {
        var match = await ArtifactRegisteredHash.MatchAsync(
            contentPath,
            contentHash,
            registered.Sha256,
            cancellationToken);
        if (match == ArtifactRegisteredHashMatch.LegacyPathOrdering)
        {
            _logger.LogInformation(
                "Imported artifact content matches the registered hash through the legacy (case-insensitive) path ordering of the directory hash. ArtifactId={ArtifactId}, Version={Version}. The content is unchanged; omp.Artifacts.Sha256 was registered before the ordering became ordinal and has not been recomputed.",
                registered.ArtifactId,
                registered.Version);
        }

        return match != ArtifactRegisteredHashMatch.Mismatch;
    }

    internal static async Task<bool> RestoreMissingImportedArtifactContentAsync(
        string packageArtifactContentPath,
        string existingFinalPath,
        string existingRelativePath,
        string expectedContentHash,
        bool existingMetadataHashMissing,
        string appKey,
        string version,
        string packageType,
        string targetName,
        CancellationToken cancellationToken,
        ImportWriteTracker? writeTracker = null)
    {
        if (File.Exists(existingFinalPath))
        {
            throw new InvalidOperationException(
                $"The existing artifact path is a file, not a directory below the artifact store: {existingRelativePath}.");
        }

        if (Directory.Exists(existingFinalPath))
        {
            var existingContentHash = await ComputeDirectorySha256Async(
                existingFinalPath,
                cancellationToken);
            if (!string.Equals(existingContentHash, expectedContentHash, StringComparison.OrdinalIgnoreCase))
            {
                var mismatchMessage = existingMetadataHashMissing
                    ? $"The existing artifact metadata has no content hash, and the artifact store path contains different content. " +
                      $"Artifact: {appKey} {version} ({packageType}, {targetName}). " +
                      $"Path: {existingRelativePath}. " +
                      $"Existing SHA-256: {existingContentHash}. Expected SHA-256: {expectedContentHash}. " +
                      $"Bump the component version, rebuild the universal package, and re-import."
                    : $"The existing artifact metadata matches this package, but the artifact store path contains different content. " +
                      $"Artifact: {appKey} {version} ({packageType}, {targetName}). " +
                      $"Path: {existingRelativePath}. " +
                      $"Existing SHA-256: {existingContentHash}. Expected SHA-256: {expectedContentHash}. " +
                      $"Bump the component version, rebuild the universal package, and re-import.";
                throw new InvalidOperationException(mismatchMessage);
            }

            return false;
        }

        try
        {
            // Same reparse gap as the primary write path above (R8-P2-1), and the same two
            // checks: MoveDirectory creates the parent, and a junction there lands the
            // restored tree outside the artifact store just as one on the target does.
            var existingFinalParent = Path.GetDirectoryName(existingFinalPath)!;
            EnsureNotReparsePoint(existingFinalParent, "artifact store target parent");
            Directory.CreateDirectory(existingFinalParent);
            EnsureNotReparsePoint(existingFinalPath, "artifact store target");
            MoveDirectory(packageArtifactContentPath, existingFinalPath);
            // R2: our move put the files back in the store, so the import wrote
            // even though no pointer moved. (The concurrent-adoption path below
            // returns true without marking: that content was written by someone else.)
            writeTracker?.MarkWrote();
            return true;
        }
        catch (IOException moveEx)
        {
            if (!Directory.Exists(existingFinalPath))
            {
                throw;
            }

            var existingContentHash = await ComputeDirectorySha256Async(
                existingFinalPath,
                cancellationToken);
            if (!string.Equals(existingContentHash, expectedContentHash, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"The existing artifact path was created concurrently with different content. " +
                    $"Artifact: {appKey} {version} ({packageType}, {targetName}). " +
                    $"Path: {existingRelativePath}. " +
                    $"Existing SHA-256: {existingContentHash}. Expected SHA-256: {expectedContentHash}. " +
                    $"Bump the component version, rebuild the universal package, and re-import.",
                    moveEx);
            }

            return true;
        }
    }

    private static async Task<ModuleDefinitionImportDocument> ReadModuleDefinitionAsync(
        string path,
        string sourceName,
        CancellationToken cancellationToken,
        string? externalSqlRoot = null)
    {
        var fileInfo = new FileInfo(path);
        if (fileInfo.Length > MaxModuleDefinitionBytes)
        {
            throw new InvalidOperationException(
                $"The module definition exceeds the limit of {MaxModuleDefinitionBytes} bytes.");
        }

        var jsonText = await File.ReadAllTextAsync(path, Encoding.UTF8, cancellationToken);
        var root = JsonNode.Parse(jsonText)
            ?? throw new InvalidOperationException("The module definition JSON file is empty.");
        if (!string.IsNullOrWhiteSpace(externalSqlRoot))
        {
            root = ModuleDefinitionPackageNormalizer.NormalizeExternalSqlFiles(
                root,
                path,
                externalSqlRoot);
        }

        var moduleKey = GetJsonStringProperty(root, "moduleKey");
        var definitionVersion = GetJsonStringProperty(root, "definitionVersion");
        if (string.IsNullOrWhiteSpace(moduleKey) || string.IsNullOrWhiteSpace(definitionVersion))
        {
            throw new InvalidOperationException("Module definition JSON must contain moduleKey and definitionVersion.");
        }

        var normalizedJson = root.ToJsonString(JsonOptions);
        var sha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalizedJson))).ToLowerInvariant();
        return new ModuleDefinitionImportDocument(
            moduleKey,
            definitionVersion,
            GetJsonIntProperty(root, "formatVersion", 1),
            normalizedJson,
            sha256,
            Truncate(sourceName, 400),
            ReadCompatibleArtifacts(root),
            ReadConsistentArtifactSets(root));
    }

    private static IReadOnlyList<ModuleDefinitionArtifactCompatibilityEntry> ReadCompatibleArtifacts(JsonNode root)
    {
        if (root["compatibleArtifacts"] is not JsonArray items)
        {
            return [];
        }

        var entries = new List<ModuleDefinitionArtifactCompatibilityEntry>();
        foreach (var item in items.OfType<JsonObject>())
        {
            var appKey = GetJsonStringProperty(item, "appKey");
            var packageType = GetJsonStringProperty(item, "packageType");
            if (string.IsNullOrWhiteSpace(appKey) || string.IsNullOrWhiteSpace(packageType))
            {
                throw new InvalidOperationException("Each compatibleArtifacts item must contain appKey and packageType.");
            }

            entries.Add(new ModuleDefinitionArtifactCompatibilityEntry(
                appKey,
                packageType,
                NullIfWhiteSpace(GetJsonStringProperty(item, "targetName")),
                NullIfWhiteSpace(GetJsonStringProperty(item, "relativePathTemplate")),
                NullIfWhiteSpace(GetJsonStringProperty(item, "minVersion")),
                NullIfWhiteSpace(GetJsonStringProperty(item, "maxVersion"))));
        }

        return entries;
    }

    private static IReadOnlyList<ModuleDefinitionConsistentArtifactSetEntry> ReadConsistentArtifactSets(JsonNode root)
    {
        if (root["consistentArtifactSets"] is not JsonArray sets)
        {
            return [];
        }

        var entries = new List<ModuleDefinitionConsistentArtifactSetEntry>();
        foreach (var set in sets.OfType<JsonObject>())
        {
            var setKey = GetJsonStringProperty(set, "setKey");
            if (string.IsNullOrWhiteSpace(setKey))
            {
                throw new InvalidOperationException("Each consistentArtifactSets item must contain setKey.");
            }

            var versionMatchRule = GetJsonStringProperty(set, "versionMatchRule");
            if (string.IsNullOrWhiteSpace(versionMatchRule))
            {
                versionMatchRule = "exact";
            }

            if (!string.Equals(versionMatchRule, "exact", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"consistentArtifactSets set '{setKey}' uses unsupported versionMatchRule '{versionMatchRule}'. Only 'exact' is supported.");
            }

            var members = new List<ModuleDefinitionConsistentArtifactSetMemberEntry>();
            if (set["expectedArtifacts"] is JsonArray expectedArtifacts)
            {
                foreach (var item in expectedArtifacts.OfType<JsonObject>())
                {
                    var appKey = GetJsonStringProperty(item, "appKey");
                    var packageType = GetJsonStringProperty(item, "packageType");
                    if (string.IsNullOrWhiteSpace(appKey) || string.IsNullOrWhiteSpace(packageType))
                    {
                        throw new InvalidOperationException(
                            "Each consistentArtifactSets expectedArtifacts item must contain appKey and packageType.");
                    }

                    members.Add(new ModuleDefinitionConsistentArtifactSetMemberEntry(
                        appKey,
                        packageType,
                        NullIfWhiteSpace(GetJsonStringProperty(item, "targetName"))));
                }
            }

            entries.Add(new ModuleDefinitionConsistentArtifactSetEntry(
                setKey,
                NullIfWhiteSpace(GetJsonStringProperty(set, "description")),
                versionMatchRule,
                members));
        }

        return entries;
    }

    private static IReadOnlyList<ModulePackageArtifactPlan> CreateModulePackageArtifactPlans(
        ModuleDefinitionImportDocument definition,
        IReadOnlyList<string> artifactPaths)
    {
        var plans = new List<ModulePackageArtifactPlan>();
        foreach (var artifactPath in artifactPaths)
        {
            var metadata = TryParseFilenameMetadata(Path.GetFileName(artifactPath));
            if (metadata is null)
            {
                plans.Add(new ModulePackageArtifactPlan(
                    artifactPath,
                    null,
                    null,
                    "The artifact package filename does not follow the standard module__app__packageType__target__version.zip format."));
                continue;
            }

            if (!metadata.ModuleKey.Equals(definition.ModuleKey, StringComparison.OrdinalIgnoreCase))
            {
                plans.Add(new ModulePackageArtifactPlan(
                    artifactPath,
                    metadata,
                    null,
                    $"The artifact belongs to module '{metadata.ModuleKey}', not '{definition.ModuleKey}'."));
                continue;
            }

            if (!IsCompatibleWithDefinition(metadata, definition.CompatibleArtifacts))
            {
                plans.Add(new ModulePackageArtifactPlan(
                    artifactPath,
                    metadata,
                    $"Artifact version {metadata.Version} is not compatible with module definition '{definition.ModuleKey}' version {definition.DefinitionVersion}.",
                    null));
                continue;
            }

            plans.Add(new ModulePackageArtifactPlan(artifactPath, metadata, null, null));
        }

        return plans;
    }

    internal static HashSet<string> SelectLatestActivationKeys(IReadOnlyList<ModulePackageArtifactPlan> plans)
    {
        return plans
            .Where(static plan => plan.Metadata is not null && string.IsNullOrWhiteSpace(plan.SkipMessage))
            .GroupBy(static plan => BuildArtifactSlotKey(plan.Metadata!), StringComparer.OrdinalIgnoreCase)
            .Select(static group => group
                .OrderByDescending(static plan => plan.Metadata!.Version, ArtifactVersionComparer.Instance)
                .First())
            .Select(static plan => BuildArtifactActivationKey(plan.Metadata!))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    internal static bool IsCompatibleWithDefinition(
        FilenameMetadata artifact,
        IReadOnlyList<ModuleDefinitionArtifactCompatibilityEntry> compatibility)
        => compatibility.Any(slot =>
            slot.AppKey.Equals(artifact.AppKey, StringComparison.OrdinalIgnoreCase)
            && slot.PackageType.Equals(artifact.PackageType, StringComparison.OrdinalIgnoreCase)
            && string.Equals(slot.TargetName ?? string.Empty, artifact.TargetName, StringComparison.OrdinalIgnoreCase)
            && IsVersionInRange(artifact.Version, slot.MinArtifactVersion, slot.MaxArtifactVersion));

    internal static void ValidateModuleDefinitionRequirement(
        ArtifactPackageExtractionResult package,
        ArtifactCompatibilitySlot compatibility)
    {
        if (string.IsNullOrWhiteSpace(package.MinModuleDefinitionVersion))
        {
            return;
        }

        if (ArtifactVersionComparer.Compare(compatibility.DefinitionVersion, package.MinModuleDefinitionVersion) < 0)
        {
            throw new InvalidOperationException(
                $"Artifact package requires module definition '{compatibility.ModuleKey}' version {package.MinModuleDefinitionVersion} or later. " +
                $"The currently applied definition is {compatibility.DefinitionVersion}.");
        }
    }

    private async Task ValidateWorkerHostRequirementAsync(
        ArtifactPackageExtractionResult package,
        string packageType,
        string hostKey,
        IReadOnlyCollection<string>? samePackageWorkerHostVersions,
        CancellationToken cancellationToken)
    {
        if (package.WorkerHostRequirement is null)
        {
            return;
        }

        if (!packageType.Equals("worker", StringComparison.OrdinalIgnoreCase)
            && !packageType.Equals("worker-plugin", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Artifact package type '{packageType}' cannot declare a worker-host requirement.");
        }

        var workerHostVersions = await _repository.GetSelectedAndProvisionedWorkerHostVersionsAsync(
            hostKey,
            package.WorkerHostRequirement.ComponentKey,
            cancellationToken);
        ValidateWorkerHostRequirement(
            package.WorkerHostRequirement,
            workerHostVersions.SelectedVersion,
            workerHostVersions.ProvisionedVersion,
            samePackageWorkerHostVersions);
    }

    internal static void ValidateWorkerHostRequirement(
        OpenModulePlatform.Worker.Abstractions.Models.WorkerHostCompatibilityRequirement requirement,
        string? selectedVersion,
        string? provisionedVersion)
        => ValidateWorkerHostRequirement(requirement, selectedVersion, provisionedVersion, null);

    /// <summary>
    /// A worker plugin is accepted when the SELECTED worker host satisfies its requirement and
    /// that selected artifact is either provisioned on this host or was registered by the
    /// universal package being imported right now.
    /// </summary>
    /// <remarks>
    /// Provisioning runs in the HostAgent cycle AFTER the import, so a package carrying a new
    /// WorkerProcessHost together with plugins that need it used to lose the plugins on its
    /// first import and only succeed on a re-import (measured 2026-09-30). Accepting the
    /// same-package host does not weaken the gate: the version must still be the selected one
    /// and must still satisfy the requirement, WorkerManager resolves only the
    /// selected-and-provisioned host so nothing launches the plugin before provisioning
    /// finishes, and WorkerProcessHost re-checks the requirement before loading the plugin.
    /// A host that is neither provisioned nor in the package is still rejected.
    /// </remarks>
    internal static void ValidateWorkerHostRequirement(
        OpenModulePlatform.Worker.Abstractions.Models.WorkerHostCompatibilityRequirement requirement,
        string? selectedVersion,
        string? provisionedVersion,
        IReadOnlyCollection<string>? samePackageWorkerHostVersions)
    {
        var requiredVersion = requirement.MinVersion.Trim();
        var normalizedSelectedVersion = selectedVersion?.Trim();
        var normalizedProvisionedVersion = provisionedVersion?.Trim();
        if (!string.IsNullOrWhiteSpace(normalizedSelectedVersion)
            && ArtifactVersionComparer.Compare(normalizedSelectedVersion, requiredVersion) >= 0)
        {
            if (!string.IsNullOrWhiteSpace(normalizedProvisionedVersion)
                && ArtifactVersionComparer.Compare(normalizedProvisionedVersion, requiredVersion) >= 0)
            {
                return;
            }

            if (samePackageWorkerHostVersions is not null
                && samePackageWorkerHostVersions.Any(version =>
                    ArtifactVersionComparer.Compare(version.Trim(), normalizedSelectedVersion) == 0))
            {
                return;
            }
        }

        throw new InvalidOperationException(
            $"Worker plugin artifact requires component '{requirement.ComponentKey}' version {requiredVersion} or later, " +
            $"but the selected worker host version is {normalizedSelectedVersion ?? "<not selected>"} and the selected artifact's provisioned version on this host is {normalizedProvisionedVersion ?? "<not provisioned>"}" +
            (samePackageWorkerHostVersions is { Count: > 0 }
                ? $", and the worker host version(s) registered by this package ({string.Join(", ", samePackageWorkerHostVersions)}) are not the selected one. "
                : ". ") +
            $"Select and provision '{requirement.ComponentKey}' version {requiredVersion} or later before importing this worker plugin.");
    }

    /// <summary>
    /// Stable reorder that imports WorkerProcessHost artifacts before everything else, so a
    /// worker plugin in the same batch is validated after the host it needs was registered.
    /// </summary>
    internal static IReadOnlyList<T> OrderWorkerHostArtifactsFirst<T>(
        IEnumerable<T> items,
        Func<T, string> pathSelector)
        => items
            .OrderBy(item => TryParseFilenameMetadata(Path.GetFileName(pathSelector(item))) is { } metadata
                && IsWorkerProcessHostArtifact(metadata) ? 0 : 1)
            .ToList();

    /// <summary>
    /// The WorkerProcessHost artifacts of a package whose module definition the package does
    /// not carry. Those are imported in a pre-pass: host and worker plugin never share a module
    /// batch, so ordering inside a batch cannot put such a host ahead of the plugins.
    /// </summary>
    /// <remarks>
    /// A definition's module key is its file name by construction (see
    /// <see cref="ModuleDefinitionApplyOrder.GetApplyRankForPath"/>).
    /// </remarks>
    internal static IReadOnlyList<T> SelectWorkerHostArtifactsWithoutPackageDefinition<T>(
        IEnumerable<T> artifactItems,
        Func<T, string> pathSelector,
        IEnumerable<string> moduleDefinitionPaths)
    {
        const string definitionSuffix = ".module-definition.json";
        var definitionModuleKeys = moduleDefinitionPaths
            .Select(static path => Path.GetFileName(path.Replace('\\', '/')))
            .Where(static fileName => fileName.EndsWith(definitionSuffix, StringComparison.OrdinalIgnoreCase))
            .Select(static fileName => fileName[..^definitionSuffix.Length])
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return artifactItems
            .Where(item => TryParseFilenameMetadata(Path.GetFileName(pathSelector(item))) is { } metadata
                && IsWorkerProcessHostArtifact(metadata)
                && !definitionModuleKeys.Contains(metadata.ModuleKey))
            .ToList();
    }

    internal static bool IsWorkerProcessHostArtifact(FilenameMetadata metadata)
        => metadata.PackageType.Equals("worker-host", StringComparison.OrdinalIgnoreCase)
            && metadata.TargetName.Equals(
                OpenModulePlatform.Worker.Abstractions.Models.WorkerPluginCompatibilityManifest.DefaultWorkerHostComponentKey,
                StringComparison.OrdinalIgnoreCase);

    private static void RecordSamePackageWorkerHost(FilenameMetadata metadata, ISet<string>? samePackageWorkerHostVersions)
    {
        if (samePackageWorkerHostVersions is not null && IsWorkerProcessHostArtifact(metadata))
        {
            samePackageWorkerHostVersions.Add(metadata.Version);
        }
    }

    private static bool IsVersionInRange(string version, string? minVersion, string? maxVersion)
    {
        if (!string.IsNullOrWhiteSpace(minVersion)
            && ArtifactVersionComparer.Compare(version, minVersion) < 0)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(maxVersion)
            && ArtifactVersionComparer.Compare(version, maxVersion) > 0)
        {
            return false;
        }

        return true;
    }

    internal static FilenameMetadata? TryParseFilenameMetadata(string fileName)
    {
        var name = Path.GetFileNameWithoutExtension(fileName);
        if (!Path.GetExtension(fileName).Equals(".zip", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var parts = name.Split("__", StringSplitOptions.None);
        if (parts.Length != 5
            || parts.Any(part => part.Length == 0 || !MetadataTokenPattern.IsMatch(part)))
        {
            return null;
        }

        return new FilenameMetadata(parts[0], parts[1], parts[2], parts[3], parts[4]);
    }

    private static string BuildDefaultRelativePath(string targetName, string packageType, string version)
    {
        var sanitizedTarget = SanitizePathSegment(targetName);
        var packageSegment = GetPackagePathSegment(packageType);
        var rootSegment = sanitizedTarget;
        var typedTargetSuffix = "-" + packageSegment;

        if (packageSegment is "web" or "service"
            && sanitizedTarget.EndsWith(typedTargetSuffix, StringComparison.OrdinalIgnoreCase))
        {
            rootSegment = sanitizedTarget[..^typedTargetSuffix.Length];
        }
        else if (packageSegment == "service"
            && sanitizedTarget.EndsWith("-backend", StringComparison.OrdinalIgnoreCase))
        {
            rootSegment = sanitizedTarget[..^"-backend".Length];
            packageSegment = "backend";
        }

        return $"{rootSegment}/{packageSegment}/{SanitizePathSegment(version)}";
    }

    private static string BuildRelativePath(
        ArtifactCompatibilitySlot compatibility,
        string targetName,
        string packageType,
        string version)
    {
        if (string.IsNullOrWhiteSpace(compatibility.RelativePathTemplate))
        {
            return BuildDefaultRelativePath(targetName, packageType, version);
        }

        return compatibility.RelativePathTemplate.Trim()
            .Replace("{moduleKey}", SanitizePathSegment(compatibility.ModuleKey), StringComparison.OrdinalIgnoreCase)
            .Replace("{appKey}", SanitizePathSegment(compatibility.AppKey), StringComparison.OrdinalIgnoreCase)
            .Replace("{targetName}", SanitizePathSegment(targetName), StringComparison.OrdinalIgnoreCase)
            .Replace("{packageType}", GetPackagePathSegment(packageType), StringComparison.OrdinalIgnoreCase)
            .Replace("{version}", SanitizePathSegment(version), StringComparison.OrdinalIgnoreCase);
    }

    private static string BuildArtifactSlotKey(FilenameMetadata artifact)
        => string.Join('\u001f', artifact.ModuleKey, artifact.AppKey, artifact.PackageType, artifact.TargetName);

    private static string BuildArtifactActivationKey(FilenameMetadata artifact)
        => string.Join('\u001f', BuildArtifactSlotKey(artifact), artifact.Version);

    private static string GetPackagePathSegment(string packageType)
        => packageType.Trim().ToLowerInvariant() switch
        {
            "web-app" => "web",
            "service-app" => "service",
            "host-agent" => "hostagent",
            "worker-host" => "host",
            "worker" => "worker",
            "worker-plugin" => "worker",
            "channel-type" => "channel-type",
            var value => SanitizePathSegment(value)
        };

    // R8-P2-16..23: delegates to the shared implementation, which also strips
    // separators and '..' segments this copy let through.
    private static string SanitizePathSegment(string value)
        => OmpArtifactNaming.SanitizePathSegment(value);

    private static string ResolveUnderRoot(string rootPath, string relativePath)
    {
        if (Path.IsPathRooted(relativePath))
        {
            throw new InvalidOperationException("Expected a relative artifact path.");
        }

        var fullRoot = Path.GetFullPath(rootPath);
        var fullPath = Path.GetFullPath(Path.Join(fullRoot, relativePath));
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        var normalizedRoot = Path.EndsInDirectorySeparator(fullRoot)
            ? fullRoot
            : fullRoot + Path.DirectorySeparatorChar;

        if (!fullPath.StartsWith(normalizedRoot, comparison))
        {
            throw new InvalidOperationException("The artifact path escapes the configured artifact store root.");
        }

        return fullPath;
    }

    private static void TrySetArchivedTimestamp(string path)
    {
        try
        {
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
        }
        catch (IOException)
        {
            // Best effort: a stale timestamp only affects when retention prunes.
        }
        catch (UnauthorizedAccessException)
        {
            // Same reasoning as the IOException above: the touch is advisory. The sibling
            // clause carried the explanation and this one was left bare, which reads like a
            // forgotten block rather than a deliberate one (cs/empty-catch-block).
        }
    }

    /// <summary>
    /// True when the import folder now holds another file under the name than the one that was
    /// copied to staging. The exclusive handle is released before the import starts, so a new
    /// package can take the name while the staged copy is being imported.
    /// </summary>
    private bool WasReplacedDuringImport(string importPath)
    {
        if (!_importObservations.TryGetValue(importPath, out var observation))
        {
            return false;
        }

        var info = new FileInfo(importPath);
        return info.Exists
            && (info.Length != observation.Length || info.LastWriteTimeUtc != observation.LastWriteUtc);
    }

    /// <summary>
    /// Archives the imported package. When the file in the import folder was replaced in the
    /// meantime, the staged copy is archived and the new file stays for the next cycle.
    /// Returns the archive destination when the package was archived, or null when the
    /// file could not be moved (it stays in place for the next cycle).
    /// </summary>
    private string? MoveImportFile(string importPath, string stagedPath, string destinationRoot, string? errorMessage)
    {
        try
        {
            // Re-check here as well as at cycle start: the archive roots live in the writable
            // import folder, so a junction can appear between the two points (R8-P2-2).
            EnsureNotReparsePoint(destinationRoot, "HostAgent import archive");
            Directory.CreateDirectory(destinationRoot);
            var destination = ImportFileArchiveDestination.CreateUniquePath(
                destinationRoot,
                importPath,
                DateTime.UtcNow);

            var archiveSource = importPath;
            if (WasReplacedDuringImport(importPath))
            {
                archiveSource = stagedPath;
                _logger.LogWarning(
                    "The HostAgent import file was replaced while the previous file with the same name was being imported. The imported copy is archived and the new file is imported in a later cycle. File={ImportPath}",
                    importPath);
            }

            if (File.Exists(archiveSource))
            {
                MoveFile(archiveSource, destination);

                // Stamp the archive with the time it was ARCHIVED. File.Move and
                // File.Copy both preserve the source's last-write time, so a package
                // whose zip mtime was already older than ProcessedRetentionDays (a
                // rollback, or a re-import from a release archive) was deleted by the
                // retention sweep on the very next import cycle -- minutes after
                // landing in processed/ or failed/, destroying the artifact an
                // operator needed to inspect (R6-D6). Retention measures age since
                // archiving, so that is what the timestamp must reflect.
                TrySetArchivedTimestamp(destination);
            }

            if (!string.IsNullOrWhiteSpace(errorMessage))
            {
                File.WriteAllText(
                    destination + ".error.txt",
                    errorMessage.Trim(),
                    new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            }

            return destination;
        }
        catch (IOException ex)
        {
            _logger.LogWarning(ex, "HostAgent could not move import file to archive (file in use). It will remain in place and be retried on the next import cycle. File={ImportPath}, DestinationRoot={DestinationRoot}", importPath, destinationRoot);
            return null;
        }
        catch (UnauthorizedAccessException ex)
        {
            _logger.LogWarning(ex, "HostAgent could not move import file to archive (access denied). It will remain in place and be retried on the next import cycle; if this persists, verify NTFS permissions on the archive directory. File={ImportPath}, DestinationRoot={DestinationRoot}", importPath, destinationRoot);
            return null;
        }
    }

    private static bool IsExpectedImportFailure(Exception exception)
        => exception is InvalidOperationException
            or InvalidDataException
            or JsonException
            or IOException
            or SqlException
            or UnauthorizedAccessException;

    private static bool IsArtifactCompatibilityFailure(Exception exception)
        => exception is InvalidOperationException
            && IsArtifactCompatibilityMessage(exception.Message);

    /// <summary>
    /// True only for artifacts this installation was never meant to receive, which are
    /// genuinely skippable.
    /// </summary>
    /// <remarks>
    /// These two rejections used to be treated alike. They are not the same thing:
    /// "does not allow artifacts" means no slot matches the appKey/packageType/targetName,
    /// which is the normal outcome for a universal package carrying artifacts for modules
    /// this host does not have. "not compatible with module definition" means the slot
    /// exists but the version falls outside its min/max range -- the exact lockstep failure
    /// the version validators exist to prevent. Counting the latter as Skipped kept
    /// FailedCount at zero, so R7-G1's routing sent the package to processed\ and
    /// --wait-for-import reported a successful deploy for an installation still running the
    /// old binaries (R7-G3). Note that ValidateModuleDefinitionRequirement's
    /// "requires module definition ... or later" already fell through to Failed, which is
    /// what made the asymmetry visible.
    /// </remarks>
    private static bool IsArtifactCompatibilityMessage(string? message)
        => !string.IsNullOrWhiteSpace(message)
            && message.Contains("does not allow artifacts", StringComparison.OrdinalIgnoreCase);

    private static void MoveDirectory(string source, string destination)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        if (HaveSameRoot(source, destination))
        {
            Directory.Move(source, destination);
            return;
        }

        try
        {
            CopyDirectory(source, destination);
            Directory.Delete(source, recursive: true);
        }
        catch
        {
            TryDelete(destination);
            throw;
        }
    }

    private static void MoveFile(string source, string destination)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        if (HaveSameRoot(source, destination))
        {
            File.Move(source, destination, overwrite: false);
            return;
        }

        File.Copy(source, destination, overwrite: false);
        File.Delete(source);
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var relativeDirectory in Directory
            .EnumerateDirectories(source, "*", OmpReparsePointGuard.RecursiveNoFollow)
            .Select(directory => Path.GetRelativePath(source, directory)))
        {
            Directory.CreateDirectory(Path.Join(destination, relativeDirectory));
        }

        foreach (var relativeFile in Directory
            .EnumerateFiles(source, "*", OmpReparsePointGuard.RecursiveNoFollow)
            .Select(file => Path.GetRelativePath(source, file)))
        {
            var targetFile = Path.Join(destination, relativeFile);
            Directory.CreateDirectory(Path.GetDirectoryName(targetFile)!);
            File.Copy(Path.Join(source, relativeFile), targetFile, overwrite: false);
        }
    }

    private static bool HaveSameRoot(string first, string second)
    {
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        return string.Equals(
            Path.GetPathRoot(Path.GetFullPath(first)),
            Path.GetPathRoot(Path.GetFullPath(second)),
            comparison);
    }

    private static void TryDelete(string path) => TryDeleteCore(path);

    /// <summary>
    /// Removes this import's own scratch copy and staging tree (the per-file
    /// .hostagent-import-staging entries, including every .artifact-staging extraction below
    /// them). The paths are generated by this service, so nothing deployed is ever a candidate.
    /// </summary>
    /// <remarks>
    /// Failures used to be swallowed without a trace, so a staging tree held by a scanner or
    /// an ACL problem grew the artifact store silently. One warning per path, at most two per
    /// imported file and therefore bounded by MaxFilesPerCycle; the aged-entry sweep retries.
    /// </remarks>
    internal bool TryDeleteImportScratch(string path)
    {
        var failure = TryDeleteCore(path);
        if (failure is null)
        {
            return true;
        }

        _logger.LogWarning(
            failure,
            "HostAgent import could not remove its staging path; the aged-entry sweep will retry it. Path={Path}, ErrorType={ErrorType}, HResult={HResult}",
            path,
            failure.GetType().Name,
            failure.HResult);
        return false;
    }

    private static Exception? TryDeleteCore(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
            else if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }

            return null;
        }
        catch (IOException ex)
        {
            return ex;
        }
        catch (UnauthorizedAccessException ex)
        {
            return ex;
        }
    }

    private static string GetJsonStringProperty(JsonNode node, string propertyName)
    {
        if (node is not JsonObject obj
            || !obj.TryGetPropertyValue(propertyName, out var value)
            || value is null)
        {
            return string.Empty;
        }

        return value is JsonValue jsonValue && jsonValue.TryGetValue<string>(out var text)
            ? text.Trim()
            : string.Empty;
    }

    private static int GetJsonIntProperty(JsonNode node, string propertyName, int defaultValue)
    {
        if (node is not JsonObject obj
            || !obj.TryGetPropertyValue(propertyName, out var value)
            || value is not JsonValue jsonValue)
        {
            return defaultValue;
        }

        if (jsonValue.TryGetValue<int>(out var number))
        {
            return number;
        }

        return jsonValue.TryGetValue<string>(out var text)
            && int.TryParse(text, out var parsed)
            ? parsed
            : defaultValue;
    }

    private static string? NullIfWhiteSpace(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? Truncate(string? value, int maxLength)
    {
        var text = value?.Trim();
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        return text.Length <= maxLength ? text : text[..maxLength];
    }

    private static string AppendWarning(string current, string next)
        => string.IsNullOrWhiteSpace(current) ? next : current + " " + next;

    /// <summary>
    /// The version-conflict message. Naming the existing and incoming hashes makes
    /// the claim verifiable: when this text appears, the content really did change
    /// under an already-imported version, and the only correct fix is a version bump.
    /// </summary>
    internal static string BuildMissingAppMessage(string moduleKey, string appKey)
        => $"No enabled app was found for module '{moduleKey}' and app '{appKey}'.";

    internal static string BuildArtifactStoreFileConflictMessage(string relativePath)
        => $"The target artifact path already exists as a file below the artifact store: {relativePath}.";

    internal static string BuildArtifactStoreContentMismatchMessage(
        string appKey,
        string version,
        string packageType,
        string targetName,
        string relativePath,
        string existingSha256,
        string incomingSha256)
        => $"The target artifact path already exists with different content. " +
           $"Artifact: {appKey} {version} ({packageType}, {targetName}). " +
           $"Path: {relativePath}. " +
           $"Existing SHA-256: {existingSha256}. Incoming SHA-256: {incomingSha256}. " +
           $"Bump the component version, rebuild the universal package, and re-import.";

    internal static string BuildIdenticalContentDuplicateMessage(
        string appKey,
        string version,
        string packageType)
        => $"An artifact with identical extracted content already exists: {appKey} {version} ({packageType}).";

    internal static string BuildVersionConflictMessage(
        string appKey,
        string version,
        string packageType,
        string? targetName,
        string? existingSha256,
        string incomingSha256)
        => $"{VersionConflictMessagePrefix}. " +
           $"Artifact: {appKey} {version} ({packageType}, {targetName}). " +
           $"Existing SHA-256: {(string.IsNullOrWhiteSpace(existingSha256) ? "<none stored>" : existingSha256)}. " +
           $"Incoming SHA-256: {incomingSha256}. " +
           "Bump the component version, rebuild the universal package, and re-import.";

    /// <summary>
    /// The package-level summary separates the three outcomes so an unchanged
    /// rebuild (imported + identical skips) never reads as a failure, and a real
    /// version conflict is visible as its own count.
    /// </summary>
    internal static string BuildPackageImportSummary(UniversalHostAgentImportResult result)
    {
        var otherFailures = result.FailedCount - result.ConflictCount;
        var summary = $"{result.Items.Count} items: {result.ImportedCount} imported, " +
                      $"{result.SkippedIdenticalCount} skipped (identical), " +
                      $"{result.ConflictCount} conflict(s)";
        return otherFailures > 0 ? $"{summary}, {otherFailures} other failure(s)." : $"{summary}.";
    }

    private static ArtifactPackageExtractionLimits BuildArtifactExtractionLimits(
        HostAgentArtifactZipImportSettings importSettings)
        => new(
            importSettings.MaxArtifactPackageTotalUncompressedBytes,
            importSettings.MaxArtifactPackageEntryUncompressedBytes);

    private static ArtifactPackageExtractionLimits BuildUniversalExtractionLimits(
        HostAgentArtifactZipImportSettings importSettings)
        => new(
            importSettings.MaxUniversalPackageTotalUncompressedBytes,
            importSettings.MaxUniversalPackageEntryUncompressedBytes);

    internal sealed record UniversalHostAgentImportResult(
        string? PackageKey,
        string? PackageVersion,
        IReadOnlyList<UniversalHostAgentImportItemResult> Items)
    {
        public int ImportedCount => Items.Count(static item =>
            item.Status is "Applied" or "Stored" or "Imported" or "Replaced" or "Updated");

        public int SkippedCount => Items.Count(static item => item.Status == "Skipped");

        public int SkippedIdenticalCount => Items.Count(static item => item.IsIdenticalSkip);

        public int FailedCount => Items.Count(static item => item.Status == "Failed");

        public int ConflictCount => Items.Count(static item => item.IsVersionConflict);

        public int SkippedInvalidWidgetCount => Items.Sum(static item => item.SkippedInvalidWidgetCount);
    }

    internal sealed record UniversalHostAgentImportItemResult(
        string Kind,
        string Path,
        string Status,
        string? Message)
    {
        /// <summary>True when the item was skipped because the same identity and
        /// content already exists -- a normal rebuild outcome, never a failure.</summary>
        public bool IsIdenticalSkip { get; init; }

        /// <summary>True when the item failed because the content changed under an
        /// already-imported version (<see cref="ArtifactVersionConflictException"/>).</summary>
        public bool IsVersionConflict { get; init; }

        /// <summary>Number of dashboard widgets in this item that were skipped as invalid
        /// while their valid siblings were imported.</summary>
        public int SkippedInvalidWidgetCount { get; init; }
    }

    internal sealed record ModulePackageArtifactPlan(
        string Path,
        FilenameMetadata? Metadata,
        string? SkipMessage,
        string? FailureMessage);

    internal sealed record FilenameMetadata(
        string ModuleKey,
        string AppKey,
        string PackageType,
        string TargetName,
        string Version);
}

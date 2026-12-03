// File: OpenModulePlatform.WorkerManager.WindowsService/Services/BrokenWorkerCatalogRowLogThrottle.cs
using Microsoft.Extensions.Logging;
using OpenModulePlatform.WorkerManager.WindowsService.Models;

namespace OpenModulePlatform.WorkerManager.WindowsService.Services;

/// <summary>
/// Rate-limits the "Skipping a broken worker catalog row" ERROR for
/// <see cref="OmpDatabaseWorkerInstanceCatalog"/>: the refusal itself stays, only
/// the logging is throttled. One ERROR per (WorkerInstanceId, problem) episode,
/// an hourly repeat carrying the suppressed count while the problem is unchanged,
/// and one INFO when a previously broken row recovers or disappears.
/// In-memory per catalog instance; entries are removed on recovery or
/// disappearance so the state stays bounded. All state changes are locked: the
/// catalog reconciles on a single cycle, the lock keeps that assumption explicit.
/// Time comes from the injected <see cref="TimeProvider"/>
/// (<see cref="TimeProvider.System"/> by default), never from a static clock.
/// </summary>
public sealed class BrokenWorkerCatalogRowLogThrottle
{
    public static readonly TimeSpan RepeatInterval = TimeSpan.FromHours(1);

    private readonly TimeProvider _clock;
    private readonly object _sync = new();
    private readonly Dictionary<Guid, BrokenRowEntry> _entries = new();

    private sealed class BrokenRowEntry
    {
        public string Problem = string.Empty;
        public DateTimeOffset LastEmittedUtc;
        public int SuppressedSinceLastEmit;
    }

    public BrokenWorkerCatalogRowLogThrottle(TimeProvider? timeProvider = null)
    {
        _clock = timeProvider ?? TimeProvider.System;
    }

    internal int TrackedRowCount
    {
        get
        {
            lock (_sync)
            {
                return _entries.Count;
            }
        }
    }

    /// <summary>
    /// Records one sighting of a broken row during a reconciliation pass and
    /// emits the ERROR when this sighting starts an episode (first sighting or
    /// changed problem text) or ends an hour of identical suppression.
    /// </summary>
    public void ReportBrokenRow(
        ILogger logger,
        WorkerCatalogRow row,
        string problem,
        string hostKey,
        string runtimeKind)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(row);
        ArgumentNullException.ThrowIfNull(problem);

        var now = _clock.GetUtcNow();
        int suppressed;

        lock (_sync)
        {
            if (!_entries.TryGetValue(row.WorkerInstanceId, out var entry))
            {
                _entries[row.WorkerInstanceId] = new BrokenRowEntry
                {
                    Problem = problem,
                    LastEmittedUtc = now,
                    SuppressedSinceLastEmit = 0
                };
                suppressed = 0;
            }
            else if (!string.Equals(entry.Problem, problem, StringComparison.Ordinal))
            {
                entry.Problem = problem;
                entry.LastEmittedUtc = now;
                entry.SuppressedSinceLastEmit = 0;
                suppressed = 0;
            }
            else if (now - entry.LastEmittedUtc >= RepeatInterval)
            {
                suppressed = entry.SuppressedSinceLastEmit;
                entry.LastEmittedUtc = now;
                entry.SuppressedSinceLastEmit = 0;
            }
            else
            {
                entry.SuppressedSinceLastEmit++;
                return;
            }
        }

        logger.LogError(
            "Skipping a broken worker catalog row; reconciliation continues for the remaining rows. HostKey={HostKey}, RuntimeKind={RuntimeKind}, AppInstanceId={AppInstanceId}, WorkerInstanceId={WorkerInstanceId}, ArtifactId={ArtifactId}, PackageType={PackageType}, Problem={Problem}, SuppressedOccurrencesSinceLastLog={SuppressedOccurrences}",
            hostKey,
            runtimeKind,
            row.AppInstanceId,
            row.WorkerInstanceId,
            row.ArtifactId,
            row.PackageType,
            problem,
            suppressed);
    }

    /// <summary>
    /// Ends one reconciliation pass. Every tracked row absent from
    /// <paramref name="brokenWorkerInstanceIds"/> is healthy again or gone from
    /// the catalog: it is forgotten and reported once with an INFO line.
    /// </summary>
    public void ReportPassCompleted(ILogger logger, ISet<Guid> brokenWorkerInstanceIds)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(brokenWorkerInstanceIds);

        List<Guid> recovered;
        lock (_sync)
        {
            recovered = _entries.Keys.Where(id => !brokenWorkerInstanceIds.Contains(id)).ToList();
            foreach (var id in recovered)
            {
                _entries.Remove(id);
            }
        }

        foreach (var id in recovered)
        {
            logger.LogInformation(
                "A previously broken worker catalog row is healthy again or has disappeared from the catalog. WorkerInstanceId={WorkerInstanceId}",
                id);
        }
    }
}

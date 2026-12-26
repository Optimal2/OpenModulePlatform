using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenModulePlatform.Artifacts;
using OpenModulePlatform.HostAgent.Runtime.Models;

namespace OpenModulePlatform.HostAgent.Runtime.Services;

public sealed class HostAgentFileMirrorService
{
    /// <summary>
    /// After this many consecutive failures a mirror is reported as an error rather than a
    /// warning, with how long it has been broken.
    /// </summary>
    /// <remarks>
    /// R12-A15. R7-D10 correctly stopped one failing mirror from taking down the rest of the
    /// agent cycle -- but the isolation it introduced is total: a mirror that stops working
    /// produces one Warning per cycle, forever, and nothing else. At a 30-second cycle that is
    /// 2 880 identical lines a day, which is indistinguishable from noise and appears on no
    /// status surface. Isolating a failure is not the same as reporting it. Three cycles is
    /// short enough to catch a real outage quickly and long enough to ride out the transient
    /// UNC blip that motivated the isolation in the first place.
    /// </remarks>
    private const int ConsecutiveFailuresBeforeError = 3;

    private readonly IOptionsMonitor<HostAgentSettings> _settings;
    private readonly ILogger<HostAgentFileMirrorService> _logger;

    /// <summary>Consecutive failure count and first-failure time, per mirror.</summary>
    private readonly ConcurrentDictionary<string, (int Count, DateTimeOffset FirstUtc)> _failures = new(StringComparer.OrdinalIgnoreCase);

    public HostAgentFileMirrorService(
        IOptionsMonitor<HostAgentSettings> settings,
        ILogger<HostAgentFileMirrorService> logger)
    {
        _settings = settings;
        _logger = logger;
    }

    private void RecordFailure(string key, string sourcePath, string targetPath, string reason, Exception? ex)
    {
        var now = DateTimeOffset.UtcNow;
        var state = _failures.AddOrUpdate(
            key,
            _ => (1, now),
            (_, existing) => (existing.Count + 1, existing.FirstUtc));

        var brokenFor = now - state.FirstUtc;

        if (state.Count >= ConsecutiveFailuresBeforeError)
        {
            _logger.LogError(
                ex,
                "Configured file mirror has failed {FailureCount} consecutive cycles over {BrokenForMinutes:F0} minutes and is still not mirroring. {Reason} SourcePath={SourcePath}, TargetPath={TargetPath}",
                state.Count,
                brokenFor.TotalMinutes,
                reason,
                sourcePath,
                targetPath);
        }
        else
        {
            _logger.LogWarning(
                ex,
                "Configured file mirror failed and was skipped this cycle ({FailureCount} in a row). {Reason} SourcePath={SourcePath}, TargetPath={TargetPath}",
                state.Count,
                reason,
                sourcePath,
                targetPath);
        }
    }

    private void RecordSuccess(string key, string sourcePath, string targetPath)
    {
        // A mirror that starts working again must say so. Without this the only trace of a
        // resolved outage is the absence of further errors, which is not something an
        // operator can search for.
        if (_failures.TryRemove(key, out var previous))
        {
            _logger.LogInformation(
                "Configured file mirror recovered after {FailureCount} failed cycles. SourcePath={SourcePath}, TargetPath={TargetPath}",
                previous.Count,
                sourcePath,
                targetPath);
        }
    }

    /// <summary>
    /// Resolves <paramref name="path"/> to the physical location the file system would use,
    /// following every junction or symlink in the ancestor chain. Only existing entries can
    /// be links, so missing trailing segments are carried over unchanged -- a target that
    /// does not exist yet still resolves through the link its parent sits below. Returns
    /// null when the path cannot be resolved; the caller treats that as a per-mirror skip,
    /// never as a reason to throw out of the cycle.
    /// </summary>
    private static string? TryResolvePhysicalPath(string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            var root = Path.GetPathRoot(full);
            if (string.IsNullOrEmpty(root))
            {
                return null;
            }

            var resolved = root;
            foreach (var segment in Path.GetRelativePath(root, full).Split(
                Path.DirectorySeparatorChar,
                Path.AltDirectorySeparatorChar,
                StringSplitOptions.RemoveEmptyEntries))
            {
                if (segment == ".")
                {
                    continue;
                }

                var candidate = Path.Join(resolved, segment);
                FileSystemInfo? entry = null;
                if (Directory.Exists(candidate))
                {
                    entry = new DirectoryInfo(candidate);
                }
                else if (File.Exists(candidate))
                {
                    entry = new FileInfo(candidate);
                }

                if (entry is not null)
                {
                    var linkTarget = entry.ResolveLinkTarget(returnFinalTarget: true);
                    if (linkTarget is not null)
                    {
                        // A symlink target may be relative; anchor it at the link itself.
                        resolved = Path.IsPathRooted(linkTarget.FullName)
                            ? linkTarget.FullName
                            : Path.GetFullPath(Path.Join(Path.GetDirectoryName(candidate) ?? resolved, linkTarget.FullName));
                        continue;
                    }
                }

                resolved = candidate;
            }

            return resolved;
        }
        catch (Exception ex) when (ex is ArgumentException
            or NotSupportedException
            or PathTooLongException
            or IOException
            or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public Task MirrorConfiguredFilesAsync(CancellationToken cancellationToken)
    {
        var mirrors = _settings.CurrentValue.FileMirrors
            .Where(static mirror => mirror.IsEnabled)
            .ToArray();

        if (mirrors.Length == 0)
        {
            return Task.CompletedTask;
        }

        // One failing mirror must not take the others with it, and above all must not take
        // down the rest of the cycle. Mirroring runs before host jobs and telemetry, so a
        // source path on a temporarily unreachable UNC share used to stop job processing
        // and resource collection on every single tick -- a file copy nobody was waiting
        // for silently disabling the parts of the agent that report what is going on
        // (R7-D10).
        foreach (var mirror in mirrors)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var sourcePath = Path.GetFullPath(mirror.SourcePath.Trim());
            var targetPath = Path.GetFullPath(mirror.TargetPath.Trim());
            var key = $"{sourcePath}\0{targetPath}";

            try
            {
                if (!Directory.Exists(sourcePath))
                {
                    RecordFailure(key, sourcePath, targetPath, "The source path was not found.", ex: null);
                    continue;
                }

                // Stale-entry deletion in a target that contains the source removes the source
                // itself, and a target below the source is copied into itself on every cycle.
                // Checked here and not at startup: an installation that already has such a
                // mirror must lose that mirror only, not its whole HostAgent.
                //
                // Path.GetFullPath resolves ".." but not junctions or symlinks in ancestor
                // folders, so SourcePath = Link\pages with Link -> Content looks disjoint
                // from TargetPath = Content while the source is physically inside the target
                // (and symmetrically the reverse copies the tree into itself). Resolve both
                // sides to their physical location and check both the configured and the
                // resolved pairs; either nesting finding skips only this mirror. A path that
                // cannot be resolved skips the mirror too -- fail closed for that mirror
                // only -- instead of throwing out of the cycle.
                var resolvedSource = TryResolvePhysicalPath(sourcePath);
                var resolvedTarget = TryResolvePhysicalPath(targetPath);
                if (resolvedSource is null
                    || resolvedTarget is null
                    || OmpPathContainment.IsSameOrChildPath(sourcePath, targetPath)
                    || OmpPathContainment.IsSameOrChildPath(targetPath, sourcePath)
                    || OmpPathContainment.IsSameOrChildPath(resolvedSource, resolvedTarget)
                    || OmpPathContainment.IsSameOrChildPath(resolvedTarget, resolvedSource))
                {
                    RecordFailure(
                        key,
                        sourcePath,
                        targetPath,
                        "The source and target paths must not contain each other. Correct HostAgent:FileMirrors.",
                        ex: null);
                    continue;
                }

                ArtifactDirectoryMirror.MirrorDirectory(
                    sourcePath,
                    targetPath,
                    mirror.ExcludedEntries,
                    cancellationToken,
                    mirror.DeleteStaleTargetEntries);
            }
            // R12-A15, second half. The filter used to list IOException,
            // UnauthorizedAccessException and NotSupportedException. That is a curated
            // allowlist on a boundary whose entire purpose is that nothing gets past it: this
            // catch exists so a file copy cannot stop job processing, telemetry and resource
            // collection for the whole host. A type outside the list -- ArgumentException from
            // a malformed configured path, a Win32Exception from the share, a
            // NullReferenceException in the mirror helper -- defeats that purpose completely.
            // The same reasoning already removed curated lists from
            // PushEventDispatcherHostedService (R3-E4) and HostAgentHostedService (R5-D1).
            // OperationCanceledException stays out: shutdown must still propagate.
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                RecordFailure(key, sourcePath, targetPath, "The mirror threw.", ex);
                continue;
            }

            RecordSuccess(key, sourcePath, targetPath);

            _logger.LogInformation(
                "Mirrored configured files. SourcePath={SourcePath}, TargetPath={TargetPath}",
                sourcePath,
                targetPath);
        }

        return Task.CompletedTask;
    }
}

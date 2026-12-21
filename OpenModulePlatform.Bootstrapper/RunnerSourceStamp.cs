// File: OpenModulePlatform.Bootstrapper/RunnerSourceStamp.cs
using System.ComponentModel;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using OpenModulePlatform.Installation;
using static OpenModulePlatform.Installation.InstallationEngine;

namespace OpenModulePlatform.Bootstrapper;

/// <summary>
/// Outcome of comparing the installer runner with the OpenModulePlatform sources it was built from.
/// </summary>
/// <param name="Refuse">True when the refresh must not run with this runner.</param>
/// <param name="Message">One line that says what was compared, or why nothing was.</param>
internal sealed record RunnerFreshness(bool Refuse, string Message);

/// <summary>
/// Git state of the source clone next to the runner, used to explain a mismatch.
/// </summary>
/// <param name="LocalCommit">Short HEAD commit of the clone, or null when it could not be read.</param>
/// <param name="BehindOrigin">True when the clone is behind its upstream/origin ref, false when it is not, null when unknown.</param>
/// <param name="BehindBy">Number of commits the clone is behind origin when measured, otherwise 0.</param>
/// <param name="IsDetachedHead">True when HEAD is detached (git rev-parse --abbrev-ref HEAD returns HEAD).</param>
/// <param name="HasTrackingBranch">True when an upstream tracking branch (@{u}) resolved. Without one, the behind/ahead counts are a fallback comparison with ComparedRef.</param>
/// <param name="AheadBy">Number of commits the clone is ahead of the compared ref when measured, otherwise 0.</param>
/// <param name="HasLocalChanges">True when git status --porcelain reports working-tree changes.</param>
/// <param name="ComparedRef">The ref the behind/ahead counts were measured against: the tracking branch, or origin/main as a fallback.</param>
internal sealed record RunnerSourceGitState(
    string? LocalCommit,
    bool? BehindOrigin,
    int BehindBy = 0,
    bool IsDetachedHead = false,
    bool HasTrackingBranch = true,
    int AheadBy = 0,
    bool HasLocalChanges = false,
    string ComparedRef = "origin/main");

/// <summary>
/// Detects an installer runner that was not built from the OpenModulePlatform sources next to it.
/// </summary>
/// <remarks>
/// The package root carries a tracked OpenModulePlatform.Bootstrapper.exe that is only replaced
/// by scripts/deployment/update-installer-runner-only.ps1. Nothing used to notice when that
/// runner fell behind the sources. Measured 2026-11-27: a runner built 2026-10-20 still hashed
/// artifact directories with case-insensitive path ordering, while the host agent had switched
/// to ordinal ordering on 2026-11-21. The pre-stage gate therefore reported 27 byte-identical
/// artifacts as "changed under the same version" and refused to stage them.
///
/// The update script asks the new runner to write a stamp of the sources it was built from
/// (--write-runner-source-stamp). A refresh run by the runner in the package root compares that
/// stamp with the current sources and refuses on a mismatch or a missing stamp. The stamp is the
/// scoped source stamp of the runner's own project closure, so commits that do not touch the
/// installer do not make the runner stale.
/// </remarks>
internal static class RunnerSourceStamp
{
    internal const string StampFileSuffix = ".source-stamp.json";

    private const int FormatVersion = 1;

    internal static string GetStampPath(string runnerPath) => runnerPath + StampFileSuffix;

    internal static string GetRunnerProjectPath(string repositoryRoot)
        => Path.Join(repositoryRoot, "OpenModulePlatform.Bootstrapper", "OpenModulePlatform.Bootstrapper.csproj");

    /// <summary>The configured source root that holds the runner's own project, or null.</summary>
    internal static string? FindRepositoryRoot(IEnumerable<string> sourceRoots)
        => sourceRoots.FirstOrDefault(root =>
            !string.IsNullOrWhiteSpace(root) && File.Exists(GetRunnerProjectPath(root)));

    /// <summary>The stamp of the runner sources under <paramref name="repositoryRoot"/>, or null.</summary>
    internal static string? Compute(string repositoryRoot)
    {
        var root = Path.GetFullPath(repositoryRoot);
        var project = GetRunnerProjectPath(root);
        return File.Exists(project)
            ? Program.ComputeRunnerScopedSourceStamp(root, project)
            : null;
    }

    /// <summary>Writes the stamp of <paramref name="repositoryRoot"/> next to <paramref name="runnerPath"/>.</summary>
    internal static string Write(string runnerPath, string repositoryRoot)
    {
        var stamp = Compute(repositoryRoot)
            ?? throw new InvalidOperationException(
                $"Could not compute the runner source stamp: {GetRunnerProjectPath(repositoryRoot)} is missing or its project closure could not be resolved.");
        var document = new JsonObject
        {
            ["formatVersion"] = FormatVersion,
            ["sourceStamp"] = stamp,
            ["createdUtc"] = DateTimeOffset.UtcNow.ToString("O")
        };
        File.WriteAllText(
            GetStampPath(runnerPath),
            document.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + Environment.NewLine,
            new UTF8Encoding(false));
        return stamp;
    }

    /// <summary>
    /// Updates the OpenModulePlatform source repository (unless --skip-refresh) and then
    /// evaluates the runner against the sources. A package-root runner that was built from
    /// newer sources than a clone that is behind origin must not refuse the very refresh
    /// that would bring the clone up to date, so the locked fast-forward step runs first.
    /// A failed update is never treated as approval: the runner cannot be verified against
    /// origin and the refresh is refused.
    /// </summary>
    /// <param name="updateSourceRepository">Runs the existing locked source update step; returns 0 on success.</param>
    /// <param name="report">Receives progress lines without a prefix.</param>
    internal static RunnerFreshness RefreshSourcesAndEvaluate(
        string? runnerPath,
        string payloadRoot,
        string? repositoryRoot,
        bool skipRefresh,
        Func<string, int> updateSourceRepository,
        Action<string> report,
        Func<string, RunnerSourceGitState>? probeGitState = null)
    {
        if (!IsCheckedPackageRootRunner(runnerPath, payloadRoot, repositoryRoot))
        {
            return Evaluate(runnerPath, payloadRoot, repositoryRoot, probeGitState);
        }

        if (skipRefresh)
        {
            report("Runner source check: --skip-refresh was given, so the source repository is not updated and the runner is compared with the clone as it is.");
            return Evaluate(runnerPath, payloadRoot, repositoryRoot, probeGitState, skippedRefresh: true);
        }

        report($"Runner source check: updating the OpenModulePlatform source repository {repositoryRoot} before comparing the runner.");
        int updateResult;
        try
        {
            updateResult = updateSourceRepository(repositoryRoot!);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or TimeoutException or Win32Exception)
        {
            return new RunnerFreshness(true, $"Runner source check: the source repository {repositoryRoot} could not be updated ({ex.Message}), so the runner cannot be verified against origin. The refresh was not run and the universal package was not created.");
        }

        if (updateResult != 0)
        {
            // A failed fetch or lock wait leaves the clone at whatever it had. Even a stamp
            // that matches that stale clone proves nothing about origin, so never approve.
            return new RunnerFreshness(true, $"Runner source check: the source repository {repositoryRoot} could not be updated, so the runner cannot be verified against origin. The refresh was not run and the universal package was not created.");
        }

        return Evaluate(runnerPath, payloadRoot, repositoryRoot, probeGitState);
    }

    private static bool IsCheckedPackageRootRunner(string? runnerPath, string payloadRoot, string? repositoryRoot)
    {
        if (string.IsNullOrWhiteSpace(runnerPath) || string.IsNullOrWhiteSpace(repositoryRoot))
        {
            return false;
        }

        var runnerDirectory = Path.GetDirectoryName(Path.GetFullPath(runnerPath));
        return string.Equals(
            Path.TrimEndingDirectorySeparator(runnerDirectory ?? string.Empty),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(payloadRoot)),
            StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Compares the runner with the sources. Only the runner in the package root is checked:
    /// that is the tracked copy that falls behind. A runner started from a build output directory
    /// is the source itself.
    /// </summary>
    internal static RunnerFreshness Evaluate(
        string? runnerPath,
        string payloadRoot,
        string? repositoryRoot,
        Func<string, RunnerSourceGitState>? probeGitState = null,
        bool skippedRefresh = false)
    {
        if (string.IsNullOrWhiteSpace(runnerPath) || string.IsNullOrWhiteSpace(repositoryRoot))
        {
            return new RunnerFreshness(false, "Runner source check: skipped, no OpenModulePlatform source root is configured.");
        }

        if (!IsCheckedPackageRootRunner(runnerPath, payloadRoot, repositoryRoot))
        {
            return new RunnerFreshness(false, "Runner source check: skipped, this runner is not the package-root copy.");
        }

        var expected = Compute(repositoryRoot);
        if (expected is null)
        {
            // Absence of a measurement must never read as a passing measurement.
            return new RunnerFreshness(true, $"Runner source check: could not compute the source stamp of {GetRunnerProjectPath(repositoryRoot)}.{UpdateHint(runnerPath, repositoryRoot)}");
        }

        var stampPath = GetStampPath(runnerPath);
        string? recorded;
        try
        {
            recorded = File.Exists(stampPath)
                ? JsonNode.Parse(File.ReadAllText(stampPath, Encoding.UTF8))?["sourceStamp"]?.GetValue<string>()
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or FormatException)
        {
            recorded = null;
        }

        if (string.IsNullOrWhiteSpace(recorded))
        {
            return new RunnerFreshness(true, $"Runner source check: {stampPath} is missing or unreadable, so the runner cannot show which sources it was built from.{UpdateHint(runnerPath, repositoryRoot)}");
        }

        if (string.Equals(recorded.Trim(), expected, StringComparison.OrdinalIgnoreCase))
        {
            return new RunnerFreshness(false, "Runner source check: the runner matches the installer sources.");
        }

        var state = (probeGitState ?? ProbeGitState)(repositoryRoot);
        return new RunnerFreshness(true, MismatchMessage(runnerPath, repositoryRoot, state, skippedRefresh));
    }

    /// <summary>
    /// Explains a real mismatch without claiming a direction the unequal hashes do not
    /// carry: names the local commit, says whether the clone is behind origin, and points
    /// at the next step. A plain pull is only suggested for a behind clone with a tracking
    /// branch on a normal (non-detached) checkout after origin was fetched.
    /// </summary>
    private static string MismatchMessage(string runnerPath, string repositoryRoot, RunnerSourceGitState state, bool skippedRefresh = false)
    {
        var message = new StringBuilder();
        message.Append("Runner source check: the runner and the installer sources at ")
            .Append(repositoryRoot)
            .Append(" differ, so the runner was not built from these sources; its artifact hashing and gates can disagree with the host agent. Local commit: ")
            .Append(string.IsNullOrWhiteSpace(state.LocalCommit) ? "unknown" : state.LocalCommit)
            .Append('.');

        if (skippedRefresh && state.BehindOrigin is not null)
        {
            message.Append(" Origin was not fetched because --skip-refresh was given, so the behind answer below is as of the last fetch.");
        }
        else if (skippedRefresh)
        {
            message.Append(" Origin was not fetched because --skip-refresh was given, so the freshness of the clone could not be re-checked.");
        }

        if (state.BehindOrigin == true)
        {
            message.Append(" The clone is behind ")
                .Append(state.HasTrackingBranch ? "origin" : state.ComparedRef);
            if (state.BehindBy > 0)
            {
                message.Append(" by ").Append(state.BehindBy).Append(state.BehindBy == 1 ? " commit" : " commits");
            }

            message.Append('.');
            AppendNoPullExplanation(message, state);
            AppendLocalAheadOrChanges(message, state);
            if (state.AheadBy > 0 || state.HasLocalChanges)
            {
                message.Append(" The clone also has local commits or changes that must be integrated first: a pull will merge or rebase local commits, and uncommitted changes must be committed or set aside first.");
            }

            if (skippedRefresh)
            {
                message.Append(" Run again without --skip-refresh to fetch origin and update the sources, then retry.");
            }
            else if (state.HasTrackingBranch && !state.IsDetachedHead && state.AheadBy == 0 && !state.HasLocalChanges)
            {
                message.Append(" Run \"git pull\" in ")
                    .Append(repositoryRoot)
                    .Append(" to update the sources, then retry.");
                return message.ToString();
            }

            message.Append(UpdateHint(runnerPath, repositoryRoot));
            return message.ToString();
        }

        if (state.BehindOrigin == false)
        {
            message.Append(" The clone is not behind ")
                .Append(state.HasTrackingBranch ? "origin" : state.ComparedRef)
                .Append('.');
        }
        else
        {
            message.Append(" Whether the clone is behind origin could not be determined, so the comparison with ")
                .Append(state.ComparedRef)
                .Append(" could not be made.");
        }

        AppendNoPullExplanation(message, state);
        AppendLocalAheadOrChanges(message, state);
        if (skippedRefresh)
        {
            message.Append(" Run again without --skip-refresh to fetch origin and re-check before rebuilding the runner.");
        }

        message.Append(UpdateHint(runnerPath, repositoryRoot));
        return message.ToString();
    }

    /// <summary>
    /// Names why a plain pull is not the answer: no tracking branch, or a detached HEAD.
    /// Never names the pull command itself, so the behind-with-tracking-branch message
    /// stays the only one that suggests it.
    /// </summary>
    private static void AppendNoPullExplanation(StringBuilder message, RunnerSourceGitState state)
    {
        if (!state.HasTrackingBranch)
        {
            if (state.BehindOrigin is null)
            {
                message.Append(" The clone has no tracking branch, so the comparison with ")
                    .Append(state.ComparedRef)
                    .Append(" could not be made and it cannot be updated in place;");
            }
            else
            {
                message.Append(" The clone has no tracking branch, so it was compared with ")
                    .Append(state.ComparedRef)
                    .Append(" and cannot be updated in place;");
            }

            message.Append(state.IsDetachedHead
                ? " it is in detached HEAD: check out a branch that tracks origin first."
                : " attach an upstream branch or update the sources explicitly first.");
        }
        else if (state.IsDetachedHead)
        {
            message.Append(" The clone is in detached HEAD, so it has no branch to update;");
            message.Append(" check out a branch that tracks origin first.");
        }
    }

    /// <summary>
    /// Says what unequal hashes plus local commits or changes do allow: the runner may have
    /// been built from origin, and rebuilding it from this clone would carry the local
    /// commits or changes into the new runner.
    /// </summary>
    private static void AppendLocalAheadOrChanges(StringBuilder message, RunnerSourceGitState state)
    {
        if (state.AheadBy > 0)
        {
            message.Append(" The clone is ahead of ")
                .Append(state.HasTrackingBranch ? "origin" : state.ComparedRef)
                .Append(" by ")
                .Append(state.AheadBy)
                .Append(state.AheadBy == 1 ? " commit." : " commits.");
        }

        if (state.HasLocalChanges)
        {
            message.Append(" The clone has local changes in the working tree.");
        }

        if (state.AheadBy > 0 || state.HasLocalChanges)
        {
            message.Append(" The runner may have been built from origin, and rebuilding the runner from this clone would include the local commits or changes.");
        }
    }

    /// <summary>Reads the local HEAD commit, the tracking branch (or the origin/main fallback), the behind/ahead counts and whether the working tree has local changes.</summary>
    internal static RunnerSourceGitState ProbeGitState(string repositoryRoot)
    {
        var head = RunGit(repositoryRoot, ["rev-parse", "--short", "HEAD"]);
        var localCommit = head.ExitCode == 0 ? FirstOutputLine(head.StdOut) : null;
        if (string.IsNullOrWhiteSpace(localCommit))
        {
            localCommit = null;
        }

        var branch = RunGit(repositoryRoot, ["rev-parse", "--abbrev-ref", "HEAD"]);
        var isDetachedHead = branch.ExitCode == 0
            && string.Equals(FirstOutputLine(branch.StdOut), "HEAD", StringComparison.Ordinal);

        var upstreamRef = "origin/main";
        var hasTrackingBranch = false;
        var upstream = RunGit(repositoryRoot, ["rev-parse", "--abbrev-ref", "--symbolic-full-name", "@{u}"]);
        if (upstream.ExitCode == 0)
        {
            var name = FirstOutputLine(upstream.StdOut);
            if (!string.IsNullOrWhiteSpace(name))
            {
                upstreamRef = name;
                hasTrackingBranch = true;
            }
        }

        bool? behindOrigin = null;
        var behindCount = 0;
        var behind = RunGit(repositoryRoot, ["rev-list", "--count", $"HEAD..{upstreamRef}"]);
        if (behind.ExitCode == 0
            && int.TryParse(FirstOutputLine(behind.StdOut), out var parsedBehind))
        {
            behindOrigin = parsedBehind > 0;
            behindCount = parsedBehind;
        }

        var aheadCount = 0;
        var ahead = RunGit(repositoryRoot, ["rev-list", "--count", $"{upstreamRef}..HEAD"]);
        if (ahead.ExitCode == 0
            && int.TryParse(FirstOutputLine(ahead.StdOut), out var parsedAhead))
        {
            aheadCount = parsedAhead;
        }

        var status = RunGit(repositoryRoot, ["status", "--porcelain"]);
        var hasLocalChanges = status.ExitCode == 0 && !string.IsNullOrWhiteSpace(status.StdOut);

        return new RunnerSourceGitState(
            localCommit,
            behindOrigin,
            behindCount,
            isDetachedHead,
            hasTrackingBranch,
            aheadCount,
            hasLocalChanges,
            upstreamRef);
    }

    private static ProcessResult RunGit(string repositoryRoot, IReadOnlyList<string> arguments)
    {
        try
        {
            return RunProcess(
                "git",
                ["-C", repositoryRoot, .. arguments],
                throwOnFailure: false,
                workingDirectory: repositoryRoot,
                timeout: TimeSpan.FromSeconds(30));
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            return new ProcessResult(-1, string.Empty, ex.Message);
        }
    }

    private static string FirstOutputLine(string value)
        => value
            .Split([Environment.NewLine, "\n"], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault() ?? string.Empty;

    private static string UpdateHint(string runnerPath, string repositoryRoot)
        => " Update it: powershell -NoProfile -File \""
           + Path.Join(repositoryRoot, "scripts", "deployment", "update-installer-runner-only.ps1")
           + "\" -PackageRoot \"" + Path.GetDirectoryName(Path.GetFullPath(runnerPath)) + "\" -RepositoryRoot \"" + repositoryRoot + "\"";
}

internal static partial class Program
{
    internal static string? ComputeRunnerScopedSourceStamp(string repositoryRoot, string projectFile)
    {
        // This stamp decides whether the runner may build at all, so it always reads the files.
        InstallerForm.ClearScopedSourceFileCaches();
        return InstallerForm.ComputeScopedSourceStateStamp(repositoryRoot, projectFile, includeSourceRoot: false);
    }

    /// <summary>
    /// --write-runner-source-stamp --repository-root &lt;path&gt;: records which installer sources
    /// this runner was built from, next to the runner. Run by update-installer-runner-only.ps1.
    /// </summary>
    private static int RunWriteRunnerSourceStamp(string[] args)
    {
        var index = Array.IndexOf(args, "--repository-root");
        if (args.Length != 3 || index != 1)
        {
            Console.Error.WriteLine("Usage: OpenModulePlatform.Bootstrapper.exe --write-runner-source-stamp --repository-root <OpenModulePlatform repository>");
            return 1;
        }

        var runnerPath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(runnerPath))
        {
            Console.Error.WriteLine("The runner path could not be determined.");
            return 1;
        }

        try
        {
            var stamp = RunnerSourceStamp.Write(runnerPath, args[2]);
            Console.WriteLine($"Runner source stamp {stamp} written to {RunnerSourceStamp.GetStampPath(runnerPath)}.");
            return 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }
}

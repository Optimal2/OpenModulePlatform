namespace OpenModulePlatform.Bootstrapper.Tests;

/// <summary>
/// The package-root runner refuses to refresh when it cannot show that it was built from the
/// installer sources next to it. Measured 2026-11-27: a runner five weeks behind the sources
/// hashed with old path ordering and refused 27 byte-identical artifacts.
/// </summary>
public sealed class RunnerSourceStampTests : IDisposable
{
    private readonly string _root = Path.Join(Path.GetTempPath(), "omp-runner-stamp-tests-" + Guid.NewGuid().ToString("N"));
    private readonly string _repository;
    private readonly string _packageRoot;
    private readonly string _runner;

    public RunnerSourceStampTests()
    {
        _repository = Path.Join(_root, "repo");
        _packageRoot = Path.Join(_root, "package");
        Directory.CreateDirectory(Path.Join(_repository, ".git"));
        Directory.CreateDirectory(Path.Join(_repository, "OpenModulePlatform.Bootstrapper"));
        File.WriteAllText(
            RunnerSourceStamp.GetRunnerProjectPath(_repository),
            "<Project Sdk=\"Microsoft.NET.Sdk\"></Project>");
        File.WriteAllText(Path.Join(_repository, "OpenModulePlatform.Bootstrapper", "Program.cs"), "// v1");
        Directory.CreateDirectory(_packageRoot);
        _runner = Path.Join(_packageRoot, "OpenModulePlatform.Bootstrapper.exe");
        File.WriteAllText(_runner, "runner");
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void AStampWrittenFromTheCurrentSourcesPasses()
    {
        RunnerSourceStamp.Write(_runner, _repository);

        var result = RunnerSourceStamp.Evaluate(_runner, _packageRoot, _repository);

        Assert.False(result.Refuse, result.Message);
    }

    [Fact]
    public void ASourceChangeAfterTheStampRefuses()
    {
        RunnerSourceStamp.Write(_runner, _repository);
        File.WriteAllText(Path.Join(_repository, "OpenModulePlatform.Bootstrapper", "Program.cs"), "// v2");

        var result = RunnerSourceStamp.Evaluate(_runner, _packageRoot, _repository);

        Assert.True(result.Refuse);
        Assert.Contains("update-installer-runner-only.ps1", result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("built from older", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnEqualLengthChangeWithTheSameWriteTimeRefuses()
    {
        var source = Path.Join(_repository, "OpenModulePlatform.Bootstrapper", "Program.cs");
        RunnerSourceStamp.Write(_runner, _repository);
        var written = File.GetLastWriteTimeUtc(source);
        File.WriteAllText(source, "// v2");
        File.SetLastWriteTimeUtc(source, written);

        Assert.True(RunnerSourceStamp.Evaluate(_runner, _packageRoot, _repository).Refuse);
    }

    [Fact]
    public void ASourceFileAddedAfterTheStampRefuses()
    {
        RunnerSourceStamp.Write(_runner, _repository);
        File.WriteAllText(Path.Join(_repository, "OpenModulePlatform.Bootstrapper", "Added.cs"), "// new");

        Assert.True(RunnerSourceStamp.Evaluate(_runner, _packageRoot, _repository).Refuse);
    }

    [Fact]
    public void AMissingStampRefuses()
    {
        var result = RunnerSourceStamp.Evaluate(_runner, _packageRoot, _repository);

        Assert.True(result.Refuse);
        Assert.Contains(RunnerSourceStamp.StampFileSuffix, result.Message, StringComparison.Ordinal);
        Assert.Contains("missing or unreadable", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ARunnerMatchingOriginIsAcceptedAfterTheRefreshUpdatesABehindClone()
    {
        // origin/main has v2 (the runner's stamp); the local clone is still at v1.
        WriteRunnerSources("// v2");
        RunnerSourceStamp.Write(_runner, _repository);
        WriteRunnerSources("// v1");
        var before = RunnerSourceStamp.Evaluate(
            _runner,
            _packageRoot,
            _repository,
            _ => new RunnerSourceGitState("8bc56b4", true, 1));
        Assert.True(before.Refuse, "The stale clone must differ from the runner before the refresh step.");

        var events = new List<string>();
        var result = RunnerSourceStamp.RefreshSourcesAndEvaluate(
            _runner,
            _packageRoot,
            _repository,
            skipRefresh: false,
            repositoryRoot =>
            {
                events.Add("update:" + Path.GetFileName(repositoryRoot));
                Assert.Equal("// v1", File.ReadAllText(Path.Join(_repository, "OpenModulePlatform.Bootstrapper", "Program.cs")));
                WriteRunnerSources("// v2");
                events.Add("updated");
                return 0;
            },
            message => events.Add("report:" + message),
            _ => new RunnerSourceGitState("8bc56b4", true, 1));

        Assert.False(result.Refuse, result.Message);
        Assert.Contains("matches the installer sources", result.Message, StringComparison.Ordinal);
        Assert.Equal(
            new[] { "update:repo", "updated" },
            events.Where(entry => !entry.StartsWith("report:", StringComparison.Ordinal)));
        Assert.Contains(events, entry => entry.StartsWith("report:Runner source check: updating the OpenModulePlatform source repository", StringComparison.Ordinal));
    }

    [Fact]
    public void ACloneThatIsNotBehindAndUpToDateNamesNoDirection()
    {
        ForceMismatch();

        var result = RunnerSourceStamp.Evaluate(
            _runner,
            _packageRoot,
            _repository,
            _ => new RunnerSourceGitState("8bc56b4", false));

        Assert.True(result.Refuse);
        Assert.Contains("8bc56b4", result.Message, StringComparison.Ordinal);
        Assert.Contains("not behind origin", result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("older", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ahead", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("git pull", result.Message, StringComparison.Ordinal);
        Assert.Contains("update-installer-runner-only.ps1", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ACloneThatIsAheadMayHaveBeenBuiltFromOrigin()
    {
        ForceMismatch();

        var result = RunnerSourceStamp.Evaluate(
            _runner,
            _packageRoot,
            _repository,
            _ => new RunnerSourceGitState("9885984", false, 0, false, true, 2));

        Assert.True(result.Refuse);
        Assert.Contains("not behind origin", result.Message, StringComparison.Ordinal);
        Assert.Contains("ahead of origin by 2 commits", result.Message, StringComparison.Ordinal);
        Assert.Contains("may have been built from origin", result.Message, StringComparison.Ordinal);
        Assert.Contains("would include the local commits or changes", result.Message, StringComparison.Ordinal);
        Assert.True(
            result.Message.IndexOf("may have been built from origin", StringComparison.Ordinal)
            < result.Message.IndexOf("update-installer-runner-only.ps1", StringComparison.Ordinal),
            "The rebuild hint must come after the origin statement.");
        Assert.DoesNotContain("older", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("git pull", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ACloneWithLocalChangesMayHaveBeenBuiltFromOrigin()
    {
        ForceMismatch();

        var result = RunnerSourceStamp.Evaluate(
            _runner,
            _packageRoot,
            _repository,
            _ => new RunnerSourceGitState("9885984", false, 0, false, true, 0, true));

        Assert.True(result.Refuse);
        Assert.Contains("not behind origin", result.Message, StringComparison.Ordinal);
        Assert.Contains("local changes", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("may have been built from origin", result.Message, StringComparison.Ordinal);
        Assert.Contains("would include the local commits or changes", result.Message, StringComparison.Ordinal);
        Assert.True(
            result.Message.IndexOf("may have been built from origin", StringComparison.Ordinal)
            < result.Message.IndexOf("update-installer-runner-only.ps1", StringComparison.Ordinal),
            "The rebuild hint must come after the origin statement.");
        Assert.DoesNotContain("older", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("git pull", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ABehindCloneThatIsAlsoAheadNamesBothAndDoesNotOfferAPlainPull()
    {
        ForceMismatch();

        var result = RunnerSourceStamp.Evaluate(
            _runner,
            _packageRoot,
            _repository,
            _ => new RunnerSourceGitState("8bc56b4", true, 2, false, true, 3));

        Assert.True(result.Refuse);
        Assert.Contains("behind origin", result.Message, StringComparison.Ordinal);
        Assert.Contains("ahead of origin by 3 commits", result.Message, StringComparison.Ordinal);
        Assert.Contains("must be integrated first", result.Message, StringComparison.Ordinal);
        Assert.Contains("merge or rebase", result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("git pull", result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("older", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("update-installer-runner-only.ps1", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ABehindCloneWithLocalChangesNamesThemAndDoesNotOfferAPlainPull()
    {
        ForceMismatch();

        var result = RunnerSourceStamp.Evaluate(
            _runner,
            _packageRoot,
            _repository,
            _ => new RunnerSourceGitState("8bc56b4", true, 2, false, true, 0, true));

        Assert.True(result.Refuse);
        Assert.Contains("behind origin", result.Message, StringComparison.Ordinal);
        Assert.Contains("local changes", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("must be integrated first", result.Message, StringComparison.Ordinal);
        Assert.Contains("committed or set aside", result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("git pull", result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("older", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("update-installer-runner-only.ps1", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnUnknownBehindStateWithoutATrackingBranchClaimsNoComparison()
    {
        ForceMismatch();

        var result = RunnerSourceStamp.Evaluate(
            _runner,
            _packageRoot,
            _repository,
            _ => new RunnerSourceGitState("8bc56b4", null, 0, false, false, 0, false, "origin/main"));

        Assert.True(result.Refuse);
        Assert.Contains("could not be determined", result.Message, StringComparison.Ordinal);
        Assert.Contains("origin/main", result.Message, StringComparison.Ordinal);
        Assert.Contains("could not be made", result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("was compared with", result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("behind answer", result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("older", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("update-installer-runner-only.ps1", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnUnknownBehindStateWithSkipRefreshNamesNoBehindAnswer()
    {
        ForceMismatch();

        var updateCalls = 0;
        var result = RunnerSourceStamp.RefreshSourcesAndEvaluate(
            _runner,
            _packageRoot,
            _repository,
            skipRefresh: true,
            _ =>
            {
                updateCalls++;
                return 0;
            },
            _ => { },
            _ => new RunnerSourceGitState("8bc56b4", null));

        Assert.Equal(0, updateCalls);
        Assert.True(result.Refuse);
        Assert.Contains("was not fetched", result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("behind answer", result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("was compared with", result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("older", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("update-installer-runner-only.ps1", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void WithSkipRefreshABehindCloneSaysTheAnswerIsStale()
    {
        WriteRunnerSources("// v2");
        RunnerSourceStamp.Write(_runner, _repository);
        WriteRunnerSources("// v1");

        var updateCalls = 0;
        var result = RunnerSourceStamp.RefreshSourcesAndEvaluate(
            _runner,
            _packageRoot,
            _repository,
            skipRefresh: true,
            _ =>
            {
                updateCalls++;
                return 0;
            },
            _ => { },
            _ => new RunnerSourceGitState("8bc56b4", true, 3));

        Assert.Equal(0, updateCalls);
        Assert.True(result.Refuse);
        Assert.Contains("8bc56b4", result.Message, StringComparison.Ordinal);
        Assert.Contains("was not fetched", result.Message, StringComparison.Ordinal);
        Assert.Contains("as of the last fetch", result.Message, StringComparison.Ordinal);
        Assert.Contains("behind origin", result.Message, StringComparison.Ordinal);
        Assert.Contains("without --skip-refresh", result.Message, StringComparison.Ordinal);
        Assert.Contains("update-installer-runner-only.ps1", result.Message, StringComparison.Ordinal);
        Assert.True(
            result.Message.IndexOf("without --skip-refresh", StringComparison.Ordinal)
            < result.Message.IndexOf("update-installer-runner-only.ps1", StringComparison.Ordinal),
            "The re-run suggestion must come before the runner rebuild hint.");
        Assert.DoesNotContain("git pull", result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("older", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void WithSkipRefreshANotBehindCloneSaysTheAnswerIsStale()
    {
        ForceMismatch();

        var updateCalls = 0;
        var result = RunnerSourceStamp.RefreshSourcesAndEvaluate(
            _runner,
            _packageRoot,
            _repository,
            skipRefresh: true,
            _ =>
            {
                updateCalls++;
                return 0;
            },
            _ => { },
            _ => new RunnerSourceGitState("9885984", false));

        Assert.Equal(0, updateCalls);
        Assert.True(result.Refuse);
        Assert.Contains("was not fetched", result.Message, StringComparison.Ordinal);
        Assert.Contains("as of the last fetch", result.Message, StringComparison.Ordinal);
        Assert.Contains("not behind origin", result.Message, StringComparison.Ordinal);
        Assert.Contains("without --skip-refresh", result.Message, StringComparison.Ordinal);
        Assert.Contains("update-installer-runner-only.ps1", result.Message, StringComparison.Ordinal);
        Assert.True(
            result.Message.IndexOf("without --skip-refresh", StringComparison.Ordinal)
            < result.Message.IndexOf("update-installer-runner-only.ps1", StringComparison.Ordinal),
            "The re-run suggestion must come before the runner rebuild hint.");
        Assert.DoesNotContain("git pull", result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("older", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ACloneWithoutATrackingBranchNeverSuggestsAPull()
    {
        ForceMismatch();

        var behind = RunnerSourceStamp.Evaluate(
            _runner,
            _packageRoot,
            _repository,
            _ => new RunnerSourceGitState("8bc56b4", true, 3, false, false, 0, false, "origin/main"));

        Assert.True(behind.Refuse);
        Assert.Contains("no tracking branch", behind.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("origin/main", behind.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("git pull", behind.Message, StringComparison.Ordinal);

        var notBehind = RunnerSourceStamp.Evaluate(
            _runner,
            _packageRoot,
            _repository,
            _ => new RunnerSourceGitState("8bc56b4", false, 0, false, false, 0, false, "origin/main"));

        Assert.True(notBehind.Refuse);
        Assert.Contains("no tracking branch", notBehind.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("origin/main", notBehind.Message, StringComparison.Ordinal);
        Assert.Contains("not behind origin/main", notBehind.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("git pull", notBehind.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("older", notBehind.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ADetachedHeadNeverSuggestsAPull()
    {
        ForceMismatch();

        var behind = RunnerSourceStamp.Evaluate(
            _runner,
            _packageRoot,
            _repository,
            _ => new RunnerSourceGitState("8bc56b4", true, 1, true, false, 0, false, "origin/main"));

        Assert.True(behind.Refuse);
        Assert.Contains("detached HEAD", behind.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("origin/main", behind.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("git pull", behind.Message, StringComparison.Ordinal);

        var notBehind = RunnerSourceStamp.Evaluate(
            _runner,
            _packageRoot,
            _repository,
            _ => new RunnerSourceGitState("8bc56b4", false, 0, true, true));

        Assert.True(notBehind.Refuse);
        Assert.Contains("detached HEAD", notBehind.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("git pull", notBehind.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("older", notBehind.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void NoMismatchMessageClaimsADirectionAndOnlyABehindCloneWithTrackingSuggestsAPull()
    {
        ForceMismatch();

        (string Name, RunnerSourceGitState State, bool SkippedRefresh)[] variants =
        [
            ("behind with tracking branch", new RunnerSourceGitState("8bc56b4", true, 3), false),
            ("behind with tracking branch and skip-refresh", new RunnerSourceGitState("8bc56b4", true, 3), true),
            ("behind and ahead with tracking branch", new RunnerSourceGitState("8bc56b4", true, 3, false, true, 1), false),
            ("behind with local changes and tracking branch", new RunnerSourceGitState("8bc56b4", true, 3, false, true, 0, true), false),
            ("behind without tracking branch", new RunnerSourceGitState("8bc56b4", true, 3, false, false, 0, false, "origin/main"), false),
            ("behind detached HEAD", new RunnerSourceGitState("8bc56b4", true, 1, true, false, 0, false, "origin/main"), false),
            ("not behind up to date", new RunnerSourceGitState("8bc56b4", false), false),
            ("not behind ahead", new RunnerSourceGitState("9885984", false, 0, false, true, 2), false),
            ("not behind local changes", new RunnerSourceGitState("9885984", false, 0, false, true, 0, true), false),
            ("not behind with skip-refresh", new RunnerSourceGitState("9885984", false), true),
            ("not behind without tracking branch", new RunnerSourceGitState("8bc56b4", false, 0, false, false, 0, false, "origin/main"), false),
            ("not behind detached HEAD", new RunnerSourceGitState("8bc56b4", false, 0, true, true), false),
            ("behind state unknown", new RunnerSourceGitState("8bc56b4", null), false),
            ("behind state unknown with skip-refresh", new RunnerSourceGitState("8bc56b4", null), true),
        ];

        var withPull = new List<string>();
        foreach (var (name, state, skippedRefresh) in variants)
        {
            var result = RunnerSourceStamp.Evaluate(
                _runner,
                _packageRoot,
                _repository,
                _ => state,
                skippedRefresh: skippedRefresh);

            Assert.True(result.Refuse, name);
            Assert.DoesNotContain("older", result.Message, StringComparison.OrdinalIgnoreCase);
            if (result.Message.Contains("git pull", StringComparison.Ordinal))
            {
                withPull.Add(name);
            }
        }

        Assert.Equal(["behind with tracking branch"], withPull);
    }

    [Fact]
    public void AnOldRunnerIsStillRefusedAfterTheRefreshStepBeforeAnyPackageIsWritten()
    {
        RunnerSourceStamp.Write(_runner, _repository);
        WriteRunnerSources("// v2");

        var updateCalls = 0;
        var result = RunnerSourceStamp.RefreshSourcesAndEvaluate(
            _runner,
            _packageRoot,
            _repository,
            skipRefresh: false,
            _ =>
            {
                updateCalls++;
                return 0;
            },
            _ => { },
            _ => new RunnerSourceGitState("9885984", false));

        Assert.Equal(1, updateCalls);
        Assert.True(result.Refuse);
        Assert.Contains("9885984", result.Message, StringComparison.Ordinal);
        Assert.Contains("not behind origin", result.Message, StringComparison.Ordinal);
        Assert.Contains("update-installer-runner-only.ps1", result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("git pull", result.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Join(_packageRoot, "exports")));
    }

    [Fact]
    public void AFailedFetchIsNeverTurnedIntoAnApproval()
    {
        // The stamp matches the stale local clone, so evaluating without a successful
        // update would approve the runner. A failed fetch must still refuse.
        RunnerSourceStamp.Write(_runner, _repository);

        var result = RunnerSourceStamp.RefreshSourcesAndEvaluate(
            _runner,
            _packageRoot,
            _repository,
            skipRefresh: false,
            _ => 1,
            _ => { },
            _ => new RunnerSourceGitState("8bc56b4", true, 2));

        Assert.True(result.Refuse);
        Assert.Contains("could not be updated", result.Message, StringComparison.Ordinal);
        Assert.Contains("not be verified against origin", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AThrowingUpdateStepIsNeverTurnedIntoAnApproval()
    {
        RunnerSourceStamp.Write(_runner, _repository);

        var result = RunnerSourceStamp.RefreshSourcesAndEvaluate(
            _runner,
            _packageRoot,
            _repository,
            skipRefresh: false,
            _ => throw new InvalidOperationException("fetch failed"),
            _ => { },
            _ => new RunnerSourceGitState("8bc56b4", true, 2));

        Assert.True(result.Refuse);
        Assert.Contains("fetch failed", result.Message, StringComparison.Ordinal);
        Assert.Contains("not be verified against origin", result.Message, StringComparison.Ordinal);
    }

    private void WriteRunnerSources(string content)
        => File.WriteAllText(Path.Join(_repository, "OpenModulePlatform.Bootstrapper", "Program.cs"), content);

    private void ForceMismatch()
    {
        RunnerSourceStamp.Write(_runner, _repository);
        WriteRunnerSources("// v2");
    }

    [Fact]
    public void ARunnerOutsideThePackageRootIsNotChecked()
    {
        var buildOutputRunner = Path.Join(_root, "bin", "OpenModulePlatform.Bootstrapper.exe");

        var result = RunnerSourceStamp.Evaluate(buildOutputRunner, _packageRoot, _repository);

        Assert.False(result.Refuse, result.Message);
    }

    [Fact]
    public void NoConfiguredInstallerSourceIsNotChecked()
    {
        Assert.Null(RunnerSourceStamp.FindRepositoryRoot([Path.Join(_root, "other")]));

        var result = RunnerSourceStamp.Evaluate(_runner, _packageRoot, repositoryRoot: null);

        Assert.False(result.Refuse, result.Message);
    }

    [Fact]
    public void TheStampDoesNotDependOnTheCheckoutPath()
    {
        var copy = Path.Join(_root, "copy");
        Directory.CreateDirectory(Path.Join(copy, ".git"));
        Directory.CreateDirectory(Path.Join(copy, "OpenModulePlatform.Bootstrapper"));
        foreach (var file in Directory.EnumerateFiles(Path.Join(_repository, "OpenModulePlatform.Bootstrapper")))
        {
            File.Copy(file, Path.Join(copy, "OpenModulePlatform.Bootstrapper", Path.GetFileName(file)));
        }

        Assert.Equal(RunnerSourceStamp.Compute(_repository), RunnerSourceStamp.Compute(copy));
    }
}

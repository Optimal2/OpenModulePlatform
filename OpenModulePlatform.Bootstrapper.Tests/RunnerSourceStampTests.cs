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
    public void WithSkipRefreshNothingIsFetchedAndTheCloneIsEvaluatedAsItIs()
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
        Assert.Contains("behind origin", result.Message, StringComparison.Ordinal);
        Assert.Contains("git pull", result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("update-installer-runner-only.ps1", result.Message, StringComparison.Ordinal);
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

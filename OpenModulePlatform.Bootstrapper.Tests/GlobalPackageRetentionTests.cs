using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using OpenModulePlatform.Installation;

namespace OpenModulePlatform.Bootstrapper.Tests;

public sealed class GlobalPackageRetentionTests : IDisposable
{
    private readonly string _testRoot = Path.Join(
        Environment.GetEnvironmentVariable("OMP_TEST_TEMP_ROOT") ?? Path.GetTempPath(),
        "omp-global-package-retention-" + Guid.NewGuid().ToString("N"));

    public GlobalPackageRetentionTests() => Directory.CreateDirectory(_testRoot);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_testRoot))
            {
                Directory.Delete(_testRoot, recursive: true);
            }
        }
        catch (IOException ex)
        {
            System.Diagnostics.Debug.WriteLine(ex);
        }
        catch (UnauthorizedAccessException ex)
        {
            System.Diagnostics.Debug.WriteLine(ex);
        }
    }

    [Fact]
    public void MoreThanTheLimitRemovesOnlyTheOldestPackagesAndReportsBytes()
    {
        WritePackage("20261201-0100", 11, 2);
        WritePackage("20261201-0200", 22, 3);
        WritePackage("20261201-0300", 33, 4);
        WritePackage("20261201-0400", 44, 5);
        WritePackage("20261201-0500", 55);
        var lines = new List<string>();

        var result = GlobalPackageRetention.Execute(_testRoot, 3, lines.Add);

        Assert.Equal(2, result.RemovedPackageCount);
        Assert.Equal(2, result.RemovedContentListCount);
        Assert.Equal(38, result.FreedBytes);
        AssertPackageNames(
            "20261201-0300",
            "20261201-0400",
            "20261201-0500");
        Assert.Contains(lines, line => line.Contains("removed 2 package(s) and 2 content list(s), freed 38 byte(s)", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(3)]
    [InlineData(2)]
    public void ExactlyOrFewerThanTheLimitKeepsEveryPackage(int packageCount)
    {
        string[] timestamps = ["20261201-0100", "20261201-0200", "20261201-0300"];
        for (var index = 0; index < packageCount; index++)
        {
            WritePackage(timestamps[index], 10);
        }

        var result = GlobalPackageRetention.Execute(_testRoot, 3, _ => { });

        Assert.Equal(0, result.RemovedPackageCount);
        Assert.Equal(packageCount, Directory.GetFiles(_testRoot, "*.zip").Length);
        for (var index = 0; index < packageCount; index++)
        {
            Assert.True(File.Exists(PackagePath(timestamps[index])));
        }
    }

    [Fact]
    public void OtherPackageFamiliesAndNearMissNamesAreNeverTouched()
    {
        WritePackage("20261201-0100", 1);
        WritePackage("20261201-0200", 1);
        var protectedNames = new[]
        {
            "omp-universal__global__20261201-0000__core.zip",
            "omp-universal__norrbotten__20261201-0000.zip",
            "omp-universal-nll__20261201-0000.zip",
            "omp-universal__global__20261301-0000.zip",
            "omp-universal__global__20261201-0000.zip.backup",
            "prefix-omp-universal__global__20261201-0000.zip",
            "omp-universal__global__20261201-0000.INNEHALL.TXT"
        };
        foreach (var name in protectedNames)
        {
            File.WriteAllBytes(Path.Join(_testRoot, name), [1]);
        }

        GlobalPackageRetention.Execute(_testRoot, 1, _ => { });

        Assert.False(File.Exists(PackagePath("20261201-0100")));
        foreach (var name in protectedNames)
        {
            Assert.True(File.Exists(Path.Join(_testRoot, name)), name);
        }
    }

    [Fact]
    public void ListsFollowPackagesAndOnlyOldOrphanListsAreRemoved()
    {
        File.WriteAllBytes(ListPath("20261201-0000"), [1]);
        WritePackage("20261201-0100", 10, 1);
        WritePackage("20261201-0200", 10, 1);
        File.WriteAllBytes(ListPath("20261201-0230"), [1]);
        WritePackage("20261201-0300", 10, 1);
        WritePackage("20261201-0400", 10); // The newest list may not have been written yet.

        var result = GlobalPackageRetention.Execute(_testRoot, 3, _ => { });

        Assert.Equal(1, result.RemovedPackageCount);
        Assert.Equal(2, result.RemovedContentListCount);
        Assert.False(File.Exists(ListPath("20261201-0000")));
        Assert.False(File.Exists(ListPath("20261201-0100")));
        Assert.True(File.Exists(ListPath("20261201-0200")));
        Assert.True(File.Exists(ListPath("20261201-0230")));
        Assert.True(File.Exists(ListPath("20261201-0300")));
        Assert.True(File.Exists(PackagePath("20261201-0400")));
    }

    [Fact]
    public void NoPackagesMeansNoOrphanListBoundaryAndNothingIsRemoved()
    {
        File.WriteAllBytes(ListPath("20261201-0000"), [1]);

        var result = GlobalPackageRetention.Execute(_testRoot, 3, _ => { });

        Assert.Equal(0, result.RemovedContentListCount);
        Assert.True(File.Exists(ListPath("20261201-0000")));
    }

    [Fact]
    public void ALockedPackageProducesAWarningAndKeepsItsList()
    {
        WritePackage("20261201-0100", 10, 2);
        WritePackage("20261201-0200", 10);
        WritePackage("20261201-0300", 10);
        WritePackage("20261201-0400", 10);
        var lines = new List<string>();
        using var locked = new FileStream(
            PackagePath("20261201-0100"),
            FileMode.Open,
            FileAccess.ReadWrite,
            FileShare.None);

        var result = GlobalPackageRetention.Execute(_testRoot, 3, lines.Add);

        Assert.Equal(0, result.RemovedPackageCount);
        Assert.Equal(0, result.RemovedContentListCount);
        Assert.True(File.Exists(PackagePath("20261201-0100")));
        Assert.True(File.Exists(ListPath("20261201-0100")));
        Assert.Contains(lines, line => line.StartsWith("WARN:", StringComparison.Ordinal)
            && line.Contains("20261201-0100.zip", StringComparison.Ordinal));
    }

    [Fact]
    public void ZeroDisablesPruning()
    {
        WritePackage("20261201-0100", 10, 2);
        WritePackage("20261201-0200", 10);
        File.WriteAllBytes(ListPath("20261201-0000"), [1]);
        var lines = new List<string>();

        var result = GlobalPackageRetention.Execute(_testRoot, 0, lines.Add);

        Assert.Equal(new GlobalPackageRetention.RetentionResult(0, 0, 0), result);
        Assert.Equal(4, Directory.GetFiles(_testRoot).Length);
        Assert.Contains(lines, line => line.Contains("disabled", StringComparison.Ordinal));
    }

    [Fact]
    public void OrderingUsesTheNameInsteadOfModificationTime()
    {
        WritePackage("20261201-0100", 10);
        WritePackage("20261201-0200", 10);
        WritePackage("20261201-0300", 10);
        File.SetLastWriteTimeUtc(PackagePath("20261201-0100"), new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        File.SetLastWriteTimeUtc(PackagePath("20261201-0300"), new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        GlobalPackageRetention.Execute(_testRoot, 2, _ => { });

        Assert.False(File.Exists(PackagePath("20261201-0100")));
        Assert.True(File.Exists(PackagePath("20261201-0200")));
        Assert.True(File.Exists(PackagePath("20261201-0300")));
    }

    [Fact]
    public void SubfoldersAreNotEnumerated()
    {
        WritePackage("20261201-0200", 10);
        var nested = Path.Join(_testRoot, "nested");
        Directory.CreateDirectory(nested);
        var nestedPackage = Path.Join(nested, Path.GetFileName(PackagePath("20261201-0100")));
        File.WriteAllBytes(nestedPackage, [1]);

        GlobalPackageRetention.Execute(_testRoot, 1, _ => { });

        Assert.True(File.Exists(nestedPackage));
    }

    [Fact]
    public void VersionSelectionStillAdvancesAfterPruningAndConsultsProcessedImports()
    {
        WritePackage("20261201-0900", 1);
        WritePackage("20261201-1000", 1);
        WritePackage("20261201-1100", 1);
        WritePackage("20261201-1200", 1);
        var processed = Path.Join(_testRoot, "processed");
        Directory.CreateDirectory(processed);
        File.WriteAllBytes(
            Path.Join(processed, "archive-omp-universal__global__20261201-1300.zip"),
            [1]);

        GlobalPackageRetention.Execute(_testRoot, 2, _ => { });
        var next = Program.NextAutomaticUniversalPackageVersion(
            new DateTime(2026, 12, 1, 12, 30, 0, DateTimeKind.Utc),
            [_testRoot, processed]);

        Assert.False(File.Exists(PackagePath("20261201-0900")));
        Assert.True(File.Exists(PackagePath("20261201-1200")));
        Assert.Equal("20261201-1301", next);
    }

    [Fact]
    public void HostProfileSettingDefaultsToThreeAndZeroIsAccepted()
    {
        var absent = DeserializeConfig("{}");
        var zero = DeserializeConfig("{\"KeepGlobalUniversalPackages\":0}");

        Assert.True(GlobalPackageRetention.TryResolveKeepCount(absent, out var defaultKeep, out var defaultError));
        Assert.Equal(3, defaultKeep);
        Assert.Null(defaultError);
        Assert.True(GlobalPackageRetention.TryResolveKeepCount(zero, out var zeroKeep, out var zeroError));
        Assert.Equal(0, zeroKeep);
        Assert.Null(zeroError);
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("1.5")]
    [InlineData("\"3\"")]
    public void InvalidHostProfileSettingIsRefusedClearly(string jsonValue)
    {
        var config = DeserializeConfig($"{{\"KeepGlobalUniversalPackages\":{jsonValue}}}");

        Assert.False(GlobalPackageRetention.TryResolveKeepCount(config, out _, out var error));
        Assert.Contains(GlobalPackageRetention.KeepPropertyName, error, StringComparison.Ordinal);
        Assert.Contains("non-negative integer", error, StringComparison.Ordinal);
    }

    [Fact]
    public void NullHostProfileSettingDefaultsToThree()
    {
        var config = DeserializeConfig("""{"KeepGlobalUniversalPackages":null}""");

        Assert.True(GlobalPackageRetention.TryResolveKeepCount(config, out var keep, out var error));
        Assert.Equal(3, keep);
        Assert.Null(error);
    }

    [Fact]
    public void SuccessfulStagePrunesOldExports()
    {
        WritePackage("20261201-0100", 1, 2);
        WritePackage("20261201-0200", 3);
        var importRoot = Path.Join(_testRoot, "import");
        var source = PackagePath("20261201-0200");

        var staged = Program.StageGlobalPackage(source, importRoot, 1, _ => { });

        Assert.NotNull(staged);
        Assert.Equal(Path.Join(importRoot, Path.GetFileName(source)), staged);
        Assert.Equal(File.ReadAllBytes(source), File.ReadAllBytes(staged));
        AssertPackageNames("20261201-0200");
        Assert.False(File.Exists(ListPath("20261201-0100")));
    }

    [Fact]
    public void RefusedStagePreservesOldExportsAndExistingTarget()
    {
        WritePackage("20261201-0100", 1, 2);
        WritePackage("20261201-0200", 3);
        var importRoot = Directory.CreateDirectory(Path.Join(_testRoot, "import")).FullName;
        var source = PackagePath("20261201-0200");
        var target = Path.Join(importRoot, Path.GetFileName(source));
        File.WriteAllText(target, "existing");

        var staged = Program.StageGlobalPackage(source, importRoot, 1, _ => { });

        Assert.Null(staged);
        Assert.Equal("existing", File.ReadAllText(target));
        AssertPackageNames("20261201-0100", "20261201-0200");
        Assert.True(File.Exists(ListPath("20261201-0100")));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void RefusedPackageDoesNotDisplaceStagedPackages(int keepCount)
    {
        var importRoot = Path.Join(_testRoot, "import");
        string[] stagedTimestamps = ["20261201-0100", "20261201-0200"];
        for (var index = 0; index < keepCount; index++)
        {
            WritePackage(stagedTimestamps[index], 10);
            Assert.NotNull(Program.StageGlobalPackage(
                PackagePath(stagedTimestamps[index]),
                importRoot,
                0,
                _ => { }));
        }

        WritePackage("20261201-0300", 30);
        var refusedTarget = Path.Join(importRoot, Path.GetFileName(PackagePath("20261201-0300")));
        File.WriteAllText(refusedTarget, "existing");
        Assert.Null(Program.StageGlobalPackage(PackagePath("20261201-0300"), importRoot, keepCount, _ => { }));

        var result = GlobalPackageRetention.Execute(_testRoot, keepCount, _ => { });

        Assert.Equal(0, result.RemovedPackageCount);
        for (var index = 0; index < keepCount; index++)
        {
            Assert.True(File.Exists(PackagePath(stagedTimestamps[index])));
        }

        Assert.True(File.Exists(PackagePath("20261201-0300")));
    }

    [Fact]
    public void InFlightPackageFromAnotherBuildIsNotDeleted()
    {
        WritePackage("20261201-0200", 20, 2);
        var inFlightMarker = PackagePath("20261201-0200") + ".inflight";
        File.WriteAllBytes(inFlightMarker, []);
        WritePackage("20261201-0300", 30);

        var staged = Program.StageGlobalPackage(
            PackagePath("20261201-0300"),
            Path.Join(_testRoot, "import"),
            1,
            _ => { });

        Assert.NotNull(staged);
        Assert.True(File.Exists(PackagePath("20261201-0200")));
        Assert.True(File.Exists(ListPath("20261201-0200")));
        Assert.True(File.Exists(inFlightMarker));
        Assert.True(File.Exists(PackagePath("20261201-0300")));
    }

    [Fact]
    public void AbandonedRefusedPackageIsRemovedWithoutDisplacingStagedPackages()
    {
        var importRoot = Path.Join(_testRoot, "import");
        string[] stagedTimestamps = ["20261201-0100", "20261201-0200"];
        foreach (var timestamp in stagedTimestamps)
        {
            WritePackage(timestamp, 10, 2);
            Assert.NotNull(Program.StageGlobalPackage(PackagePath(timestamp), importRoot, 0, _ => { }));
        }

        WritePackage("20261201-0300", 30, 3);
        var refusedTarget = Path.Join(importRoot, Path.GetFileName(PackagePath("20261201-0300")));
        File.WriteAllText(refusedTarget, "existing");
        Assert.Null(Program.StageGlobalPackage(PackagePath("20261201-0300"), importRoot, 2, _ => { }));
        var marker = PackagePath("20261201-0300") + ".inflight";
        File.SetLastWriteTimeUtc(marker, DateTime.UtcNow.AddHours(-25));
        var lines = new List<string>();

        var result = GlobalPackageRetention.Execute(_testRoot, 2, lines.Add);

        Assert.Equal(1, result.RemovedPackageCount);
        Assert.Equal(1, result.RemovedContentListCount);
        Assert.False(File.Exists(PackagePath("20261201-0300")));
        Assert.False(File.Exists(ListPath("20261201-0300")));
        Assert.False(File.Exists(marker));
        foreach (var timestamp in stagedTimestamps)
        {
            Assert.True(File.Exists(PackagePath(timestamp)));
            Assert.True(File.Exists(ListPath(timestamp)));
        }

        Assert.Contains(lines, line => line.Contains("removed omp-universal__global__20261201-0300.zip.inflight", StringComparison.Ordinal));
    }

    [Fact]
    public void FailedManualWriteKeepsTheMarkerOnlyForALeftoverFile()
    {
        var leftover = PackagePath("20261227-0100");
        Assert.Throws<IOException>(() => GlobalPackageRetention.WriteManualPackage<int>(
            leftover,
            () =>
            {
                File.WriteAllBytes(leftover, []);
                throw new IOException("write failed");
            },
            static _ => { }));
        Assert.True(File.Exists(leftover + ".inflight"));

        var clean = PackagePath("20261227-0200");
        Assert.Throws<IOException>(() => GlobalPackageRetention.WriteManualPackage<int>(
            clean, static () => throw new IOException("write failed"), static _ => { }));
        Assert.False(File.Exists(clean + ".inflight"));
    }

    [Fact]
    public void ManualWriteClearsTheMarkerOnSuccessAndForAnotherBuildsPackage()
    {
        var written = PackagePath("20261227-0100");
        Assert.Equal(7, GlobalPackageRetention.WriteManualPackage(
            written,
            () =>
            {
                Assert.True(File.Exists(written + ".inflight"));
                File.WriteAllBytes(written, [1]);
                return 7;
            },
            static _ => { }));
        Assert.False(File.Exists(written + ".inflight"));

        Assert.Throws<OutputFileExistsException>(() => GlobalPackageRetention.WriteManualPackage<int>(
            written, () => throw new OutputFileExistsException(written), static _ => { }));
        Assert.False(File.Exists(written + ".inflight"));

        // Another build can finish the same name while this one is still preparing.
        var raced = PackagePath("20261227-0300");
        Assert.Throws<InvalidDataException>(() => GlobalPackageRetention.WriteManualPackage<int>(
            raced,
            () =>
            {
                File.WriteAllBytes(raced, [1]);
                throw new InvalidDataException("invalid configuration");
            },
            static _ => { }));
        Assert.False(File.Exists(raced + ".inflight"));

        // The writer can also fail before it finds out that the file exists.
        Assert.Throws<InvalidDataException>(() => GlobalPackageRetention.WriteManualPackage<int>(
            written, static () => throw new InvalidDataException("invalid configuration"), static _ => { }));
        Assert.False(File.Exists(written + ".inflight"));
    }

    [Fact]
    public void FreshInFlightPackageIsKeptDuringNormalPruning()
    {
        WritePackage("20261201-0100", 10, 2);
        WritePackage("20261201-0200", 20, 2);
        WritePackage("20261201-0300", 30, 3);
        var marker = PackagePath("20261201-0300") + ".inflight";
        File.WriteAllBytes(marker, []);
        File.SetLastWriteTimeUtc(marker, DateTime.UtcNow);

        var result = GlobalPackageRetention.Execute(_testRoot, 1, _ => { });

        Assert.Equal(1, result.RemovedPackageCount);
        Assert.True(File.Exists(PackagePath("20261201-0200")));
        Assert.True(File.Exists(PackagePath("20261201-0300")));
        Assert.True(File.Exists(ListPath("20261201-0300")));
        Assert.True(File.Exists(marker));
    }

    [Fact]
    public void OnlyAbandonedOrphanMarkersAndTheirListsAreRemoved()
    {
        var abandonedMarker = PackagePath("20261201-0100") + ".inflight";
        var freshMarker = PackagePath("20261201-0200") + ".inflight";
        File.WriteAllBytes(abandonedMarker, []);
        File.WriteAllBytes(freshMarker, []);
        File.WriteAllBytes(ListPath("20261201-0100"), [1]);
        File.WriteAllBytes(ListPath("20261201-0200"), [1]);
        File.SetLastWriteTimeUtc(abandonedMarker, DateTime.UtcNow.AddHours(-25));
        File.SetLastWriteTimeUtc(freshMarker, DateTime.UtcNow);

        var result = GlobalPackageRetention.Execute(_testRoot, 3, _ => { });

        Assert.Equal(1, result.RemovedContentListCount);
        Assert.False(File.Exists(abandonedMarker));
        Assert.False(File.Exists(ListPath("20261201-0100")));
        Assert.True(File.Exists(freshMarker));
        Assert.True(File.Exists(ListPath("20261201-0200")));
    }

    [Fact]
    public void PackagesWithoutInFlightMarkersKeepLegacyPruningBehavior()
    {
        WritePackage("20261201-0100", 10, 2);
        WritePackage("20261201-0200", 20, 2);

        var result = GlobalPackageRetention.Execute(_testRoot, 1, _ => { });

        Assert.Equal(1, result.RemovedPackageCount);
        Assert.False(File.Exists(PackagePath("20261201-0100")));
        Assert.False(File.Exists(ListPath("20261201-0100")));
        Assert.True(File.Exists(PackagePath("20261201-0200")));
        Assert.True(File.Exists(ListPath("20261201-0200")));
    }

    [Fact]
    public void ThrowingRetentionLoggerPreservesSuccessfulStage()
    {
        WritePackage("20261201-0100", 1, 2);
        WritePackage("20261201-0200", 3);
        var source = PackagePath("20261201-0200");
        var messages = new List<string>();

        var staged = Program.StageGlobalPackage(source, Path.Join(_testRoot, "import"), 1, message =>
        {
            messages.Add(message);
            throw new IOException("Progress unavailable");
        });

        Assert.NotNull(staged);
        Assert.Equal(File.ReadAllBytes(source), File.ReadAllBytes(staged));
        Assert.Contains(messages, message => message.Contains("WARN: Global package retention: Progress unavailable"));
        Assert.Contains(messages, message => message.Contains("removed 1 package(s) and 1 content list(s)"));
        Assert.DoesNotContain(messages, message => message.Contains("could not remove"));
    }

    [Fact]
    public void FailedBuildDoesNotPruneExistingExports()
        => RunOnStaThread(() =>
        {
            var payloadRoot = Path.Join(_testRoot, "payload");
            var exports = Path.Join(payloadRoot, "exports");
            Directory.CreateDirectory(exports);
            var oldPackage = Path.Join(exports, "omp-universal__global__20261201-0100.zip");
            var oldList = Path.Join(exports, "omp-universal__global__20261201-0000.innehall.txt");
            File.WriteAllBytes(oldPackage, [1]);
            File.WriteAllBytes(oldList, [1]);
            var configPath = Path.Join(_testRoot, "bootstrap.json");
            var config = new BootstrapConfig();
            using var form = Assert.IsAssignableFrom<IDisposable>(Activator.CreateInstance(
                typeof(Program).GetNestedType("InstallerForm", BindingFlags.NonPublic)!,
                Array.Empty<BootstrapConfigProfile>(),
                config,
                configPath,
                payloadRoot,
                CliOptions.Parse(["--config", configPath]),
                false));
            var previousContext = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(null);
            try
            {
                var method = form.GetType().GetMethod(
                    "RefreshAndStageGlobalPackageCoreAsync",
                    BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!;
                var task = Assert.IsAssignableFrom<Task>(method.Invoke(
                    form,
                    new object?[] { null, false, true, 0, false }));
                task.GetAwaiter().GetResult();
                var result = task.GetType().GetProperty("Result")!.GetValue(task)!;
                var exitCode = (int)result.GetType().GetProperty("ExitCode")!.GetValue(result)!;

                Assert.Equal(1, exitCode);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(previousContext);
            }

            Assert.True(File.Exists(oldPackage));
            Assert.True(File.Exists(oldList));
        });

    private static BootstrapConfig DeserializeConfig(string json)
        => JsonSerializer.Deserialize<BootstrapConfig>(json, BootstrapConfigLoader.SerializerOptions)!;

    private void WritePackage(string timestamp, int packageBytes, int? listBytes = null)
    {
        File.WriteAllBytes(PackagePath(timestamp), new byte[packageBytes]);
        if (listBytes.HasValue)
        {
            File.WriteAllBytes(ListPath(timestamp), new byte[listBytes.Value]);
        }
    }

    private string PackagePath(string timestamp)
        => Path.Join(_testRoot, $"omp-universal__global__{timestamp}.zip");

    private string ListPath(string timestamp)
        => Path.Join(_testRoot, $"omp-universal__global__{timestamp}.innehall.txt");

    private void AssertPackageNames(params string[] timestamps)
    {
        var actual = Directory.GetFiles(_testRoot, "*.zip")
            .Select(Path.GetFileName)
            .OrderBy(static name => name, StringComparer.Ordinal)
            .ToArray();
        var expected = timestamps
            .Select(timestamp => $"omp-universal__global__{timestamp}.zip")
            .OrderBy(static name => name, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(expected, actual);
    }

    private static void RunOnStaThread(Action action)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                failure = ExceptionDispatchInfo.Capture(ex);
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        failure?.Throw();
    }
}

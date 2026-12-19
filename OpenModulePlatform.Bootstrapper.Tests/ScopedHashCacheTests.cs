using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OpenModulePlatform.Bootstrapper.Tests;

public sealed class ScopedHashCacheTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("omp-hashes-").FullName;
    private string Source => Path.Join(_root, "src");
    private string FilePath => Path.Join(Source, "A.cs");
    private string CachePath => Path.Join(_root, "data", "scoped-source-hashes.json");
    private ScopedHashCache Open() => new(_root, releaseSigning: false);

    public ScopedHashCacheTests()
    {
        Directory.CreateDirectory(Source);
        File.WriteAllText(FilePath, "old");
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private void Git(params string[] args)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = _root,
            CreateNoWindow = true,
            UseShellExecute = false
        };
        foreach (var name in start.Environment.Keys.Where(k => k.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToArray())
            start.Environment.Remove(name);
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        foreach (var arg in args)
            start.ArgumentList.Add(arg);
        using var git = Process.Start(start)!;
        if (!git.WaitForExit(5000))
        {
            git.Kill();
            Assert.Fail("Git fixture setup timed out.");
        }
        Assert.Equal(0, git.ExitCode);
    }

    [Theory]
    [InlineData("outside", true)]
    [InlineData("ignored", true)]
    [InlineData("unignored", false)]
    [InlineData("tracked", false)]
    public void PersistenceRequiresAnIgnoredPathInsideWorkTree(string location, bool enabled)
    {
        if (location != "outside")
            Git("init", "--quiet", "--template=");
        if (location == "tracked")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(CachePath)!);
            File.WriteAllText(CachePath, "tracked");
            // Only the disposable index is needed. Avoid read-only loose objects on Windows.
            Git("update-index", "--info-only", "--add", "--", "data/scoped-source-hashes.json");
        }
        if (location is "ignored" or "tracked")
            File.WriteAllText(Path.Join(_root, ".gitignore"), "/data/\n");

        var cache = Open();
        ScopedHashCache.ContentStamp(FilePath, cache);
        cache.Save();
        if (enabled)
            Assert.True(File.Exists(CachePath));
        else if (location == "tracked")
            Assert.Equal("tracked", File.ReadAllText(CachePath));
        else
            Assert.False(File.Exists(CachePath));
        Assert.Equal(0, cache.Unusable);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SharedFileIsHashedOncePerMemoryOnlyRefresh(bool signed)
    {
        Directory.CreateDirectory(Path.Join(_root, ".git"));
        for (var refresh = 0; refresh < 2; refresh++)
        {
            var cache = new ScopedHashCache(_root, releaseSigning: signed);
            var first = ScopedHashCache.ContentStamp(FilePath, cache);
            Assert.Equal(first, ScopedHashCache.ContentStamp(FilePath, cache));
            Assert.Equal(1, cache.Misses);
            Assert.Equal(1, cache.Hits);
            File.AppendAllText(FilePath, "x");
            Assert.NotEqual(first, ScopedHashCache.ContentStamp(FilePath, cache));
            Assert.Equal(2, cache.Misses);
            cache.Save();
            Assert.False(File.Exists(CachePath));
        }
    }

    private string Seed()
    {
        var cold = Open();
        var stamp = ScopedHashCache.ContentStamp(FilePath, cold);
        cold.Save();
        Assert.Equal(1, cold.Misses);
        Assert.Equal(0, cold.Unusable);
        return stamp;
    }

    [Fact]
    public void RunnerCheckStartsWithAFreshMemoryOnlyMemo()
    {
        Directory.CreateDirectory(Path.Join(Source, ".git"));
        var project = Path.Join(Source, "A.csproj");
        File.WriteAllText(project, "<Project />");
        for (var check = 0; check < 2; check++)
        {
            Assert.NotNull(Program.ComputeRunnerScopedSourceStamp(Source, project));
            Assert.Equal(0, ScopedHashCache.CheckMemo.Hits);
            Assert.Equal(2, ScopedHashCache.CheckMemo.Misses);
            ScopedHashCache.ContentStamp(FilePath, null);
            Assert.Equal(1, ScopedHashCache.CheckMemo.Hits);
        }
    }

    [Fact]
    public void ColdAndWarmScopesMatchUncachedStamp()
    {
        Directory.CreateDirectory(Path.Join(Source, ".git"));
        var project = Path.Join(Source, "A.csproj");
        File.WriteAllText(project, "<Project />");
        static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
        var expected = Hash($"scoped-source-state-v1\n{Source}\nfile\tA.cs\t3\t{Hash("old")}\nfile\tA.csproj\t11\t{Hash("<Project />")}");
        Assert.Equal(expected, Program.ComputeArtifactScope(Source, project, null));
        var cold = Open();
        Assert.Equal(expected, Program.ComputeArtifactScope(Source, project, cold));
        cold.Save();
        var warm = Open();
        Assert.Equal(expected, Program.ComputeArtifactScope(Source, project, warm));
        Assert.True(warm.Hits >= 2);
        Assert.Equal(0, warm.Misses);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PreservedLengthAndWriteTimeDoNotHideEdits(bool replace)
    {
        var before = Seed();
        var time = File.GetLastWriteTimeUtc(FilePath);
        Thread.Sleep(35); // Cross the NTFS clock tick for the in-place edit.
        if (replace)
        {
            File.WriteAllText(FilePath + ".new", "new");
            File.Move(FilePath + ".new", FilePath, overwrite: true);
        }
        else
            File.WriteAllText(FilePath, "new");
        File.SetLastWriteTimeUtc(FilePath, time);
        var warm = Open();
        Assert.NotEqual(before, ScopedHashCache.ContentStamp(FilePath, warm));
        Assert.Equal(1, warm.Misses);
    }

    [Theory]
    [InlineData("Path")]
    [InlineData("Length")]
    [InlineData("WriteTicks")]
    [InlineData("ChangeTime")]
    [InlineData("Volume")]
    [InlineData("Index")]
    public void EveryIdentityFieldIsRequired(string field)
    {
        var expected = Seed();
        var doc = JsonNode.Parse(File.ReadAllText(CachePath))!;
        var entries = doc["Entries"]!.AsObject();
        if (field == "Path")
        {
            entries.Remove(FilePath, out var entry);
            entries.Add(FilePath + ".other", entry);
        }
        else
        {
            var key = entries[FilePath]!["Key"]!;
            key[field] = key[field]!.GetValue<ulong>() ^ 1UL;
        }
        doc["Checksum"] = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(entries)));
        File.WriteAllText(CachePath, doc.ToJsonString());
        var warm = Open();
        Assert.Equal(expected, ScopedHashCache.ContentStamp(FilePath, warm));
        Assert.Equal(0, warm.Unusable);
        Assert.Equal(1, warm.Misses);
    }

    [Theory]
    [InlineData("locked")]
    [InlineData("truncated")]
    [InlineData("version")]
    [InlineData("checksum")]
    public void BadCacheIsDiscarded(string kind)
    {
        var expected = Seed();
        var doc = JsonNode.Parse(File.ReadAllText(CachePath))!;
        if (kind == "version")
            doc["SchemaVersion"] = 2;
        if (kind == "checksum")
            doc["Entries"]![FilePath]!["Sha256"] = new string('0', 64);
        File.WriteAllText(CachePath, kind == "truncated" ? "{" : doc.ToJsonString());
        using var locked = kind == "locked" ? File.Open(CachePath, FileMode.Open, FileAccess.Read, FileShare.None) : null;
        var warm = Open();
        Assert.Equal(expected, ScopedHashCache.ContentStamp(FilePath, warm));
        Assert.Equal(1, warm.Misses);
        Assert.Equal(1, warm.Unusable);
    }

    [Fact]
    public void SaveDropsUntouchedAndDeletedFiles()
    {
        Seed();
        var warm = Open();
        var other = Path.Join(Source, "B.cs");
        File.WriteAllText(other, "source");
        ScopedHashCache.ContentStamp(other, warm);
        File.Delete(other);
        warm.Save();
        Assert.Empty(JsonNode.Parse(File.ReadAllText(CachePath))!["Entries"]!.AsObject());
    }

    [Fact]
    public void BlockedReplacementPreservesPreviousDocument()
    {
        Seed();
        var previous = File.ReadAllText(CachePath);
        var warm = Open();
        using (File.OpenRead(CachePath))
            warm.Save();
        Assert.Equal(1, warm.Unusable);
        Assert.Equal(previous, File.ReadAllText(CachePath));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(CachePath)!));
    }

    [Fact]
    public void InstallerInsideCheckoutDoesNotWriteSourceState()
    {
        Directory.CreateDirectory(Path.Join(_root, ".git"));
        var cache = Open();
        ScopedHashCache.ContentStamp(FilePath, cache);
        cache.Save();
        Assert.False(File.Exists(CachePath));
        Assert.Equal(1, cache.Misses);
    }

    [Fact]
    public void SigningNeitherReusesNorRewritesCache()
    {
        var expected = Seed();
        var signed = new ScopedHashCache(_root, releaseSigning: true);
        Assert.Equal(expected, ScopedHashCache.ContentStamp(FilePath, signed));
        Assert.Equal(1, signed.Misses);
        File.Delete(FilePath);
        var previous = File.ReadAllText(CachePath);
        signed.Save();
        Assert.Equal(previous, File.ReadAllText(CachePath));
    }
}

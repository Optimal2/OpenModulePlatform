namespace OpenModulePlatform.Bootstrapper.Tests;

public sealed class NpmRestoreTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("npm-restore-").FullName;
    private string Modules => Path.Join(_root, "node_modules");
    private string Stamp => Path.Join(Modules, NpmRestore.StampName);
    private string Hidden => Path.Join(Modules, ".package-lock.json");
    private int _calls;

    public NpmRestoreTests()
    {
        File.WriteAllText(Path.Join(_root, "package.json"), "{}");
        File.WriteAllText(Path.Join(_root, "package-lock.json"), "{}");
        Ensure();
        Assert.True(File.Exists(Stamp));
    }

    private void Ensure(string node = "22", string npm = "10")
    {
        var lines = new List<string>();
        NpmRestore.Ensure(_root, () => (node, npm), () =>
        {
            Assert.False(File.Exists(Stamp));
            _calls++;
            Directory.CreateDirectory(Modules);
            File.WriteAllText(Hidden, "{}");
        }, lines.Add);
        Assert.Single(lines);
    }

    [Fact]
    public void MatchingStampSkipsInstall()
    {
        Ensure();
        Assert.Equal(1, _calls);
    }

    [Theory]
    [InlineData("package.json")]
    [InlineData("package-lock.json")]
    [InlineData("node")]
    [InlineData("npm")]
    [InlineData("hidden")]
    [InlineData("missing hidden")]
    [InlineData("missing modules")]
    [InlineData("missing stamp")]
    [InlineData("corrupt stamp")]
    public void ChangesRequireInstall(string change)
    {
        switch (change)
        {
            case "hidden": File.AppendAllText(Hidden, " "); break;
            case "missing hidden": File.Delete(Hidden); break;
            case "missing modules": Directory.Delete(Modules, true); break;
            case "missing stamp": File.Delete(Stamp); break;
            case "corrupt stamp": File.WriteAllText(Stamp, "{"); break;
            case "node": case "npm": break;
            default: File.AppendAllText(Path.Join(_root, change), " "); break;
        }
        Ensure(change == "node" ? "23" : "22", change == "npm" ? "11" : "10");
        Assert.Equal(2, _calls);
    }

    [Fact]
    public void UnreadableStampRequiresInstall()
    {
        using var locked = File.Open(Stamp, FileMode.Open, FileAccess.Read, FileShare.Delete);
        NpmRestore.Ensure(_root, () => ("22", "10"), () =>
        {
            locked.Dispose();
            _calls++;
        }, _ => { });
        Assert.Equal(2, _calls);
    }

    [Fact]
    public void MissingVersionCannotProduceReusableStamp()
    {
        Ensure(npm: "");
        Assert.False(File.Exists(Stamp));
        Ensure();
        Assert.Equal(3, _calls);
    }

    [Theory]
    [InlineData("package-lock.json")]
    [InlineData("package.json")]
    public void MissingManifestForcesInstallWithoutWritingStamp(string manifest)
    {
        File.Delete(Path.Join(_root, manifest));
        Ensure();
        Assert.False(File.Exists(Stamp));
        Assert.Equal(2, _calls);
    }

    [Fact]
    public void ManifestChangedDuringInstallCannotProduceReusableStamp()
    {
        NpmRestore.Ensure(_root, () => ("23", "10"),
            () => File.AppendAllText(Path.Join(_root, "package.json"), " "), _ => { });
        Assert.False(File.Exists(Stamp));
    }

    [Fact]
    public void FailedInstallCannotLeaveOldStamp()
    {
        Assert.Throws<IOException>(() => NpmRestore.Ensure(_root, () => ("23", "10"), () =>
        {
            Assert.False(File.Exists(Stamp));
            throw new IOException();
        }, _ => { }));
        Assert.False(File.Exists(Stamp));
        Ensure();
        Assert.Equal(2, _calls);
    }

    public void Dispose() => Directory.Delete(_root, true);
}

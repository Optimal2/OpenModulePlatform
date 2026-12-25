namespace OpenModulePlatform.Bootstrapper.Tests;

public sealed class RuntimeDirectoryRemovalTests : IDisposable
{
    private readonly string _testRoot = Path.Join(Path.GetTempPath(), "omp-runtime-removal-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_testRoot))
        {
            Directory.Delete(_testRoot, recursive: true);
        }
    }

    [Fact]
    public void HostAgentBackupsAreRemovedAndOtherFoldersAreKept()
    {
        var installPath = CreateDirectory("Agent", "HostAgent");
        var servicesRoot = CreateDirectory("Services");
        var installBackup = CreateDirectory("AgentBackups", "HostAgent-20260101-000000Z");
        var servicesBackup = CreateDirectory("ServicesBackups", "HostAgent-1.2.3-20260102-000000Z-2");
        var unrelated = CreateDirectory("ServicesBackups", "Other");
        var config = new BootstrapConfig
        {
            HostAgent = new HostAgentInstallOptions { InstallPath = installPath, ServicesRoot = servicesRoot }
        };

        Program.RemoveRuntimeDirectories(config);

        Assert.False(Directory.Exists(installPath));
        Assert.False(Directory.Exists(servicesRoot));
        Assert.False(Directory.Exists(installBackup));
        Assert.False(Directory.Exists(servicesBackup));
        Assert.True(Directory.Exists(unrelated));
    }

    [Fact]
    public void BackupsOfACustomInstallFolderNameAreRemoved()
    {
        var installPath = CreateDirectory("Agent", "Production");
        var backup = CreateDirectory("AgentBackups", "Production-20260101-000000Z");
        File.WriteAllText(Path.Join(backup, "hostagent.credentials.json"), "{}");
        var sameNameWithoutHostAgentFiles = CreateDirectory("AgentBackups", "Production-notes");
        var otherInstall = CreateDirectory("AgentBackups", "Staging-20260101-000000Z");
        File.WriteAllText(Path.Join(otherInstall, "hostagent.credentials.json"), "{}");

        Program.RemoveRuntimeDirectories(new BootstrapConfig
        {
            HostAgent = new HostAgentInstallOptions { InstallPath = installPath }
        });

        Assert.False(Directory.Exists(backup));
        Assert.True(Directory.Exists(sameNameWithoutHostAgentFiles));
        Assert.True(Directory.Exists(otherInstall));
    }

    [Fact]
    public void NetworkPathIsSkippedAndLocalFoldersAreStillRemoved()
    {
        var servicesRoot = CreateDirectory("Services");
        var config = new BootstrapConfig
        {
            // A share root would be refused as unsafe if it were not skipped first.
            ArtifactStoreRoot = @"\\server.invalid\share",
            HostAgent = new HostAgentInstallOptions { ServicesRoot = servicesRoot }
        };

        Program.RemoveRuntimeDirectories(config);

        Assert.False(Directory.Exists(servicesRoot));
    }

    [Fact]
    public void DriveRootIsStillRefused()
    {
        // A drive that does not exist, so that a missing check could never delete anything.
        var usedDrives = Environment.GetLogicalDrives();
        var driveRoot = Enumerable.Range('D', 'Z' - 'D' + 1)
            .Select(static letter => (char)letter + @":\")
            .First(root => !usedDrives.Contains(root, StringComparer.OrdinalIgnoreCase));
        var config = new BootstrapConfig { ArtifactStoreRoot = driveRoot };

        Assert.Throws<InvalidOperationException>(() => Program.RemoveRuntimeDirectories(config));
    }

    private string CreateDirectory(params string[] parts)
    {
        var path = Path.Join([_testRoot, .. parts]);
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Join(path, "content.txt"), "content");
        return path;
    }
}

namespace OpenModulePlatform.Installation.Tests;

[Collection(InstallOutputTestCollection.Name)]
public sealed class HostAgentFailedUpdateRecoveryTests : IDisposable
{
    private const string ServiceName = "OMP.HostAgent.1.2.3";

    private readonly string _testRoot = Path.Join(
        Path.GetTempPath(),
        "omp-hostagent-recovery-tests-" + Guid.NewGuid().ToString("N"));

    private readonly IInstallProgress _originalProgress = InstallOutput.Current;
    private readonly CollectingProgress _progress = new();
    private readonly string _installPath;
    private readonly string _installedFile;

    public HostAgentFailedUpdateRecoveryTests()
    {
        _installPath = Path.Join(_testRoot, "Services", "HostAgent");
        _installedFile = Path.Join(_installPath, "app.dll");
        Directory.CreateDirectory(_installPath);
        File.WriteAllText(_installedFile, "new");
        InstallOutput.Current = _progress;
    }

    public void Dispose()
    {
        InstallOutput.Current = _originalProgress;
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
    public void FilesAreRestoredBeforeTheServiceIsStarted()
    {
        var backupPath = Path.Join(_testRoot, "ServicesBackups", "HostAgent-old");
        Directory.CreateDirectory(backupPath);
        File.WriteAllText(Path.Join(backupPath, "app.dll"), "old");
        var started = new List<string>();

        InstallationEngine.RecoverFailedHostAgentUpdate(
            _installPath,
            installChanged: true,
            backupPath,
            [ServiceIn(_installPath, ServiceName)],
            name => started.Add($"{name}:{File.ReadAllText(_installedFile)}"));

        Assert.Equal([$"{ServiceName}:old"], started);
        Assert.Empty(_progress.ErrorLines);
    }

    [Theory]
    [InlineData("old", true)]
    [InlineData("new", false)]
    public void ALockedFileStopsNeitherTheOtherFilesNorAnUnchangedInstall(string lockedContent, bool restored)
    {
        // The name sorts first, so the restore meets the locked file before the others.
        var lockedFile = Path.Join(_installPath, "a-locked.dll");
        File.WriteAllText(lockedFile, lockedContent);
        var backupPath = Path.Join(_testRoot, "ServicesBackups", "HostAgent-old");
        Directory.CreateDirectory(backupPath);
        File.WriteAllText(Path.Join(backupPath, "a-locked.dll"), "old");
        File.WriteAllText(Path.Join(backupPath, "app.dll"), "old");
        var started = new List<string>();

        using (new FileStream(lockedFile, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            InstallationEngine.RecoverFailedHostAgentUpdate(
                _installPath,
                installChanged: true,
                backupPath,
                [ServiceIn(_installPath, ServiceName)],
                started.Add);
        }

        Assert.Equal("old", File.ReadAllText(_installedFile));
        Assert.Equal(restored ? [ServiceName] : [], started);
        Assert.Equal(!restored, _progress.ErrorLines.Exists(static line => line.Contains("a-locked.dll", StringComparison.Ordinal)));
    }

    [Fact]
    public void FailureBeforeAnyFileChangedOnlyStartsTheService()
    {
        var started = new List<string>();

        InstallationEngine.RecoverFailedHostAgentUpdate(
            _installPath,
            installChanged: false,
            backupPath: string.Empty,
            [ServiceIn(_installPath, ServiceName)],
            started.Add);

        Assert.Equal([ServiceName], started);
        Assert.Empty(_progress.ErrorLines);
    }

    [Fact]
    public void ChangedInstallWithoutBackupIsReportedAndNotStarted()
    {
        const string otherService = "OMP.HostAgent";
        var started = new List<string>();

        InstallationEngine.RecoverFailedHostAgentUpdate(
            _installPath,
            installChanged: true,
            backupPath: string.Empty,
            [
                ServiceIn(_installPath, ServiceName),
                ServiceIn(Path.Join(_testRoot, "Services", "Other"), otherService)
            ],
            started.Add);

        Assert.Equal([otherService], started);
        Assert.Contains(ServiceName, Assert.Single(_progress.ErrorLines), StringComparison.Ordinal);
    }

    [Fact]
    public void FailedStartIsReportedInsteadOfThrown()
    {
        InstallationEngine.RecoverFailedHostAgentUpdate(
            _installPath,
            installChanged: false,
            backupPath: string.Empty,
            [ServiceIn(_installPath, ServiceName)],
            static _ => throw new InvalidOperationException("start refused"));

        var error = Assert.Single(_progress.ErrorLines);
        Assert.Contains(ServiceName, error, StringComparison.Ordinal);
        Assert.Contains("start refused", error, StringComparison.Ordinal);
    }

    private static WindowsServiceCandidate ServiceIn(string directory, string name)
        => new(name, Path.Join(directory, InstallationEngine.HostAgentWindowsServiceExecutableName));

    private sealed class CollectingProgress : IInstallProgress
    {
        public List<string> ErrorLines { get; } = [];

        public void Info(string message)
        {
        }

        public void Error(string message) => ErrorLines.Add(message);
    }
}

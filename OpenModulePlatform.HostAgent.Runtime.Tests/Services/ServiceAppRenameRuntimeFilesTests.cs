using Microsoft.Extensions.Logging.Abstractions;
using OpenModulePlatform.HostAgent.Runtime.Models;
using OpenModulePlatform.HostAgent.Runtime.Services;

namespace OpenModulePlatform.HostAgent.Runtime.Tests.Services;

/// <summary>
/// A renamed service app keeps the runtime-local files an ordinary upgrade preserves, and a
/// previous directory that cannot be removed does not keep the renamed service down.
/// </summary>
public sealed class ServiceAppRenameRuntimeFilesTests : IDisposable
{
    private const string HostKey = "test-host";
    private const string OldName = "backend";
    private const string NewName = "OMP.xSample2.Backend";
    private const string ExecutableName = "xSample2.Backend.exe";
    private const string StopMarkerPath = "App_Data/omp-runtime-stopped-for-deployment.json";

    private readonly string _root = Directory.CreateTempSubdirectory("omp-serviceapp-rename-tests-").FullName;
    private readonly ServiceAppDeploymentServiceTests.FakeWindowsServiceControl _control = new();
    private readonly FakeOmpHostArtifactRepository _repository = new();

    private string OldPath => Path.Join(_root, OldName);

    private string NewPath => Path.Join(_root, NewName);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup of temp test artifacts.
        }
    }

    [WindowsTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Rename_CarriesRuntimeLocalFilesToTheNewDirectory(bool quarantineEnabled)
    {
        var service = CreateScenario(quarantineEnabled);
        WriteFile(OldPath, "App_Data/nested/state.db", "state");
        WriteFile(OldPath, "logs/service.log", "log");
        WriteFile(OldPath, "appsettings.Local.json", "{\"local\":true}");
        WriteFile(OldPath, "appsettings.json", "{\"staleGeneratedSetting\":true}");
        WriteFile(OldPath, StopMarkerPath, "{}");
        WriteFile(OldPath, "removed-in-artifact.dll", "stale");

        await service.DeployDesiredServiceAppsAsync(HostKey, CancellationToken.None);

        Assert.Equal("state", ReadFile(NewPath, "App_Data/nested/state.db"));
        Assert.Equal("log", ReadFile(NewPath, "logs/service.log"));
        Assert.Equal("{\"local\":true}", ReadFile(NewPath, "appsettings.Local.json"));
        Assert.DoesNotContain("staleGeneratedSetting", ReadFile(NewPath, "appsettings.json"), StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Join(NewPath, StopMarkerPath)));
        Assert.False(File.Exists(Path.Join(NewPath, "removed-in-artifact.dll")));

        Assert.False(Directory.Exists(OldPath));
        var quarantineRoot = Path.Join(_root, MaintenanceQuarantine.DefaultFolderName);
        if (quarantineEnabled)
        {
            var quarantined = Assert.Single(Directory.GetDirectories(quarantineRoot));
            Assert.Equal("state", ReadFile(quarantined, "App_Data/nested/state.db"));
        }
        else
        {
            Assert.False(Directory.Exists(quarantineRoot));
        }

        AssertRenamedServiceRuns();
        Assert.Null(_repository.PublishedServiceAppResults[^1].Result.DiagnosticWarningMessage);
    }

    [WindowsFact]
    public async Task Rename_WithHeldFileInTheOldDirectory_StillStartsTheNewService()
    {
        var service = CreateScenario();
        WriteFile(OldPath, "held.bin", "held");

        using (new FileStream(Path.Join(OldPath, "held.bin"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await service.DeployDesiredServiceAppsAsync(HostKey, CancellationToken.None);
        }

        AssertRenamedServiceRuns();
        Assert.True(Directory.Exists(OldPath));
        Assert.Contains(
            "could not be removed",
            _repository.PublishedServiceAppResults[^1].Result.DiagnosticWarningMessage,
            StringComparison.Ordinal);
    }

    [WindowsFact]
    public async Task Rename_NeverOverwritesFilesInTheNewDirectory_AndKeepsTheOldCopy()
    {
        var service = CreateScenario();
        WriteFile(OldPath, "App_Data/state.db", "old state");
        WriteFile(NewPath, "App_Data/state.db", "existing new state");

        await service.DeployDesiredServiceAppsAsync(HostKey, CancellationToken.None);

        AssertRenamedServiceRuns();
        Assert.Equal("existing new state", ReadFile(NewPath, "App_Data/state.db"));
        Assert.Equal("old state", ReadFile(OldPath, "App_Data/state.db"));
        Assert.Contains(
            "state.db",
            _repository.PublishedServiceAppResults[^1].Result.DiagnosticWarningMessage,
            StringComparison.Ordinal);
    }

    private void AssertRenamedServiceRuns()
    {
        Assert.Single(_control.DeletedServices, OldName);
        Assert.True(_control.IsServiceRunning(NewName));
        var result = _repository.PublishedServiceAppResults[^1].Result;
        Assert.Equal(HostDeploymentStatuses.Succeeded, result.State);
        Assert.Equal(NewName, result.RuntimeName);
    }

    private ServiceAppDeploymentService CreateScenario(bool quarantineEnabled = true)
    {
        var settings = new HostAgentSettings
        {
            DeployServiceApps = true,
            CentralArtifactRoot = _root,
            LocalArtifactCacheRoot = _root,
            ServicesRoot = _root,
            StartServiceAfterServiceAppDeployment = true,
            StopServiceForServiceAppDeployment = true,
            ServiceAppStopTimeoutSeconds = 1,
            ServiceAppStartTimeoutSeconds = 1
        };
        settings.MaintenanceQuarantine.IsEnabled = quarantineEnabled;

        var sourcePath = Path.Join(_root, "source");
        WriteFile(sourcePath, ExecutableName, string.Empty);
        WriteFile(OldPath, ExecutableName, string.Empty);

        var appInstanceId = Guid.NewGuid();
        _repository.DesiredServiceAppDeployments.Add(new ServiceAppDeploymentDescriptor
        {
            HostId = Guid.NewGuid(),
            HostKey = HostKey,
            AppInstanceId = appInstanceId,
            AppInstanceKey = $"test-app-{appInstanceId:N}",
            ModuleInstanceKey = $"module-{appInstanceId:N}",
            DisplayName = "OMP xSample Backend",
            ArtifactId = 42,
            Version = "1.0.0",
            SourceLocalPath = sourcePath,
            InstallationName = NewName,
            DeployedArtifactId = 42,
            DeploymentState = HostDeploymentStatuses.Succeeded,
            DeployedSourceLocalPath = sourcePath,
            DeployedTargetPath = OldPath,
            DeployedRuntimeName = OldName
        });
        _control.SetState(OldName, "STOPPED");

        var optionsMonitor = new FakeOptionsMonitor<HostAgentSettings> { CurrentValue = settings };
        return new ServiceAppDeploymentService(
            optionsMonitor,
            _repository,
            new HostAgentCredentialStoreService(optionsMonitor),
            NullLogger<ServiceAppDeploymentService>.Instance,
            _control);
    }

    private static void WriteFile(string root, string relativePath, string content)
    {
        var path = Path.Join(root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private static string ReadFile(string root, string relativePath)
        => File.ReadAllText(Path.Join(root, relativePath));
}

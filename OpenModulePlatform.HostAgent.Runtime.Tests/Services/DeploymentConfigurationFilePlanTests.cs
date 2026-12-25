using Microsoft.Extensions.Logging.Abstractions;
using OpenModulePlatform.HostAgent.Runtime.Models;
using OpenModulePlatform.HostAgent.Runtime.Services;

namespace OpenModulePlatform.HostAgent.Runtime.Tests.Services;

/// <summary>
/// A file that moves from a config overlay to an artifact configuration file is still
/// supplied by the deployment, so it is neither removed, restored nor reported.
/// </summary>
public sealed class DeploymentConfigurationFilePlanTests : IDisposable
{
    private const string RelativePath = "odv.site.config.js";
    private const string Content = "// site configuration";

    private readonly string _root = ArtifactImportTestScratch.Create("omp-configuration-file-plan-");

    public void Dispose() => ArtifactImportTestScratch.Delete(_root);

    [WindowsFact]
    public async Task WebApp_KeepsAFileThatBecomesAnArtifactConfigurationFile()
    {
        var settings = new HostAgentSettings
        {
            DeployWebApps = true,
            CentralArtifactRoot = Path.Join(_root, "central"),
            LocalArtifactCacheRoot = Path.Join(_root, "cache"),
            IisSiteName = "TestSite",
            EnsureIisSite = false,
            WebAppsRoot = Directory.CreateDirectory(Path.Join(_root, "webapps")).FullName,
            PortalPhysicalPath = Directory.CreateDirectory(Path.Join(_root, "portal")).FullName,
            StopIisAppPoolForWebAppDeployment = false,
            StartIisAppPoolAfterWebAppDeployment = false,
            AppOfflineShutdownDelayMilliseconds = 0,
            WebAppDataProtectionKeyPath = @"\\localhost\omp-dataprotection",
            PortalHealthCheck = new HostAgentPortalHealthCheckSettings { Enabled = false }
        };
        var source = Directory.CreateDirectory(Path.Join(_root, "source")).FullName;
        var target = Directory.CreateDirectory(Path.Join(_root, "target")).FullName;
        await File.WriteAllTextAsync(Path.Join(source, "app.txt"), "content");
        var deployment = new WebAppDeploymentDescriptor
        {
            HostId = Guid.NewGuid(),
            HostKey = "test-host",
            AppInstanceId = Guid.NewGuid(),
            AppInstanceKey = "test-app",
            AppKey = "test-app",
            ModuleInstanceKey = "test-module-instance",
            DisplayName = "Test App",
            ArtifactId = 1,
            Version = "1.0.0",
            SourceLocalPath = source,
            InstallPath = target,
            DeploymentState = HostDeploymentStatuses.Succeeded,
            DeployedArtifactId = 1,
            DeployedSourceLocalPath = source,
            DeployedTargetPath = target,
            DeployedRuntimeName = "TestSite/"
        };
        var repository = new FakeOmpHostArtifactRepository();
        repository.DesiredWebAppDeployments.Add(deployment);
        var service = new WebAppDeploymentService(
            new FakeOptionsMonitor<HostAgentSettings> { CurrentValue = settings },
            repository,
            credentialStore: null!,
            NullLogger<WebAppDeploymentService>.Instance,
            (_, _, _, _) => Task.CompletedTask);

        SupplyFile(repository, deployment.ArtifactId, fromOverlay: true);
        await service.DeployDesiredWebAppsAsync(deployment.HostKey, CancellationToken.None);
        SupplyFile(repository, deployment.ArtifactId, fromOverlay: false);
        await service.DeployDesiredWebAppsAsync(deployment.HostKey, CancellationToken.None);

        AssertFileKept(
            repository.PublishedWebAppResults.Last().Result,
            settings.LocalArtifactCacheRoot,
            target,
            deployment.AppInstanceId);
    }

    [WindowsFact]
    public async Task ServiceApp_KeepsAFileThatBecomesAnArtifactConfigurationFile()
    {
        using var fixture = new ServiceAppDeploymentServiceTests();
        var stateRoot = string.Empty;
        var (service, repository, control, deployment, targetPath) = fixture.CreateScenario(
            configure: settings => stateRoot = settings.LocalArtifactCacheRoot);
        control.SetState(deployment.DeployedRuntimeName!, "RUNNING");

        SupplyFile(repository, deployment.ArtifactId, fromOverlay: true);
        await service.DeployDesiredServiceAppsAsync(deployment.HostKey, CancellationToken.None);
        SupplyFile(repository, deployment.ArtifactId, fromOverlay: false);
        await service.DeployDesiredServiceAppsAsync(deployment.HostKey, CancellationToken.None);

        AssertFileKept(
            repository.PublishedServiceAppResults.Last().Result,
            stateRoot,
            targetPath,
            deployment.AppInstanceId);
    }

    private static void SupplyFile(FakeOmpHostArtifactRepository repository, int artifactId, bool fromOverlay)
    {
        repository.ArtifactConfigurationFiles.Clear();
        repository.ArtifactConfigurationFiles.Add(new ArtifactConfigurationFileDescriptor
        {
            ArtifactConfigurationFileId = 1,
            ArtifactId = artifactId,
            RelativePath = RelativePath,
            FileContent = Content,
            IsOverlayOwnedWholeFile = fromOverlay
        });
    }

    private static void AssertFileKept(
        AppDeploymentResult result,
        string stateRoot,
        string targetPath,
        Guid appInstanceId)
    {
        Assert.Equal(HostDeploymentStatuses.Succeeded, result.State);
        // A planned removal or restoration would leave the already-applied path.
        Assert.False(result.Applied);
        Assert.DoesNotContain(RelativePath, result.DiagnosticWarningMessage ?? string.Empty, StringComparison.Ordinal);
        Assert.Equal(Content, File.ReadAllText(Path.Join(targetPath, RelativePath)));
        var inventory = AppliedOverlayFileInventory.TryRead(stateRoot, targetPath, appInstanceId, out var diagnostic);
        Assert.Null(diagnostic);
        Assert.NotNull(inventory);
        Assert.Empty(inventory.Files);
    }
}

using OpenModulePlatform.HostAgent.Runtime.Models;
using OpenModulePlatform.HostAgent.Runtime.Services;
using ServiceAppServiceCandidate = OpenModulePlatform.HostAgent.Runtime.Services.HostAgentJobProcessor.ServiceAppServiceCandidate;

namespace OpenModulePlatform.HostAgent.Runtime.Tests.Services;

public sealed class OrphanServiceAppDirectoryCleanupTests
{
    [Fact]
    public void ValidateCleanup_AllowsUnownedOrphanDirectory()
    {
        using var root = new TempDirectory();
        var orphan = CreateSubDirectory(root.Path, "OMP.xSample2.Backend");

        var refusal = HostAgentJobProcessor.ValidateOrphanServiceAppDirectoryCleanup(
            CreateSettings(root.Path),
            Array.Empty<ServiceAppDeploymentDescriptor>(),
            Array.Empty<ServiceAppServiceCandidate>(),
            orphan);

        Assert.Null(refusal);
    }

    [Fact]
    public void ValidateCleanup_RefusesDirectoryOutsideServicesRoot()
    {
        using var root = new TempDirectory();
        using var outside = new TempDirectory();
        var outsideDirectory = CreateSubDirectory(outside.Path, "OMP.xSample2.Backend");

        var refusal = HostAgentJobProcessor.ValidateOrphanServiceAppDirectoryCleanup(
            CreateSettings(root.Path),
            Array.Empty<ServiceAppDeploymentDescriptor>(),
            Array.Empty<ServiceAppServiceCandidate>(),
            outsideDirectory);

        Assert.NotNull(refusal);
        Assert.Contains("services root", refusal, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ValidateCleanup_RefusesServicesRootItself()
    {
        using var root = new TempDirectory();

        var refusal = HostAgentJobProcessor.ValidateOrphanServiceAppDirectoryCleanup(
            CreateSettings(root.Path),
            Array.Empty<ServiceAppDeploymentDescriptor>(),
            Array.Empty<ServiceAppServiceCandidate>(),
            root.Path);

        Assert.NotNull(refusal);
    }

    [Fact]
    public void ValidateCleanup_RefusesDirectoryOwnedByActiveAppInstance()
    {
        using var root = new TempDirectory();
        var activePath = CreateSubDirectory(root.Path, "MyActiveService");

        var deployment = new ServiceAppDeploymentDescriptor
        {
            AppInstanceId = Guid.NewGuid(),
            AppInstanceKey = "active-instance",
            InstallationName = "MyActiveService",
            DeployedTargetPath = activePath
        };

        var refusal = HostAgentJobProcessor.ValidateOrphanServiceAppDirectoryCleanup(
            CreateSettings(root.Path),
            new[] { deployment },
            Array.Empty<ServiceAppServiceCandidate>(),
            activePath);

        Assert.NotNull(refusal);
        Assert.Contains("active-instance", refusal, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ValidateCleanup_RefusesDirectoryReferencedByRunningService()
    {
        using var root = new TempDirectory();
        var orphan = CreateSubDirectory(root.Path, "OMP.xSample2.Backend");

        var candidates = new[]
        {
            new ServiceAppServiceCandidate(
                "OMP.xSample2.Backend",
                "RUNNING",
                Path.Join(orphan, "xSample2.Backend.exe"),
                "OMP xSample Backend")
        };

        var refusal = HostAgentJobProcessor.ValidateOrphanServiceAppDirectoryCleanup(
            CreateSettings(root.Path),
            Array.Empty<ServiceAppDeploymentDescriptor>(),
            candidates,
            orphan);

        Assert.NotNull(refusal);
        Assert.Contains("OMP.xSample2.Backend", refusal, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ValidateCleanup_RefusesDirectoryReferencedByStoppedService()
    {
        using var root = new TempDirectory();
        var orphan = CreateSubDirectory(root.Path, "OrphanApp");

        var candidates = new[]
        {
            new ServiceAppServiceCandidate(
                "OrphanApp",
                "STOPPED",
                Path.Join(orphan, "OrphanApp.exe"),
                "Orphan App")
        };

        var refusal = HostAgentJobProcessor.ValidateOrphanServiceAppDirectoryCleanup(
            CreateSettings(root.Path),
            Array.Empty<ServiceAppDeploymentDescriptor>(),
            candidates,
            orphan);

        Assert.NotNull(refusal);
    }

    [Fact]
    public void ValidateCleanup_RefusesHostAgentInstallDirectory()
    {
        using var root = new TempDirectory();
        var hostAgentDirectory = CreateSubDirectory(root.Path, "HostAgent");

        var settings = CreateSettings(root.Path);
        settings.SelfUpgrade.InstallRoot = hostAgentDirectory;

        var refusal = HostAgentJobProcessor.ValidateOrphanServiceAppDirectoryCleanup(
            settings,
            Array.Empty<ServiceAppDeploymentDescriptor>(),
            Array.Empty<ServiceAppServiceCandidate>(),
            hostAgentDirectory);

        Assert.NotNull(refusal);
        Assert.Contains("HostAgent install", refusal, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("OMP.WorkerManager")]
    [InlineData("OpenModulePlatform.WorkerManager.v2")]
    public void ValidateCleanup_RefusesWorkerManagerDirectory(string folderName)
    {
        using var root = new TempDirectory();
        var workerManagerDirectory = CreateSubDirectory(root.Path, folderName);

        var refusal = HostAgentJobProcessor.ValidateOrphanServiceAppDirectoryCleanup(
            CreateSettings(root.Path),
            Array.Empty<ServiceAppDeploymentDescriptor>(),
            Array.Empty<ServiceAppServiceCandidate>(),
            workerManagerDirectory);

        Assert.NotNull(refusal);
    }

    [Fact]
    public void ValidateCleanup_RefusesConfiguredLegacyWorkerManagerDirectory()
    {
        using var root = new TempDirectory();
        var workerManagerDirectory = CreateSubDirectory(root.Path, "Legacy.WorkerManager.v2");
        var settings = CreateSettings(root.Path);
        settings.LegacyWorkerManagerServiceNamePrefixes = ["Legacy.WorkerManager"];

        var refusal = HostAgentJobProcessor.ValidateOrphanServiceAppDirectoryCleanup(
            settings,
            Array.Empty<ServiceAppDeploymentDescriptor>(),
            Array.Empty<ServiceAppServiceCandidate>(),
            workerManagerDirectory);

        Assert.NotNull(refusal);
        Assert.Contains("protected platform service", refusal, StringComparison.Ordinal);
    }

    [Fact]
    public void ValidateCleanup_DoesNotProtectUnconfiguredLegacyWorkerManagerDirectory()
    {
        using var root = new TempDirectory();
        var directory = CreateSubDirectory(root.Path, "Legacy.WorkerManager.v2");

        var refusal = HostAgentJobProcessor.ValidateOrphanServiceAppDirectoryCleanup(
            CreateSettings(root.Path),
            Array.Empty<ServiceAppDeploymentDescriptor>(),
            Array.Empty<ServiceAppServiceCandidate>(),
            directory);

        Assert.True(
            refusal is null || !refusal.Contains("protected platform service", StringComparison.Ordinal),
            $"An unconfigured prefix must not be protected as a platform service: {refusal}");
    }

    [Fact]
    public void ValidateCleanup_RefusesActiveHostAgentServiceNameDirectory()
    {
        using var root = new TempDirectory();
        var directory = CreateSubDirectory(root.Path, "OMP.HostAgent");

        var refusal = HostAgentJobProcessor.ValidateOrphanServiceAppDirectoryCleanup(
            CreateSettings(root.Path),
            Array.Empty<ServiceAppDeploymentDescriptor>(),
            Array.Empty<ServiceAppServiceCandidate>(),
            directory);

        Assert.NotNull(refusal);
    }

    [Fact]
    public void ValidateCleanup_RefusesWhenServicesRootNotConfigured()
    {
        using var root = new TempDirectory();
        var orphan = CreateSubDirectory(root.Path, "OrphanApp");

        var refusal = HostAgentJobProcessor.ValidateOrphanServiceAppDirectoryCleanup(
            CreateSettings(string.Empty),
            Array.Empty<ServiceAppDeploymentDescriptor>(),
            Array.Empty<ServiceAppServiceCandidate>(),
            orphan);

        Assert.NotNull(refusal);
    }

    [Fact]
    public void ValidateCleanup_RefusesNestedLocalArtifactCacheRoot()
    {
        // Hard guard, independent of detection: the remediation path must refuse the
        // configured artifact cache root even when a (broken) detection flagged it.
        using var root = new TempDirectory();
        var cacheRoot = CreateSubDirectory(root.Path, "ArtifactCache");

        var settings = CreateSettings(root.Path);
        settings.LocalArtifactCacheRoot = cacheRoot;

        var refusal = HostAgentJobProcessor.ValidateOrphanServiceAppDirectoryCleanup(
            settings,
            Array.Empty<ServiceAppDeploymentDescriptor>(),
            Array.Empty<ServiceAppServiceCandidate>(),
            cacheRoot);

        Assert.NotNull(refusal);
        Assert.Contains("artifact cache", refusal, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ValidateCleanup_RefusesDirectoryUnderLocalArtifactCacheRoot()
    {
        using var root = new TempDirectory();
        var cacheRoot = CreateSubDirectory(root.Path, "ArtifactCache");
        var cacheSubDirectory = CreateSubDirectory(cacheRoot, "omp_someapp");

        var settings = CreateSettings(root.Path);
        settings.LocalArtifactCacheRoot = cacheRoot;

        var refusal = HostAgentJobProcessor.ValidateOrphanServiceAppDirectoryCleanup(
            settings,
            Array.Empty<ServiceAppDeploymentDescriptor>(),
            Array.Empty<ServiceAppServiceCandidate>(),
            cacheSubDirectory);

        Assert.NotNull(refusal);
        Assert.Contains("artifact cache", refusal, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ValidateCleanup_RefusesDirectoryContainingLocalArtifactCacheRoot()
    {
        using var root = new TempDirectory();
        var parent = CreateSubDirectory(root.Path, "Shared");
        var cacheRoot = CreateSubDirectory(parent, "ArtifactCache");

        var settings = CreateSettings(root.Path);
        settings.LocalArtifactCacheRoot = cacheRoot;

        var refusal = HostAgentJobProcessor.ValidateOrphanServiceAppDirectoryCleanup(
            settings,
            Array.Empty<ServiceAppDeploymentDescriptor>(),
            Array.Empty<ServiceAppServiceCandidate>(),
            parent);

        Assert.NotNull(refusal);
        Assert.Contains("artifact cache", refusal, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ValidateCleanup_RefusesTheMaintenanceQuarantine()
    {
        using var root = new TempDirectory();
        var quarantine = CreateSubDirectory(root.Path, MaintenanceQuarantine.DefaultFolderName);
        var quarantined = CreateSubDirectory(quarantine, "OMP.Old__20261007-120000__finding-1");

        foreach (var candidate in new[] { quarantine, quarantined })
        {
            var refusal = HostAgentJobProcessor.ValidateOrphanServiceAppDirectoryCleanup(
                CreateSettings(root.Path),
                Array.Empty<ServiceAppDeploymentDescriptor>(),
                Array.Empty<ServiceAppServiceCandidate>(),
                candidate);

            Assert.NotNull(refusal);
            Assert.Contains("quarantine", refusal, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void ValidateCleanup_RefusesADirectoryOwnedByADisabledInstance()
    {
        using var root = new TempDirectory();
        var paused = CreateSubDirectory(root.Path, "OMP.Paused");
        var owned = new[] { new ServiceAppDeploymentDescriptor { AppInstanceKey = "paused", DeployedTargetPath = paused } };

        var refusal = HostAgentJobProcessor.ValidateOrphanServiceAppDirectoryCleanup(
            CreateSettings(root.Path),
            Array.Empty<ServiceAppDeploymentDescriptor>(),
            owned,
            Array.Empty<ServiceAppServiceCandidate>(),
            paused);

        Assert.NotNull(refusal);
        Assert.Contains("owned by AppInstance 'paused'", refusal, StringComparison.Ordinal);
    }

    [Fact]
    public void ValidateCleanup_RefusesADirectoryBelowAnAllowedDirectory()
    {
        using var root = new TempDirectory();
        var rigs = CreateSubDirectory(root.Path, "Rigs");
        var rig = CreateSubDirectory(rigs, "Customer-Sim");
        var settings = CreateSettings(root.Path);
        settings.MaintenanceAllowedDirectories.Add(rigs);

        var refusal = HostAgentJobProcessor.ValidateOrphanServiceAppDirectoryCleanup(
            settings,
            Array.Empty<ServiceAppDeploymentDescriptor>(),
            Array.Empty<ServiceAppServiceCandidate>(),
            rig);

        Assert.NotNull(refusal);
        Assert.Contains("MaintenanceAllowedDirectories", refusal, StringComparison.Ordinal);
    }

    private static string CreateSubDirectory(string root, string name)
    {
        var path = Path.Join(root, name);
        Directory.CreateDirectory(path);
        return path;
    }

    private static HostAgentSettings CreateSettings(string servicesRoot)
    {
        return new HostAgentSettings
        {
            ServicesRoot = servicesRoot,
            ServiceName = "OMP.HostAgent"
        };
    }

    private sealed class TempDirectory : IDisposable
    {
        public string Path { get; }

        public TempDirectory()
        {
            Path = System.IO.Path.Join(
                System.IO.Path.GetTempPath(),
                $"omp-orphan-cleanup-test-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path);
        }

        public void Dispose()
        {
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, recursive: true);
            }
        }
    }
}

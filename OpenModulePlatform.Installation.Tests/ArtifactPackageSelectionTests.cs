namespace OpenModulePlatform.Installation.Tests;

/// <summary>
/// Which package version an install run uses when the host profile and the package folder
/// name different versions of the same artifact.
/// </summary>
public sealed class ArtifactPackageSelectionTests : IDisposable
{
    private readonly string _payloadRoot = Path.Join(Path.GetTempPath(), "omp-package-selection-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_payloadRoot))
            {
                Directory.Delete(_payloadRoot, recursive: true);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup of the temp work root.
        }
    }

    [Fact]
    public void A_missing_configured_package_is_not_replaced_by_an_older_one()
    {
        WritePackage("web-app", "1.2.0");
        var artifact = Artifact("web-app", "1.3.0");
        var source = artifact.Source;
        var target = artifact.Target;
        var config = new BootstrapConfig { Artifacts = [artifact] };

        var messages = InstallationEngine.SelectLatestAvailableArtifactPackages(config, _payloadRoot);

        Assert.Equal(source, artifact.Source);
        Assert.Equal(target, artifact.Target);
        var message = Assert.Single(messages);
        Assert.Contains("kept configured version 1.3.0", message, StringComparison.Ordinal);
        Assert.Contains("1.2.0", message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_missing_configured_host_agent_package_is_not_replaced_by_an_older_one()
    {
        WritePackage("host-agent", "1.2.0");
        var artifact = Artifact("host-agent", "1.3.0");
        var source = artifact.Source;
        var config = new BootstrapConfig
        {
            Artifacts = [artifact],
            HostAgent = new HostAgentInstallOptions { PackagePath = source }
        };

        InstallationEngine.SelectLatestAvailableArtifactPackages(config, _payloadRoot);

        Assert.Equal(source, artifact.Source);
        Assert.Equal(source, config.HostAgent.PackagePath);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_newer_available_package_replaces_the_configured_one(bool configuredPackageExists)
    {
        WritePackage("web-app", "1.10.0");
        if (configuredPackageExists)
        {
            WritePackage("web-app", "1.9.0");
        }

        var artifact = Artifact("web-app", "1.9.0");
        var config = new BootstrapConfig { Artifacts = [artifact] };

        InstallationEngine.SelectLatestAvailableArtifactPackages(config, _payloadRoot);

        Assert.EndsWith("__1.10.0.zip", artifact.Source, StringComparison.Ordinal);
        Assert.Equal("web/selection/1.10.0", artifact.Target);
    }

    private static string PackageName(string packageType, string version)
        => $"selection-module__selection-app__{packageType}__site__{version}.zip";

    private static ArtifactPayloadOptions Artifact(string packageType, string version)
        => new()
        {
            Source = "data/global/artifacts/" + PackageName(packageType, version),
            Target = "web/selection/" + version
        };

    private void WritePackage(string packageType, string version)
    {
        // Only the file name takes part in the selection.
        var artifactsRoot = InstallationEngine.ResolvePackageArtifactsRoot(_payloadRoot);
        Directory.CreateDirectory(artifactsRoot);
        File.WriteAllText(Path.Join(artifactsRoot, PackageName(packageType, version)), string.Empty);
    }
}

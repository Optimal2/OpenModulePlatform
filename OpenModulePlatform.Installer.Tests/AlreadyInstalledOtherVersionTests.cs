using OpenModulePlatform.Installation;
using OpenModulePlatform.Installer.Core;

namespace OpenModulePlatform.Installer.Tests;

public sealed class AlreadyInstalledOtherVersionTests : IDisposable
{
    private readonly string _servicesRoot = Path.Join(Path.GetTempPath(), "omp-already-installed-" + Guid.NewGuid().ToString("N"));

    public AlreadyInstalledOtherVersionTests() => Directory.CreateDirectory(_servicesRoot);

    [Theory]
    [InlineData("OMP.HostAgent")]
    [InlineData("OMP.HostAgent.0.3.1")]
    public void Service_of_any_version_means_already_installed(string installedService)
        => Assert.True(AlreadyInstalledDetector.IsAlreadyInstalled(CreateConfig(), () => ["Spooler", installedService]));

    [Theory]
    [InlineData("HostAgent-0.3.1")]
    [InlineData("HostAgent")]
    public void HostAgent_folder_of_any_version_means_already_installed(string folder)
    {
        var path = Directory.CreateDirectory(Path.Join(_servicesRoot, folder)).FullName;
        File.WriteAllText(Path.Join(path, InstallationEngine.HostAgentWindowsServiceExecutableName), string.Empty);

        Assert.True(AlreadyInstalledDetector.IsAlreadyInstalled(CreateConfig(), () => []));
    }

    [Fact]
    public void Versioned_folder_is_found_next_to_the_install_path_without_a_services_root()
    {
        var path = Directory.CreateDirectory(Path.Join(_servicesRoot, "HostAgent-0.3.1")).FullName;
        File.WriteAllText(Path.Join(path, InstallationEngine.HostAgentWindowsServiceExecutableName), string.Empty);
        var config = CreateConfig();
        config.HostAgent.ServicesRoot = string.Empty;

        Assert.True(AlreadyInstalledDetector.IsAlreadyInstalled(config, () => []));
    }

    [Fact]
    public void Unrelated_services_and_empty_folders_mean_first_install()
    {
        Directory.CreateDirectory(Path.Join(_servicesRoot, "HostAgent-0.3.1"));

        Assert.False(AlreadyInstalledDetector.IsAlreadyInstalled(
            CreateConfig(),
            () => ["Spooler", "OMP.HostAgent.Sentinel", "OMP.HostAgentTools"]));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Legacy_prefixed_service_means_already_installed_only_when_configured(bool configured)
    {
        var config = CreateConfig();
        if (configured)
        {
            config.HostAgent.LegacyHostAgentServiceNamePrefixes = ["Legacy.HostAgent"];
        }

        Assert.Equal(
            configured,
            AlreadyInstalledDetector.IsAlreadyInstalled(config, () => ["Spooler", "Legacy.HostAgent.0.9.0"]));
    }

    public void Dispose() => Directory.Delete(_servicesRoot, recursive: true);

    private BootstrapConfig CreateConfig() => new()
    {
        HostAgent = new HostAgentInstallOptions
        {
            ServiceName = "OMP.HostAgent",
            InstallPath = Path.Join(_servicesRoot, "HostAgent"),
            ServicesRoot = _servicesRoot
        }
    };
}

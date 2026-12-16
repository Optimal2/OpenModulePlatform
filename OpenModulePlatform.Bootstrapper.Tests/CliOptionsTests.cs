using Xunit;

namespace OpenModulePlatform.Bootstrapper.Tests;

public sealed class CliOptionsTests
{
    [Theory]
    [InlineData("--sync-package-objects")]
    [InlineData("--refresh-and-stage-package")]
    public void Parse_PackageOperations_RequireExplicitReleaseSigning(string operation)
    {
        Assert.False(CliOptions.Parse([operation, "--config", "bootstrap.json"]).ReleaseSigning);
        Assert.True(CliOptions.Parse([operation, "--release-signing", "--config", "bootstrap.json"]).ReleaseSigning);
    }

    [Theory]
    [InlineData("--refresh-installer-package")]
    [InlineData("--check-developer-source-status")]
    [InlineData("--upgrade-or-complete")]
    public void Parse_ReleaseSigningOnOtherOperations_Throws(string operation)
    {
        var exception = Assert.Throws<InvalidOperationException>(
            () => CliOptions.Parse([operation, "--release-signing", "--config", "bootstrap.json"]));

        Assert.Contains("--release-signing requires", exception.Message);
    }

    [Fact]
    public void Parse_RefreshAndStagePackageWithReleaseSigningAndSkipRefresh_Throws()
    {
        var exception = Assert.Throws<InvalidOperationException>(
            () => CliOptions.Parse(["--refresh-and-stage-package", "--release-signing", "--skip-refresh", "--config", "bootstrap.json"]));

        Assert.Contains("--release-signing cannot be combined with --skip-refresh", exception.Message);
    }

    [Fact]
    public void Parse_RefreshAndStagePackageWithReleaseSigningWithoutSkipRefresh_Succeeds()
    {
        var options = CliOptions.Parse(["--refresh-and-stage-package", "--release-signing", "--config", "bootstrap.json"]);

        Assert.True(options.RefreshAndStagePackage);
        Assert.True(options.ReleaseSigning);
        Assert.False(options.SkipRefresh);
    }

    [Fact]
    public void Parse_CheckDeveloperSourceStatus_SetsFlag()
    {
        var options = CliOptions.Parse(["--config", "bootstrap.json", "--check-developer-source-status"]);

        Assert.True(options.CheckDeveloperSourceStatus);
        Assert.False(options.Json);
    }

    [Fact]
    public void Parse_CheckDeveloperSourceStatusWithJson_SetsBothFlags()
    {
        var options = CliOptions.Parse(["--config", "bootstrap.json", "--check-developer-source-status", "--json"]);

        Assert.True(options.CheckDeveloperSourceStatus);
        Assert.True(options.Json);
    }

    [Fact]
    public void Parse_JsonWithoutCheckDeveloperSourceStatus_Throws()
    {
        var ex = Assert.Throws<InvalidOperationException>(
            () => CliOptions.Parse(["--config", "bootstrap.json", "--json"]));

        Assert.Contains("--json can only be used with --check-developer-source-status", ex.Message);
    }

    [Fact]
    public void Parse_CheckDeveloperSourceStatusWithRefreshAndStagePackage_Throws()
    {
        var ex = Assert.Throws<InvalidOperationException>(
            () => CliOptions.Parse(["--config", "bootstrap.json", "--check-developer-source-status", "--refresh-and-stage-package"]));

        Assert.Contains("Choose only one operation mode", ex.Message);
    }

    [Fact]
    public void Parse_CheckDeveloperSourceStatusWithSyncPackageObjects_Throws()
    {
        Assert.Throws<InvalidOperationException>(
            () => CliOptions.Parse(["--config", "bootstrap.json", "--check-developer-source-status", "--sync-package-objects"]));
    }

    [Fact]
    public void Parse_CheckDeveloperSourceStatusWithUpgradeOrComplete_Throws()
    {
        Assert.Throws<InvalidOperationException>(
            () => CliOptions.Parse(["--config", "bootstrap.json", "--check-developer-source-status", "--upgrade-or-complete"]));
    }
}

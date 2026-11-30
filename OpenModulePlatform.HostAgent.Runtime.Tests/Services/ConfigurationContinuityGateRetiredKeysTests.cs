using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using OpenModulePlatform.HostAgent.Runtime.Models;
using OpenModulePlatform.HostAgent.Runtime.Services;

namespace OpenModulePlatform.HostAgent.Runtime.Tests.Services;

public sealed class ConfigurationContinuityGateRetiredKeysTests : IDisposable
{
    private const string RetiredKeysFileName = "appsettings.retired-keys.json";
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"OmpRetiredKeysTests-{Guid.NewGuid():N}");
    private string TargetPath => Path.Join(_root, "target");
    private string AppSettingsPath => Path.Join(TargetPath, "appsettings.json");

    [Fact]
    public async Task Deploy_DeclaredSecondLevelKeyIsAbsentFromWrittenAppSettings()
    {
        var result = await DeployAsync(
            previous: """{ "Feature": { "Retired": 1, "Kept": 2 } }""",
            next: """{ "Feature": { "Kept": 3 } }""",
            declaration: """{ "formatVersion": 1, "retiredKeys": ["feature:RETIRED"] }""",
            declarationPath: "./APPSETTINGS.RETIRED-KEYS.JSON");

        Assert.True(result.IsSuccess, result.ErrorMessage);
        Assert.True(result.Applied);
        using var written = JsonDocument.Parse(File.ReadAllText(AppSettingsPath));
        var feature = written.RootElement.GetProperty("Feature");
        Assert.False(feature.TryGetProperty("Retired", out _));
        Assert.Equal(3, feature.GetProperty("Kept").GetInt32());
        Assert.False(File.Exists(Path.Join(TargetPath, RetiredKeysFileName)));
    }

    [Fact]
    public async Task Deploy_DeclaredSectionCanBeRemovedAndDeclarationFileIsNeverWritten()
    {
        var result = await DeployAsync(
            previous: """{ "Legacy": { "Key": 1 } }""",
            next: "{}",
            declaration: """{ "formatVersion": 1, "retiredKeys": ["LEGACY"] }""");

        Assert.True(result.IsSuccess, result.ErrorMessage);
        Assert.True(result.Applied);
        using var written = JsonDocument.Parse(File.ReadAllText(AppSettingsPath));
        Assert.False(written.RootElement.TryGetProperty("Legacy", out _));
        Assert.False(File.Exists(Path.Join(TargetPath, RetiredKeysFileName)));
    }

    [Fact]
    public async Task Deploy_UndeclaredLossAlongsideDeclaredLossStillFails()
    {
        const string previous = """{ "Feature": { "Retired": 1, "Unexpected": 2 } }""";
        var result = await DeployAsync(
            previous,
            next: """{ "Feature": {} }""",
            declaration: """{ "formatVersion": 1, "retiredKeys": ["Feature:Retired"] }""");

        Assert.Equal(HostDeploymentStatuses.Failed, result.State);
        Assert.StartsWith(
            "the previous deploy had configuration the new artifact resolution no longer provides: Feature:Unexpected;",
            result.ErrorMessage);
        Assert.DoesNotContain("Feature:Retired", result.ErrorMessage);
        Assert.Equal(previous, File.ReadAllText(AppSettingsPath));
    }

    [Fact]
    public async Task Deploy_IgnoresHostOwnedRetirementAndPreservesStillProvidedKey()
    {
        var result = await DeployAsync(
            previous: """{ "AllowedHosts": "localhost", "Feature": { "Kept": 2 } }""",
            next: """{ "Feature": { "Kept": 3 } }""",
            declaration: """{ "formatVersion": 1, "retiredKeys": ["allowedhosts", "Feature:Kept"] }""");

        Assert.True(result.IsSuccess, result.ErrorMessage);
        Assert.True(result.Applied);
        using var written = JsonDocument.Parse(File.ReadAllText(AppSettingsPath));
        Assert.Equal("localhost", written.RootElement.GetProperty("AllowedHosts").GetString());
        Assert.Equal(3, written.RootElement.GetProperty("Feature").GetProperty("Kept").GetInt32());
    }

    [Theory]
    [InlineData("""{ "formatVersion": 1, "retiredKeys": ["private-value"]""")]
    [InlineData("""{ "formatVersion": 2, "retiredKeys": ["private-value"] }""")]
    [InlineData("""{ "retiredKeys": ["private-value"] }""")]
    [InlineData("""{ "formatVersion": 1, "retiredKeys": ["private-value:Key:Child"] }""")]
    [InlineData("""{ "formatVersion": 1, "retiredKeys": ["private-value:"] }""")]
    [InlineData("""{ "formatVersion": 1, "retiredKeys": "private-value" }""")]
    public async Task Deploy_InvalidDeclarationFailsEvenOnFirstDeployWithoutEchoingContent(string declaration)
    {
        var result = await DeployAsync(previous: null, next: "{}", declaration);

        Assert.Equal(HostDeploymentStatuses.Failed, result.State);
        Assert.Equal(
            "the artifact configuration file appsettings.retired-keys.json is invalid; expected a JSON object with " +
            "formatVersion 1 and a retiredKeys array of one- or two-segment paths. Correct the file and retry the deployment.",
            result.ErrorMessage);
        Assert.False(File.Exists(AppSettingsPath));
        Assert.False(File.Exists(Path.Join(TargetPath, RetiredKeysFileName)));
    }

    private async Task<AppDeploymentResult> DeployAsync(
        string? previous,
        string next,
        string declaration,
        string declarationPath = RetiredKeysFileName)
    {
        var sourcePath = Directory.CreateDirectory(Path.Join(_root, "source")).FullName;
        Directory.CreateDirectory(TargetPath);
        File.WriteAllText(Path.Join(sourcePath, "app.txt"), "payload");
        if (previous is not null)
        {
            File.WriteAllText(AppSettingsPath, previous);
        }

        var deployment = new WebAppDeploymentDescriptor
        {
            HostId = Guid.NewGuid(),
            HostKey = "test-host",
            AppInstanceId = Guid.NewGuid(),
            AppInstanceKey = "test-app",
            AppKey = "test-app",
            ModuleInstanceKey = "test-module-instance",
            ArtifactId = 1,
            Version = "1.0.1",
            SourceLocalPath = sourcePath,
            InstallPath = TargetPath
        };
        var repository = new FakeOmpHostArtifactRepository();
        repository.DesiredWebAppDeployments.Add(deployment);
        repository.ArtifactConfigurationFiles.AddRange([
            new ArtifactConfigurationFileDescriptor
            {
                ArtifactId = deployment.ArtifactId, RelativePath = "appsettings.json", FileContent = next
            },
            new ArtifactConfigurationFileDescriptor
            {
                ArtifactId = deployment.ArtifactId, RelativePath = declarationPath, FileContent = declaration
            }
        ]);
        var settings = new HostAgentSettings
        {
            DeployWebApps = true,
            LocalArtifactCacheRoot = Path.Join(_root, "cache"),
            IisSiteName = "TestSite",
            EnsureIisSite = false,
            UseAppOfflineForWebAppDeployment = false,
            StopIisAppPoolForWebAppDeployment = false,
            StartIisAppPoolAfterWebAppDeployment = false,
            PortalHealthCheck = new HostAgentPortalHealthCheckSettings { Enabled = false }
        };
        var service = new WebAppDeploymentService(
            new FakeOptionsMonitor<HostAgentSettings> { CurrentValue = settings },
            repository,
            credentialStore: null!,
            NullLogger<WebAppDeploymentService>.Instance,
            (_, _, _, _) => Task.CompletedTask);

        await service.DeployDesiredWebAppsAsync(deployment.HostKey, CancellationToken.None);
        return repository.PublishedWebAppResults.Last().Result;
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}

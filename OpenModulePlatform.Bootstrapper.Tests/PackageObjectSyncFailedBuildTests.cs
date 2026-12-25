using System.Reflection;
using System.Text.Json;

namespace OpenModulePlatform.Bootstrapper.Tests;

public sealed class PackageObjectSyncFailedBuildTests : IDisposable
{
    private const string PackageName = "example__example_web__web-app__example-web__1.2.3.zip";

    private readonly string _testRoot = Path.Join(
        Path.GetTempPath(),
        "omp-bootstrapper-tests-" + Guid.NewGuid().ToString("N"));

    private string SourceRoot => Path.Join(_testRoot, "source");

    private string PayloadRoot => Path.Join(_testRoot, "payload");

    private string LibraryPackagePath => Path.Join(PayloadRoot, "data", "global", "artifacts", PackageName);

    public void Dispose()
    {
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
    public async Task LibraryArtifactThatCouldNotBeBuiltIsReportedAsWarning()
    {
        CreateSourceRepository(projectPath: "missing/Example.Web");
        WriteFile(LibraryPackagePath, "earlier build");

        var result = await SyncWithFullContentCheckAsync();

        Assert.True(result.HasWarnings);
        Assert.Contains(result.Lines, line =>
            line.Contains("WARN", StringComparison.Ordinal)
            && line.Contains("NOT known to match the source", StringComparison.Ordinal));
        Assert.DoesNotContain(result.Lines, line =>
            line.Contains("package library artifact is present", StringComparison.Ordinal));
        Assert.Equal("earlier build", File.ReadAllText(LibraryPackagePath));
    }

    [Fact]
    public async Task ArchiveInSearchRootDoesNotReplaceFailedBuild()
    {
        // A project path outside the source root fails the build before any tool is started.
        CreateSourceRepository(projectPath: "../outside");
        WriteFile(Path.Join(SourceRoot, "artifacts", PackageName), "earlier build");

        var result = await SyncWithFullContentCheckAsync();

        Assert.Contains(result.Lines, line =>
            line.Contains("selective build failed", StringComparison.Ordinal));
        Assert.True(result.HasWarnings);
        Assert.False(File.Exists(LibraryPackagePath));
    }

    [Fact]
    public async Task ArchiveInSearchRootIsUsedWhenProjectIsNotBuildableHere()
    {
        CreateSourceRepository(projectPath: "missing/Example.Web");
        WriteFile(Path.Join(SourceRoot, "artifacts", PackageName), "supplied archive");

        var result = await SyncWithFullContentCheckAsync();

        Assert.False(result.HasWarnings, string.Join(Environment.NewLine, result.Lines));
        Assert.Equal("supplied archive", File.ReadAllText(LibraryPackagePath));
    }

    private async Task<(bool HasWarnings, IReadOnlyList<string> Lines)> SyncWithFullContentCheckAsync()
    {
        var configPath = Path.Join(_testRoot, "bootstrap.json");
        var config = new BootstrapConfig
        {
            // Build output goes to the folder next to this one.
            ArtifactStoreRoot = Path.Join(_testRoot, "runtime", "ArtifactStore")
        };
        config.DeveloperSource.SourceRoot = SourceRoot;
        var cli = CliOptions.Parse(["--sync-package-objects", "--full-content-check", "--config", configPath]);

        var sync = typeof(Program).GetMethod(
            "SyncPackageObjectsIntoConfigAsync",
            BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(sync);
        var task = Assert.IsAssignableFrom<Task>(sync.Invoke(null, [cli, config, configPath, PayloadRoot]));
        await task;

        var result = task.GetType().GetProperty("Result")?.GetValue(task);
        Assert.NotNull(result);
        var hasWarnings = Assert.IsType<bool>(result.GetType().GetProperty("HasWarnings")?.GetValue(result));
        var lines = Assert.IsAssignableFrom<IReadOnlyList<string>>(
            result.GetType().GetProperty("Lines")?.GetValue(result));
        return (hasWarnings, lines);
    }

    private void CreateSourceRepository(string projectPath)
    {
        WriteFile(Path.Join(SourceRoot, "OpenModulePlatform.slnx"), "<Solution />");
        WriteFile(Path.Join(SourceRoot, "scripts", "deployment", "package-hostagent-first.ps1"), string.Empty);
        WriteFile(
            Path.Join(SourceRoot, "omp-components.json"),
            JsonSerializer.Serialize(new
            {
                repositoryKey = "example",
                components = new[]
                {
                    new
                    {
                        componentKey = "example-web",
                        moduleKey = "example",
                        appKey = "example_web",
                        packageType = "web-app",
                        targetName = "example-web",
                        version = "1.2.3",
                        relativePathTemplate = "example/web/{version}",
                        projectPath
                    }
                }
            }));
    }

    private static void WriteFile(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }
}

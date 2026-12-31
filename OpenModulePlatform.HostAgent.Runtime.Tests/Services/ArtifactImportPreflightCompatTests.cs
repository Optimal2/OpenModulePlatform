using System.IO.Compression;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using OpenModulePlatform.Artifacts;
using OpenModulePlatform.HostAgent.Runtime.Models;
using OpenModulePlatform.HostAgent.Runtime.Services;

namespace OpenModulePlatform.HostAgent.Runtime.Tests.Services;

/// <summary>
/// F2: the preflight measures an artifact against the package definition's
/// slots when the package brings a definition that will be applied (not older
/// than the installed one), and against the installed definition otherwise.
/// F3: a new module's artifact zip gets every check that needs no app
/// (readable, extraction rules, store-path conflicts). All against a real test
/// database, not a fake whose slot always matches.
/// </summary>
public sealed class ArtifactImportPreflightCompatTests : IDisposable
{
    private const string ModuleKey = "sample";
    private const string AppKey = "sample_app";

    private readonly string _root = ArtifactImportTestScratch.Create("omp-preflight-compat");
    private readonly OmpHostArtifactRepositoryTestDatabase _database = new();
    private readonly OmpHostArtifactRepository _repository;
    private readonly HostAgentSettings _settings;
    private readonly ArtifactZipImportService _service;

    public ArtifactImportPreflightCompatTests()
    {
        _repository = new OmpHostArtifactRepository(_database.CreateFactory());
        _database.CreateConfigurationFileResolutionTables();
        _database.EnsureArtifactSha256Column();
        _database.EnsureModulesIsEnabledColumn();
        _database.CreateModuleDefinitionTables();

        _settings = new HostAgentSettings
        {
            HostKey = "compat-host",
            CentralArtifactRoot = Path.Join(_root, "store"),
            ArtifactZipImport = new HostAgentArtifactZipImportSettings
            {
                IsEnabled = true,
                ImportPath = Path.Join(_root, "import"),
                MinFileAgeSeconds = 0,
                StableSizeSeconds = 0
            }
        };
        Directory.CreateDirectory(_settings.ArtifactZipImport.ImportPath);
        Directory.CreateDirectory(_settings.CentralArtifactRoot);
        _service = new ArtifactZipImportService(
            new FakeOptionsMonitor<HostAgentSettings> { CurrentValue = _settings },
            _repository,
            NullLogger<ArtifactZipImportService>.Instance);
    }

    public void Dispose()
    {
        _database.Dispose();
        ArtifactImportTestScratch.Delete(_root);
    }

    [Fact]
    public async Task OrdinaryUpgrade_OfDefinitionPlusArtifact_PassesBlock()
    {
        SeedModuleWithAppliedDefinition("1.0.0", minVersion: "1.0.0", maxVersion: "1.9.9");
        var package = ExtractPackage(
            definitionVersion: "2.0.0", minVersion: "1.0.0", maxVersion: "2.9.9",
            artifacts: [("sample__sample_app__web-app__site__2.0.0.zip", ValidArtifactZip("upgrade-content"))]);

        var findings = await _service.RunPreflightAsync(_settings, package, NewStagingPath(), CancellationToken.None);

        Assert.Empty(findings);
    }

    [Fact]
    public async Task ModuleWithoutAppliedDefinition_PassesBlockWhenPackageBringsOne()
    {
        SeedModuleWithoutDefinition();
        var package = ExtractPackage(
            definitionVersion: "1.0.0", minVersion: "1.0.0", maxVersion: "1.9.9",
            artifacts: [("sample__sample_app__web-app__site__1.0.0.zip", ValidArtifactZip("first-content"))]);

        var findings = await _service.RunPreflightAsync(_settings, package, NewStagingPath(), CancellationToken.None);

        Assert.Empty(findings);
    }

    [Fact]
    public async Task NewModule_PassesBlock()
    {
        var package = ExtractPackage(
            definitionVersion: "1.0.0", minVersion: "1.0.0", maxVersion: "1.9.9",
            artifacts: [("sample__sample_app__web-app__site__1.0.0.zip", ValidArtifactZip("brand-new-content"))]);

        var findings = await _service.RunPreflightAsync(_settings, package, NewStagingPath(), CancellationToken.None);

        Assert.Empty(findings);
    }

    [Fact]
    public async Task OlderPackageDefinition_IsMeasuredAgainstInstalledDefinition()
    {
        SeedModuleWithAppliedDefinition("2.0.0", minVersion: "2.0.0", maxVersion: "2.9.9");
        var package = ExtractPackage(
            definitionVersion: "1.0.0", minVersion: "1.0.0", maxVersion: "1.9.9",
            artifacts: [("sample__sample_app__web-app__site__2.5.0.zip", ValidArtifactZip("installed-range-content"))]);

        var findings = await _service.RunPreflightAsync(_settings, package, NewStagingPath(), CancellationToken.None);

        Assert.Empty(findings);
    }

    [Fact]
    public async Task NewModule_CorruptArtifactZip_IsReported()
    {
        var package = ExtractPackage(
            definitionVersion: "1.0.0", minVersion: "1.0.0", maxVersion: "1.9.9",
            artifacts: [("sample__sample_app__web-app__site__1.0.0.zip", "this is not a zip file"u8.ToArray())]);

        var findings = await _service.RunPreflightAsync(_settings, package, NewStagingPath(), CancellationToken.None);

        var finding = Assert.Single(findings);
        Assert.Equal("artifact-package", finding.Kind);
    }

    [Fact]
    public async Task NewModule_ArtifactViolatingExtractionRules_IsReported()
    {
        var package = ExtractPackage(
            definitionVersion: "1.0.0", minVersion: "1.0.0", maxVersion: "1.9.9",
            artifacts: [("sample__sample_app__web-app__site__1.0.0.zip", ArtifactZipWithFile("appsettings.json", "{ }"))]);

        var findings = await _service.RunPreflightAsync(_settings, package, NewStagingPath(), CancellationToken.None);

        var finding = Assert.Single(findings);
        Assert.Equal("artifact-package", finding.Kind);
        Assert.Contains("appsettings.json", finding.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NewModule_StorePathFileConflict_IsReported()
    {
        // Default relative path for target "site", web-app 1.0.0: site/web/1.0.0.
        var conflictingPath = Path.Join(_settings.CentralArtifactRoot, "site", "web", "1.0.0");
        Directory.CreateDirectory(Path.GetDirectoryName(conflictingPath)!);
        File.WriteAllText(conflictingPath, "blocking file");

        var package = ExtractPackage(
            definitionVersion: "1.0.0", minVersion: "1.0.0", maxVersion: "1.9.9",
            artifacts: [("sample__sample_app__web-app__site__1.0.0.zip", ValidArtifactZip("conflict-content"))]);

        var findings = await _service.RunPreflightAsync(_settings, package, NewStagingPath(), CancellationToken.None);

        var finding = Assert.Single(findings);
        Assert.Equal("artifact-package", finding.Kind);
        Assert.Contains("already exists as a file", finding.Message, StringComparison.Ordinal);
    }

    private void SeedModuleWithAppliedDefinition(string definitionVersion, string minVersion, string maxVersion)
    {
        _database.InsertModule(1, ModuleKey);
        _database.InsertApp(1, 1, AppKey);
        _database.InsertAppliedModuleDefinition(ModuleKey, definitionVersion, AppKey, "web-app", "site", minVersion, maxVersion);
    }

    private void SeedModuleWithoutDefinition()
    {
        _database.InsertModule(1, ModuleKey);
        _database.InsertApp(1, 1, AppKey);
    }

    private PortableUniversalModulePackage ExtractPackage(
        string definitionVersion,
        string minVersion,
        string maxVersion,
        (string FileName, byte[] Content)[] artifacts)
    {
        var zipPath = Path.Join(_settings.ArtifactZipImport.ImportPath, $"package-{Guid.NewGuid():N}.zip");
        using (var stream = File.Create(zipPath))
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
        {
            WriteEntry(archive, "omp-universal-package.json",
                """{ "formatVersion": 1, "packageKey": "test-package", "packageVersion": "9.9.9" }""");
            WriteEntry(archive, $"module-definitions/{ModuleKey}.module-definition.json",
                JsonSerializer.Serialize(new
                {
                    formatVersion = 1,
                    moduleKey = ModuleKey,
                    definitionVersion,
                    compatibleArtifacts = new[]
                    {
                        new { appKey = AppKey, packageType = "web-app", targetName = "site", minVersion, maxVersion }
                    }
                }));
            foreach (var (fileName, content) in artifacts)
            {
                WriteEntry(archive, $"artifacts/{fileName}", content);
            }
        }

        var extractRoot = Path.Join(_root, $"extract-{Guid.NewGuid():N}");
        return new UniversalModulePackageReader().ExtractToDirectory(zipPath, extractRoot);
    }

    private string NewStagingPath()
    {
        var staging = Path.Join(_root, $"staging-{Guid.NewGuid():N}");
        Directory.CreateDirectory(staging);
        return staging;
    }

    private static byte[] ValidArtifactZip(string content)
    {
        var payloadRoot = Path.Join(Path.GetTempPath(), "omp-compat-payload", Guid.NewGuid().ToString("N"));
        var packagePath = Path.Join(Path.GetTempPath(), "omp-compat-payload", Guid.NewGuid().ToString("N") + ".zip");
        Directory.CreateDirectory(payloadRoot);
        try
        {
            File.WriteAllText(Path.Join(payloadRoot, "content.txt"), content);
            new ArtifactPackageWriter().CreateFromPayloadDirectory(payloadRoot, packagePath, []);
            return File.ReadAllBytes(packagePath);
        }
        finally
        {
            ArtifactImportTestScratch.Delete(payloadRoot);
            try
            {
                if (File.Exists(packagePath))
                {
                    File.Delete(packagePath);
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private static byte[] ArtifactZipWithFile(string fileName, string content)
    {
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var writer = new StreamWriter(archive.CreateEntry("content.txt").Open()))
            {
                writer.Write("payload");
            }

            using (var writer = new StreamWriter(archive.CreateEntry(fileName).Open()))
            {
                writer.Write(content);
            }
        }

        return buffer.ToArray();
    }

    private static void WriteEntry(ZipArchive archive, string name, string text)
    {
        using var writer = new StreamWriter(archive.CreateEntry(name).Open());
        writer.Write(text);
    }

    private static void WriteEntry(ZipArchive archive, string name, byte[] bytes)
    {
        using var target = archive.CreateEntry(name).Open();
        target.Write(bytes, 0, bytes.Length);
    }
}

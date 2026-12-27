using System.IO.Compression;
using System.Text.Json;
using OpenModulePlatform.Artifacts;

namespace OpenModulePlatform.Installation.Tests;

// Companion to tests/ArtifactConfigurationMappingMerge.Tests.ps1, which proves
// that Merge-ComponentConfigurationMappings de-duplicates manifest and caller
// mappings and that the repository package script writes a single manifest
// entry for them. These tests prove the other half: the extractor rules that
// the merge exists to satisfy (the B029-0 duplicate that threw at import).
public sealed class ArtifactConfigurationMappingMergeTests : IDisposable
{
    private readonly string _root = Path.Join(Path.GetTempPath(), "omp-installation-merge-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void Writer_RejectsDuplicateNormalizedConfigurationRelativePath()
    {
        var payload = Path.Join(_root, "payload");
        Directory.CreateDirectory(payload);
        File.WriteAllText(Path.Join(payload, "plugin.txt"), "fixture");

        var writer = new ArtifactPackageWriter();
        var files = new List<ArtifactPackageConfigurationFile>
        {
            new("appsettings.json", "{ \"Title\": \"manifest\" }"),
            new("AppSettings.json", "{ \"Title\": \"caller\" }"),
        };

        var ex = Assert.Throws<InvalidOperationException>(() =>
            writer.CreateFromPayloadDirectory(payload, Path.Join(_root, "dup.zip"), files));
        Assert.Contains("duplicate configuration relative path", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Extractor_RejectsPackageWithDuplicateNormalizedConfigurationRelativePath()
    {
        // The shape the old concatenation produced: the manifest names
        // appsettings.json twice (case variant), so import must fail.
        var packagePath = Path.Join(_root, "concatenated.zip");
        WriteRawPackage(packagePath, manifestConfigurationFiles: new[]
        {
            ("appsettings.json", "configuration/001-appsettings.json", "{ \"Title\": \"manifest\" }"),
            ("AppSettings.json", "configuration/002-AppSettings.json", "{ \"Title\": \"caller\" }"),
        });

        var extractor = new ArtifactPackageExtractor();
        var ex = Assert.Throws<InvalidOperationException>(() =>
            extractor.Extract(packagePath, Path.Join(_root, "staging-raw")));
        Assert.Contains("duplicate configuration relative path", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Extractor_ReadsMergedSingleEntryPackageWithCallerContent()
    {
        // The shape the merge produces: one entry per normalized path, with
        // the caller content winning for appsettings.json.
        const string callerContent = "{ \"Title\": \"caller\" }";
        var payload = Path.Join(_root, "payload");
        Directory.CreateDirectory(payload);
        File.WriteAllText(Path.Join(payload, "plugin.txt"), "fixture");

        var packagePath = Path.Join(_root, "merged.zip");
        new ArtifactPackageWriter().CreateFromPayloadDirectory(
            payload,
            packagePath,
            new List<ArtifactPackageConfigurationFile>
            {
                new("AppSettings.json", callerContent),
                new("config/site.json", callerContent),
            });

        var result = new ArtifactPackageExtractor().Extract(packagePath, Path.Join(_root, "staging"));
        Assert.Equal(2, result.ConfigurationFiles.Count);
        var byPath = result.ConfigurationFiles.ToDictionary(
            file => file.RelativePath,
            file => file.FileContent,
            StringComparer.OrdinalIgnoreCase);
        Assert.Equal(callerContent, byPath["appsettings.json"]);
        Assert.Equal(callerContent, byPath["config/site.json"]);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private void WriteRawPackage(
        string packagePath,
        (string RelativePath, string Source, string Content)[] manifestConfigurationFiles)
    {
        Directory.CreateDirectory(_root);
        var payloadZip = Path.Join(_root, "artifact-payload.zip");
        using (var payload = ZipFile.Open(payloadZip, ZipArchiveMode.Create))
        {
            var entry = payload.CreateEntry("plugin.txt");
            using var writer = new StreamWriter(entry.Open());
            writer.Write("fixture");
        }

        var manifest = new
        {
            formatVersion = 1,
            payload = new { type = "zip", path = "payload/artifact.zip" },
            configurationFiles = manifestConfigurationFiles.Select(item => new
            {
                relativePath = item.RelativePath,
                source = item.Source,
            }).ToArray(),
        };

        using var package = ZipFile.Open(packagePath, ZipArchiveMode.Create);
        WriteTextEntry(package, "payload/artifact.zip", File.ReadAllBytes(payloadZip));
        foreach (var item in manifestConfigurationFiles)
        {
            WriteTextEntry(package, item.Source, System.Text.Encoding.UTF8.GetBytes(item.Content));
        }

        var manifestEntry = package.CreateEntry(ArtifactPackageExtractor.ManifestEntryName);
        using (var stream = manifestEntry.Open())
        {
            JsonSerializer.Serialize(stream, manifest);
        }
    }

    private static void WriteTextEntry(ZipArchive package, string entryName, byte[] content)
    {
        var entry = package.CreateEntry(entryName);
        using var stream = entry.Open();
        stream.Write(content, 0, content.Length);
    }
}

using System.Text.Json;
using OpenModulePlatform.Installation;

namespace OpenModulePlatform.Bootstrapper.Tests;

// Covers the --refresh-installer-package payload-metadata merge: an artifact
// entry that exists only in the host profile's bootstrap.json must survive the
// refresh together with its version overrides, and a replaced entry must take
// the generated values so no old version comes back.
public sealed class RefreshPayloadMetadataMergeTests
{
    private const string SharedSourceV1 =
        "data/global/artifacts/example_shop__example_app__web-app__shop__1.0.0.zip";

    private const string SharedSourceV2 =
        "data/global/artifacts/example_shop__example_app__web-app__shop__2.0.0.zip";

    private const string ProfileOnlySource =
        "data/global/artifacts/example_extra__example_extra__web-app__extra__1.0.0.zip";

    private const string RetiredSource =
        "data/global/artifacts/example_retired__example_retired__web-app__retired__1.0.0.zip";

    [Fact]
    public void Apply_KeepsProfileOnlyEntryAndLogsIt()
    {
        var profile = ProfileConfig(
            [ArtifactEntry(SharedSourceV1, "shop/web/1.0.0"), ArtifactEntry(ProfileOnlySource, "extra/web/1.0.0")]);
        var generated = ProfileConfig([ArtifactEntry(SharedSourceV2, "shop/web/2.0.0")]);
        var output = CaptureConsole(() => Program.ApplyGeneratedPayloadMetadata(profile, generated));

        var kept = Assert.Single(profile.Artifacts, item => item.Source == ProfileOnlySource);
        Assert.Equal("extra/web/1.0.0", kept.Target);
        Assert.Contains(profile.Artifacts, item => item.Source == SharedSourceV2);
        Assert.Contains(ProfileOnlySource, output, StringComparison.Ordinal);
    }

    [Fact]
    public void Apply_ReplacesEntryWithSameIdentitySoOldVersionDoesNotReturn()
    {
        var profile = ProfileConfig([ArtifactEntry(SharedSourceV1, "shop/web/1.0.0")]);
        var generated = ProfileConfig([ArtifactEntry(SharedSourceV2, "shop/web/2.0.0")]);

        CaptureConsole(() => Program.ApplyGeneratedPayloadMetadata(profile, generated));

        var replaced = Assert.Single(profile.Artifacts);
        Assert.Equal(SharedSourceV2, replaced.Source);
        Assert.DoesNotContain(profile.Artifacts, item => item.Source == SharedSourceV1);
    }

    [Fact]
    public void Apply_KeepsOverridesOfKeptEntryAndTakesGeneratedOverridesForReplacedEntry()
    {
        var profile = ProfileConfig(
            [ArtifactEntry(SharedSourceV1, "shop/web/1.0.0"), ArtifactEntry(ProfileOnlySource, "extra/web/1.0.0")]);
        profile.Sql.ArtifactVersionOverrides["sql/example-extra.sql"] = "1.0.0-extra";
        profile.Sql.ArtifactVersionOverrides["sql/example-shared.sql"] = "1.0.0-old";
        profile.Sql.ArtifactVersionVariableOverrides["sql/example-extra.sql"] = new Dictionary<string, string>
        {
            ["ExtraVersion"] = "1.0.0-extra"
        };
        profile.Sql.ArtifactVersionVariableOverrides["sql/example-shared.sql"] = new Dictionary<string, string>
        {
            ["SharedVersion"] = "1.0.0-old"
        };

        var generated = ProfileConfig([ArtifactEntry(SharedSourceV2, "shop/web/2.0.0")]);
        generated.Sql.ArtifactVersionOverrides["sql/example-shared.sql"] = "2.0.0-new";
        generated.Sql.ArtifactVersionVariableOverrides["sql/example-shared.sql"] = new Dictionary<string, string>
        {
            ["SharedVersion"] = "2.0.0-new"
        };

        CaptureConsole(() => Program.ApplyGeneratedPayloadMetadata(profile, generated));

        Assert.Equal("1.0.0-extra", profile.Sql.ArtifactVersionOverrides["sql/example-extra.sql"]);
        Assert.Equal("2.0.0-new", profile.Sql.ArtifactVersionOverrides["sql/example-shared.sql"]);
        Assert.Equal(
            "1.0.0-extra",
            profile.Sql.ArtifactVersionVariableOverrides["sql/example-extra.sql"]["ExtraVersion"]);
        Assert.Equal(
            "2.0.0-new",
            profile.Sql.ArtifactVersionVariableOverrides["sql/example-shared.sql"]["SharedVersion"]);
    }

    [Fact]
    public void Apply_KeepsEntryWithMissingModuleAndWarnsByName()
    {
        var profile = ProfileConfig(
            [ArtifactEntry(SharedSourceV1, "shop/web/1.0.0"), ArtifactEntry(RetiredSource, "retired/web/1.0.0")]);
        var generated = ProfileConfig([ArtifactEntry(SharedSourceV2, "shop/web/2.0.0")]);
        var output = CaptureConsole(() => Program.ApplyGeneratedPayloadMetadata(profile, generated));

        Assert.Contains(profile.Artifacts, item => item.Source == RetiredSource);
        Assert.Contains("WARNING", output, StringComparison.Ordinal);
        Assert.Contains("example_retired", output, StringComparison.Ordinal);
        Assert.Contains("package sources", output, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Apply_DoesNotWarnWhenKeptEntryModuleExistsInPackageSources()
    {
        // The extra module ships in the generated package under another slot, so
        // this profile-only slot (same module, different target) is kept quietly.
        const string otherExtraSource =
            "data/global/artifacts/example_extra__example_extra__web-app__other__1.0.0.zip";
        var profile = ProfileConfig(
            [ArtifactEntry(SharedSourceV1, "shop/web/1.0.0"), ArtifactEntry(ProfileOnlySource, "extra/web/1.0.0")]);
        var generated = ProfileConfig(
            [ArtifactEntry(SharedSourceV2, "shop/web/2.0.0"), ArtifactEntry(otherExtraSource, "other/web/1.0.0")]);
        var output = CaptureConsole(() => Program.ApplyGeneratedPayloadMetadata(profile, generated));

        Assert.Contains(profile.Artifacts, item => item.Source == ProfileOnlySource);
        Assert.DoesNotContain("WARNING", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WriteJson_KeepsProfileOnlyEntryAndHandMaintainedProperties()
    {
        var root = Path.Join(Path.GetTempPath(), "omp-refresh-merge-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var configPath = Path.Join(root, "bootstrap.json");
            await File.WriteAllTextAsync(configPath, """
                {
                  // Kept comment.
                  "profile": { "displayName": "Example host" },
                  "sql": {
                    "server": "example-db",
                    "artifactVersionOverrides": {
                      "sql/example-extra.sql": "1.0.0-extra",
                      "sql/example-shared.sql": "1.0.0-old"
                    },
                    "artifactVersionVariableOverrides": {
                      "sql/example-extra.sql": { "ExtraVersion": "1.0.0-extra" }
                    }
                  },
                  "artifacts": [
                    { "source": "data/global/artifacts/example_shop__example_app__web-app__shop__1.0.0.zip", "target": "shop/web/1.0.0" },
                    { "source": "data/global/artifacts/example_retired__example_retired__web-app__retired__1.0.0.zip", "target": "retired/web/1.0.0" }
                  ]
                }
                """);
            var generated = ProfileConfig([ArtifactEntry(SharedSourceV2, "shop/web/2.0.0")]);
            generated.Sql.ArtifactVersionOverrides["sql/example-shared.sql"] = "2.0.0-new";

            var lines = new List<string>();
            await Program.WriteGeneratedPayloadMetadataIntoJsonFileAsync(
                configPath,
                generated,
                packageSourceModuleKeys: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "example_shop" },
                logLine: lines.Add);

            var bytes = await File.ReadAllBytesAsync(configPath);
            Assert.NotEqual(new byte[] { 0xEF, 0xBB, 0xBF }, bytes.Take(3).ToArray());
            var json = System.Text.Json.Nodes.JsonNode.Parse(bytes)!;
            Assert.Equal("Example host", json["profile"]!["displayName"]!.GetValue<string>());
            Assert.Equal("example-db", json["sql"]!["server"]!.GetValue<string>());
            var sources = json["artifacts"]!.AsArray()
                .Select(item => item!["source"]!.GetValue<string>())
                .ToList();
            Assert.Contains(SharedSourceV2, sources);
            Assert.Contains(RetiredSource, sources);
            Assert.DoesNotContain(SharedSourceV1, sources);
            Assert.Equal("1.0.0-extra", json["sql"]!["artifactVersionOverrides"]!["sql/example-extra.sql"]!.GetValue<string>());
            Assert.Equal("2.0.0-new", json["sql"]!["artifactVersionOverrides"]!["sql/example-shared.sql"]!.GetValue<string>());
            Assert.Equal(
                "1.0.0-extra",
                json["sql"]!["artifactVersionVariableOverrides"]!["sql/example-extra.sql"]!["ExtraVersion"]!.GetValue<string>());
            Assert.Contains(lines, line => line.Contains(RetiredSource, StringComparison.Ordinal));
            Assert.Contains(lines, line =>
                line.Contains("WARNING", StringComparison.Ordinal)
                && line.Contains("example_retired", StringComparison.Ordinal)
                && line.Contains("package sources", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void CollectPackageSourceModuleKeys_SeesShippedPackagesAndGeneratedArtifacts()
    {
        var root = Path.Join(Path.GetTempPath(), "omp-refresh-merge-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Join(root, "data", "global", "artifacts"));
        try
        {
            File.WriteAllText(
                Path.Join(root, "data", "global", "artifacts", Path.GetFileName(SharedSourceV2)),
                string.Empty);
            var generated = ProfileConfig(
                [ArtifactEntry(
                    "data/global/artifacts/example_extra__example_extra__web-app__extra__1.0.0.zip",
                    "extra/web/1.0.0")]);

            var keys = Program.CollectPackageSourceModuleKeys(root, generated);

            Assert.Contains("example_shop", keys, StringComparer.OrdinalIgnoreCase);
            Assert.Contains("example_extra", keys, StringComparer.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Apply_KeepsEntryWithoutArtifactIdentity()
    {
        // A Source file name outside the module__app__type__target__version
        // convention has no comparable identity, so it is never dropped.
        const string customSource = "payload/ExampleCustomPayload.zip";
        var profile = ProfileConfig([ArtifactEntry(customSource, "custom/dir")]);
        var generated = ProfileConfig([ArtifactEntry(SharedSourceV2, "shop/web/2.0.0")]);
        var lines = new List<string>();

        Program.ApplyGeneratedPayloadMetadata(profile, generated, new HashSet<string>(StringComparer.OrdinalIgnoreCase), lines.Add);

        Assert.Contains(profile.Artifacts, item => item.Source == customSource);
        Assert.Contains(lines, line => line.Contains(customSource, StringComparison.Ordinal));
        Assert.DoesNotContain(lines, line => line.Contains("WARNING", StringComparison.Ordinal));
    }

    private static BootstrapConfig ProfileConfig(IReadOnlyList<ArtifactPayloadOptions> artifacts)
        => new() { Artifacts = [.. artifacts] };

    private static ArtifactPayloadOptions ArtifactEntry(string source, string target)
        => new() { Source = source, Target = target };

    private static string CaptureConsole(Action action)
    {
        var writer = new StringWriter();
        var previous = Console.Out;
        Console.SetOut(writer);
        try
        {
            action();
        }
        finally
        {
            Console.SetOut(previous);
        }

        return writer.ToString();
    }
}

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
        Assert.Contains(lines, line => line.StartsWith("Kept profile-only", StringComparison.Ordinal)
            && line.Contains(customSource, StringComparison.Ordinal));
        Assert.Contains(lines, line => line.Contains("compared with the generated entries by source and target only", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, line => line.Contains("WARNING", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("payload/shop-directory")]
    [InlineData("data/global/artifacts/example_shop__example_app__web-app__shop__v2__2.0.0.zip")]
    [InlineData(ProfileOnlySource)]
    public void Apply_DropsProfileEntryWithGeneratedTarget(string source)
    {
        // Entries are prepared in order and overwrite their target, so the kept
        // profile entry would replace the artifact the package just delivered.
        var profile = ProfileConfig([ArtifactEntry(source, "Shop\\web\\2.0.0")]);
        var generated = ProfileConfig([ArtifactEntry(SharedSourceV2, "shop/web/2.0.0")]);
        var lines = new List<string>();

        Program.ApplyGeneratedPayloadMetadata(profile, generated, new HashSet<string>(StringComparer.OrdinalIgnoreCase), lines.Add);

        Assert.Equal(SharedSourceV2, Assert.Single(profile.Artifacts).Source);
        Assert.Contains(lines, line =>
            line.StartsWith("Dropped profile artifact entry", StringComparison.Ordinal)
            && line.Contains(source, StringComparison.Ordinal));
    }

    [Fact]
    public void Apply_GeneratedOverrideKeyWinsOverBareFileName()
    {
        // The consumer matches on file name, so both keys name the same script even
        // though the raw keys differ.
        var profile = ProfileConfig([]);
        profile.Sql.ArtifactVersionOverrides["2-INITIALIZE-omp-auth.sql"] = "0.0.0-stale";
        var generated = ProfileConfig([]);
        generated.Sql.ArtifactVersionOverrides["OpenModulePlatform.Auth/2-initialize-omp-auth.sql"] = "2.0.0-new";

        Program.ApplyGeneratedPayloadMetadata(
            profile,
            generated,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            static _ => { },
            new HashSet<string>(StringComparer.OrdinalIgnoreCase));

        Assert.Equal("2.0.0-new", Assert.Single(profile.Sql.ArtifactVersionOverrides).Value);
    }

    [Fact]
    public void CollectSqlScriptKeys_WarnsWhenThePackageHasNoSqlFolder()
    {
        var root = Path.Join(Path.GetTempPath(), "omp-refresh-merge-" + Guid.NewGuid().ToString("N"));
        var lines = new List<string>();

        Assert.Empty(Program.CollectGeneratedPackageSqlScriptKeys(root, lines.Add));

        Assert.StartsWith("WARNING", Assert.Single(lines), StringComparison.Ordinal);
    }

    [Fact]
    public void Apply_DropsProfileOverrideKeyWhoseFileNameMatchesShippedScript()
    {
        // F1: the generated map carries no key for this script, but the
        // generated package ships a script with the same file name under
        // another directory. The consumer (ResolveArtifactVersionOverride)
        // matches on file name, so the stale profile key would come back for
        // the shipped script: it must be dropped and logged by name.
        var profile = ProfileConfig([ArtifactEntry(SharedSourceV1, "shop/web/1.0.0")]);
        profile.Sql.ArtifactVersionOverrides["OpenModulePlatform.Auth/2-initialize-omp-auth.sql"] = "0.0.0-stale";
        profile.Sql.ArtifactVersionVariableOverrides["OpenModulePlatform.Auth/2-initialize-omp-auth.sql"] =
            new Dictionary<string, string> { ["AuthVersion"] = "0.0.0-stale" };
        var generated = ProfileConfig([ArtifactEntry(SharedSourceV2, "shop/web/2.0.0")]);
        var shipped = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "SomeOtherDir/2-initialize-omp-auth.sql"
        };
        var lines = new List<string>();

        Program.ApplyGeneratedPayloadMetadata(
            profile,
            generated,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            lines.Add,
            shipped);

        Assert.DoesNotContain(
            profile.Sql.ArtifactVersionOverrides.Keys,
            key => key.Contains("2-initialize-omp-auth.sql", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(
            profile.Sql.ArtifactVersionVariableOverrides.Keys,
            key => key.Contains("2-initialize-omp-auth.sql", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(
            lines,
            line => line.Contains("Dropped profile override key", StringComparison.Ordinal)
                && line.Contains("2-initialize-omp-auth.sql", StringComparison.Ordinal));
    }

    [Fact]
    public void Apply_KeepsProfileOverrideKeyForScriptNotShipped()
    {
        // F1: a profile-only key that resolves to no shipped script and to no
        // generated key survives with its value, in both maps, and is logged.
        var profile = ProfileConfig([ArtifactEntry(SharedSourceV1, "shop/web/1.0.0")]);
        profile.Sql.ArtifactVersionOverrides["sql/custom-kept.sql"] = "9.9.9-custom";
        profile.Sql.ArtifactVersionVariableOverrides["sql/custom-kept.sql"] =
            new Dictionary<string, string> { ["CustomVersion"] = "9.9.9-custom" };
        var generated = ProfileConfig([ArtifactEntry(SharedSourceV2, "shop/web/2.0.0")]);
        generated.Sql.ArtifactVersionOverrides["sql/example-shared.sql"] = "2.0.0-new";
        var shipped = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "OpenModulePlatform/2-initialize-openmoduleplatform.sql"
        };
        var lines = new List<string>();

        Program.ApplyGeneratedPayloadMetadata(
            profile,
            generated,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            lines.Add,
            shipped);

        Assert.Equal("9.9.9-custom", profile.Sql.ArtifactVersionOverrides["sql/custom-kept.sql"]);
        Assert.Equal("9.9.9-custom", profile.Sql.ArtifactVersionVariableOverrides["sql/custom-kept.sql"]["CustomVersion"]);
        Assert.Equal("2.0.0-new", profile.Sql.ArtifactVersionOverrides["sql/example-shared.sql"]);
        Assert.Contains(
            lines,
            line => line.Contains("Kept profile-only override key", StringComparison.Ordinal)
                && line.Contains("sql/custom-kept.sql", StringComparison.Ordinal));
    }

    [Fact]
    public void Apply_GeneratedOverrideKeyWinsOverProfileKeyWithOtherSlashesAndCasing()
    {
        // F1/F4: a profile key that names the same script as a generated key
        // with other slashes/casing takes the generated value; the two raw
        // keys collapse to one normalized entry.
        var profile = ProfileConfig([ArtifactEntry(SharedSourceV1, "shop/web/1.0.0")]);
        profile.Sql.ArtifactVersionOverrides["SQL\\EXAMPLE-SHARED.SQL"] = "1.0.0-old";
        var generated = ProfileConfig([ArtifactEntry(SharedSourceV2, "shop/web/2.0.0")]);
        generated.Sql.ArtifactVersionOverrides["sql/example-shared.sql"] = "2.0.0-new";
        var lines = new List<string>();

        Program.ApplyGeneratedPayloadMetadata(
            profile,
            generated,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            lines.Add,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase));

        var merged = Assert.Single(profile.Sql.ArtifactVersionOverrides);
        Assert.Equal("sql/example-shared.sql", merged.Key);
        Assert.Equal("2.0.0-new", merged.Value);
    }

    [Fact]
    public void Apply_CollapsesSlashVariantsToOneKey()
    {
        // F4: 'a\b.sql' and 'a/b.sql' name the same script under the
        // consumer's NormalizePathForMatch rule, so they collapse to one key.
        var profile = ProfileConfig([ArtifactEntry(SharedSourceV1, "shop/web/1.0.0")]);
        profile.Sql.ArtifactVersionOverrides["a\\b.sql"] = "1.0.0-first";
        profile.Sql.ArtifactVersionOverrides["a/b.sql"] = "1.0.0-second";
        var generated = ProfileConfig([ArtifactEntry(SharedSourceV2, "shop/web/2.0.0")]);
        var lines = new List<string>();

        Program.ApplyGeneratedPayloadMetadata(
            profile,
            generated,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            lines.Add,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase));

        Assert.Single(profile.Sql.ArtifactVersionOverrides);
    }

    [Fact]
    public async Task MergeOutsidePackage_LogsEachKeptEntryOnce()
    {
        // F3: a host profile config outside the package is merged through the
        // JSON file path exactly once per kept entry (the in-memory apply and
        // the file merge used to log the same entry twice).
        var root = Path.Join(Path.GetTempPath(), "omp-refresh-merge-" + Guid.NewGuid().ToString("N"));
        var currentPackageRoot = Path.Join(root, "current");
        var generatedPackageRoot = Path.Join(root, "generated");
        Directory.CreateDirectory(currentPackageRoot);
        Directory.CreateDirectory(Path.Join(generatedPackageRoot, "configs"));
        Directory.CreateDirectory(Path.Join(generatedPackageRoot, "data", "global", "artifacts"));
        Directory.CreateDirectory(Path.Join(generatedPackageRoot, "data", "global", "sql"));
        try
        {
            var outsideConfigPath = Path.Join(root, "outside", "bootstrap.json");
            Directory.CreateDirectory(Path.GetDirectoryName(outsideConfigPath)!);
            await File.WriteAllTextAsync(outsideConfigPath, """
                {
                  "artifacts": [
                    { "source": "data/global/artifacts/example_extra__example_extra__web-app__extra__1.0.0.zip", "target": "extra/web/1.0.0" }
                  ]
                }
                """);
            await File.WriteAllTextAsync(
                Path.Join(generatedPackageRoot, "configs", "bootstrap.local.sample.json"),
                """
                {
                  "artifacts": [
                    { "source": "data/global/artifacts/example_shop__example_app__web-app__shop__2.0.0.zip", "target": "shop/web/2.0.0" }
                  ]
                }
                """);
            await File.WriteAllTextAsync(
                Path.Join(generatedPackageRoot, "data", "global", "sql", "setup-only.sql"),
                "-- test script");

            // As in the installer: the in-memory config was read from the same file.
            var currentConfig = System.Text.Json.JsonSerializer.Deserialize<BootstrapConfig>(
                await File.ReadAllTextAsync(outsideConfigPath),
                BootstrapConfigLoader.SerializerOptions)!;
            Assert.Single(currentConfig.Artifacts);

            var writer = new StringWriter();
            var previous = Console.Out;
            Console.SetOut(writer);
            try
            {
                await Program.MergeCurrentBootstrapConfigAsync(
                    currentConfig,
                    outsideConfigPath,
                    currentPackageRoot,
                    generatedPackageRoot);
            }
            finally
            {
                Console.SetOut(previous);
            }

            var matching = writer.ToString().Split(Environment.NewLine)
                .Count(line => line.Contains("Kept profile-only artifact entry", StringComparison.Ordinal)
                    && line.Contains(ProfileOnlySource, StringComparison.Ordinal));
            Assert.Equal(1, matching);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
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

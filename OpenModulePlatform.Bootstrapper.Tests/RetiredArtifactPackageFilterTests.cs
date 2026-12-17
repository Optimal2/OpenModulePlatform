using System.IO.Compression;
using System.Text;

namespace OpenModulePlatform.Bootstrapper.Tests;

public sealed class RetiredArtifactPackageFilterTests : IDisposable
{
    private readonly string _testRoot = Path.Join(
        Path.GetTempPath(),
        "omp-retired-filter-tests-" + Guid.NewGuid().ToString("N"));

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
    public void RetiredAppIsLeftOutWithDefinitionVersion()
    {
        var definition = Definition(
            "sample_module",
            "0.2.0",
            ("sample_web", "web-app", "sample-web", null, null));
        var retired = Artifact("sample_module__sample_old__web-app__old-app__0.1.50.zip");

        var result = Program.EvaluateRetiredArtifactPackages([retired], [definition]);

        var leftOut = Assert.Single(result.LeftOut);
        Assert.Equal("0.2.0", leftOut.DefinitionVersion);
        Assert.Equal(retired, leftOut.Artifact);
        Assert.Empty(result.Kept);
    }

    [Fact]
    public void RetiredTargetNameIsLeftOutWhenAppStays()
    {
        var definition = Definition(
            "sample_module",
            "0.2.0",
            ("sample_web", "web-app", "sample-web", null, null));
        var retired = Artifact("sample_module__sample_web__web-app__renamed-web__0.1.50.zip");

        var result = Program.EvaluateRetiredArtifactPackages([retired], [definition]);

        Assert.Empty(result.Kept);
        Assert.Single(result.LeftOut);
    }

    [Fact]
    public void PackageTypeMismatchIsLeftOut()
    {
        var definition = Definition(
            "sample_module",
            "0.2.0",
            ("sample_web", "web-app", "sample-web", null, null));
        var retired = Artifact("sample_module__sample_web__service-app__sample-web__0.1.50.zip");

        var result = Program.EvaluateRetiredArtifactPackages([retired], [definition]);

        Assert.Empty(result.Kept);
        Assert.Single(result.LeftOut);
    }

    [Fact]
    public void MatchingIdentityIsKeptWithoutReason()
    {
        var definition = Definition(
            "sample_module",
            "0.2.0",
            ("sample_web", "web-app", "sample-web", null, null));
        var normal = Artifact("SAMPLE_MODULE__sample_web__web-app__sample-web__0.1.50.zip");

        var result = Program.EvaluateRetiredArtifactPackages([normal], [definition]);

        Assert.Empty(result.LeftOut);
        var kept = Assert.Single(result.Kept);
        Assert.Null(kept.KeptReason);
    }

    [Fact]
    public void VersionOutsideRangeIsKeptAndVersionIsIgnored()
    {
        // A version outside compatibleArtifacts min/max is a different fault
        // with its own import-time message. The selection looks at identity
        // only, so the artifact stays and present behaviour is unchanged.
        var definition = Definition(
            "sample_module",
            "0.2.0",
            ("sample_web", "web-app", "sample-web", "2.0.0", "2.9.9"));
        var normal = Artifact("sample_module__sample_web__web-app__sample-web__0.1.50.zip");

        var result = Program.EvaluateRetiredArtifactPackages([normal], [definition]);

        Assert.Empty(result.LeftOut);
        Assert.Single(result.Kept);
    }

    [Fact]
    public void MissingDefinitionKeepsArtifact()
    {
        var normal = Artifact("sample_module__sample_web__web-app__sample-web__0.1.50.zip");

        var result = Program.EvaluateRetiredArtifactPackages([normal], []);

        Assert.Empty(result.LeftOut);
        var kept = Assert.Single(result.Kept);
        Assert.Contains("not part of the package", kept.KeptReason, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("sample_module", kept.KeptReason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void UnreadableDefinitionKeepsArtifact()
    {
        var unreadable = new Program.RetiredArtifactModuleDefinition(
            "sample_module",
            DefinitionVersion: string.Empty,
            CompatibleArtifacts: [],
            "sample_module.module-definition.json",
            ReadError: "Unexpected character");
        var normal = Artifact("sample_module__sample_web__web-app__sample-web__0.1.50.zip");

        var result = Program.EvaluateRetiredArtifactPackages([normal], [unreadable]);

        Assert.Empty(result.LeftOut);
        var kept = Assert.Single(result.Kept);
        Assert.Contains("could not be read", kept.KeptReason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void MatchingEntryInAnyDuplicateDefinitionKeepsArtifact()
    {
        var without = Definition(
            "sample_module",
            "0.2.0",
            ("sample_web", "web-app", "other-web", null, null));
        var with = Definition(
            "sample_module",
            "0.1.0",
            ("sample_web", "web-app", "sample-web", null, null));
        var normal = Artifact("sample_module__sample_web__web-app__sample-web__0.1.50.zip");

        var result = Program.EvaluateRetiredArtifactPackages([normal], [without, with]);

        Assert.Empty(result.LeftOut);
        Assert.Single(result.Kept);
    }

    [Fact]
    public void NormalPackageStaysIdenticalWithNoLines()
    {
        var definition = Definition(
            "sample_module",
            "0.2.0",
            ("sample_web", "web-app", "sample-web", null, null),
            ("sample_svc", "service-app", "sample-svc", null, null));
        var first = Artifact("sample_module__sample_web__web-app__sample-web__0.1.50.zip");
        var second = Artifact("sample_module__sample_svc__service-app__sample-svc__0.1.50.zip");

        var result = Program.EvaluateRetiredArtifactPackages([first, second], [definition]);

        Assert.Equal(2, result.Kept.Count);
        Assert.Empty(result.LeftOut);
        Assert.Empty(Program.DescribeRetiredArtifactPackages(result));
    }

    [Fact]
    public void DescribeLinesNameFileModuleAppTypeTargetVersionAndCount()
    {
        var definition = Definition(
            "sample_module",
            "0.2.0",
            ("sample_web", "web-app", "sample-web", null, null));
        var retired = Artifact("sample_module__sample_old__web-app__old-app__0.1.50.zip");

        var result = Program.EvaluateRetiredArtifactPackages([retired], [definition]);
        var lines = Program.DescribeRetiredArtifactPackages(result);

        Assert.Equal(2, lines.Count);
        Assert.Contains("sample_module__sample_old__web-app__old-app__0.1.50.zip", lines[0], StringComparison.Ordinal);
        Assert.Contains("sample_module", lines[0], StringComparison.Ordinal);
        Assert.Contains("sample_old", lines[0], StringComparison.Ordinal);
        Assert.Contains("web-app", lines[0], StringComparison.Ordinal);
        Assert.Contains("old-app", lines[0], StringComparison.Ordinal);
        Assert.Contains("0.2.0", lines[0], StringComparison.Ordinal);
        Assert.Contains("Left out 1 retired artifact package(s)", lines[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task StageExcludesRetiredArtifactThroughRealSelectionAndCopy()
    {
        var payloadRoot = Path.Join(_testRoot, "payload");
        var definitionsRoot = Path.Join(payloadRoot, "data", "global", "module-definitions");
        var artifactsRoot = Path.Join(payloadRoot, "data", "global", "artifacts");
        Directory.CreateDirectory(definitionsRoot);
        Directory.CreateDirectory(artifactsRoot);

        await File.WriteAllTextAsync(
            Path.Join(definitionsRoot, "sample_module.module-definition.json"),
            """
            {
              "formatVersion": 1,
              "moduleKey": "sample_module",
              "definitionVersion": "0.2.0",
              "compatibleArtifacts": [
                {
                  "appKey": "sample_web",
                  "packageType": "web-app",
                  "targetName": "sample-web",
                  "minVersion": "0.1.0",
                  "maxVersion": "0.9.9"
                },
                {
                  "appKey": "sample_svc",
                  "packageType": "service-app",
                  "targetName": "sample-svc",
                  "minVersion": "2.0.0"
                }
              ]
            }
            """,
            Encoding.UTF8);

        const string normalWeb = "sample_module__sample_web__web-app__sample-web__0.1.50.zip";
        const string normalSvcOutOfRange = "sample_module__sample_svc__service-app__sample-svc__0.1.50.zip";
        const string retiredApp = "sample_module__sample_old__web-app__old-app__0.1.50.zip";
        const string retiredTarget = "sample_module__sample_web__web-app__renamed-web__0.1.50.zip";
        CreateArtifactZip(Path.Join(artifactsRoot, normalWeb));
        CreateArtifactZip(Path.Join(artifactsRoot, normalSvcOutOfRange));
        CreateArtifactZip(Path.Join(artifactsRoot, retiredApp));
        CreateArtifactZip(Path.Join(artifactsRoot, retiredTarget));

        var lines = new List<string>();
        var candidates = await Program.CollectGlobalPackageCandidatesAsync(payloadRoot, lines.Add);

        var keptPaths = candidates.Select(static item => item.PackagePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Contains("artifacts/" + normalWeb, keptPaths);
        // Identity matches, version range is ignored: the version fault keeps
        // its present behaviour and stays in the package.
        Assert.Contains("artifacts/" + normalSvcOutOfRange, keptPaths);
        Assert.Contains("module-definitions/sample_module.module-definition.json", keptPaths);
        Assert.DoesNotContain("artifacts/" + retiredApp, keptPaths);
        Assert.DoesNotContain("artifacts/" + retiredTarget, keptPaths);

        Assert.Equal(3, lines.Count);
        Assert.Contains(lines, line => line.Contains(retiredApp, StringComparison.Ordinal));
        Assert.Contains(lines, line => line.Contains(retiredTarget, StringComparison.Ordinal));
        Assert.Contains(lines, line => line.Contains(
            "Left out 2 retired artifact package(s)",
            StringComparison.Ordinal));

        var outputPath = Path.Join(_testRoot, "exports", "test-package.zip");
        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        var result = Program.CreateUniversalPackageZip(new Program.UniversalPackageBuildRequest(
            "omp-universal",
            "20990101-0000",
            "Test package",
            string.Empty,
            null,
            "No target host",
            outputPath,
            candidates));

        Assert.True(File.Exists(result.PackagePath));
        using var exported = ZipFile.OpenRead(result.PackagePath);
        var entryNames = exported.Entries.Select(static entry => entry.FullName).ToArray();
        Assert.Contains("artifacts/" + normalWeb, entryNames);
        Assert.Contains("artifacts/" + normalSvcOutOfRange, entryNames);
        Assert.Contains("module-definitions/sample_module.module-definition.json", entryNames);
        Assert.DoesNotContain("artifacts/" + retiredApp, entryNames);
        Assert.DoesNotContain("artifacts/" + retiredTarget, entryNames);
    }

    [Fact]
    public void OperatorSelectedPackageLeavesOutRetiredArtifactAndLogsIt()
    {
        var selectionRoot = Path.Join(_testRoot, "selection");
        var definitionsRoot = Path.Join(selectionRoot, "module-definitions");
        var artifactsRoot = Path.Join(selectionRoot, "artifacts");
        Directory.CreateDirectory(definitionsRoot);
        Directory.CreateDirectory(artifactsRoot);

        const string definitionFile = "sample_module.module-definition.json";
        var definitionPath = Path.Join(definitionsRoot, definitionFile);
        File.WriteAllText(
            definitionPath,
            """
            {
              "formatVersion": 1,
              "moduleKey": "sample_module",
              "definitionVersion": "0.2.0",
              "compatibleArtifacts": [
                {
                  "appKey": "sample_web",
                  "packageType": "web-app",
                  "targetName": "sample-web",
                  "minVersion": "0.1.0",
                  "maxVersion": "0.9.9"
                },
                {
                  "appKey": "sample_svc",
                  "packageType": "service-app",
                  "targetName": "sample-svc",
                  "minVersion": "2.0.0"
                }
              ]
            }
            """,
            Encoding.UTF8);

        const string normalWeb = "sample_module__sample_web__web-app__sample-web__0.1.50.zip";
        const string normalSvcOutOfRange = "sample_module__sample_svc__service-app__sample-svc__0.1.50.zip";
        const string retiredApp = "sample_module__sample_old__web-app__old-app__0.1.50.zip";
        CreateArtifactZip(Path.Join(artifactsRoot, normalWeb));
        CreateArtifactZip(Path.Join(artifactsRoot, normalSvcOutOfRange));
        CreateArtifactZip(Path.Join(artifactsRoot, retiredApp));

        var items = new List<Program.UniversalPackageCandidate>
        {
            new(
                "module-definition",
                definitionPath,
                "module-definitions/" + definitionFile,
                "0.2.0"),
            new(
                "artifact-package",
                Path.Join(artifactsRoot, normalWeb),
                "artifacts/" + normalWeb,
                "0.1.50"),
            new(
                "artifact-package",
                Path.Join(artifactsRoot, normalSvcOutOfRange),
                "artifacts/" + normalSvcOutOfRange,
                "0.1.50"),
            new(
                "artifact-package",
                Path.Join(artifactsRoot, retiredApp),
                "artifacts/" + retiredApp,
                "0.1.50")
        };

        var warnings = new List<string>();
        var outputPath = Path.Join(_testRoot, "exports", "operator-selected.zip");
        var result = Program.CreateUniversalPackageZip(
            new Program.UniversalPackageBuildRequest(
                "sample-operator",
                "20990101-0000",
                "Test package",
                string.Empty,
                null,
                "No target host",
                outputPath,
                items),
            warnings.Add);

        // The retired artifact is left out; everything else is packed, with
        // the same count the package manifest carries.
        Assert.Equal(3, result.ItemCount);
        Assert.Equal(3, result.Items.Count);
        Assert.DoesNotContain(result.Items, item => item.PackagePath.Contains(retiredApp, StringComparison.Ordinal));
        Assert.True(File.Exists(result.PackagePath));
        using var exported = ZipFile.OpenRead(result.PackagePath);
        var entryNames = exported.Entries.Select(static entry => entry.FullName).ToArray();
        Assert.Contains("module-definitions/" + definitionFile, entryNames);
        Assert.Contains("artifacts/" + normalWeb, entryNames);
        // Identity matches, version range is ignored: the version fault keeps
        // its present behaviour and stays in the package.
        Assert.Contains("artifacts/" + normalSvcOutOfRange, entryNames);
        Assert.DoesNotContain("artifacts/" + retiredApp, entryNames);

        // The same line format WP1 logs, through the builder warning channel.
        Assert.Equal(2, warnings.Count);
        Assert.Contains(retiredApp, warnings[0], StringComparison.Ordinal);
        Assert.Contains("sample_module", warnings[0], StringComparison.Ordinal);
        Assert.Contains("sample_old", warnings[0], StringComparison.Ordinal);
        Assert.Contains("web-app", warnings[0], StringComparison.Ordinal);
        Assert.Contains("old-app", warnings[0], StringComparison.Ordinal);
        Assert.Contains("0.2.0", warnings[0], StringComparison.Ordinal);
        Assert.Contains("Left out 1 retired artifact package(s)", warnings[1], StringComparison.Ordinal);

        // The source selection is never modified: no files are deleted.
        Assert.True(File.Exists(definitionPath));
        Assert.True(File.Exists(Path.Join(artifactsRoot, normalWeb)));
        Assert.True(File.Exists(Path.Join(artifactsRoot, normalSvcOutOfRange)));
        Assert.True(File.Exists(Path.Join(artifactsRoot, retiredApp)));
    }

    [Fact]
    public void OperatorSelectedPackageKeepsArtifactWhenDefinitionIsMissing()
    {
        var selectionRoot = Path.Join(_testRoot, "selection-nodef");
        Directory.CreateDirectory(selectionRoot);

        const string orphan = "sample_module__sample_web__web-app__sample-web__0.1.50.zip";
        CreateArtifactZip(Path.Join(selectionRoot, orphan));

        var warnings = new List<string>();
        var outputPath = Path.Join(_testRoot, "exports", "operator-selected-nodef.zip");
        var result = Program.CreateUniversalPackageZip(
            new Program.UniversalPackageBuildRequest(
                "sample-operator",
                "20990101-0000",
                "Test package",
                string.Empty,
                null,
                "No target host",
                outputPath,
                [
                    new Program.UniversalPackageCandidate(
                        "artifact-package",
                        Path.Join(selectionRoot, orphan),
                        "artifacts/" + orphan,
                        "0.1.50")
                ]),
            warnings.Add);

        Assert.True(File.Exists(result.PackagePath));
        using var exported = ZipFile.OpenRead(result.PackagePath);
        Assert.Contains(
            exported.Entries,
            entry => entry.FullName == "artifacts/" + orphan);
        Assert.Empty(warnings);
    }

    [Fact]
    public async Task GlobalStagingRunLogsLeftOutArtifactExactlyOnce()
    {
        var payloadRoot = Path.Join(_testRoot, "payload-staging");
        var definitionsRoot = Path.Join(payloadRoot, "data", "global", "module-definitions");
        var artifactsRoot = Path.Join(payloadRoot, "data", "global", "artifacts");
        Directory.CreateDirectory(definitionsRoot);
        Directory.CreateDirectory(artifactsRoot);

        await File.WriteAllTextAsync(
            Path.Join(definitionsRoot, "sample_module.module-definition.json"),
            """
            {
              "formatVersion": 1,
              "moduleKey": "sample_module",
              "definitionVersion": "0.2.0",
              "compatibleArtifacts": [
                {
                  "appKey": "sample_web",
                  "packageType": "web-app",
                  "targetName": "sample-web",
                  "minVersion": "0.1.0",
                  "maxVersion": "0.9.9"
                }
              ]
            }
            """,
            Encoding.UTF8);

        const string normalWeb = "sample_module__sample_web__web-app__sample-web__0.1.50.zip";
        const string retiredApp = "sample_module__sample_old__web-app__old-app__0.1.50.zip";
        CreateArtifactZip(Path.Join(artifactsRoot, normalWeb));
        CreateArtifactZip(Path.Join(artifactsRoot, retiredApp));

        // The global staging sequence: collect (already filtered, one log
        // line) then build through the operator-selected builder, which
        // re-evaluates the already-filtered set and must log nothing more.
        var log = new List<string>();
        var candidates = await Program.CollectGlobalPackageCandidatesAsync(
            payloadRoot,
            message => log.Add("> " + message));

        var outputPath = Path.Join(_testRoot, "exports", "staging.zip");
        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        var result = Program.CreateUniversalPackageZip(
            new Program.UniversalPackageBuildRequest(
                "omp-universal",
                "20990101-0000",
                "Test package",
                string.Empty,
                null,
                "No target host",
                outputPath,
                candidates),
            message => log.Add("> Warning: " + message));

        Assert.True(File.Exists(result.PackagePath));
        using var exported = ZipFile.OpenRead(result.PackagePath);
        var entryNames = exported.Entries.Select(static entry => entry.FullName).ToArray();
        Assert.Contains("artifacts/" + normalWeb, entryNames);
        Assert.DoesNotContain("artifacts/" + retiredApp, entryNames);

        Assert.Equal(
            1,
            log.Count(line => line.Contains(retiredApp, StringComparison.Ordinal)));
    }

    [Fact]
    public async Task MalformedDefinitionFileKeepsArtifactThroughBothPaths()
    {
        // Invalid JSON: the reader treats the file as unreadable (ReadError
        // set, module key unknown), so the artifact is kept and nothing is
        // logged as retired on either builder path.
        var payloadRoot = await WriteGlobalPayloadAsync(
            "payload-malformed-definition",
            "sample_module.module-definition.json",
            "{ not valid json",
            "sample_module__sample_web__web-app__sample-web__0.1.50.zip");

        var log = new List<string>();
        var candidates = await Program.CollectGlobalPackageCandidatesAsync(payloadRoot, log.Add);

        Assert.Contains(
            candidates,
            item => item.PackagePath == "artifacts/sample_module__sample_web__web-app__sample-web__0.1.50.zip");
        Assert.DoesNotContain(
            log,
            line => line.Contains("Left out", StringComparison.Ordinal));

        var warnings = new List<string>();
        var outputPath = Path.Join(_testRoot, "exports", "malformed-definition.zip");
        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        var result = Program.CreateUniversalPackageZip(
            new Program.UniversalPackageBuildRequest(
                "sample-operator",
                "20990101-0000",
                "Test package",
                string.Empty,
                null,
                "No target host",
                outputPath,
                candidates),
            warnings.Add);

        Assert.True(File.Exists(result.PackagePath));
        using var exported = ZipFile.OpenRead(result.PackagePath);
        Assert.Contains(
            exported.Entries,
            entry => entry.FullName == "artifacts/sample_module__sample_web__web-app__sample-web__0.1.50.zip");
        Assert.Empty(warnings);
    }

    [Fact]
    public void MissingDefinitionVersionKeepsArtifactAsUnreadable()
    {
        // Valid JSON but no definitionVersion: the parse throws, so the reader
        // records the file as unreadable (ReadError set) and the artifact is
        // kept with no left-out line. The artifact uses a retired identity
        // (no entry would list it), so the keep proves the definition was
        // judged unreadable rather than read and matched.
        const string definitionJson = """
            {
              "formatVersion": 1,
              "moduleKey": "sample_module",
              "compatibleArtifacts": [
                {
                  "appKey": "sample_web",
                  "packageType": "web-app",
                  "targetName": "sample-web"
                }
              ]
            }
            """;

        var read = WriteDefinitionFile("selection-missing-version", definitionJson);
        Assert.NotNull(read.ReadError);
        Assert.Equal("sample_module", read.ModuleKey);

        var warnings = BuildOperatorPackage(
            "selection-missing-version",
            "missing-version.zip",
            "sample_module__sample_old__web-app__old-app__0.1.50.zip");

        Assert.Empty(warnings);
    }

    [Fact]
    public void MalformedCompatibleArtifactsEntryKeepsArtifactAsUnreadable()
    {
        // Valid JSON but a compatibleArtifacts entry without appKey: the entry
        // read throws, so the reader records the file as unreadable (ReadError
        // set) and the artifact is kept with no left-out line. The artifact
        // uses a retired identity (no entry would list it), so the keep proves
        // the definition was judged unreadable rather than read and matched.
        const string definitionJson = """
            {
              "formatVersion": 1,
              "moduleKey": "sample_module",
              "definitionVersion": "0.2.0",
              "compatibleArtifacts": [
                {
                  "packageType": "web-app",
                  "targetName": "sample-web"
                }
              ]
            }
            """;

        var read = WriteDefinitionFile("selection-malformed-entry", definitionJson);
        Assert.NotNull(read.ReadError);
        Assert.Equal("sample_module", read.ModuleKey);

        var warnings = BuildOperatorPackage(
            "selection-malformed-entry",
            "malformed-entry.zip",
            "sample_module__sample_old__web-app__old-app__0.1.50.zip");

        Assert.Empty(warnings);
    }

    [Fact]
    public void MalformedArtifactFileNamesAreKeptWhileWellFormedRetiredIsLeftOut()
    {
        // File names the host import would reject as malformed (space in a
        // part, empty target part, non-.zip extension) pass through the filter
        // unjudged: kept, packed, and never logged as retired. A well-formed
        // retired artifact in the same package is still left out and logged.
        var selectionRoot = Path.Join(_testRoot, "selection-malformed-names");
        var definitionsRoot = Path.Join(selectionRoot, "module-definitions");
        var artifactsRoot = Path.Join(selectionRoot, "artifacts");
        Directory.CreateDirectory(definitionsRoot);
        Directory.CreateDirectory(artifactsRoot);

        const string definitionFile = "sample_module.module-definition.json";
        File.WriteAllText(
            Path.Join(definitionsRoot, definitionFile),
            """
            {
              "formatVersion": 1,
              "moduleKey": "sample_module",
              "definitionVersion": "0.2.0",
              "compatibleArtifacts": [
                {
                  "appKey": "sample_web",
                  "packageType": "web-app",
                  "targetName": "sample-web"
                }
              ]
            }
            """,
            Encoding.UTF8);

        const string retired = "sample_module__sample_old__web-app__old-app__0.1.50.zip";
        const string spaceTarget = "sample_module__sample_old__web-app__bad target__0.1.50.zip";
        const string emptyTarget = "sample_module__sample_old__web-app____0.1.50.zip";
        const string nonZip = "sample_module__sample_old__web-app__old-app__0.1.50.nupkg";
        CreateArtifactZip(Path.Join(artifactsRoot, retired));
        CreateArtifactZip(Path.Join(artifactsRoot, spaceTarget));
        CreateArtifactZip(Path.Join(artifactsRoot, emptyTarget));
        CreateArtifactZip(Path.Join(artifactsRoot, nonZip));

        var items = new List<Program.UniversalPackageCandidate>
        {
            new(
                "module-definition",
                Path.Join(definitionsRoot, definitionFile),
                "module-definitions/" + definitionFile,
                "0.2.0"),
            new(
                "artifact-package",
                Path.Join(artifactsRoot, retired),
                "artifacts/" + retired,
                "0.1.50"),
            new(
                "artifact-package",
                Path.Join(artifactsRoot, spaceTarget),
                "artifacts/" + spaceTarget,
                "0.1.50"),
            new(
                "artifact-package",
                Path.Join(artifactsRoot, emptyTarget),
                "artifacts/" + emptyTarget,
                "0.1.50"),
            new(
                "artifact-package",
                Path.Join(artifactsRoot, nonZip),
                "artifacts/" + nonZip,
                "0.1.50")
        };

        var warnings = new List<string>();
        var outputPath = Path.Join(_testRoot, "exports", "malformed-names.zip");
        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        var result = Program.CreateUniversalPackageZip(
            new Program.UniversalPackageBuildRequest(
                "sample-operator",
                "20990101-0000",
                "Test package",
                string.Empty,
                null,
                "No target host",
                outputPath,
                items),
            warnings.Add);

        Assert.True(File.Exists(result.PackagePath));
        using var exported = ZipFile.OpenRead(result.PackagePath);
        var entryNames = exported.Entries.Select(static entry => entry.FullName).ToArray();
        Assert.Contains("artifacts/" + spaceTarget, entryNames);
        Assert.Contains("artifacts/" + emptyTarget, entryNames);
        Assert.Contains("artifacts/" + nonZip, entryNames);
        Assert.DoesNotContain("artifacts/" + retired, entryNames);

        Assert.Equal(2, warnings.Count);
        Assert.Contains(retired, warnings[0], StringComparison.Ordinal);
        Assert.DoesNotContain(
            warnings,
            line => line.Contains("bad target", StringComparison.Ordinal)
                || line.Contains("____", StringComparison.Ordinal)
                || line.Contains(".nupkg", StringComparison.Ordinal));
    }

    [Fact]
    public async Task MissingDefinitionVersionKeepsArtifactThroughGlobalPath()
    {
        // Global-path twin of MissingDefinitionVersionKeepsArtifactAsUnreadable:
        // the same unreadable definition through CollectGlobalPackageCandidatesAsync
        // (the async reader) and then the build. The artifact uses a retired
        // identity (no entry would list it), so the keep proves the definition
        // was judged unreadable rather than read and matched.
        const string definitionJson = """
            {
              "formatVersion": 1,
              "moduleKey": "sample_module",
              "compatibleArtifacts": [
                {
                  "appKey": "sample_web",
                  "packageType": "web-app",
                  "targetName": "sample-web"
                }
              ]
            }
            """;
        const string retired = "sample_module__sample_old__web-app__old-app__0.1.50.zip";

        var payloadRoot = await WriteGlobalPayloadAsync(
            "payload-missing-version",
            "sample_module.module-definition.json",
            definitionJson,
            retired);

        var log = new List<string>();
        var candidates = await Program.CollectGlobalPackageCandidatesAsync(payloadRoot, log.Add);

        Assert.Contains(
            candidates,
            item => item.PackagePath == "artifacts/" + retired);
        Assert.DoesNotContain(
            log,
            line => line.Contains("Left out", StringComparison.Ordinal));

        var warnings = new List<string>();
        var outputPath = Path.Join(_testRoot, "exports", "missing-version-global.zip");
        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        var result = Program.CreateUniversalPackageZip(
            new Program.UniversalPackageBuildRequest(
                "omp-universal",
                "20990101-0000",
                "Test package",
                string.Empty,
                null,
                "No target host",
                outputPath,
                candidates),
            warnings.Add);

        Assert.True(File.Exists(result.PackagePath));
        using var exported = ZipFile.OpenRead(result.PackagePath);
        Assert.Contains(
            exported.Entries,
            entry => entry.FullName == "artifacts/" + retired);
        Assert.Empty(warnings);
    }

    [Fact]
    public async Task MalformedCompatibleArtifactsEntryKeepsArtifactThroughGlobalPath()
    {
        // Global-path twin of MalformedCompatibleArtifactsEntryKeepsArtifactAsUnreadable:
        // the same unreadable definition through CollectGlobalPackageCandidatesAsync
        // (the async reader) and then the build. The artifact uses a retired
        // identity (no entry would list it), so the keep proves the definition
        // was judged unreadable rather than read and matched.
        const string definitionJson = """
            {
              "formatVersion": 1,
              "moduleKey": "sample_module",
              "definitionVersion": "0.2.0",
              "compatibleArtifacts": [
                {
                  "packageType": "web-app",
                  "targetName": "sample-web"
                }
              ]
            }
            """;
        const string retired = "sample_module__sample_old__web-app__old-app__0.1.50.zip";

        var payloadRoot = await WriteGlobalPayloadAsync(
            "payload-malformed-entry",
            "sample_module.module-definition.json",
            definitionJson,
            retired);

        var log = new List<string>();
        var candidates = await Program.CollectGlobalPackageCandidatesAsync(payloadRoot, log.Add);

        Assert.Contains(
            candidates,
            item => item.PackagePath == "artifacts/" + retired);
        Assert.DoesNotContain(
            log,
            line => line.Contains("Left out", StringComparison.Ordinal));

        var warnings = new List<string>();
        var outputPath = Path.Join(_testRoot, "exports", "malformed-entry-global.zip");
        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        var result = Program.CreateUniversalPackageZip(
            new Program.UniversalPackageBuildRequest(
                "omp-universal",
                "20990101-0000",
                "Test package",
                string.Empty,
                null,
                "No target host",
                outputPath,
                candidates),
            warnings.Add);

        Assert.True(File.Exists(result.PackagePath));
        using var exported = ZipFile.OpenRead(result.PackagePath);
        Assert.Contains(
            exported.Entries,
            entry => entry.FullName == "artifacts/" + retired);
        Assert.Empty(warnings);
    }

    [Fact]
    public async Task MalformedArtifactFileNamesKeptThroughGlobalPath()
    {
        // Global-path twin of MalformedArtifactFileNamesAreKeptWhileWellFormedRetiredIsLeftOut:
        // the same file-name rule through CollectGlobalPackageCandidatesAsync.
        // The global collection only takes "*.zip" (AddUniversalPackageCandidates
        // in Program.Gui.cs), so the non-.zip variant is not exercised here;
        // the operator-selected test above covers it.
        const string definitionJson = """
            {
              "formatVersion": 1,
              "moduleKey": "sample_module",
              "definitionVersion": "0.2.0",
              "compatibleArtifacts": [
                {
                  "appKey": "sample_web",
                  "packageType": "web-app",
                  "targetName": "sample-web"
                }
              ]
            }
            """;
        const string retired = "sample_module__sample_old__web-app__old-app__0.1.50.zip";
        const string spaceTarget = "sample_module__sample_old__web-app__bad target__0.1.50.zip";
        const string emptyTarget = "sample_module__sample_old__web-app____0.1.50.zip";

        var payloadRoot = await WriteGlobalPayloadAsync(
            "payload-malformed-names",
            "sample_module.module-definition.json",
            definitionJson,
            retired,
            spaceTarget,
            emptyTarget);

        // The full staging sequence shares one log, so the well-formed retired
        // artifact is proven to be logged exactly once across collect + build.
        var log = new List<string>();
        var candidates = await Program.CollectGlobalPackageCandidatesAsync(payloadRoot, log.Add);

        var keptPaths = candidates.Select(static item => item.PackagePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Contains("artifacts/" + spaceTarget, keptPaths);
        Assert.Contains("artifacts/" + emptyTarget, keptPaths);
        Assert.DoesNotContain("artifacts/" + retired, keptPaths);

        var outputPath = Path.Join(_testRoot, "exports", "malformed-names-global.zip");
        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        var result = Program.CreateUniversalPackageZip(
            new Program.UniversalPackageBuildRequest(
                "omp-universal",
                "20990101-0000",
                "Test package",
                string.Empty,
                null,
                "No target host",
                outputPath,
                candidates),
            message => log.Add("> Warning: " + message));

        Assert.True(File.Exists(result.PackagePath));
        using var exported = ZipFile.OpenRead(result.PackagePath);
        var entryNames = exported.Entries.Select(static entry => entry.FullName).ToArray();
        Assert.Contains("artifacts/" + spaceTarget, entryNames);
        Assert.Contains("artifacts/" + emptyTarget, entryNames);
        Assert.DoesNotContain("artifacts/" + retired, entryNames);

        Assert.Equal(1, log.Count(line => line.Contains(retired, StringComparison.Ordinal)));
        Assert.DoesNotContain(
            log,
            line => line.Contains("bad target", StringComparison.Ordinal)
                || line.Contains("____", StringComparison.Ordinal));
    }

    private static Program.RetiredArtifactFilterInput Artifact(string fileName)
    {
        var identity = Assert.IsType<Program.ArtifactPackageIdentity>(
            Program.ParseArtifactPackageIdentity(fileName));
        return new Program.RetiredArtifactFilterInput(
            new Program.UniversalPackageCandidate(
                "artifact-package",
                Path.Join("artifacts", fileName),
                "artifacts/" + fileName,
                identity.Version),
            identity);
    }

    private static Program.RetiredArtifactModuleDefinition Definition(
        string moduleKey,
        string version,
        params (string App, string Type, string? Target, string? Min, string? Max)[] entries)
        => new(
            moduleKey,
            version,
            entries
                .Select(entry => new ModuleDefinitionCompatibilityEntry(
                    entry.App,
                    entry.Type,
                    entry.Target,
                    RelativePathTemplate: null,
                    MinArtifactVersion: entry.Min,
                    MaxArtifactVersion: entry.Max))
                .ToArray(),
            moduleKey + ".module-definition.json",
            ReadError: null);

    private async Task<string> WriteGlobalPayloadAsync(
        string payloadName,
        string definitionFileName,
        string definitionJson,
        params string[] artifactFileNames)
    {
        var payloadRoot = Path.Join(_testRoot, payloadName);
        var definitionsRoot = Path.Join(payloadRoot, "data", "global", "module-definitions");
        var artifactsRoot = Path.Join(payloadRoot, "data", "global", "artifacts");
        Directory.CreateDirectory(definitionsRoot);
        Directory.CreateDirectory(artifactsRoot);

        await File.WriteAllTextAsync(
            Path.Join(definitionsRoot, definitionFileName),
            definitionJson,
            Encoding.UTF8);
        foreach (var artifactFileName in artifactFileNames)
        {
            CreateArtifactZip(Path.Join(artifactsRoot, artifactFileName));
        }

        return payloadRoot;
    }

    private Program.RetiredArtifactModuleDefinition WriteDefinitionFile(
        string selectionName,
        string definitionJson)
    {
        var selectionRoot = Path.Join(_testRoot, selectionName);
        Directory.CreateDirectory(selectionRoot);
        var definitionPath = Path.Join(selectionRoot, "sample_module.module-definition.json");
        File.WriteAllText(definitionPath, definitionJson, Encoding.UTF8);
        return Program.ReadRetiredArtifactModuleDefinition(definitionPath);
    }

    private List<string> BuildOperatorPackage(
        string selectionName,
        string outputFileName,
        string artifactFileName)
    {
        var selectionRoot = Path.Join(_testRoot, selectionName);
        var definitionPath = Path.Join(selectionRoot, "sample_module.module-definition.json");
        var artifactPath = Path.Join(selectionRoot, artifactFileName);
        CreateArtifactZip(artifactPath);

        var warnings = new List<string>();
        var outputPath = Path.Join(_testRoot, "exports", outputFileName);
        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        var result = Program.CreateUniversalPackageZip(
            new Program.UniversalPackageBuildRequest(
                "sample-operator",
                "20990101-0000",
                "Test package",
                string.Empty,
                null,
                "No target host",
                outputPath,
                [
                    new Program.UniversalPackageCandidate(
                        "module-definition",
                        definitionPath,
                        "module-definitions/sample_module.module-definition.json",
                        "0.2.0"),
                    new Program.UniversalPackageCandidate(
                        "artifact-package",
                        artifactPath,
                        "artifacts/" + artifactFileName,
                        "0.1.50")
                ]),
            warnings.Add);

        Assert.True(File.Exists(result.PackagePath));
        using var exported = ZipFile.OpenRead(result.PackagePath);
        Assert.Contains(
            exported.Entries,
            entry => entry.FullName == "artifacts/" + artifactFileName);
        return warnings;
    }

    private static void CreateArtifactZip(string path)
    {
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        var entry = archive.CreateEntry("content/readme.txt");
        using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
        writer.Write("test");
    }
}

using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using OpenModulePlatform.Artifacts;

namespace OpenModulePlatform.Installation.Tests;

// Companion to tests/ArtifactConfigurationMappingMerge.Tests.ps1, which proves
// that Merge-ComponentConfigurationMappings de-duplicates manifest and caller
// mappings and that the repository package script writes a single manifest
// entry for them. These tests prove the other half: the extractor rules that
// the merge exists to satisfy (the B029-0 duplicate that threw at import).
// The last two tests close the remaining gap: they build the packages with
// the real scripts/omp/build-repository-objects.ps1 merge function and the
// real scripts/deployment/new-omp-artifact-package.ps1, then read them back
// with the real ArtifactPackageExtractor.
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

    [Fact]
    public void Extractor_ReadsCallerContentFromRealPackageScriptBuiltWithMergedMappings()
    {
        BuildPackagesWithRealScripts(out var mergedPackagePath, out _);

        var result = new ArtifactPackageExtractor().Extract(mergedPackagePath, Path.Join(_root, "staging-merged"));

        var file = Assert.Single(result.ConfigurationFiles);
        Assert.Equal("config/AppSettings.json", file.RelativePath);
        Assert.Equal(RealScriptCallerContent, file.FileContent);
    }

    [Fact]
    public void Extractor_RejectsRealPackageScriptBuiltWithRawConcatenatedMappings()
    {
        BuildPackagesWithRealScripts(out _, out var concatenatedPackagePath);

        var extractor = new ArtifactPackageExtractor();
        var ex = Assert.Throws<InvalidOperationException>(() =>
            extractor.Extract(concatenatedPackagePath, Path.Join(_root, "staging-raw")));
        Assert.Contains("duplicate configuration relative path", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private const string RealScriptManifestContent = "{ \"Title\": \"manifest\" }";
    private const string RealScriptCallerContent = "{ \"Title\": \"caller\" }";

    // Builds two packages with the real repository scripts: one from the
    // output of the real Merge-ComponentConfigurationMappings function
    // (manifest "Config\appsettings.json" plus caller "config/AppSettings.json",
    // a slash and case variant of the same normalized path), and one from the
    // raw concatenation of the same two mappings (the pre-fix behaviour).
    // The packaging script runs in a hidden pwsh child process; the generated
    // driver script lives under this test's temp root, never in the repo.
    private void BuildPackagesWithRealScripts(out string mergedPackagePath, out string concatenatedPackagePath)
    {
        Directory.CreateDirectory(_root);

        var manifestFile = Path.Join(_root, "manifest-appsettings.json");
        var callerFile = Path.Join(_root, "caller-appsettings.json");
        File.WriteAllText(manifestFile, RealScriptManifestContent);
        File.WriteAllText(callerFile, RealScriptCallerContent);

        var payload = Path.Join(_root, "payload");
        Directory.CreateDirectory(payload);
        File.WriteAllText(Path.Join(payload, "plugin.txt"), "fixture");

        var repositoryRoot = FindRepositoryRoot();
        var driverScript = Path.Join(_root, "build-merge-roundtrip-packages.ps1");
        File.WriteAllText(driverScript, BuildMergeRoundTripDriverScript());

        mergedPackagePath = Path.Join(_root, "merged-real.zip");
        concatenatedPackagePath = Path.Join(_root, "concatenated-real.zip");

        var startInfo = new ProcessStartInfo
        {
            FileName = "pwsh",
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-NonInteractive");
        startInfo.ArgumentList.Add("-File");
        startInfo.ArgumentList.Add(driverScript);
        startInfo.ArgumentList.Add("-BuilderScript");
        startInfo.ArgumentList.Add(Path.Join(repositoryRoot, "scripts", "omp", "build-repository-objects.ps1"));
        startInfo.ArgumentList.Add("-PackageScript");
        startInfo.ArgumentList.Add(Path.Join(repositoryRoot, "scripts", "deployment", "new-omp-artifact-package.ps1"));
        startInfo.ArgumentList.Add("-ManifestFile");
        startInfo.ArgumentList.Add(manifestFile);
        startInfo.ArgumentList.Add("-CallerFile");
        startInfo.ArgumentList.Add(callerFile);
        startInfo.ArgumentList.Add("-PayloadPath");
        startInfo.ArgumentList.Add(payload);
        startInfo.ArgumentList.Add("-MergedOutputPath");
        startInfo.ArgumentList.Add(mergedPackagePath);
        startInfo.ArgumentList.Add("-ConcatenatedOutputPath");
        startInfo.ArgumentList.Add(concatenatedPackagePath);

        Process process;
        try
        {
            process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("Starting pwsh returned null; pwsh is required on PATH for this test.");
        }
        catch (Exception ex) when (ex is not InvalidOperationException)
        {
            throw new InvalidOperationException("This test requires pwsh on PATH to run the real packaging scripts.", ex);
        }

        using (process)
        {
            // Read both streams while the process runs. A synchronous read waits for the
            // process, so a full stderr buffer deadlocks and the timeout never applies.
            var standardOutput = process.StandardOutput.ReadToEndAsync();
            var standardError = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(120_000))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                }

                throw new InvalidOperationException("The packaging driver script timed out after 120 seconds.");
            }

            Assert.True(
                process.ExitCode == 0,
                $"The packaging driver script exited with code {process.ExitCode}. Stdout: {standardOutput.GetAwaiter().GetResult()} Stderr: {standardError.GetAwaiter().GetResult()}");
        }
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        for (var depth = 0; depth < 12 && directory is not null; depth++, directory = directory.Parent)
        {
            if (File.Exists(Path.Join(directory.FullName, "scripts", "deployment", "new-omp-artifact-package.ps1")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException(
            $"Could not locate the repository root from '{AppContext.BaseDirectory}': "
            + "no ancestor holds scripts/deployment/new-omp-artifact-package.ps1.");
    }

    private static string BuildMergeRoundTripDriverScript()
    {
        return """
            param(
                [Parameter(Mandatory = $true)][string]$BuilderScript,
                [Parameter(Mandatory = $true)][string]$PackageScript,
                [Parameter(Mandatory = $true)][string]$ManifestFile,
                [Parameter(Mandatory = $true)][string]$CallerFile,
                [Parameter(Mandatory = $true)][string]$PayloadPath,
                [Parameter(Mandatory = $true)][string]$MergedOutputPath,
                [Parameter(Mandatory = $true)][string]$ConcatenatedOutputPath
            )

            $ErrorActionPreference = 'Stop'
            Set-StrictMode -Version Latest

            $builderAst = [System.Management.Automation.Language.Parser]::ParseFile($BuilderScript, [ref]$null, [ref]$null)
            $mergeDefinition = $builderAst.Find({ param($node)
                $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and
                    $node.Name -eq 'Merge-ComponentConfigurationMappings'
            }, $true)
            if ($null -eq $mergeDefinition) {
                throw 'Merge-ComponentConfigurationMappings was not found in build-repository-objects.ps1.'
            }
            . ([scriptblock]::Create($mergeDefinition.Extent.Text))

            $manifestMapping = 'Config\appsettings.json=' + $ManifestFile
            $callerMapping = 'config/AppSettings.json=' + $CallerFile
            $merged = Merge-ComponentConfigurationMappings `
                -ComponentKey 'fake-web' `
                -ManifestMappings @($manifestMapping) `
                -CallerMappings @($callerMapping)

            & $PackageScript `
                -ModuleKey 'fake_module' `
                -AppKey 'fake_app' `
                -PackageType 'web-app' `
                -TargetName 'fake-target' `
                -Version '9.9.9' `
                -PayloadPath $PayloadPath `
                -OutputPath $MergedOutputPath `
                -ConfigurationFile $merged | Out-Null

            & $PackageScript `
                -ModuleKey 'fake_module' `
                -AppKey 'fake_app' `
                -PackageType 'web-app' `
                -TargetName 'fake-target' `
                -Version '9.9.9' `
                -PayloadPath $PayloadPath `
                -OutputPath $ConcatenatedOutputPath `
                -ConfigurationFile @($manifestMapping, $callerMapping) | Out-Null
            """;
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

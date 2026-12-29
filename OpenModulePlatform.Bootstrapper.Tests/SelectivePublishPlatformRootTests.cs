// File: OpenModulePlatform.Bootstrapper.Tests/SelectivePublishPlatformRootTests.cs
namespace OpenModulePlatform.Bootstrapper.Tests;

/// <summary>
/// The Bootstrapper selective dotnet publish must mirror
/// scripts/omp/build-repository-objects.ps1: pass
/// -p:OpenModulePlatformRoot=&lt;canonical platform root&gt; for a component whose
/// source root is not the platform itself, and omit it for the platform
/// self-build.
/// </summary>
public sealed class SelectivePublishPlatformRootTests : IDisposable
{
    private readonly string _root = Path.Join(
        Path.GetTempPath(),
        "omp-selective-platform-root-tests-" + Guid.NewGuid().ToString("N"));
    private readonly string? _savedOmpPlatformRoot =
        Environment.GetEnvironmentVariable(SelectivePublishPlatformRoot.OmpPlatformRootEnvironmentVariable);
    private readonly string? _savedLegacyPlatformRoot =
        Environment.GetEnvironmentVariable(SelectivePublishPlatformRoot.LegacyPlatformRootEnvironmentVariable);

    public SelectivePublishPlatformRootTests()
    {
        Directory.CreateDirectory(_root);
        Environment.SetEnvironmentVariable(SelectivePublishPlatformRoot.OmpPlatformRootEnvironmentVariable, null);
        Environment.SetEnvironmentVariable(SelectivePublishPlatformRoot.LegacyPlatformRootEnvironmentVariable, null);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(
            SelectivePublishPlatformRoot.OmpPlatformRootEnvironmentVariable, _savedOmpPlatformRoot);
        Environment.SetEnvironmentVariable(
            SelectivePublishPlatformRoot.LegacyPlatformRootEnvironmentVariable, _savedLegacyPlatformRoot);
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch
        {
            // Best effort; the temp folder is unique per test class instance.
        }
    }

    private string CreatePlatformRoot(string name)
    {
        var directory = Path.Join(_root, name);
        Directory.CreateDirectory(Path.Join(directory, "scripts", "deployment"));
        File.WriteAllText(
            Path.Join(directory, "scripts", "deployment", "new-omp-artifact-package.ps1"),
            "# platform marker");
        return directory;
    }

    private string CreateConsumerRoot(string name)
    {
        var directory = Path.Join(_root, name);
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static Program.ManifestComponent Component(string sourceRoot) => new(
        sourceRoot,
        "consumer",
        "test-component",
        "test_module",
        "test_app",
        "service",
        "test",
        "0.3.999",
        "test/{version}",
        "Test/Test.csproj",
        "payload/test.zip",
        "0.0.0",
        "0.0.0");

    private static string[] PublishArguments(string source, string developerRoot) =>
        SelectivePublishPlatformRoot.BuildDeterministicDotNetPublishArguments(
            Component(source), Path.Join(source, "Test.csproj"), Path.Join(source, "publish"), developerRoot);

    private static void AssertPlatformArgument(string expected, string[] arguments)
    {
        const string prefix = "-p:OpenModulePlatformRoot=";
        var argument = Assert.Single(arguments, value => value.StartsWith(prefix, StringComparison.Ordinal));
        Assert.Equal(SelectivePublishPlatformRoot.CanonicalizeDirectoryPath(expected), argument[prefix.Length..]);
    }

    [Theory]
    [InlineData("OMP_PLATFORM_ROOT")]
    [InlineData("OpenModulePlatformRoot")]
    public void Publish_EnvironmentWinsOverSiblingAndDeveloperRoot(string variable)
    {
        var feature = CreatePlatformRoot("Feature");
        var source = CreateConsumerRoot("Source");
        CreatePlatformRoot("OpenModulePlatform");
        Environment.SetEnvironmentVariable(variable, feature);

        AssertPlatformArgument(feature, PublishArguments(source, CreatePlatformRoot("Developer")));
    }

    [Fact]
    public void Publish_SelfSuppressesEnvironmentSiblingAndDeveloperRoot()
    {
        Environment.SetEnvironmentVariable("OMP_PLATFORM_ROOT", CreatePlatformRoot("Feature"));
        var source = CreatePlatformRoot("Source");
        CreatePlatformRoot("OpenModulePlatform");
        var arguments = PublishArguments(source, CreatePlatformRoot("Developer"));

        Assert.DoesNotContain(arguments, value => value.StartsWith("-p:OpenModulePlatformRoot=", StringComparison.Ordinal));
    }

    [Fact]
    public void Publish_SiblingWinsOverDeveloperRoot()
    {
        var sibling = CreatePlatformRoot("OpenModulePlatform");
        AssertPlatformArgument(sibling, PublishArguments(CreateConsumerRoot("Consumer"), CreatePlatformRoot("Developer")));
    }

    [Fact]
    public void Publish_UsesDeveloperRootAsLastFallback()
    {
        var developer = CreatePlatformRoot("Developer");
        AssertPlatformArgument(developer, PublishArguments(CreateConsumerRoot("Consumer"), developer));
    }

    [Fact]
    public void Publish_AnchorsRelativeEnvironmentAtComponentRoot()
    {
        var source = CreateConsumerRoot("Consumer");
        var feature = CreatePlatformRoot(Path.Join("Consumer", "Feature"));
        Environment.SetEnvironmentVariable("OMP_PLATFORM_ROOT", "Feature");

        AssertPlatformArgument(feature, PublishArguments(source, CreatePlatformRoot("Developer")));
    }

    // xUnit v2 needs the skip reason at discovery time.
    private sealed class JunctionFactAttribute : FactAttribute
    {
        public JunctionFactAttribute()
        {
            var probe = Directory.CreateTempSubdirectory("omp-junction-");
            try
            {
                probe.CreateSubdirectory("Target");
                if (CreateJunction(probe.FullName))
                {
                    Directory.Delete(Path.Join(probe.FullName, "Alias"));
                }
                else
                {
                    Skip = "The OS refused directory junction creation.";
                }
            }
            finally
            {
                probe.Delete(recursive: true);
            }
        }
    }

    private static bool CreateJunction(string root, string target = "Target")
    {
        var start = new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/d /c mklink /J Alias {target}")
        {
            WorkingDirectory = root,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using var process = System.Diagnostics.Process.Start(start)!;
        if (!process.WaitForExit(10_000))
        {
            process.Kill(entireProcessTree: true);
            process.WaitForExit(10_000);
            return false;
        }

        return process.ExitCode == 0;
    }

    [JunctionFact]
    public void Publish_AnchorsRelativeEnvironmentAtTheConsumerPathAsGiven()
    {
        // The link and the folder it points at each have a platform checkout beside them.
        CreateConsumerRoot(Path.Join("real", "Consumer"));
        var besideLink = CreatePlatformRoot("Platform");
        CreatePlatformRoot(Path.Join("real", "Platform"));
        Environment.SetEnvironmentVariable("OMP_PLATFORM_ROOT", @"..\Platform");
        var alias = Path.Join(_root, "Alias");
        Assert.True(CreateJunction(_root, @"real\Consumer"));
        try
        {
            AssertPlatformArgument(besideLink, PublishArguments(alias, CreatePlatformRoot("Developer")));
        }
        finally
        {
            Directory.Delete(alias);
        }
    }

    [JunctionFact]
    public void Publish_ResolvesParentJunctionForSelfAndConsumer()
    {
        var platform = CreatePlatformRoot(Path.Join("Target", "Platform"));
        var alias = Path.Join(_root, "Alias");
        Assert.True(CreateJunction(_root));
        try
        {
            var linked = Path.Join(alias, "Platform");
            Assert.True(File.Exists(Path.Join(linked, "scripts", "deployment", "new-omp-artifact-package.ps1")));
            Environment.SetEnvironmentVariable("OMP_PLATFORM_ROOT", linked);
            Assert.Null(SelectivePublishPlatformRoot.ResolvePublishPlatformRoot(platform));
            AssertPlatformArgument(platform, PublishArguments(CreateConsumerRoot("Consumer"), linked));
        }
        finally
        {
            Directory.Delete(alias);
        }
    }

    [Fact]
    public void ConsumerBuild_ResolvesCanonicalPlatformRootAndEmitsTheArgument()
    {
        var platformRoot = CreatePlatformRoot("OpenModulePlatform");
        var consumerRoot = CreateConsumerRoot("Consumer");

        var resolved = SelectivePublishPlatformRoot.ResolvePublishPlatformRoot(consumerRoot, platformRoot);

        Assert.Equal(SelectivePublishPlatformRoot.CanonicalizeDirectoryPath(platformRoot), resolved);
        var arguments = SelectivePublishPlatformRoot.BuildDeterministicDotNetPublishArguments(
            Component(consumerRoot),
            Path.Join(consumerRoot, "Test.csproj"),
            Path.Join(consumerRoot, "publish"),
            resolved);
        Assert.Contains($"-p:OpenModulePlatformRoot={resolved}", arguments);
        Assert.Contains(arguments, argument => argument.StartsWith("-p:PathMap=", StringComparison.Ordinal));
    }

    [Fact]
    public void PlatformSelfBuild_OmitsTheArgument()
    {
        var platformRoot = CreatePlatformRoot("OpenModulePlatform");

        Assert.Null(SelectivePublishPlatformRoot.ResolvePublishPlatformRoot(platformRoot, platformRoot));
        Assert.Null(SelectivePublishPlatformRoot.ResolvePublishPlatformRoot(platformRoot));

        var arguments = SelectivePublishPlatformRoot.BuildDeterministicDotNetPublishArguments(
            Component(platformRoot),
            Path.Join(platformRoot, "Test.csproj"),
            Path.Join(platformRoot, "publish"), developerSourceRoot: null);
        Assert.DoesNotContain(arguments, argument => argument.Contains("OpenModulePlatformRoot=", StringComparison.Ordinal));
    }

    [Fact]
    public void PlatformSelfBuild_OmitsTheArgumentForEquivalentSpellings()
    {
        var platformRoot = CreatePlatformRoot("OpenModulePlatform");

        Assert.Null(SelectivePublishPlatformRoot.ResolvePublishPlatformRoot(
            platformRoot + Path.DirectorySeparatorChar, platformRoot));
        Assert.Null(SelectivePublishPlatformRoot.ResolvePublishPlatformRoot(
            platformRoot.ToUpperInvariant(), platformRoot));
        Assert.Null(SelectivePublishPlatformRoot.ResolvePublishPlatformRoot(
            platformRoot.ToLowerInvariant(), platformRoot.ToUpperInvariant()));
    }

    [Fact]
    public void DifferentEnvironmentRoots_AreRefused()
    {
        var consumerRoot = CreateConsumerRoot("Consumer");
        Environment.SetEnvironmentVariable("OMP_PLATFORM_ROOT", CreatePlatformRoot("FirstPlatform"));
        Environment.SetEnvironmentVariable("OpenModulePlatformRoot", CreatePlatformRoot("SecondPlatform"));

        var error = Assert.Throws<InvalidOperationException>(
            () => SelectivePublishPlatformRoot.ResolvePublishPlatformRoot(consumerRoot));

        Assert.Contains("OMP_PLATFORM_ROOT", error.Message, StringComparison.Ordinal);
        Assert.Contains("OpenModulePlatformRoot", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void EnvironmentRootsWithTheSameCheckout_AreAccepted()
    {
        var platformRoot = CreatePlatformRoot("Platform");
        Environment.SetEnvironmentVariable("OMP_PLATFORM_ROOT", platformRoot);
        Environment.SetEnvironmentVariable("OpenModulePlatformRoot", platformRoot.ToUpperInvariant() + "\\");

        Assert.Equal(
            SelectivePublishPlatformRoot.CanonicalizeDirectoryPath(platformRoot),
            SelectivePublishPlatformRoot.ResolvePublishPlatformRoot(CreateConsumerRoot("Consumer")));
    }

    [Theory]
    [InlineData("OMP_PLATFORM_ROOT")]
    [InlineData("OpenModulePlatformRoot")]
    public void NamedRootWithoutMarkerFile_IsRefusedInsteadOfSkipped(string variable)
    {
        CreatePlatformRoot("OpenModulePlatform");
        var consumerRoot = CreateConsumerRoot("Consumer");
        Environment.SetEnvironmentVariable(variable, CreateConsumerRoot("Empty"));

        var error = Assert.Throws<InvalidOperationException>(
            () => SelectivePublishPlatformRoot.ResolvePublishPlatformRoot(consumerRoot));

        Assert.Contains(variable, error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("C:Feature")]
    [InlineData("\\Feature")]
    [InlineData("/Feature")]
    public void DriveOrRootRelativeNamedRoot_IsRefused(string value)
    {
        // The anchored spelling is a real checkout, so only the refusal explains the error.
        var consumerRoot = CreateConsumerRoot("Consumer");
        CreatePlatformRoot(Path.Join("Consumer", "Feature"));
        Environment.SetEnvironmentVariable("OMP_PLATFORM_ROOT", value);

        var error = Assert.Throws<InvalidOperationException>(
            () => SelectivePublishPlatformRoot.ResolvePublishPlatformRoot(consumerRoot));

        Assert.Contains("root-relative", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void NoPlatformCheckout_IsRefused()
    {
        var consumerRoot = CreateConsumerRoot("Consumer");

        Assert.Throws<InvalidOperationException>(
            () => SelectivePublishPlatformRoot.ResolvePublishPlatformRoot(consumerRoot, CreateConsumerRoot("Developer")));
    }

    [Fact]
    public void UnresolvableFinalPath_IsRefusedInsteadOfUnresolved()
    {
        var platformRoot = CreatePlatformRoot("Platform");

        Assert.Throws<IOException>(
            () => SelectivePublishPlatformRoot.CanonicalizeDirectoryPath(platformRoot, static _ => null));
    }
}

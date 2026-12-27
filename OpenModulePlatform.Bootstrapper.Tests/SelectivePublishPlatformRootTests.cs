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
        Assert.Null(SelectivePublishPlatformRoot.ResolvePublishPlatformRoot(platformRoot, configuredPlatformRoot: null));

        var arguments = SelectivePublishPlatformRoot.BuildDeterministicDotNetPublishArguments(
            Component(platformRoot),
            Path.Join(platformRoot, "Test.csproj"),
            Path.Join(platformRoot, "publish"));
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
    public void OmpPlatformRootEnvironmentVariable_WinsOverLegacyVariable()
    {
        var first = CreatePlatformRoot("FirstPlatform");
        var second = CreatePlatformRoot("SecondPlatform");
        var consumerRoot = CreateConsumerRoot("Consumer");
        Environment.SetEnvironmentVariable(SelectivePublishPlatformRoot.OmpPlatformRootEnvironmentVariable, first);
        Environment.SetEnvironmentVariable(SelectivePublishPlatformRoot.LegacyPlatformRootEnvironmentVariable, second);

        var resolved = SelectivePublishPlatformRoot.ResolvePublishPlatformRoot(consumerRoot, configuredPlatformRoot: null);

        Assert.Equal(SelectivePublishPlatformRoot.CanonicalizeDirectoryPath(first), resolved);
    }

    [Fact]
    public void CandidateWithoutMarkerFile_IsSkipped()
    {
        var emptyDirectory = CreateConsumerRoot("Empty");
        var platformRoot = CreatePlatformRoot("OpenModulePlatform");
        var consumerRoot = CreateConsumerRoot("Consumer");
        Environment.SetEnvironmentVariable(SelectivePublishPlatformRoot.OmpPlatformRootEnvironmentVariable, platformRoot);

        var resolved = SelectivePublishPlatformRoot.ResolvePublishPlatformRoot(consumerRoot, emptyDirectory);

        Assert.Equal(SelectivePublishPlatformRoot.CanonicalizeDirectoryPath(platformRoot), resolved);
    }

    [Fact]
    public void NoPlatformCandidate_ResolvesToNull()
    {
        var consumerRoot = CreateConsumerRoot("Consumer");

        Assert.Null(SelectivePublishPlatformRoot.ResolvePublishPlatformRoot(consumerRoot, configuredPlatformRoot: null));
    }
}

using OpenModulePlatform.HostAgent.Runtime.Services;

namespace OpenModulePlatform.HostAgent.Runtime.Tests.Services;

/// <summary>
/// Tests for the recycle precondition: a complete 10.x version of BOTH
/// Microsoft.NETCore.App and Microsoft.AspNetCore.App must exist under the
/// dotnet root's shared directory. Every framework directory is synthetic and
/// lives under a temp folder; no real .NET install is inspected.
/// </summary>
public sealed class DotNetSharedFrameworkInspectorTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("omp-dotnet-root-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (Exception)
        {
            // Best-effort cleanup of the test-owned temp folder.
        }
    }

    [Fact]
    public void CompleteDotNet10Pair_IsAvailable()
    {
        RuntimeIntegrityTestSupport.CreateFrameworkDirectory(_root, "Microsoft.NETCore.App", "10.0.1");
        RuntimeIntegrityTestSupport.CreateFrameworkDirectory(_root, "Microsoft.AspNetCore.App", "10.0.1");

        var availability = new DotNetSharedFrameworkInspector(_root).Inspect();

        Assert.True(availability.HasCompleteDotNet10Framework);
        Assert.Equal("10.0.1", availability.NetCoreAppVersion);
        Assert.Equal("10.0.1", availability.AspNetCoreAppVersion);
    }

    [Fact]
    public void MissingAspNetCoreFramework_IsNotAvailable()
    {
        RuntimeIntegrityTestSupport.CreateFrameworkDirectory(_root, "Microsoft.NETCore.App", "10.0.1");

        var availability = new DotNetSharedFrameworkInspector(_root).Inspect();

        Assert.False(availability.HasCompleteDotNet10Framework);
        Assert.Equal("10.0.1", availability.NetCoreAppVersion);
        Assert.Null(availability.AspNetCoreAppVersion);
    }

    [Fact]
    public void PartlyRemovedNetCoreFramework_IsNotAvailable()
    {
        var netCore = RuntimeIntegrityTestSupport.CreateFrameworkDirectory(_root, "Microsoft.NETCore.App", "10.0.1");
        RuntimeIntegrityTestSupport.CreateFrameworkDirectory(_root, "Microsoft.AspNetCore.App", "10.0.1");
        File.Delete(Path.Combine(netCore, "System.Runtime.dll"));

        var availability = new DotNetSharedFrameworkInspector(_root).Inspect();

        Assert.False(availability.HasCompleteDotNet10Framework);
        Assert.Null(availability.NetCoreAppVersion);
        Assert.Equal("10.0.1", availability.AspNetCoreAppVersion);
    }

    [Fact]
    public void OnlyNon10MajorVersion_IsNotAvailable()
    {
        RuntimeIntegrityTestSupport.CreateFrameworkDirectory(_root, "Microsoft.NETCore.App", "9.0.1");
        RuntimeIntegrityTestSupport.CreateFrameworkDirectory(_root, "Microsoft.AspNetCore.App", "9.0.1");

        var availability = new DotNetSharedFrameworkInspector(_root).Inspect();

        Assert.False(availability.HasCompleteDotNet10Framework);
    }

    [Fact]
    public void IncompleteNewestVersion_FallsBackToCompleteOlder10xVersion()
    {
        var broken = RuntimeIntegrityTestSupport.CreateFrameworkDirectory(_root, "Microsoft.NETCore.App", "10.0.2");
        RuntimeIntegrityTestSupport.CreateFrameworkDirectory(_root, "Microsoft.NETCore.App", "10.0.1");
        RuntimeIntegrityTestSupport.CreateFrameworkDirectory(_root, "Microsoft.AspNetCore.App", "10.0.1");
        File.Delete(Path.Combine(broken, "System.Private.CoreLib.dll"));

        var availability = new DotNetSharedFrameworkInspector(_root).Inspect();

        Assert.True(availability.HasCompleteDotNet10Framework);
        Assert.Equal("10.0.1", availability.NetCoreAppVersion);
    }

    [Fact]
    public void MissingDotNetRoot_IsNotAvailable()
    {
        var missingRoot = Path.Combine(_root, "does-not-exist");

        var availability = new DotNetSharedFrameworkInspector(missingRoot).Inspect();

        Assert.False(availability.HasCompleteDotNet10Framework);
    }
}

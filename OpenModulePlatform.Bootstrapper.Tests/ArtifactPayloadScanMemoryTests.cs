using System.IO.Compression;

namespace OpenModulePlatform.Bootstrapper.Tests;

public sealed class ArtifactPayloadScanMemoryTests : IDisposable
{
    private const int PayloadBytes = 32 * 1024 * 1024;

    private readonly string _testRoot = Path.Join(
        Path.GetTempPath(),
        "omp-bootstrapper-tests-" + Guid.NewGuid().ToString("N"));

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
    public void NestedPayloadIsScannedWithoutHoldingItInMemory()
    {
        var packagePath = CreatePackageWithLargePayload();

        var allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        var offenders = Program.FindRuntimeConfigurationEntriesInArtifactPackage(packagePath);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;

        Assert.Equal("payload/artifact.zip!appsettings.json", Assert.Single(offenders));
        Assert.True(allocated < PayloadBytes / 4, $"The scan allocated {allocated} bytes.");
    }

    private string CreatePackageWithLargePayload()
    {
        Directory.CreateDirectory(_testRoot);
        var payloadPath = Path.Join(_testRoot, "artifact.zip");
        using (var payload = ZipFile.Open(payloadPath, ZipArchiveMode.Create))
        {
            using (var content = payload.CreateEntry("bin/app.dll", CompressionLevel.NoCompression).Open())
            {
                var block = new byte[1024 * 1024];
                for (var written = 0; written < PayloadBytes; written += block.Length)
                {
                    content.Write(block);
                }
            }

            using var configuration = payload.CreateEntry("appsettings.json").Open();
            configuration.Write("{}"u8);
        }

        var packagePath = Path.Join(_testRoot, "package.zip");
        using var package = ZipFile.Open(packagePath, ZipArchiveMode.Create);
        package.CreateEntryFromFile(payloadPath, "payload/artifact.zip", CompressionLevel.NoCompression);
        return packagePath;
    }
}

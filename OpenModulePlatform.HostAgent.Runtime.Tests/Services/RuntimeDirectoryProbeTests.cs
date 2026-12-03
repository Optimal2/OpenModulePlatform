using OpenModulePlatform.HostAgent.Runtime.Services;

namespace OpenModulePlatform.HostAgent.Runtime.Tests.Services;

public sealed class RuntimeDirectoryProbeTests
{
    [Fact]
    public void ProbeDetectsBothMissingCoreLibraryAndMissingDirectory()
    {
        var directory = Directory.CreateTempSubdirectory();
        var coreLibraryPath = Path.Join(directory.FullName, "System.Private.CoreLib.dll");
        try
        {
            var probe = new RuntimeDirectoryProbe(coreLibraryPath);

            File.WriteAllText(coreLibraryPath, "");
            Assert.Null(probe.GetMissingDirectory());

            File.Delete(coreLibraryPath);
            Assert.Equal(directory.FullName, probe.GetMissingDirectory());

            directory.Delete();
            Assert.Equal(directory.FullName, probe.GetMissingDirectory());
        }
        finally
        {
            if (directory.Exists)
            {
                File.Delete(coreLibraryPath);
                directory.Delete();
            }
        }
    }
}

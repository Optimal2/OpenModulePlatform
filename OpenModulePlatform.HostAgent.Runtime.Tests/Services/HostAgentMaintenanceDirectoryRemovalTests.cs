using Microsoft.Extensions.Logging.Abstractions;
using OpenModulePlatform.HostAgent.Runtime.Services;

namespace OpenModulePlatform.HostAgent.Runtime.Tests.Services;

public sealed class HostAgentMaintenanceDirectoryRemovalTests
{
    private const string UnreadableServiceName = "OMP.HostAgent.Unreadable";
    private static readonly string CandidateDirectory = Path.GetFullPath(@"C:\Services\HostAgent-Candidate");

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void UnreadableServiceExecutableRefusesDirectoryRemoval(string? executablePath)
    {
        var services = new[]
        {
            new HostAgentJobProcessor.HostAgentServiceCandidate(UnreadableServiceName, "STOPPED", executablePath),
            new HostAgentJobProcessor.HostAgentServiceCandidate(
                "OMP.HostAgent.Current",
                "RUNNING",
                @"C:\Services\HostAgent-Current\OpenModulePlatform.HostAgent.WindowsService.exe")
        };

        var refusal = HostAgentJobProcessor.GetHostAgentDirectoryRemovalRefusal(
            CandidateDirectory,
            services,
            NullLogger<HostAgentJobProcessor>.Instance);

        Assert.NotNull(refusal);
        Assert.Contains(UnreadableServiceName, refusal, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void UnreadableHostAgentServiceDoesNotBlockOtherDirectoryRemoval()
    {
        var services = new[]
        {
            new HostAgentJobProcessor.HostAgentServiceCandidate(UnreadableServiceName, "STOPPED", null)
        };

        var refusal = HostAgentJobProcessor.GetHostAgentDirectoryRemovalRefusal(
            Path.GetFullPath(@"C:\Services\ServiceApp-Candidate"),
            services,
            NullLogger<HostAgentJobProcessor>.Instance);

        Assert.Null(refusal);
    }

    [Fact]
    public void ReadableUnrelatedServiceExecutablesAllowDirectoryRemoval()
    {
        var services = new[]
        {
            new HostAgentJobProcessor.HostAgentServiceCandidate(
                "OMP.HostAgent.Current",
                "RUNNING",
                @"C:\Services\HostAgent-Current\OpenModulePlatform.HostAgent.WindowsService.exe")
        };

        var refusal = HostAgentJobProcessor.GetHostAgentDirectoryRemovalRefusal(
            CandidateDirectory,
            services,
            NullLogger<HostAgentJobProcessor>.Instance);

        Assert.Null(refusal);
    }

    [Fact]
    public void ReadableReferencingServiceStillProtectsItsDirectory()
    {
        const string serviceName = "OMP.HostAgent.Current";
        var services = new[]
        {
            new HostAgentJobProcessor.HostAgentServiceCandidate(
                serviceName,
                "STOPPED",
                Path.Join(CandidateDirectory, HostAgentServiceNames.HostAgentWindowsServiceExecutableName))
        };

        var refusal = HostAgentJobProcessor.GetHostAgentDirectoryRemovalRefusal(
            CandidateDirectory,
            services,
            NullLogger<HostAgentJobProcessor>.Instance);

        Assert.NotNull(refusal);
        Assert.Contains(serviceName, refusal, StringComparison.OrdinalIgnoreCase);
    }
}

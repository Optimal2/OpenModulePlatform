namespace OpenModulePlatform.Bootstrapper.Tests;

/// <summary>
/// The signing script runs in Windows PowerShell 5.1, which must not inherit the
/// module path of a PowerShell 7 launcher. The normal execution policy still applies.
/// </summary>
public sealed class ReleaseSigningProcessTests
{
    [Fact]
    public void SigningProcess_UsesTheWindowsPowerShellModulePath()
    {
        var info = ReleaseComponentSigning.CreateStartInfo(["-NoProfile", "-File", "sign-artifacts.ps1"]);

        var expected = InstallationEngine.BuildWindowsPowerShellModulePath();
        Assert.False(string.IsNullOrWhiteSpace(expected));
        Assert.Equal(expected, info.Environment["PSModulePath"]);
    }

    [Fact]
    public void SigningProcess_PassesArgumentsWithoutAnExecutionPolicyOverride()
    {
        string[] arguments = ["-NoProfile", "-NonInteractive", "-File", "sign-artifacts.ps1", "-Mode", "Sign"];

        var info = ReleaseComponentSigning.CreateStartInfo(arguments);

        Assert.Equal(arguments, info.ArgumentList);
        Assert.EndsWith("powershell.exe", info.FileName, StringComparison.OrdinalIgnoreCase);
        Assert.False(info.UseShellExecute);
        Assert.True(info.CreateNoWindow);
    }
}

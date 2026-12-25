namespace OpenModulePlatform.HostAgent.Runtime.Tests.Services;

/// <summary>
/// The guards have their own tests. These hold the callers to them. They read the source,
/// because a run without the guard would delete a real service on the test machine.
/// </summary>
public sealed class HostAgentGuardWiringTests
{
    [Fact]
    public void ServiceCleanup_ChecksTheDeletionScopeBeforeItDeletes()
    {
        var method = ReadMethod("HostAgentJobProcessor.cs", "CleanupWindowsServiceFindingAsync(");

        var guard = method.IndexOf("EvaluateServiceDeletionScope(", StringComparison.Ordinal);
        var refusal = method.IndexOf("if (refusalReason is not null)", StringComparison.Ordinal);
        var delete = method.IndexOf("WindowsServiceQuery.Run(\"delete\"", StringComparison.Ordinal);
        Assert.True(guard >= 0 && guard < refusal && refusal < delete, "The deletion scope must be checked before the service is deleted.");
    }

    [Fact]
    public void TakeoverSettings_AreWrittenWithoutReplacedPasswords()
    {
        var method = ReadMethod("HostAgentSelfUpgradeService.cs", "void WriteTakeoverSettings(");

        Assert.Contains("ScrubReplacedServiceAppPasswords(hostAgent, settings);", method, StringComparison.Ordinal);
        Assert.Contains("ScrubPlainTextIisOverridePasswords(hostAgent);", method, StringComparison.Ordinal);
    }

    private static string ReadMethod(string fileName, string signature)
    {
        var source = File.ReadAllText(Path.Join(
            OmpRepositoryFiles.FindRepositoryRoot(),
            "OpenModulePlatform.HostAgent.Runtime", "Services", fileName)).ReplaceLineEndings("\n");
        var declaration = source
            .Split('\n')
            .Single(line => line.StartsWith("    private ", StringComparison.Ordinal) && line.Contains(signature, StringComparison.Ordinal));
        var start = source.IndexOf(declaration, StringComparison.Ordinal);
        var end = source.IndexOf("\n    }\n", start, StringComparison.Ordinal);
        return source[start..end];
    }
}

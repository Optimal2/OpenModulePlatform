using OpenModulePlatform.TestSupport;

namespace OpenModulePlatform.Portal.Tests.Services;

/// <summary>
/// No test project references the example service app, so this reads its source: a
/// configuration that is not valid JSON must leave the service idle, because an exception
/// that escapes the worker loop stops the whole service host.
/// </summary>
public sealed class ExampleServiceAppConfigFailureGuardTests
{
    [Fact]
    public void WorkerLoop_TreatsInvalidConfigJsonAsInactive()
    {
        var source = OmpRepositoryFiles.ReadRepositoryTextFile(
            "examples", "ServiceAppModule", "ServiceApp", "Services", "ExampleServiceAppModuleWorkerEngine.cs");

        var refresh = source.IndexOf("_configService.RefreshAsync(", StringComparison.Ordinal);
        Assert.True(refresh >= 0, "The worker loop no longer refreshes its configuration.");

        var handler = source.IndexOf("catch (JsonException", refresh, StringComparison.Ordinal);
        Assert.True(handler >= 0, "Invalid ConfigJson is not handled where the configuration is refreshed.");

        var inactive = source.IndexOf("\"config_invalid\"", handler, StringComparison.Ordinal);
        var assignment = source.IndexOf("_config = refresh.Config", handler, StringComparison.Ordinal);
        Assert.True(
            inactive >= 0 && assignment > inactive,
            "Invalid ConfigJson must produce an inactive refresh result before the loop applies it.");
    }
}

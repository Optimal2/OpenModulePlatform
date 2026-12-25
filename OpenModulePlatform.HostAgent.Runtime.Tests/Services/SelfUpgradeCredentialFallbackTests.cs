using System.Text.Json.Nodes;
using OpenModulePlatform.HostAgent.Runtime.Models;
using OpenModulePlatform.HostAgent.Runtime.Services;

namespace OpenModulePlatform.HostAgent.Runtime.Tests.Services;

/// <summary>
/// The password and credential key of the self-upgrade account apply to service apps only
/// when they run under that same account.
/// </summary>
public sealed class SelfUpgradeCredentialFallbackTests : IDisposable
{
    private const string SelfUpgradeAccount = @"EXAMPLE\svc-omp";
    private const string OtherAccount = @"OTHER\svc-app";
    private const string Password = "synthetic-value";

    private readonly ServiceAppDeploymentServiceTests _fixture = new();

    public void Dispose() => _fixture.Dispose();

    [WindowsTheory]
    [InlineData("")]
    [InlineData(@"example\SVC-OMP")]
    [InlineData("svc-omp@example.test")]
    public async Task SameAccount_UsesTheSelfUpgradePassword(string serviceAppUserName)
    {
        var (service, repository, control, deployment, _) = CreateScenario(serviceAppUserName);

        await service.DeployDesiredServiceAppsAsync(deployment.HostKey, CancellationToken.None);

        Assert.Single(control.StartAccountChanges);
        var result = repository.PublishedServiceAppResults.Last().Result;
        Assert.Equal(HostDeploymentStatuses.Succeeded, result.State);
        Assert.Equal(HostAppIdentityCheckStatuses.Compliant, result.IdentityCheckStatus);
    }

    [WindowsFact]
    public async Task OtherAccount_DoesNotUseTheSelfUpgradePassword()
    {
        var (service, repository, control, deployment, _) = CreateScenario(OtherAccount);

        await service.DeployDesiredServiceAppsAsync(deployment.HostKey, CancellationToken.None);

        Assert.Empty(control.StartAccountChanges);
        var result = repository.PublishedServiceAppResults.Last().Result;
        Assert.Equal(HostDeploymentStatuses.Succeeded, result.State);
        Assert.Equal(HostAppIdentityCheckStatuses.ManualActionRequired, result.IdentityCheckStatus);
        Assert.Contains("no stored password", result.DiagnosticWarningMessage, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("", 2)]
    [InlineData("svc-omp@example.test", 2)]
    [InlineData(OtherAccount, 1)]
    public void RequiredCredentialKeys_IncludeTheFallbackOnlyForTheSameAccount(string serviceAppUserName, int expectedCount)
    {
        const string credentialKey = "hostagent:self-upgrade";
        var settings = new HostAgentSettings
        {
            DeployWebApps = false,
            DeployServiceApps = true,
            ServiceAppUserName = serviceAppUserName
        };
        settings.SelfUpgrade.ServiceAccountName = SelfUpgradeAccount;
        settings.SelfUpgrade.ServiceAccountPasswordCredentialKey = credentialKey;

        // The self-upgrade account always needs its own key; the second one is the fallback.
        var keys = HostAgentSelfUpgradeService.GetRequiredCredentialKeys(settings).ToArray();

        Assert.Equal(expectedCount, keys.Length);
        Assert.All(keys, key => Assert.Equal(credentialKey, key));
    }

    [Theory]
    [InlineData(SelfUpgradeAccount, false)]
    [InlineData(OtherAccount, true)]
    public void Takeover_KeepsThePasswordOfAnotherAccountWithoutItsOwnKey(string serviceAppUserName, bool expectedKept)
    {
        var settings = new HostAgentSettings { ServiceAppUserName = serviceAppUserName, ServiceAppPassword = Password };
        settings.SelfUpgrade.ServiceAccountName = SelfUpgradeAccount;
        settings.SelfUpgrade.ServiceAccountPasswordCredentialKey = "hostagent:self-upgrade";
        var hostAgent = new JsonObject { ["ServiceAppPassword"] = Password };

        HostAgentSelfUpgradeService.ScrubReplacedServiceAppPasswords(hostAgent, settings);

        Assert.Equal(expectedKept, hostAgent.ContainsKey("ServiceAppPassword"));
    }

    private (ServiceAppDeploymentService Service, FakeOmpHostArtifactRepository Repository, ServiceAppDeploymentServiceTests.FakeWindowsServiceControl Control, ServiceAppDeploymentDescriptor Deployment, string TargetPath) CreateScenario(
        string serviceAppUserName)
    {
        var scenario = _fixture.CreateScenario(configure: settings =>
        {
            settings.ServiceAppUserName = serviceAppUserName;
            settings.SelfUpgrade.ServiceAccountName = SelfUpgradeAccount;
            settings.SelfUpgrade.ServiceAccountPassword = Password;
            settings.CredentialStore.AutomationMode = HostAgentCredentialAutomationModes.Full;
        });
        var serviceName = scenario.Deployment.DeployedRuntimeName!;
        scenario.Control.SetState(serviceName, "RUNNING");
        scenario.Control.SetStartName(serviceName, @"NT AUTHORITY\NetworkService");
        return scenario;
    }
}

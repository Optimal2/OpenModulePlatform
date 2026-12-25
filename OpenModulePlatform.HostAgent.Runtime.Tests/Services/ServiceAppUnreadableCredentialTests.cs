using System.Text.Json;
using OpenModulePlatform.HostAgent.Runtime.Models;

namespace OpenModulePlatform.HostAgent.Runtime.Tests.Services;

public sealed class ServiceAppUnreadableCredentialTests : IDisposable
{
    private readonly string _root = ArtifactImportTestScratch.Create("omp-serviceapp-credential-");
    private readonly ServiceAppDeploymentServiceTests _fixture = new();

    public void Dispose()
    {
        _fixture.Dispose();
        ArtifactImportTestScratch.Delete(_root);
    }

    [WindowsTheory]
    [InlineData("not base64")]
    [InlineData("AQIDBA==")]
    public async Task UnreadableCredential_FailsOnlyTheDeployment(string encryptedPassword)
    {
        const string credentialKey = "service-app:test";
        var document = new HostAgentCredentialStoreDocument();
        document.Credentials[credentialKey] = new HostAgentStoredCredentialEntry
        {
            UserName = "test-user",
            EncryptedPassword = encryptedPassword,
            ProtectionProvider = "WindowsDpapi",
            ProtectionScope = HostAgentCredentialProtectionScopes.CurrentUser
        };
        var storePath = Path.Join(_root, "credentials.json");
        await File.WriteAllTextAsync(storePath, JsonSerializer.Serialize(document));
        var (service, repository, control, deployment, _) = _fixture.CreateScenario(configure: settings =>
        {
            settings.ServiceAppPasswordCredentialKey = credentialKey;
            settings.CredentialStore = new HostAgentCredentialStoreSettings
            {
                AutomationMode = HostAgentCredentialAutomationModes.Full,
                FilePath = storePath,
                ProtectionScope = HostAgentCredentialProtectionScopes.CurrentUser
            };
        });
        control.SetState(deployment.DeployedRuntimeName!, "RUNNING");

        await service.DeployDesiredServiceAppsAsync(deployment.HostKey, CancellationToken.None);

        var result = Assert.Single(repository.PublishedServiceAppResults).Result;
        Assert.Equal(HostDeploymentStatuses.Failed, result.State);
        Assert.Contains(credentialKey, result.ErrorMessage, StringComparison.Ordinal);
        Assert.DoesNotContain(encryptedPassword, result.ErrorMessage, StringComparison.Ordinal);
        Assert.Empty(control.StopAttempts);
    }
}

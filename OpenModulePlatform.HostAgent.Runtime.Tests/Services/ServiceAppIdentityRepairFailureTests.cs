using Microsoft.Extensions.Logging.Abstractions;
using OpenModulePlatform.HostAgent.Runtime.Models;
using OpenModulePlatform.HostAgent.Runtime.Services;

namespace OpenModulePlatform.HostAgent.Runtime.Tests.Services;

/// <summary>
/// A logon account that cannot be applied must not take a working service down.
/// </summary>
public sealed class ServiceAppIdentityRepairFailureTests : IDisposable
{
    private const string ServiceName = "TestService";
    private const string CurrentAccount = @"NT AUTHORITY\NetworkService";

    private readonly ServiceAppDeploymentServiceTests _fixture = new();

    public void Dispose() => _fixture.Dispose();

    [WindowsFact]
    public async Task MissingPassword_OnConvergedService_KeepsItRunningAndReportsManualAction()
    {
        var (service, repository, control, deployment, _) = _fixture.CreateScenario(
            configure: ConfigureAccountWithoutPassword);
        repository.EnabledHostCount = 2;
        control.SetState(ServiceName, "RUNNING");
        control.SetStartName(ServiceName, CurrentAccount);

        await service.DeployDesiredServiceAppsAsync(deployment.HostKey, CancellationToken.None);

        Assert.Empty(control.StopAttempts);
        Assert.Empty(control.StartAccountChanges);
        Assert.True(control.IsServiceRunning(ServiceName));
        Assert.Equal(0, repository.AppLeaseCalls);
        AssertSucceededWithManualAction(repository, "no stored password");
    }

    [WindowsFact]
    public async Task RejectedAccountChange_OnConvergedService_KeepsItRunningEveryCycle()
    {
        HostAgentSettings? settings = null;
        var (_, repository, control, deployment, _) = _fixture.CreateScenario(configure: value =>
        {
            settings = value;
            value.ServiceAppUserName = @"NT AUTHORITY\LocalService";
            value.CredentialStore.AutomationMode = HostAgentCredentialAutomationModes.Full;
        });
        control.SetState(ServiceName, "RUNNING");
        control.SetStartName(ServiceName, CurrentAccount);
        var optionsMonitor = new FakeOptionsMonitor<HostAgentSettings> { CurrentValue = settings! };
        var service = new ServiceAppDeploymentService(
            optionsMonitor,
            repository,
            new HostAgentCredentialStoreService(optionsMonitor),
            NullLogger<ServiceAppDeploymentService>.Instance,
            new AccountRejectingServiceControl(control));

        for (var cycle = 0; cycle < 2; cycle++)
        {
            await service.DeployDesiredServiceAppsAsync(deployment.HostKey, CancellationToken.None);

            Assert.Empty(control.StopAttempts);
            Assert.True(control.IsServiceRunning(ServiceName));
            AssertSucceededWithManualAction(repository, AccountRejectingServiceControl.Message);
        }
    }

    [WindowsTheory]
    [InlineData("RUNNING")]
    [InlineData("STOPPED")]
    public async Task MissingPassword_DuringUpgrade_StartsTheServiceUnderItsCurrentAccount(string initialState)
    {
        var (service, repository, control, deployment, _) = _fixture.CreateScenario(
            contentSha256: "new",
            deployedContentSha256: "old",
            configure: ConfigureAccountWithoutPassword);
        control.SetState(ServiceName, initialState);
        control.SetStartName(ServiceName, CurrentAccount);

        await service.DeployDesiredServiceAppsAsync(deployment.HostKey, CancellationToken.None);

        Assert.Empty(control.StartAccountChanges);
        Assert.True(control.IsServiceRunning(ServiceName));
        AssertSucceededWithManualAction(repository, "no stored password");
    }

    [WindowsFact]
    public async Task MissingPassword_ForNewService_NeverStartsItAsLocalSystem()
    {
        var (service, repository, control, deployment, _) = _fixture.CreateScenario(
            configure: ConfigureAccountWithoutPassword);

        await service.DeployDesiredServiceAppsAsync(deployment.HostKey, CancellationToken.None);

        Assert.Equal("LocalSystem", control.GetServiceStartName(ServiceName));
        Assert.Empty(control.StartAttempts);
        Assert.False(control.IsServiceRunning(ServiceName));
        var result = repository.PublishedServiceAppResults[^1].Result;
        Assert.Equal(HostDeploymentStatuses.Failed, result.State);
        Assert.Contains("no stored password", result.ErrorMessage, StringComparison.Ordinal);
    }

    [WindowsTheory]
    [InlineData(@"NT AUTHORITY\NETWORK SERVICE")]
    [InlineData("NETWORK SERVICE")]
    [InlineData(@"NT AUTHORITY\NetworkService")]
    public async Task BuiltInAccount_IsAppliedOnceWithoutPassword(string configuredAccount)
    {
        var (service, repository, control, deployment, _) = _fixture.CreateScenario(configure: settings =>
        {
            settings.ServiceAppUserName = configuredAccount;
            settings.CredentialStore.AutomationMode = HostAgentCredentialAutomationModes.Full;
        });
        control.SetState(ServiceName, "RUNNING");

        await service.DeployDesiredServiceAppsAsync(deployment.HostKey, CancellationToken.None);

        Assert.Single(control.StartAccountChanges);
        Assert.True(control.IsServiceRunning(ServiceName));
        Assert.Equal(
            HostAppIdentityCheckStatuses.Compliant,
            repository.PublishedServiceAppResults[^1].Result.IdentityCheckStatus);

        // The service control manager reports the account in its own spelling.
        control.SetStartName(ServiceName, CurrentAccount);
        await service.DeployDesiredServiceAppsAsync(deployment.HostKey, CancellationToken.None);

        Assert.Single(control.StartAccountChanges);
        Assert.Single(control.StopAttempts);
        var result = repository.PublishedServiceAppResults[^1].Result;
        Assert.Equal(HostDeploymentStatuses.Succeeded, result.State);
        Assert.Equal(HostAppIdentityCheckStatuses.Compliant, result.IdentityCheckStatus);
    }

    private static void ConfigureAccountWithoutPassword(HostAgentSettings settings)
    {
        settings.ServiceAppUserName = @"EXAMPLE\svc-omp";
        settings.CredentialStore.AutomationMode = HostAgentCredentialAutomationModes.Full;
    }

    private static void AssertSucceededWithManualAction(FakeOmpHostArtifactRepository repository, string warning)
    {
        var result = repository.PublishedServiceAppResults[^1].Result;
        Assert.Equal(HostDeploymentStatuses.Succeeded, result.State);
        Assert.Equal(HostAppIdentityCheckStatuses.ManualActionRequired, result.IdentityCheckStatus);
        Assert.False(result.ClearIdentityRepairRequest);
        Assert.Contains(warning, result.DiagnosticWarningMessage, StringComparison.Ordinal);
    }

    private sealed class AccountRejectingServiceControl(IWindowsServiceControl inner) : IWindowsServiceControl
    {
        public const string Message = "Simulated rejected logon account.";

        public string? GetServiceState(string serviceName) => inner.GetServiceState(serviceName);

        public string? GetServiceExecutablePath(string serviceName) => inner.GetServiceExecutablePath(serviceName);

        public bool IsServiceRunning(string serviceName) => inner.IsServiceRunning(serviceName);

        public void StartServiceIfStopped(string serviceName, int timeoutSeconds)
            => inner.StartServiceIfStopped(serviceName, timeoutSeconds);

        public bool StopServiceIfRunning(string serviceName, int timeoutSeconds)
            => inner.StopServiceIfRunning(serviceName, timeoutSeconds);

        public void EnsureServiceConfigured(
            string serviceName,
            string executablePath,
            string displayName,
            string description)
            => inner.EnsureServiceConfigured(serviceName, executablePath, displayName, description);

        public void DeleteService(string serviceName) => inner.DeleteService(serviceName);

        public string? GetServiceStartName(string serviceName) => inner.GetServiceStartName(serviceName);

        public void ChangeServiceStartAccount(string serviceName, string startName, string? startPassword)
            => throw new InvalidOperationException(Message);
    }
}

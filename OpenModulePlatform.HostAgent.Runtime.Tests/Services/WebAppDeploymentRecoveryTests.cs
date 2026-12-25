using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using OpenModulePlatform.HostAgent.Runtime.Models;
using OpenModulePlatform.HostAgent.Runtime.Services;

namespace OpenModulePlatform.HostAgent.Runtime.Tests.Services;

/// <summary>
/// Web app deployments that are slow, interrupted or misconfigured must not leave the app
/// offline or end the HostAgent cycle.
/// </summary>
public sealed class WebAppDeploymentRecoveryTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("omp-webapp-recovery-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup of the test-owned temporary directory.
        }
    }

    [Fact]
    public async Task Readiness_IsRetriedWhileTheAppStarts()
    {
        using var app = new LoopbackApp(503, 503, 200);

        await VerifyHealthAsync(app);

        Assert.Equal(3, app.Requests);
    }

    [Fact]
    public async Task Readiness_RedirectToSignInFailsAtOnce()
    {
        using var app = new LoopbackApp(302, 200);

        await Assert.ThrowsAsync<InvalidOperationException>(() => VerifyHealthAsync(app));

        Assert.Equal(1, app.Requests);
    }

    [WindowsFact]
    public async Task UnconfirmedReadiness_IsProbedOnceMoreBeforeTheAppIsRedeployed()
    {
        var healthChecks = 0;
        var descriptor = CreateDescriptor();
        var (service, repository) = CreateService(CreateSettings(), (_, _, _, _) =>
            ++healthChecks < 3
                ? throw new InvalidOperationException("Still starting")
                : Task.CompletedTask);
        repository.EnabledHostCount = 2;
        repository.DesiredWebAppDeployments.Add(descriptor);

        await service.DeployDesiredWebAppsAsync(descriptor.HostKey, CancellationToken.None);
        // The mirror deletes files the artifact does not ship, so this shows when it runs.
        var mirrorProbe = Path.Join(descriptor.InstallPath!, "mirror-probe.txt");
        await File.WriteAllTextAsync(mirrorProbe, "untouched");

        await service.DeployDesiredWebAppsAsync(descriptor.HostKey, CancellationToken.None);
        Assert.Equal(2, healthChecks);
        Assert.True(File.Exists(mirrorProbe));
        Assert.Equal(HostDeploymentStatuses.Failed, repository.PublishedWebAppResults.Last().Result.State);

        await service.DeployDesiredWebAppsAsync(descriptor.HostKey, CancellationToken.None);
        Assert.False(File.Exists(mirrorProbe));
        Assert.Equal(HostDeploymentStatuses.Succeeded, repository.PublishedWebAppResults.Last().Result.State);
    }

    [WindowsFact]
    public async Task ReadinessConfirmedOnTheNextCycle_SucceedsWithoutTakingTheAppOffline()
    {
        var healthChecks = 0;
        var descriptor = CreateDescriptor();
        var (service, repository) = CreateService(CreateSettings(), (_, _, _, _) =>
            ++healthChecks < 2
                ? throw new InvalidOperationException("Still starting")
                : Task.CompletedTask);
        repository.EnabledHostCount = 2;
        repository.DesiredWebAppDeployments.Add(descriptor);

        await service.DeployDesiredWebAppsAsync(descriptor.HostKey, CancellationToken.None);
        var mirrorProbe = Path.Join(descriptor.InstallPath!, "mirror-probe.txt");
        await File.WriteAllTextAsync(mirrorProbe, "untouched");
        await service.DeployDesiredWebAppsAsync(descriptor.HostKey, CancellationToken.None);

        Assert.True(File.Exists(mirrorProbe));
        Assert.Equal(HostDeploymentStatuses.Succeeded, repository.PublishedWebAppResults.Last().Result.State);
    }

    [WindowsFact]
    public async Task CancelledDeployment_RemovesAppOfflineFile()
    {
        var settings = CreateSettings();
        settings.AppOfflineShutdownDelayMilliseconds = 60_000;
        var descriptor = CreateDescriptor();
        var (service, repository) = CreateService(settings);
        repository.DesiredWebAppDeployments.Add(descriptor);
        var appOffline = Path.Join(descriptor.InstallPath!, "app_offline.htm");
        using var cancellation = new CancellationTokenSource();

        var deployment = service.DeployDesiredWebAppsAsync(descriptor.HostKey, cancellation.Token);
        for (var attempt = 0; attempt < 600 && !File.Exists(appOffline) && !deployment.IsCompleted; attempt++)
        {
            await Task.Delay(50);
        }

        Assert.True(File.Exists(appOffline), "The deployment did not reach its shutdown delay.");
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => deployment);
        Assert.False(File.Exists(appOffline));
    }

    [WindowsTheory]
    [InlineData("not base64")]
    [InlineData("AQIDBA==")]
    public async Task UnreadableAppPoolCredential_FailsOnlyTheDeployment(string encryptedPassword)
    {
        const string credentialKey = "test-pool";
        var settings = CreateSettings();
        // The credential is read before the first IIS call, so no IIS is needed here.
        settings.EnsureIisSite = true;
        settings.IisAppPoolPasswordCredentialKey = credentialKey;
        settings.CredentialStore = new HostAgentCredentialStoreSettings
        {
            AutomationMode = HostAgentCredentialAutomationModes.Full,
            FilePath = Path.Join(_root, "credentials.json"),
            ProtectionScope = HostAgentCredentialProtectionScopes.CurrentUser
        };
        var document = new HostAgentCredentialStoreDocument();
        document.Credentials[credentialKey] = new HostAgentStoredCredentialEntry
        {
            UserName = "test-user",
            EncryptedPassword = encryptedPassword,
            ProtectionProvider = "WindowsDpapi",
            ProtectionScope = HostAgentCredentialProtectionScopes.CurrentUser
        };
        await File.WriteAllTextAsync(settings.CredentialStore.FilePath, JsonSerializer.Serialize(document));
        var descriptor = CreateDescriptor();
        var (service, repository) = CreateService(settings);
        repository.DesiredWebAppDeployments.Add(descriptor);

        await service.DeployDesiredWebAppsAsync(descriptor.HostKey, CancellationToken.None);

        var result = Assert.Single(repository.PublishedWebAppResults).Result;
        Assert.Equal(HostDeploymentStatuses.Failed, result.State);
        Assert.Contains(credentialKey, result.ErrorMessage, StringComparison.Ordinal);
    }

    private static Task VerifyHealthAsync(LoopbackApp app)
    {
        var settings = new HostAgentSettings();
        settings.DeploymentHealthUrls["test-app"] = app.Url;
        return WebAppDeploymentService.VerifyDeploymentHealthAsync(
            settings,
            new WebAppDeploymentDescriptor { AppKey = "test-app" },
            runtimeName: null,
            CancellationToken.None);
    }

    private static (WebAppDeploymentService Service, FakeOmpHostArtifactRepository Repository) CreateService(
        HostAgentSettings settings,
        Func<HostAgentSettings, WebAppDeploymentDescriptor, string?, CancellationToken, Task>? health = null)
    {
        var repository = new FakeOmpHostArtifactRepository();
        var options = new FakeOptionsMonitor<HostAgentSettings> { CurrentValue = settings };
        var service = new WebAppDeploymentService(
            options,
            repository,
            new HostAgentCredentialStoreService(options),
            NullLogger<WebAppDeploymentService>.Instance,
            health ?? ((_, _, _, _) => Task.CompletedTask));
        return (service, repository);
    }

    private HostAgentSettings CreateSettings()
        => new()
        {
            DeployWebApps = true,
            CentralArtifactRoot = Path.Join(_root, "central"),
            LocalArtifactCacheRoot = Path.Join(_root, "cache"),
            IisSiteName = "TestSite",
            WebAppsRoot = Directory.CreateDirectory(Path.Join(_root, "webapps")).FullName,
            PortalPhysicalPath = Directory.CreateDirectory(Path.Join(_root, "portal")).FullName,
            StopIisAppPoolForWebAppDeployment = false,
            StartIisAppPoolAfterWebAppDeployment = false,
            AppOfflineShutdownDelayMilliseconds = 0,
            WebAppDataProtectionKeyPath = @"\\localhost\omp-dataprotection",
            PortalHealthCheck = new HostAgentPortalHealthCheckSettings { Enabled = false }
        };

    private WebAppDeploymentDescriptor CreateDescriptor()
    {
        var source = Directory.CreateDirectory(Path.Join(_root, "source")).FullName;
        var target = Directory.CreateDirectory(Path.Join(_root, "target")).FullName;
        File.WriteAllText(Path.Join(source, "app.txt"), "content");
        return new WebAppDeploymentDescriptor
        {
            HostId = Guid.NewGuid(),
            HostKey = "test-host",
            AppInstanceId = Guid.NewGuid(),
            AppInstanceKey = "test-app",
            AppKey = "test-app",
            ModuleInstanceKey = "test-module-instance",
            DisplayName = "Test App",
            ArtifactId = 1,
            Version = "1.0.0",
            SourceLocalPath = source,
            InstallPath = target,
            DeploymentState = HostDeploymentStatuses.Failed
        };
    }

    /// <summary>Answers one status code per connection on a free loopback port.</summary>
    private sealed class LoopbackApp : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private int _requests;

        public LoopbackApp(params int[] statusCodes)
        {
            _listener.Start();
            Url = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/health/ready";
            _ = ServeAsync(statusCodes);
        }

        public string Url { get; }

        public int Requests => Volatile.Read(ref _requests);

        public void Dispose() => _listener.Stop();

        private async Task ServeAsync(int[] statusCodes)
        {
            foreach (var statusCode in statusCodes)
            {
                try
                {
                    using var client = await _listener.AcceptTcpClientAsync();
                    Interlocked.Increment(ref _requests);
                    await using var stream = client.GetStream();
                    using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                    while (!string.IsNullOrEmpty(await reader.ReadLineAsync()))
                    {
                        // Skip the request headers.
                    }

                    await stream.WriteAsync(Encoding.ASCII.GetBytes(
                        $"HTTP/1.1 {statusCode} Test\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"));
                }
                catch (Exception ex) when (ex is SocketException or ObjectDisposedException or IOException or InvalidOperationException)
                {
                    return;
                }
            }
        }
    }
}

using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OpenModulePlatform.HostAgent.Runtime.Models;
using OpenModulePlatform.HostAgent.Runtime.Services;

namespace OpenModulePlatform.HostAgent.Runtime.Tests.Services;

/// <summary>
/// Covers the post-deployment SQL-access check wiring: the structured warning
/// stored in LastWarning for each of the four states, the unchanged success
/// state (detection, not a gate), and the once-per-cycle probe for shared accounts.
/// </summary>
public sealed class WebAppSqlAccessWarningTests : IDisposable
{
    private readonly List<string> _tempPaths = [];

    public void Dispose()
    {
        foreach (var path in _tempPaths)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    Directory.Delete(path, recursive: true);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best-effort cleanup of temp test directories.
            }
        }
    }

    [Fact]
    public async Task DeployDesiredWebAppsAsync_WhenLoginMissing_StoresLoginMissingWarningAndStillSucceeds()
    {
        var probeAccounts = new List<string>();
        var (service, repository, _) = CreateServiceWithProbe((account, _) =>
        {
            probeAccounts.Add(account);
            return Task.FromResult(Observation(account,
                canSeeServerPrincipals: true, loginExists: false,
                canSeeDatabasePrincipals: true, userExists: null,
                isReader: false, isWriter: false));
        });
        var descriptor = CreateWebAppDeploymentDescriptor();
        repository.DesiredWebAppDeployments.Add(descriptor);

        await service.DeployDesiredWebAppsAsync(descriptor.HostKey, CancellationToken.None);

        var result = repository.PublishedWebAppResults.Last().Result;
        Assert.Equal(HostDeploymentStatuses.Succeeded, result.State);
        Assert.Contains(@"""code"":""SqlAccess.LoginMissing""", result.DiagnosticWarningMessage, StringComparison.Ordinal);
        Assert.Contains("CREATE LOGIN", result.DiagnosticWarningMessage, StringComparison.Ordinal);
        using var storedLine = System.Text.Json.JsonDocument.Parse(result.DiagnosticWarningMessage!);
        Assert.Equal(
            probeAccounts[0],
            storedLine.RootElement.GetProperty("params")[0].GetString());
    }

    [Fact]
    public async Task DeployDesiredWebAppsAsync_WhenUserMissing_StoresUserMissingWarning()
    {
        var (service, repository, _) = CreateServiceWithProbe((account, _) =>
            Task.FromResult(Observation(account,
                canSeeServerPrincipals: true, loginExists: true,
                canSeeDatabasePrincipals: true, userExists: false,
                isReader: false, isWriter: false)));
        var descriptor = CreateWebAppDeploymentDescriptor();
        repository.DesiredWebAppDeployments.Add(descriptor);

        await service.DeployDesiredWebAppsAsync(descriptor.HostKey, CancellationToken.None);

        var result = repository.PublishedWebAppResults.Last().Result;
        Assert.Equal(HostDeploymentStatuses.Succeeded, result.State);
        Assert.Contains(@"""code"":""SqlAccess.UserMissing""", result.DiagnosticWarningMessage, StringComparison.Ordinal);
        Assert.DoesNotContain("CREATE LOGIN", result.DiagnosticWarningMessage, StringComparison.Ordinal);
        Assert.Contains("CREATE USER", result.DiagnosticWarningMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DeployDesiredWebAppsAsync_WhenRoleMissing_StoresRoleMissingWarning()
    {
        var (service, repository, _) = CreateServiceWithProbe((account, _) =>
            Task.FromResult(Observation(account,
                canSeeServerPrincipals: true, loginExists: true,
                canSeeDatabasePrincipals: true, userExists: true,
                isReader: true, isWriter: false)));
        var descriptor = CreateWebAppDeploymentDescriptor();
        repository.DesiredWebAppDeployments.Add(descriptor);

        await service.DeployDesiredWebAppsAsync(descriptor.HostKey, CancellationToken.None);

        var result = repository.PublishedWebAppResults.Last().Result;
        Assert.Equal(HostDeploymentStatuses.Succeeded, result.State);
        Assert.Contains(@"""code"":""SqlAccess.RoleMissing""", result.DiagnosticWarningMessage, StringComparison.Ordinal);
        Assert.Contains("ALTER ROLE", result.DiagnosticWarningMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DeployDesiredWebAppsAsync_WhenPrincipalsNotReadable_StoresUnmeasuredWarning()
    {
        var (service, repository, _) = CreateServiceWithProbe((account, _) =>
            Task.FromResult(Observation(account,
                canSeeServerPrincipals: false, loginExists: null,
                canSeeDatabasePrincipals: false, userExists: null,
                isReader: false, isWriter: false)));
        var descriptor = CreateWebAppDeploymentDescriptor();
        repository.DesiredWebAppDeployments.Add(descriptor);

        await service.DeployDesiredWebAppsAsync(descriptor.HostKey, CancellationToken.None);

        var result = repository.PublishedWebAppResults.Last().Result;
        Assert.Equal(HostDeploymentStatuses.Succeeded, result.State);
        Assert.Contains(@"""code"":""SqlAccess.Unmeasured""", result.DiagnosticWarningMessage, StringComparison.Ordinal);
        Assert.DoesNotContain("CREATE LOGIN", result.DiagnosticWarningMessage, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DeployDesiredWebAppsAsync_WhenAccessInPlace_StoresNoSqlAccessWarning(bool serverVisible)
    {
        var (service, repository, _) = CreateServiceWithProbe((account, _) =>
            Task.FromResult(Observation(account,
                canSeeServerPrincipals: serverVisible, loginExists: serverVisible ? true : null,
                canSeeDatabasePrincipals: true, userExists: true,
                isReader: true, isWriter: true)));
        var descriptor = CreateWebAppDeploymentDescriptor();
        repository.DesiredWebAppDeployments.Add(descriptor);

        await service.DeployDesiredWebAppsAsync(descriptor.HostKey, CancellationToken.None);

        var result = repository.PublishedWebAppResults.Last().Result;
        Assert.Equal(HostDeploymentStatuses.Succeeded, result.State);
        Assert.True(
            string.IsNullOrEmpty(result.DiagnosticWarningMessage)
            || !result.DiagnosticWarningMessage.Contains("SqlAccess", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DeployDesiredWebAppsAsync_WhenAppsShareAccount_ProbesOncePerCycle()
    {
        var probeCount = 0;
        var (service, repository, _) = CreateServiceWithProbe((account, _) =>
        {
            probeCount++;
            return Task.FromResult(Observation(account,
                canSeeServerPrincipals: true, loginExists: false,
                canSeeDatabasePrincipals: true, userExists: null,
                isReader: false, isWriter: false));
        });
        var first = CreateWebAppDeploymentDescriptor();
        var second = CreateWebAppDeploymentDescriptor();
        repository.DesiredWebAppDeployments.Add(first);
        repository.DesiredWebAppDeployments.Add(second);

        await service.DeployDesiredWebAppsAsync(first.HostKey, CancellationToken.None);

        Assert.Equal(1, probeCount);
        var succeeded = repository.PublishedWebAppResults
            .Where(published => published.Result.State == HostDeploymentStatuses.Succeeded)
            .ToList();
        Assert.Equal(2, succeeded.Count);
        foreach (var published in succeeded)
        {
            Assert.Contains(@"""code"":""SqlAccess.LoginMissing""", published.Result.DiagnosticWarningMessage, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("NetworkService", "IdentityNotResolved")]
    [InlineData(@"CONTOSO\svc-webapp", "ProbeFailed")]
    public async Task DeployDesiredWebAppsAsync_StoresUnmeasuredCause(string identity, string cause)
    {
        var (service, repository, settings) = CreateServiceWithProbe((_, _) =>
            throw new InvalidOperationException("Probe unavailable"));
        settings.IisAppPoolUserName = identity;
        var descriptor = CreateWebAppDeploymentDescriptor();
        repository.DesiredWebAppDeployments.Add(descriptor);

        await service.DeployDesiredWebAppsAsync(descriptor.HostKey, CancellationToken.None);

        var result = repository.PublishedWebAppResults.Last().Result;
        Assert.Equal(HostDeploymentStatuses.Succeeded, result.State);
        using var stored = System.Text.Json.JsonDocument.Parse(result.DiagnosticWarningMessage!);
        Assert.Equal("SqlAccess.Unmeasured", stored.RootElement.GetProperty("code").GetString());
        Assert.Equal([identity, cause], stored.RootElement.GetProperty("params").Deserialize<string[]>());
    }

    [Fact]
    public async Task DeployDesiredWebAppsAsync_WhenVirtualAccountOnRemoteSql_StoresUnmeasuredWarning()
    {
        var (service, repository, _) = CreateServiceWithProbe((account, _) =>
            Task.FromResult(new WebAppSqlAccessObservation(
                account,
                CanSeeServerPrincipals: true, LoginExists: false,
                CanSeeDatabasePrincipals: true, UserExists: null,
                IsReader: false, IsWriter: false,
                SidResolves: false, SqlServerIsLocal: false)));
        var descriptor = CreateWebAppDeploymentDescriptor();
        repository.DesiredWebAppDeployments.Add(descriptor);

        await service.DeployDesiredWebAppsAsync(descriptor.HostKey, CancellationToken.None);

        var result = repository.PublishedWebAppResults.Last().Result;
        Assert.Equal(HostDeploymentStatuses.Succeeded, result.State);
        Assert.Contains(@"""code"":""SqlAccess.Unmeasured""", result.DiagnosticWarningMessage, StringComparison.Ordinal);
        Assert.DoesNotContain("CREATE LOGIN", result.DiagnosticWarningMessage, StringComparison.Ordinal);
        using var stored = System.Text.Json.JsonDocument.Parse(result.DiagnosticWarningMessage!);
        Assert.Equal("IdentityNotResolved", stored.RootElement.GetProperty("params")[1].GetString());
    }

    [Fact]
    public async Task DeployDesiredWebAppsAsync_WhenSpecificUserConfigured_ChecksThatAccount()
    {
        string? probedAccount = null;
        var (service, repository, settings) = CreateServiceWithProbe((account, _) =>
        {
            probedAccount = account;
            return Task.FromResult(Observation(account,
                canSeeServerPrincipals: true, loginExists: true,
                canSeeDatabasePrincipals: true, userExists: true,
                isReader: true, isWriter: true));
        });
        settings.IisAppPoolUserName = @"CONTOSO\svc-webapp";
        var descriptor = CreateWebAppDeploymentDescriptor();
        repository.DesiredWebAppDeployments.Add(descriptor);

        await service.DeployDesiredWebAppsAsync(descriptor.HostKey, CancellationToken.None);

        Assert.Equal(@"CONTOSO\svc-webapp", probedAccount);
    }

    [Fact]
    public async Task DeployDesiredWebAppsAsync_WhenFullApply_StoresWarningOnAppliedPublish()
    {
        var (service, repository, _) = CreateServiceWithProbe((account, _) =>
            Task.FromResult(Observation(account,
                canSeeServerPrincipals: true, loginExists: false,
                canSeeDatabasePrincipals: true, userExists: null,
                isReader: false, isWriter: false)));
        var descriptor = CreateWebAppDeploymentDescriptor(contentSha256: "new-sha");
        repository.DesiredWebAppDeployments.Add(descriptor);

        await service.DeployDesiredWebAppsAsync(descriptor.HostKey, CancellationToken.None);

        var result = repository.PublishedWebAppResults.Last().Result;
        Assert.Equal(HostDeploymentStatuses.Succeeded, result.State);
        Assert.True(result.Applied, "The content change must take the full-apply publish path.");
        Assert.Contains(@"""code"":""SqlAccess.LoginMissing""", result.DiagnosticWarningMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DeployDesiredWebAppsAsync_WhenAlreadyApplied_StoresWarningOnUnappliedPublish()
    {
        var (service, repository, settings) = CreateServiceWithProbe((account, _) =>
            Task.FromResult(Observation(account,
                canSeeServerPrincipals: true, loginExists: false,
                canSeeDatabasePrincipals: true, userExists: null,
                isReader: false, isWriter: false)));
        var descriptor = CreateWebAppDeploymentDescriptor(contentSha256: "same-sha", deployedContentSha256: "same-sha");
        repository.DesiredWebAppDeployments.Add(descriptor);
        ApplyBuiltInConfiguration(repository, settings, descriptor);

        await service.DeployDesiredWebAppsAsync(descriptor.HostKey, CancellationToken.None);

        var result = repository.PublishedWebAppResults.Last().Result;
        Assert.Equal(HostDeploymentStatuses.Succeeded, result.State);
        Assert.False(result.Applied, "Matching content must take the already-applied publish path.");
        Assert.Contains(@"""code"":""SqlAccess.LoginMissing""", result.DiagnosticWarningMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DeployDesiredWebAppsAsync_LogsUnchangedWarningOnce_ButStoresItEveryCycle()
    {
        var hasAccess = false;
        var logger = new CountingLogger();
        var (service, repository, _) = CreateServiceWithProbe((account, _) =>
            Task.FromResult(Observation(account,
                canSeeServerPrincipals: true, loginExists: true,
                canSeeDatabasePrincipals: true, userExists: hasAccess,
                isReader: hasAccess, isWriter: hasAccess)), logger);
        var descriptor = CreateWebAppDeploymentDescriptor();
        repository.DesiredWebAppDeployments.Add(descriptor);

        async Task<string?> RunCycleAsync()
        {
            await service.DeployDesiredWebAppsAsync(descriptor.HostKey, CancellationToken.None);
            return repository.PublishedWebAppResults.Last().Result.DiagnosticWarningMessage;
        }

        Assert.Contains("SqlAccess.UserMissing", await RunCycleAsync(), StringComparison.Ordinal);
        Assert.Contains("SqlAccess.UserMissing", await RunCycleAsync(), StringComparison.Ordinal);
        Assert.Equal(1, logger.SqlAccessWarnings);

        hasAccess = true;
        await RunCycleAsync();
        hasAccess = false;
        await RunCycleAsync();
        Assert.Equal(2, logger.SqlAccessWarnings);
    }

    [Fact]
    public async Task DeployDesiredWebAppsAsync_LogsRepeatedProbeFailureOnce()
    {
        var logger = new CountingLogger();
        var failure = "Probe unavailable";
        var (service, repository, _) = CreateServiceWithProbe((_, _) =>
            throw new InvalidOperationException(failure), logger);
        var descriptor = CreateWebAppDeploymentDescriptor();
        repository.DesiredWebAppDeployments.Add(descriptor);

        await service.DeployDesiredWebAppsAsync(descriptor.HostKey, CancellationToken.None);
        await service.DeployDesiredWebAppsAsync(descriptor.HostKey, CancellationToken.None);

        Assert.Equal(0, logger.SqlAccessWarnings);
        Assert.Equal(1, logger.SqlAccessInformation);

        failure = "Connection lost";
        await service.DeployDesiredWebAppsAsync(descriptor.HostKey, CancellationToken.None);
        Assert.Equal(2, logger.SqlAccessInformation);
    }

    private sealed class CountingLogger : ILogger<WebAppDeploymentService>
    {
        public int SqlAccessWarnings { get; private set; }
        public int SqlAccessInformation { get; private set; }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!formatter(state, exception).Contains("SQL database access", StringComparison.Ordinal))
                return;
            if (logLevel == LogLevel.Information)
                SqlAccessInformation++;
            if (logLevel == LogLevel.Warning)
            {
                SqlAccessWarnings++;
            }
        }
    }

    private static WebAppSqlAccessObservation Observation(
        string account,
        bool canSeeServerPrincipals, bool? loginExists,
        bool canSeeDatabasePrincipals, bool? userExists,
        bool isReader, bool isWriter)
        => new(
            account,
            canSeeServerPrincipals,
            loginExists,
            canSeeDatabasePrincipals,
            userExists,
            isReader,
            isWriter);

    private (WebAppDeploymentService Service, FakeOmpHostArtifactRepository Repository, HostAgentSettings Settings) CreateServiceWithProbe(
        Func<string, CancellationToken, Task<WebAppSqlAccessObservation>> probe,
        ILogger<WebAppDeploymentService>? logger = null)
    {
        var repository = new FakeOmpHostArtifactRepository();
        var settings = CreateTestSettings();
        var optionsMonitor = new FakeOptionsMonitor<HostAgentSettings> { CurrentValue = settings };

        var service = new WebAppDeploymentService(
            optionsMonitor,
            repository,
            credentialStore: null!,
            logger ?? NullLogger<WebAppDeploymentService>.Instance,
            (_, _, _, _) => Task.CompletedTask,
            sqlAccessProbe: probe);

        return (service, repository, settings);
    }

    private HostAgentSettings CreateTestSettings()
    {
        var tempRoot = CreateTempDirectory();
        var webAppsRoot = Path.Join(tempRoot, "webapps");
        var portalPath = Path.Join(tempRoot, "portal");
        Directory.CreateDirectory(webAppsRoot);
        Directory.CreateDirectory(portalPath);

        return new HostAgentSettings
        {
            DeployWebApps = true,
            CentralArtifactRoot = Path.Join(tempRoot, "central"),
            LocalArtifactCacheRoot = Path.Join(tempRoot, "cache"),
            IisSiteName = "TestSite",
            EnsureIisSite = false,
            WebAppsRoot = webAppsRoot,
            PortalPhysicalPath = portalPath,
            UseAppOfflineForWebAppDeployment = true,
            StopIisAppPoolForWebAppDeployment = false,
            StartIisAppPoolAfterWebAppDeployment = false,
            AppOfflineShutdownDelayMilliseconds = 0,
            WebAppDataProtectionKeyPath = @"\\localhost\omp-dataprotection",
            MaxArtifactsPerCycle = 10,
            PortalHealthCheck = new HostAgentPortalHealthCheckSettings { Enabled = false }
        };
    }

    private WebAppDeploymentDescriptor CreateWebAppDeploymentDescriptor(
        string? contentSha256 = null,
        string? deployedContentSha256 = null,
        string? deployedRuntimeName = "TestSite/")
    {
        var tempRoot = CreateTempDirectory();
        var sourcePath = Path.Join(tempRoot, "source");
        var targetPath = Path.Join(tempRoot, "target");
        Directory.CreateDirectory(sourcePath);
        Directory.CreateDirectory(targetPath);
        File.WriteAllText(Path.Join(sourcePath, "app.txt"), "content");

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
            SourceLocalPath = sourcePath,
            ContentSha256 = contentSha256,
            InstallPath = targetPath,
            DeploymentState = HostDeploymentStatuses.Succeeded,
            DeployedArtifactId = 1,
            DeployedSourceLocalPath = sourcePath,
            DeployedTargetPath = targetPath,
            DeployedRuntimeName = deployedRuntimeName,
            DeployedContentSha256 = deployedContentSha256 ?? (contentSha256 is null ? null : "old-sha")
        };
    }

    private static void ApplyBuiltInConfiguration(
        FakeOmpHostArtifactRepository repository,
        HostAgentSettings settings,
        WebAppDeploymentDescriptor deployment)
    {
        var configuredConnectionString = repository.GetConfiguredConnectionString();
        var configurationFiles = repository.GetArtifactConfigurationFilesAsync(
            deployment.ArtifactId,
            deployment.HostKey,
            CancellationToken.None).GetAwaiter().GetResult();
        configurationFiles = ArtifactConfigurationFileWriter.WithBuiltInWebAppConfiguration(
            configurationFiles,
            deployment,
            configuredConnectionString,
            settings);
        var configurationVariables = ArtifactConfigurationFileWriter.CreateVariables(
            deployment,
            configuredConnectionString,
            settings);
        ArtifactConfigurationFileWriter.ApplyAsync(
            deployment.InstallPath!,
            configurationFiles,
            configurationVariables,
            CancellationToken.None).GetAwaiter().GetResult();
    }

    private string CreateTempDirectory()
    {
        var path = Path.Join(Path.GetTempPath(), $"OmpWebAppSqlAccessTests-{Guid.NewGuid():N}");
        _tempPaths.Add(path);
        return path;
    }
}

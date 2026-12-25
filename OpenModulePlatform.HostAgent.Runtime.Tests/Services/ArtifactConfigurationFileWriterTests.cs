using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using OpenModulePlatform.HostAgent.Runtime.Models;
using OpenModulePlatform.HostAgent.Runtime.Services;

namespace OpenModulePlatform.HostAgent.Runtime.Tests.Services;

public sealed class ArtifactConfigurationFileWriterTests
{
    [Fact]
    public void ServiceAppOverlay_WithStaleWorkerAppInstanceId_GetsLiveDeploymentAppInstanceId()
    {
        var deployment = CreateDeployment();
        var staleAppInstanceId = Guid.NewGuid();
        var overlay = CreateOverlay($$"""
            {
              "SqlServer": { "Server": "localhost" },
              "Worker": {
                "AppInstanceId": "{{staleAppInstanceId}}",
                "PollSeconds": 30
              }
            }
            """);

        var result = ArtifactConfigurationFileWriter.WithBuiltInServiceAppConfiguration(
            [overlay],
            deployment,
            "Server=localhost;Database=OpenModulePlatform;",
            new HostAgentSettings());

        var appsettings = Assert.Single(result);
        var root = JsonNode.Parse(appsettings.FileContent)!.AsObject();
        var worker = root["Worker"]!.AsObject();
        Assert.Equal(deployment.AppInstanceId.ToString("D"), worker["AppInstanceId"]!.GetValue<string>());
        Assert.Equal(30, worker["PollSeconds"]!.GetValue<int>());
    }

    [Theory]
    [InlineData("""{ "Worker:AppInstanceId": "stale", "Worker:PollSeconds": 30 }""")]
    [InlineData("""{ "worker:appInstanceId": "stale", "Worker": { "PollSeconds": 30, "AppInstanceId": "older" } }""")]
    public void ServiceAppOverlay_WithFlatWorkerKey_SuppliesTheLiveIdOnce(string content)
    {
        var deployment = CreateDeployment();

        var result = ArtifactConfigurationFileWriter.WithBuiltInServiceAppConfiguration(
            [CreateOverlay(content)],
            deployment,
            "Server=localhost;Database=OpenModulePlatform;",
            new HostAgentSettings());

        var configuration = Load(Assert.Single(result).FileContent);
        Assert.Equal(deployment.AppInstanceId.ToString("D"), configuration["Worker:AppInstanceId"]);
        Assert.Equal("30", configuration["Worker:PollSeconds"]);
    }

    [Theory]
    [InlineData("""{ "WorkerManager:HostKey": "stale", "WorkerManager:HostName": "stale", "WorkerManager:HostAgentRpc:PipeName": "stale" }""")]
    [InlineData("""{ "WorkerManager": { "HostAgentRpc:PipeName": "stale" }, "WorkerManager:HostAgentRpc": { "PipeName": "stale" } }""")]
    public void WorkerManagerOverlay_WithFlatIdentityKeys_SuppliesTheLiveIdentityOnce(string content)
    {
        var deployment = CreateWorkerManagerDeployment();
        var settings = new HostAgentSettings();

        var result = ArtifactConfigurationFileWriter.WithBuiltInServiceAppConfiguration(
            [CreateOverlay(content)],
            deployment,
            "Server=localhost;Database=OpenModulePlatform;",
            settings);

        var configuration = Load(Assert.Single(result).FileContent);
        Assert.Equal(deployment.HostKey, configuration["WorkerManager:HostKey"]);
        Assert.Equal(Environment.MachineName, configuration["WorkerManager:HostName"]);
        Assert.Equal(settings.ResolveRpcPipeName(), configuration["WorkerManager:HostAgentRpc:PipeName"]);
    }

    // The provider itself throws on a file that supplies a key twice.
    private static IConfigurationRoot Load(string content)
        => new ConfigurationBuilder()
            .AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(content)))
            .Build();

    [Fact]
    public void ServiceAppOverlay_WithoutWorkerSection_GetsAppInstanceIdFromDeployment()
    {
        var deployment = CreateDeployment();
        var overlay = CreateOverlay("""
            {
              "SqlServer": { "Server": "localhost" }
            }
            """);

        var result = ArtifactConfigurationFileWriter.WithBuiltInServiceAppConfiguration(
            [overlay],
            deployment,
            "Server=localhost;Database=OpenModulePlatform;",
            new HostAgentSettings());

        var appsettings = Assert.Single(result);
        var root = JsonNode.Parse(appsettings.FileContent)!.AsObject();
        var worker = root["Worker"]!.AsObject();
        Assert.Equal(deployment.AppInstanceId.ToString("D"), worker["AppInstanceId"]!.GetValue<string>());
    }

    [Fact]
    public void ServiceAppOverlay_OtherConfiguration_IsPreserved()
    {
        var deployment = CreateDeployment();
        var overlay = CreateOverlay("""
            {
              "SqlServer": { "Server": "localhost", "Database": "OtherDb" },
              "WorkOrders": { "Enabled": true },
              "ConnectionStrings": { "OmpDb": "Server=localhost;Database=OpenModulePlatform;" }
            }
            """);

        var result = ArtifactConfigurationFileWriter.WithBuiltInServiceAppConfiguration(
            [overlay],
            deployment,
            "Server=localhost;Database=OpenModulePlatform;",
            new HostAgentSettings());

        var appsettings = Assert.Single(result);
        var root = JsonNode.Parse(appsettings.FileContent)!.AsObject();
        Assert.Equal("localhost", root["SqlServer"]!["Server"]!.GetValue<string>());
        Assert.Equal("OtherDb", root["SqlServer"]!["Database"]!.GetValue<string>());
        Assert.True(root["WorkOrders"]!["Enabled"]!.GetValue<bool>());
        Assert.Equal(
            "Server=localhost;Database=OpenModulePlatform;",
            root["ConnectionStrings"]!["OmpDb"]!.GetValue<string>());
    }

    [Fact]
    public void ServiceAppOverlay_NonAppSettingsFiles_AreLeftUnchanged()
    {
        var deployment = CreateDeployment();
        var overlay = CreateOverlay("""{ "Worker": { "AppInstanceId": "00000000-0000-0000-0000-000000000000" } }""");
        var other = new ArtifactConfigurationFileDescriptor
        {
            ArtifactConfigurationFileId = 2,
            ArtifactId = deployment.ArtifactId,
            RelativePath = "config/nlog.config",
            FileContent = "<nlog />"
        };

        var result = ArtifactConfigurationFileWriter.WithBuiltInServiceAppConfiguration(
            [overlay, other],
            deployment,
            "Server=localhost;Database=OpenModulePlatform;",
            new HostAgentSettings());

        Assert.Equal(2, result.Count);
        Assert.Same(other, result[1]);
    }

    [Fact]
    public void WorkerManagerBuiltInConfiguration_FileTargetKeepsFourteenDaysLikeTheCheckedInOne()
    {
        // The built-in template is the appsettings.json a host's WorkerManager runs with
        // when no artifact configuration file is registered. Without a limit on the file
        // target its day files are never removed.
        var result = ArtifactConfigurationFileWriter.WithBuiltInServiceAppConfiguration(
            [],
            CreateWorkerManagerDeployment(),
            "Server=localhost;Database=OpenModulePlatform;",
            new HostAgentSettings());

        var builtIn = Assert.Single(result);
        var logFile = JsonNode.Parse(builtIn.FileContent)!["NLog"]!["targets"]!["logfile"]!.AsObject();
        Assert.Equal("File", logFile["type"]!.GetValue<string>());
        Assert.Equal(14, logFile["maxArchiveDays"]!.GetValue<int>());

        var checkedIn = JsonNode.Parse(
            OpenModulePlatform.TestSupport.OmpRepositoryFiles.ReadRepositoryTextFile(
                "OpenModulePlatform.WorkerManager.WindowsService",
                "appsettings.json"))!["NLog"]!["targets"]!["logfile"]!.AsObject();
        Assert.Equal(checkedIn["maxArchiveDays"]!.GetValue<int>(), logFile["maxArchiveDays"]!.GetValue<int>());
        Assert.Equal(checkedIn["fileName"]!.GetValue<string>(), logFile["fileName"]!.GetValue<string>());
    }

    [Fact]
    public void WorkerManagerOverlay_WithAppSettingsJson_ForcesLiveIdentityAndPreservesRest()
    {
        var deployment = CreateWorkerManagerDeployment();
        var settings = new HostAgentSettings();
        var overlay = CreateOverlay("""
            {
              "ConnectionStrings": { "OmpDb": "Server=stale;Database=StaleDb;" },
              "WorkerManager": {
                "HostKey": "stale-host",
                "HostName": "STALE-MACHINE",
                "RefreshSeconds": 60,
                "MaxRestartsPerWindow": 9,
                "OmpDatabase": { "RuntimeKind": "custom-runtime" },
                "HostAgentRpc": { "Enabled": false, "PipeName": "stale-pipe", "TimeoutSeconds": 99 }
              },
              "Logging": { "LogLevel": { "Default": "Debug" } }
            }
            """);

        var result = ArtifactConfigurationFileWriter.WithBuiltInServiceAppConfiguration(
            [overlay],
            deployment,
            "Server=localhost;Database=OpenModulePlatform;",
            settings);

        var appsettings = Assert.Single(result);
        var root = JsonNode.Parse(appsettings.FileContent)!.AsObject();
        var workerManager = root["WorkerManager"]!.AsObject();

        // Identity is forced from the live deployment/settings.
        Assert.Equal("test-host", workerManager["HostKey"]!.GetValue<string>());
        Assert.Equal(Environment.MachineName, workerManager["HostName"]!.GetValue<string>());
        Assert.Equal(
            "Server=localhost;Database=OpenModulePlatform;",
            root["ConnectionStrings"]!["OmpDb"]!.GetValue<string>());
        var rpc = workerManager["HostAgentRpc"]!.AsObject();
        Assert.Equal(settings.ResolveRpcPipeName(), rpc["PipeName"]!.GetValue<string>());

        // Everything else in the overlay is preserved.
        Assert.Equal(60, workerManager["RefreshSeconds"]!.GetValue<int>());
        Assert.Equal(9, workerManager["MaxRestartsPerWindow"]!.GetValue<int>());
        Assert.Equal("custom-runtime", workerManager["OmpDatabase"]!["RuntimeKind"]!.GetValue<string>());
        Assert.False(rpc["Enabled"]!.GetValue<bool>());
        Assert.Equal(99, rpc["TimeoutSeconds"]!.GetValue<int>());
        Assert.Equal("Debug", root["Logging"]!["LogLevel"]!["Default"]!.GetValue<string>());
    }

    [Fact]
    public void WorkerManagerOverlay_WithoutIdentitySections_GetsLiveIdentity()
    {
        var deployment = CreateWorkerManagerDeployment();
        var settings = new HostAgentSettings();
        var overlay = CreateOverlay("""{ "Custom": { "Enabled": true } }""");

        var result = ArtifactConfigurationFileWriter.WithBuiltInServiceAppConfiguration(
            [overlay],
            deployment,
            "Server=localhost;Database=OpenModulePlatform;",
            settings);

        var appsettings = Assert.Single(result);
        var root = JsonNode.Parse(appsettings.FileContent)!.AsObject();
        var workerManager = root["WorkerManager"]!.AsObject();
        Assert.Equal("test-host", workerManager["HostKey"]!.GetValue<string>());
        Assert.Equal(Environment.MachineName, workerManager["HostName"]!.GetValue<string>());
        Assert.Equal(
            settings.ResolveRpcPipeName(),
            workerManager["HostAgentRpc"]!["PipeName"]!.GetValue<string>());
        Assert.Equal(
            "Server=localhost;Database=OpenModulePlatform;",
            root["ConnectionStrings"]!["OmpDb"]!.GetValue<string>());
        Assert.True(root["Custom"]!["Enabled"]!.GetValue<bool>());
    }

    [Fact]
    public void WorkerManagerOverlay_NonAppSettingsFiles_AreLeftUnchanged()
    {
        var deployment = CreateWorkerManagerDeployment();
        var overlay = CreateOverlay("""{ "WorkerManager": { "HostKey": "stale-host" } }""");
        var other = new ArtifactConfigurationFileDescriptor
        {
            ArtifactConfigurationFileId = 2,
            ArtifactId = deployment.ArtifactId,
            RelativePath = "config/nlog.config",
            FileContent = "<nlog />"
        };

        var result = ArtifactConfigurationFileWriter.WithBuiltInServiceAppConfiguration(
            [overlay, other],
            deployment,
            "Server=localhost;Database=OpenModulePlatform;",
            new HostAgentSettings());

        Assert.Equal(2, result.Count);
        Assert.Same(other, result[1]);
    }

    [Fact]
    public void ServiceAppOverlay_InvalidJson_Throws()
    {
        var deployment = CreateDeployment();
        var overlay = CreateOverlay("{ not json");

        Assert.Throws<InvalidOperationException>(() =>
            ArtifactConfigurationFileWriter.WithBuiltInServiceAppConfiguration(
                [overlay],
                deployment,
                "Server=localhost;Database=OpenModulePlatform;",
                new HostAgentSettings()));
    }

    [Fact]
    public void ServiceAppOverlay_WithoutAppSettingsJson_AddsBuiltInConfiguration()
    {
        var deployment = CreateDeployment();

        var result = ArtifactConfigurationFileWriter.WithBuiltInServiceAppConfiguration(
            [],
            deployment,
            "Server=localhost;Database=OpenModulePlatform;",
            new HostAgentSettings());

        var appsettings = Assert.Single(result);
        var root = JsonNode.Parse(appsettings.FileContent)!.AsObject();
        Assert.Equal(
            deployment.AppInstanceId.ToString("D"),
            root["Worker"]!["AppInstanceId"]!.GetValue<string>());
    }

    private const string LiveConnectionString = "Server=live-sql;Database=LiveOmp;Integrated Security=true;";
    private const string PackagedConnectionString = "Data Source=localhost;Initial Catalog=OpenModulePlatform;Integrated Security=true;";

    [Fact]
    public void WebAppArtifactConfiguration_WithLiteralOmpDb_GetsLiveConnectionAndReportsReplacement()
    {
        var overlay = CreateOverlay($$"""
            {
              "ConnectionStrings": { "OmpDb": "{{PackagedConnectionString}}" },
              "Portal": { "Title": "Artifact title" }
            }
            """);

        var result = ArtifactConfigurationFileWriter.WithBuiltInWebAppConfiguration(
            [overlay],
            CreateWebDeployment(),
            LiveConnectionString,
            new HostAgentSettings(),
            out var replaced);

        Assert.True(replaced);
        var root = JsonNode.Parse(Assert.Single(result).FileContent)!.AsObject();
        Assert.Equal(LiveConnectionString, root["ConnectionStrings"]!["OmpDb"]!.GetValue<string>());
        Assert.DoesNotContain(PackagedConnectionString, Assert.Single(result).FileContent, StringComparison.Ordinal);
        // The rest of the artifact configuration still wins the merge.
        Assert.Equal("Artifact title", root["Portal"]!["Title"]!.GetValue<string>());
    }

    [Fact]
    public void WebAppArtifactConfiguration_WithDifferentlyCasedLiteralOmpDb_GetsLiveConnection()
    {
        var overlay = CreateOverlay($$"""
            { "connectionStrings": { "ompdb": "{{PackagedConnectionString}}" } }
            """);

        var result = ArtifactConfigurationFileWriter.WithBuiltInWebAppConfiguration(
            [overlay],
            CreateWebDeployment(),
            LiveConnectionString,
            new HostAgentSettings(),
            out var replaced);

        Assert.True(replaced);
        Assert.DoesNotContain(PackagedConnectionString, Assert.Single(result).FileContent, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{ "ConnectionStrings": { "OmpDb": "{{Omp.Json.ConnectionStrings.OmpDb}}" } }""")]
    [InlineData("""{ "Portal": { "Title": "No connection string" } }""")]
    public void WebAppArtifactConfiguration_WithPlaceholderOrNoOmpDb_GetsLiveConnectionWithoutReplacement(string content)
    {
        var result = ArtifactConfigurationFileWriter.WithBuiltInWebAppConfiguration(
            [CreateOverlay(content)],
            CreateWebDeployment(),
            LiveConnectionString,
            new HostAgentSettings(),
            out var replaced);

        Assert.False(replaced);
        var root = JsonNode.Parse(Assert.Single(result).FileContent)!.AsObject();
        Assert.Equal(LiveConnectionString, root["ConnectionStrings"]!["OmpDb"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("""{ "Portal": { "Title": "No push setting" } }""", true)]
    [InlineData("""{ "PushEvents": { "Producers": { "UseOutboxForNotificationStateChanges": false } } }""", false)]
    [InlineData("""{ "pushEvents": { "producers": { "useOutboxForNotificationStateChanges": false } } }""", false)]
    [InlineData("""{ "PushEvents:Producers:UseOutboxForNotificationStateChanges": false }""", false)]
    [InlineData("""{ "PushEvents": { "Producers:UseOutboxForNotificationStateChanges": false } }""", false)]
    [InlineData("""{ "PushEvents:Dispatcher:Enabled": false }""", true)]
    public void WebAppArtifactConfiguration_UsesTheOutboxForNotificationsUnlessTheArtifactSaysOtherwise(
        string content,
        bool expected)
    {
        var result = ArtifactConfigurationFileWriter.WithBuiltInWebAppConfiguration(
            [CreateOverlay(content)],
            CreateWebDeployment(),
            LiveConnectionString,
            new HostAgentSettings());

        // Loaded as the web app loads it: the provider rejects a file that supplies one key twice.
        var configuration = new ConfigurationBuilder()
            .AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(Assert.Single(result).FileContent)))
            .Build();
        Assert.Equal(
            expected,
            bool.Parse(configuration["PushEvents:Producers:UseOutboxForNotificationStateChanges"]!));
    }

    [Fact]
    public void WebAppWithoutArtifactConfiguration_UsesTheOutboxForNotifications()
    {
        var result = ArtifactConfigurationFileWriter.WithBuiltInWebAppConfiguration(
            [],
            CreateWebDeployment(),
            LiveConnectionString,
            new HostAgentSettings());

        var root = JsonNode.Parse(Assert.Single(result).FileContent)!.AsObject();
        Assert.True(root["PushEvents"]!["Producers"]!["UseOutboxForNotificationStateChanges"]!.GetValue<bool>());
    }

    [Fact]
    public void ServiceAppOverlay_WithLiteralOmpDb_GetsLiveConnectionAndReportsReplacement()
    {
        var overlay = CreateOverlay($$"""
            {
              "ConnectionStrings": { "OmpDb": "{{PackagedConnectionString}}", "Other": "keep" },
              "Worker": { "PollSeconds": 30 }
            }
            """);

        var result = ArtifactConfigurationFileWriter.WithBuiltInServiceAppConfiguration(
            [overlay],
            CreateDeployment(),
            LiveConnectionString,
            new HostAgentSettings(),
            out var replaced);

        Assert.True(replaced);
        var root = JsonNode.Parse(Assert.Single(result).FileContent)!.AsObject();
        Assert.Equal(LiveConnectionString, root["ConnectionStrings"]!["OmpDb"]!.GetValue<string>());
        Assert.Equal("keep", root["ConnectionStrings"]!["Other"]!.GetValue<string>());
        Assert.Equal(30, root["Worker"]!["PollSeconds"]!.GetValue<int>());
    }

    [Fact]
    public void ServiceAppOverlay_WithoutOmpDb_DoesNotAddOne()
    {
        var result = ArtifactConfigurationFileWriter.WithBuiltInServiceAppConfiguration(
            [CreateOverlay("""{ "Custom": { "Enabled": true } }""")],
            CreateDeployment(),
            LiveConnectionString,
            new HostAgentSettings(),
            out var replaced);

        Assert.False(replaced);
        var root = JsonNode.Parse(Assert.Single(result).FileContent)!.AsObject();
        Assert.Null(root["ConnectionStrings"]);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("\"\"")]
    public void ExplicitNullOrEmptyOmpDb_IsReplacedAndReportedForWebAndService(string value)
    {
        var overlay = CreateOverlay("{ \"ConnectionStrings\": { \"OmpDb\": " + value + " } }");
        var web = ArtifactConfigurationFileWriter.WithBuiltInWebAppConfiguration(
            [overlay], CreateWebDeployment(), LiveConnectionString, new HostAgentSettings(), out var webReplaced);
        var service = ArtifactConfigurationFileWriter.WithBuiltInServiceAppConfiguration(
            [overlay], CreateDeployment(), LiveConnectionString, new HostAgentSettings(), out var serviceReplaced);

        Assert.True(webReplaced);
        Assert.True(serviceReplaced);
        foreach (var result in new[] { web, service })
        {
            var root = JsonNode.Parse(Assert.Single(result).FileContent)!.AsObject();
            Assert.Equal(LiveConnectionString, root["ConnectionStrings"]!["OmpDb"]!.GetValue<string>());
        }
    }

    [Fact]
    public void EnvironmentOverlay_ProtectedConnectionIsPreservedForWebAndService()
    {
        var overlay = new ArtifactConfigurationFileDescriptor
        {
            ArtifactConfigurationFileId = 2,
            ArtifactId = 42,
            RelativePath = "appsettings.Production.json",
            FileContent = """{ "ConnectionStrings": { "OmpDb": "dpapi:opaque-test-payload" } }"""
        };
        var web = ArtifactConfigurationFileWriter.WithBuiltInWebAppConfiguration(
            [overlay], CreateWebDeployment(), LiveConnectionString, new HostAgentSettings(), out var webReplaced);
        var service = ArtifactConfigurationFileWriter.WithBuiltInServiceAppConfiguration(
            [overlay], CreateDeployment(), LiveConnectionString, new HostAgentSettings(), out var serviceReplaced);

        Assert.False(webReplaced);
        Assert.False(serviceReplaced);
        foreach (var result in new[] { web, service })
        {
            Assert.Same(overlay, Assert.Single(result, file => file.RelativePath == overlay.RelativePath));
        }
    }

    private static WebAppDeploymentDescriptor CreateWebDeployment()
        => new()
        {
            HostId = Guid.NewGuid(),
            HostKey = "test-host",
            AppInstanceId = Guid.NewGuid(),
            AppInstanceKey = "test-web-app",
            AppKey = "test-web-app",
            ModuleInstanceKey = "module-test",
            DisplayName = "Test web app",
            ArtifactId = 42,
            Version = "1.0.0"
        };

    private static ServiceAppDeploymentDescriptor CreateDeployment()
        => new()
        {
            HostId = Guid.NewGuid(),
            HostKey = "test-host",
            AppInstanceId = Guid.NewGuid(),
            AppInstanceKey = "xsample_backend",
            ModuleInstanceKey = "module-test",
            DisplayName = "Test service app",
            ArtifactId = 42,
            Version = "1.0.0"
        };

    private static ServiceAppDeploymentDescriptor CreateWorkerManagerDeployment()
        => new()
        {
            HostId = Guid.NewGuid(),
            HostKey = "test-host",
            AppInstanceId = Guid.NewGuid(),
            AppInstanceKey = "omp_workermanager",
            ModuleInstanceKey = "module-test",
            DisplayName = "OMP WorkerManager",
            ArtifactId = 42,
            Version = "1.0.0"
        };

    private static ArtifactConfigurationFileDescriptor CreateOverlay(string content)
        => new()
        {
            ArtifactConfigurationFileId = 1,
            ArtifactId = 42,
            RelativePath = "appsettings.json",
            FileContent = content
        };
}

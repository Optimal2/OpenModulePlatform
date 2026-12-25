using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using OpenModulePlatform.HostAgent.Runtime.Models;
using OpenModulePlatform.HostAgent.Runtime.Services;

namespace OpenModulePlatform.HostAgent.Runtime.Tests.Services;

/// <summary>
/// The written appsettings.json is loaded through the .NET configuration provider here,
/// because it ignores key case and rejects a file that supplies one key twice.
/// </summary>
public sealed class ArtifactConfigurationKeyCasingTests
{
    private const string LiveConnectionString = "Server=live-sql;Database=LiveOmp;Integrated Security=true;";
    private const string PackagedConnectionString = "Server=packaged-sql;Database=PackagedOmp;Integrated Security=true;";

    [Fact]
    public void Web_app_with_differently_cased_sections_loads_and_the_artifact_value_wins()
    {
        var configuration = Load(WriteWeb($$"""
            {
              "connectionStrings": { "ompdb": "{{PackagedConnectionString}}", "Reports": "keep" },
              "logging": { "logLevel": { "default": "Debug" } },
              "portal": { "title": "Artifact title" }
            }
            """));

        Assert.Equal(LiveConnectionString, configuration["ConnectionStrings:OmpDb"]);
        Assert.Equal("keep", configuration["ConnectionStrings:Reports"]);
        Assert.Equal("Debug", configuration["Logging:LogLevel:Default"]);
        Assert.Equal("Warning", configuration["Logging:LogLevel:Microsoft.AspNetCore"]);
        Assert.Equal("Artifact title", configuration["Portal:Title"]);
    }

    [Fact]
    public void Differently_cased_sections_without_a_common_key_are_left_as_they_are()
    {
        var content = WriteWeb("""{ "logging": { "Console": { "FormatterName": "simple" } } }""");

        var root = JsonNode.Parse(content)!.AsObject();
        Assert.True(root.ContainsKey("Logging"));
        Assert.True(root.ContainsKey("logging"));
        var configuration = Load(content);
        Assert.Equal("simple", configuration["Logging:Console:FormatterName"]);
        Assert.Equal("Information", configuration["Logging:LogLevel:Default"]);
    }

    [Fact]
    public void Web_app_with_a_flat_connection_key_loads_with_only_the_live_value()
    {
        var content = WriteWeb($$"""{ "ConnectionStrings:OmpDb": "{{PackagedConnectionString}}" }""");

        Assert.DoesNotContain("packaged-sql", content, StringComparison.Ordinal);
        Assert.Equal(LiveConnectionString, Load(content)["ConnectionStrings:OmpDb"]);
    }

    [Fact]
    public void Service_app_with_duplicate_connection_entries_keeps_one_live_value()
    {
        var content = WriteService($$"""
            {
              "ConnectionStrings": { "OmpDb": "{{PackagedConnectionString}}" },
              "connectionstrings:ompdb": "{{PackagedConnectionString}}",
              "worker": { "appInstanceId": "00000000-0000-0000-0000-000000000000", "PollSeconds": 30 }
            }
            """, out var deployment, out var replaced);

        Assert.True(replaced);
        Assert.DoesNotContain("packaged-sql", content, StringComparison.Ordinal);
        var configuration = Load(content);
        Assert.Equal(LiveConnectionString, configuration["ConnectionStrings:OmpDb"]);
        Assert.Equal(deployment.AppInstanceId.ToString("D"), configuration["Worker:AppInstanceId"]);
        Assert.Equal("30", configuration["Worker:PollSeconds"]);
    }

    [Fact]
    public void Service_app_with_only_a_flat_connection_key_gets_the_live_value_there()
    {
        var content = WriteService(
            $$"""{ "ConnectionStrings:OmpDb": "{{PackagedConnectionString}}" }""",
            out _,
            out var replaced);

        Assert.True(replaced);
        Assert.Equal(LiveConnectionString, Load(content)["ConnectionStrings:OmpDb"]);
    }

    [Fact]
    public void Worker_manager_with_differently_cased_sections_loads_with_the_live_identity()
    {
        var settings = new HostAgentSettings();
        var deployment = CreateServiceDeployment("omp_workermanager");

        var content = Assert.Single(ArtifactConfigurationFileWriter.WithBuiltInServiceAppConfiguration(
            [CreateFile("""
                {
                  "workerManager": {
                    "hostKey": "stale-host",
                    "RefreshSeconds": 60,
                    "hostAgentRpc": { "pipeName": "stale-pipe", "TimeoutSeconds": 99 }
                  }
                }
                """)],
            deployment,
            LiveConnectionString,
            settings)).FileContent;

        var configuration = Load(content);
        Assert.Equal("test-host", configuration["WorkerManager:HostKey"]);
        Assert.Equal("60", configuration["WorkerManager:RefreshSeconds"]);
        Assert.Equal(settings.ResolveRpcPipeName(), configuration["WorkerManager:HostAgentRpc:PipeName"]);
        Assert.Equal("99", configuration["WorkerManager:HostAgentRpc:TimeoutSeconds"]);
        Assert.Equal(LiveConnectionString, configuration["ConnectionStrings:OmpDb"]);
    }

    [Fact]
    public void Overlay_merge_ignores_key_case_only_for_appsettings_files()
    {
        const string baseContent = """{ "Feature": { "Enabled": false } }""";
        const string overlayContent = """{ "feature": { "enabled": true } }""";

        var appSettings = ArtifactConfigurationFileWriter.MergeOverlayJsonConfiguration(
            baseContent, overlayContent, "appsettings.Production.json");
        var otherFile = ArtifactConfigurationFileWriter.MergeOverlayJsonConfiguration(
            baseContent, overlayContent, "config/site.json");

        Assert.Equal("true", Load(appSettings)["Feature:Enabled"], ignoreCase: true);
        var other = JsonNode.Parse(otherFile)!.AsObject();
        Assert.False(other["Feature"]!["Enabled"]!.GetValue<bool>());
        Assert.True(other["feature"]!["enabled"]!.GetValue<bool>());
    }

    private static string WriteWeb(string artifactContent)
        => Assert.Single(ArtifactConfigurationFileWriter.WithBuiltInWebAppConfiguration(
            [CreateFile(artifactContent)],
            new WebAppDeploymentDescriptor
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
            },
            LiveConnectionString,
            new HostAgentSettings(),
            out _)).FileContent;

    private static string WriteService(
        string artifactContent,
        out ServiceAppDeploymentDescriptor deployment,
        out bool replaced)
    {
        deployment = CreateServiceDeployment("sample_backend");
        return Assert.Single(ArtifactConfigurationFileWriter.WithBuiltInServiceAppConfiguration(
            [CreateFile(artifactContent)],
            deployment,
            LiveConnectionString,
            new HostAgentSettings(),
            out replaced)).FileContent;
    }

    private static ServiceAppDeploymentDescriptor CreateServiceDeployment(string appInstanceKey)
        => new()
        {
            HostId = Guid.NewGuid(),
            HostKey = "test-host",
            AppInstanceId = Guid.NewGuid(),
            AppInstanceKey = appInstanceKey,
            ModuleInstanceKey = "module-test",
            DisplayName = "Test service app",
            ArtifactId = 42,
            Version = "1.0.0"
        };

    private static ArtifactConfigurationFileDescriptor CreateFile(string content)
        => new()
        {
            ArtifactConfigurationFileId = 1,
            ArtifactId = 42,
            RelativePath = "appsettings.json",
            FileContent = content
        };

    private static IConfigurationRoot Load(string content)
        => new ConfigurationBuilder()
            .AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(content)))
            .Build();
}

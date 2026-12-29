using System.Text.Json;
using System.Text.Json.Nodes;

namespace OpenModulePlatform.Installation.Tests;

/// <summary>
/// A HostAgent installed under an older prefix is recognised through the installation
/// profile's HostAgent:LegacyHostAgentServiceNamePrefixes, and the installer carries both
/// legacy lists into the HostAgent appsettings without dropping values already there.
/// "Legacy.*" is a made-up prefix used throughout.
/// </summary>
[Collection(InstallOutputTestCollection.Name)]
public sealed class LegacyServiceNamePrefixTests
{
    private static readonly HostAgentBootstrapServiceIdentity Identity =
        new("OMP.HostAgent", "OMP.HostAgent.1.2.3", @"C:\Program Files\OMP", "OMP HostAgent 1.2.3", "1.2.3");

    [Fact]
    public void KnownPrefixes_HaveOnlyPlatformPrefixesByDefault()
    {
        var prefixes = InstallationEngine.GetKnownHostAgentServiceNamePrefixes("OMP.HostAgent.1.2.3", legacyServiceNamePrefixes: null);

        Assert.Equal(
            new[] { "OMP.HostAgent", "OpenModulePlatform.HostAgent" }.Order(StringComparer.Ordinal),
            prefixes.Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void HostAgentServiceWithPrefixExists_RecognisesLegacyPrefixOnlyWhenConfigured(bool configured)
    {
        // The executable is not the HostAgent's, so only the service name can match.
        WindowsServiceCandidate[] services = [new("Legacy.HostAgent.0.9.0", @"C:\Other\Legacy.exe")];

        var exists = InstallationEngine.HostAgentServiceWithPrefixExists(
            "OMP.HostAgent",
            configured ? ["Legacy.HostAgent"] : [],
            () => services);

        Assert.Equal(configured, exists);
    }

    [Fact]
    public void ProfileOption_BindsFromBootstrapJson()
    {
        var config = JsonSerializer.Deserialize<BootstrapConfig>(
            """{"hostAgent":{"legacyHostAgentServiceNamePrefixes":["Legacy.HostAgent"],"legacyWorkerManagerServiceNamePrefixes":["Legacy.WorkerManager"]}}""",
            BootstrapConfigLoader.SerializerOptions)!;

        Assert.Equal(["Legacy.HostAgent"], config.HostAgent.LegacyHostAgentServiceNamePrefixes);
        Assert.Equal(["Legacy.WorkerManager"], config.HostAgent.LegacyWorkerManagerServiceNamePrefixes);
        Assert.Empty(new HostAgentInstallOptions().LegacyHostAgentServiceNamePrefixes);
        Assert.Empty(new HostAgentInstallOptions().LegacyWorkerManagerServiceNamePrefixes);
    }

    [Fact]
    public void SynchronizeHostAgentSettings_WritesConfiguredLegacyPrefixes()
    {
        var config = CreateConfig();
        config.HostAgent.LegacyHostAgentServiceNamePrefixes = ["Legacy.HostAgent"];
        config.HostAgent.LegacyWorkerManagerServiceNamePrefixes = ["Legacy.WorkerManager"];
        var settings = JsonNode.Parse("""{"HostAgent":{}}""")!;

        Synchronize(settings, config);

        var hostAgent = settings["HostAgent"]!.AsObject();
        Assert.Equal(["Legacy.HostAgent"], ReadStrings(hostAgent["LegacyHostAgentServiceNamePrefixes"]));
        Assert.Equal(["Legacy.WorkerManager"], ReadStrings(hostAgent["LegacyWorkerManagerServiceNamePrefixes"]));
    }

    [Fact]
    public void SynchronizeHostAgentSettings_KeepsExistingLegacyPrefixesOnUpgrade()
    {
        var config = CreateConfig();
        config.HostAgent.LegacyHostAgentServiceNamePrefixes = ["Second.HostAgent", "legacy.hostagent"];
        var settings = JsonNode.Parse("""
            {"hostAgent":{
              "legacyHostAgentServiceNamePrefixes":["Legacy.HostAgent"],
              "LegacyWorkerManagerServiceNamePrefixes":["Legacy.WorkerManager"]
            }}
            """)!;

        Synchronize(settings, config);

        var hostAgent = settings["hostAgent"]!.AsObject();
        // One key, under its canonical name, whatever casing the file used before.
        Assert.Single(hostAgent, property => property.Key.Equals("LegacyHostAgentServiceNamePrefixes", StringComparison.OrdinalIgnoreCase));
        Assert.True(hostAgent.ContainsKey("LegacyHostAgentServiceNamePrefixes"));
        Assert.Equal(["Legacy.HostAgent", "Second.HostAgent"], ReadStrings(hostAgent["LegacyHostAgentServiceNamePrefixes"]));
        // The profile does not list WorkerManager prefixes; the value on disk survives.
        Assert.Equal(["Legacy.WorkerManager"], ReadStrings(hostAgent["LegacyWorkerManagerServiceNamePrefixes"]));
    }

    [Fact]
    public void SynchronizeHostAgentSettings_NamesTheSavedPrefixesItRemoves()
    {
        var config = CreateConfig();
        config.HostAgent.LegacyHostAgentServiceNamePrefixes = ["Second.HostAgent"];
        var settings = JsonNode.Parse("""
            {"HostAgent":{"LegacyHostAgentServiceNamePrefixes":[5,"Legacy","Legacy.HostAgent"]}}
            """)!;
        var original = InstallOutput.Current;
        var progress = new CollectingProgress();
        InstallOutput.Current = progress;
        try
        {
            Synchronize(settings, config);
        }
        finally
        {
            InstallOutput.Current = original;
        }

        Assert.Equal(
            ["Legacy.HostAgent", "Second.HostAgent"],
            ReadStrings(settings["HostAgent"]!["LegacyHostAgentServiceNamePrefixes"]));
        Assert.Contains(progress.Lines, static line => line.Contains("not use: 5, Legacy.", StringComparison.Ordinal));
    }

    private sealed class CollectingProgress : IInstallProgress
    {
        public List<string> Lines { get; } = [];

        public void Info(string message) => Lines.Add(message);

        public void Error(string message) => Lines.Add(message);
    }

    [Fact]
    public void SynchronizeHostAgentSettings_AddsNothingWhenNoLegacyPrefixesExist()
    {
        var settings = JsonNode.Parse("""{"HostAgent":{}}""")!;

        Synchronize(settings, CreateConfig());

        var hostAgent = settings["HostAgent"]!.AsObject();
        Assert.False(hostAgent.ContainsKey("LegacyHostAgentServiceNamePrefixes"));
        Assert.False(hostAgent.ContainsKey("LegacyWorkerManagerServiceNamePrefixes"));
    }

    private static BootstrapConfig CreateConfig()
    {
        var config = new BootstrapConfig { ArtifactStoreRoot = Identity.InstallPath };
        config.Sql.Server = ".";
        return config;
    }

    private static void Synchronize(JsonNode settings, BootstrapConfig config)
    {
        var credentialPlan = InstallationEngine.CreateHostAgentCredentialPlan(config, Identity.InstallPath);
        InstallationEngine.SynchronizeHostAgentSettings(settings, config, credentialPlan, Identity);
    }

    private static string[] ReadStrings(JsonNode? node)
        => node!.AsArray().Select(static item => item!.GetValue<string>()).ToArray();
}

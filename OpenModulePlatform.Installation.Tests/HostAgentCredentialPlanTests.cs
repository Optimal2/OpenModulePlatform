using System.Text.Json.Nodes;

namespace OpenModulePlatform.Installation.Tests;

[Collection(InstallOutputTestCollection.Name)]
public sealed class HostAgentCredentialPlanTests : IDisposable
{
    private const string ServiceAccount = @"EXAMPLE\svc-hostagent";
    private const string PoolAccount = @"EXAMPLE\svc-pool";
    private const string ServiceAppAccount = @"EXAMPLE\svc-app";
    private const string SyntheticPassword = "synthetic-password";

    private readonly string _installPath = Path.Join(
        Path.GetTempPath(),
        "omp-credential-plan-tests-" + Guid.NewGuid().ToString("N"));

    public HostAgentCredentialPlanTests() => Directory.CreateDirectory(_installPath);

    private string SettingsPath => Path.Join(_installPath, "appsettings.Production.json");

    private string StorePath => Path.Join(_installPath, "custom.credentials.json");

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_installPath))
            {
                Directory.Delete(_installPath, recursive: true);
            }
        }
        catch (IOException ex)
        {
            System.Diagnostics.Debug.WriteLine(ex);
        }
        catch (UnauthorizedAccessException ex)
        {
            System.Diagnostics.Debug.WriteLine(ex);
        }
    }

    [Fact]
    public async Task BlankPasswordsKeepTheStoredCredentialReferences()
    {
        WriteExistingSettings();

        var hostAgent = await RefreshSettingsAsync(CreateConfig());

        Assert.Equal("custom:self-upgrade", Text(hostAgent["SelfUpgrade"]!["ServiceAccountPasswordCredentialKey"]));
        Assert.Equal("custom:pool", Text(hostAgent["IisAppPoolPasswordCredentialKey"]));
        Assert.Equal("custom:app", Text(hostAgent["ServiceAppPasswordCredentialKey"]));
        Assert.Equal(
            "custom:portal",
            InstallationEngine.GetJsonStringProperty(
                hostAgent["IisAppPoolOverrides"]!["portal"],
                "PasswordCredentialKey"));

        var store = hostAgent["CredentialStore"]!;
        Assert.Equal("PortalAdminApproved", Text(store["AutomationMode"]));
        Assert.Equal(StorePath, Text(store["FilePath"]));
        Assert.Equal("custom-entropy", Text(store["EntropyPurpose"]));
    }

    [Fact]
    public async Task ChangedAccountDoesNotKeepTheOldReference()
    {
        WriteExistingSettings();
        var config = CreateConfig();
        config.HostAgent.IisAppPoolUserName = @"EXAMPLE\svc-new-pool";

        var hostAgent = await RefreshSettingsAsync(config);

        Assert.Equal(string.Empty, Text(hostAgent["IisAppPoolPasswordCredentialKey"]));
        Assert.Equal("custom:self-upgrade", Text(hostAgent["SelfUpgrade"]!["ServiceAccountPasswordCredentialKey"]));
    }

    [Fact]
    public async Task ProfileCanStillTurnTheStoreOff()
    {
        WriteExistingSettings();
        var config = CreateConfig();
        config.HostAgent.CredentialStore.AutomationMode = "Disabled";

        var hostAgent = await RefreshSettingsAsync(config);

        Assert.Equal("Disabled", Text(hostAgent["CredentialStore"]!["AutomationMode"]));
        Assert.Equal(string.Empty, Text(hostAgent["SelfUpgrade"]!["ServiceAccountPasswordCredentialKey"]));
    }

    [Fact]
    public async Task UnreadableExistingSettingsAreReplaced()
    {
        File.WriteAllText(SettingsPath, "{ not json");

        var hostAgent = await RefreshSettingsAsync(CreateConfig());

        Assert.Equal("Disabled", Text(hostAgent["CredentialStore"]!["AutomationMode"]));
    }

    [Theory]
    [InlineData("stored:app")]
    [InlineData("")]
    public void ServiceAccountPasswordIsNotStoredForAnotherServiceAppAccount(string credentialKey)
    {
        var config = CreateConfig();
        config.HostAgent.ServiceAccountPassword = SyntheticPassword;
        config.HostAgent.ServiceAppPasswordCredentialKey = credentialKey;

        var plan = InstallationEngine.CreateHostAgentCredentialPlan(config, _installPath);

        Assert.Equal(credentialKey, plan.DefaultServiceAppCredentialKey);
        var credential = Assert.Single(plan.Credentials);
        Assert.Equal(ServiceAccount, credential.UserName);
    }

    [Theory]
    [InlineData("")]
    [InlineData(ServiceAccount)]
    [InlineData("svc-hostagent@example.test")]
    public void ServiceAppWithTheServiceAccountReusesItsCredential(string serviceAppUserName)
    {
        var config = CreateConfig();
        config.HostAgent.ServiceAccountPassword = SyntheticPassword;
        config.HostAgent.ServiceAppUserName = serviceAppUserName;

        var plan = InstallationEngine.CreateHostAgentCredentialPlan(config, _installPath);

        Assert.Equal("hostagent:self-upgrade", plan.DefaultServiceAppCredentialKey);
        Assert.All(plan.Credentials, credential => Assert.Equal(SyntheticPassword, credential.Password));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("""{"HostAgent":{"LocalArtifactCacheRoot":"{HostAgent.LocalArtifactCacheRoot}"}}""")]
    public async Task BlankArtifactCacheRootGetsTheDefault(string? appSettings)
    {
        var config = CreateConfig();
        config.HostAgent.AppSettings = appSettings is null ? null : JsonNode.Parse(appSettings);

        var hostAgent = await RefreshSettingsAsync(config);

        Assert.Equal(Path.Join(_installPath, "ArtifactCache"), Text(hostAgent["LocalArtifactCacheRoot"]));
    }

    [Fact]
    public async Task ConfiguredArtifactCacheRootIsUsed()
    {
        var configured = Path.Join(_installPath, "configured-cache");
        var config = CreateConfig();
        config.HostAgent.LocalArtifactCacheRoot = configured;

        var hostAgent = await RefreshSettingsAsync(config);

        Assert.Equal(configured, Text(hostAgent["LocalArtifactCacheRoot"]));
    }

    [Fact]
    public async Task GeneratedDefaultSettingsHaveNoKeysThatDifferOnlyByCase()
    {
        await RefreshSettingsAsync(CreateConfig());

        var settings = JsonNode.Parse(await File.ReadAllTextAsync(SettingsPath));

        AssertKeysAreUniqueIgnoringCase(settings);
    }

    private static void AssertKeysAreUniqueIgnoringCase(JsonNode? node)
    {
        if (node is JsonObject obj)
        {
            var keys = obj.Select(static property => property.Key).ToArray();
            Assert.Equal(keys.Distinct(StringComparer.OrdinalIgnoreCase), keys);
            foreach (var property in obj)
            {
                AssertKeysAreUniqueIgnoringCase(property.Value);
            }
        }
        else if (node is JsonArray array)
        {
            foreach (var item in array)
            {
                AssertKeysAreUniqueIgnoringCase(item);
            }
        }
    }

    private static string Text(JsonNode? node) => node!.GetValue<string>();

    private BootstrapConfig CreateConfig()
    {
        var config = new BootstrapConfig { ArtifactStoreRoot = Path.Join(_installPath, "store") };
        config.HostAgent.ServiceAccountName = ServiceAccount;
        config.HostAgent.IisAppPoolUserName = PoolAccount;
        config.HostAgent.ServiceAppUserName = ServiceAppAccount;
        config.HostAgent.IisAppPoolOverrides["portal"] = new IisAppPoolIdentityOptions { UserName = PoolAccount };
        return config;
    }

    private void WriteExistingSettings()
    {
        var settings = new JsonObject
        {
            ["HostAgent"] = new JsonObject
            {
                ["IisAppPoolUserName"] = PoolAccount,
                ["IisAppPoolPasswordCredentialKey"] = "custom:pool",
                ["IisAppPoolOverrides"] = new JsonObject
                {
                    ["portal"] = new JsonObject
                    {
                        ["userName"] = PoolAccount,
                        ["passwordCredentialKey"] = "custom:portal"
                    }
                },
                ["ServiceAppUserName"] = ServiceAppAccount,
                ["ServiceAppPasswordCredentialKey"] = "custom:app",
                ["SelfUpgrade"] = new JsonObject
                {
                    ["ServiceAccountName"] = ServiceAccount,
                    ["ServiceAccountPasswordCredentialKey"] = "custom:self-upgrade"
                },
                ["CredentialStore"] = new JsonObject
                {
                    ["AutomationMode"] = "PortalAdminApproved",
                    ["FilePath"] = StorePath,
                    ["ProtectionScope"] = "LocalMachine",
                    ["EntropyPurpose"] = "custom-entropy"
                }
            }
        };
        File.WriteAllText(SettingsPath, settings.ToJsonString());
    }

    private async Task<JsonNode> RefreshSettingsAsync(BootstrapConfig config)
    {
        var identity = new HostAgentBootstrapServiceIdentity(
            "OMP.HostAgent",
            "OMP.HostAgent.1.2.3",
            _installPath,
            "OMP HostAgent 1.2.3",
            "1.2.3");
        await InstallationEngine.WriteHostAgentSettingsAsync(config, _installPath, identity);
        return JsonNode.Parse(await File.ReadAllTextAsync(SettingsPath))!["HostAgent"]!;
    }
}

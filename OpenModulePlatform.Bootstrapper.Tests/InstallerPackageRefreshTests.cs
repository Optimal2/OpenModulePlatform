using System.Text.Json;
using System.Text.Json.Nodes;

namespace OpenModulePlatform.Bootstrapper.Tests;

/// <summary>
/// An installer package refresh replaces the whole package root, so everything the
/// operator owns must be carried into the generated package before the swap, and no
/// credential may follow the refreshed bootstrap config into it.
/// </summary>
public sealed class InstallerPackageRefreshTests : IDisposable
{
    private const string Secret = "synthetic-secret";

    private readonly string _testRoot = Path.Join(
        Path.GetTempPath(),
        "omp-package-refresh-tests-" + Guid.NewGuid().ToString("N"));

    private string Current => Path.Join(_testRoot, "current");

    private string Generated => Path.Join(_testRoot, "generated");

    public void Dispose()
    {
        if (Directory.Exists(_testRoot))
        {
            Directory.Delete(_testRoot, recursive: true);
        }
    }

    [Fact]
    public void Merge_KeepsPackageLocalHostProfiles()
    {
        WriteFile(Current, "hosts/A/bootstrap.json", "current-a");
        WriteFile(Current, "hosts/A/package.psd1", "package-a");
        WriteFile(Current, "hosts/B/bootstrap.json", """{ "name": "current-b" }""");
        WriteFile(Current, "hosts/B/sql/host.sql", "sql-b");
        // The merged config of the active profile is written before the data merge.
        WriteFile(Generated, "hosts/A/bootstrap.json", "\"merged-a\"");

        Program.MergeCurrentPackageData(Current, Generated, Path.Join(Current, "hosts", "A", "bootstrap.json"));

        Assert.Equal("\"merged-a\"", ReadGenerated("hosts/A/bootstrap.json"));
        Assert.Equal("package-a", ReadGenerated("hosts/A/package.psd1"));
        Assert.Equal("current-b", JsonNode.Parse(ReadGenerated("hosts/B/bootstrap.json"))!["name"]!.GetValue<string>());
        Assert.Equal("sql-b", ReadGenerated("hosts/B/sql/host.sql"));
    }

    [Fact]
    public void Merge_RemovesPasswordsFromEveryCarriedOverProfile()
    {
        WriteFile(
            Current,
            "hosts/B/bootstrap.json",
            $$"""
            {
              // Comments are allowed in profiles.
              "sql": { "server": "example-db", "password": "{{Secret}}" },
              "hostAgent": { "serviceAccountPassword": "{{Secret}}", },
            }
            """);
        WriteFile(
            Current,
            "hosts/B/package.psd1",
            $"@{{\n    SqlServer = 'example-db'\n    SqlPassword = '{Secret}'\n    RunAsPassword = \"{Secret}\"\n}}\n");
        WriteFile(Current, "data/profiles/B/bootstrap.json", $$"""{ "sql": { "password": "{{Secret}}" } }""");

        Program.MergeCurrentPackageData(Current, Generated, Path.Join(Current, "hosts", "A", "bootstrap.json"));

        var profile = ReadGenerated("hosts/B/bootstrap.json");
        Assert.DoesNotContain(Secret, profile, StringComparison.Ordinal);
        Assert.Equal("example-db", JsonNode.Parse(profile)!["sql"]!["server"]!.GetValue<string>());
        Assert.Equal(
            "@{\n    SqlServer = 'example-db'\n    SqlPassword = ''\n    RunAsPassword = ''\n}\n",
            ReadGenerated("hosts/B/package.psd1"));
        Assert.DoesNotContain(Secret, ReadGenerated("data/profiles/B/bootstrap.json"), StringComparison.Ordinal);
    }

    [Fact]
    public void Merge_RemovesPasswordsFromAJsonProfileInAnyCasing()
    {
        WriteFile(
            Current,
            "hosts/B/bootstrap.json",
            $$"""{ "Sql": { "Password": "{{Secret}}" }, "HOSTAGENT": { "ServiceAccountPassword": "{{Secret}}" } }""");

        Program.MergeCurrentPackageData(Current, Generated, Path.Join(Current, "hosts", "A", "bootstrap.json"));

        Assert.DoesNotContain(Secret, ReadGenerated("hosts/B/bootstrap.json"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("SqlPassword = @'\r\n<secret>\r\n'@", "SqlPassword = ''")]
    [InlineData("SqlPassword = @\"\n<secret>\n\"@", "SqlPassword = ''")]
    [InlineData("# SqlPassword = '<secret>'", "# SqlPassword = ''")]
    [InlineData("@{ User = 'example'; Password = '<secret>' }", "@{ User = 'example'; Password = '' }")]
    [InlineData("'Run As Password' = '<secret>'", "'Run As Password' = ''")]
    [InlineData("RunAsPassword = \"a`\"<secret>\"\nNext = 'kept'", "RunAsPassword = ''\nNext = 'kept'")]
    [InlineData("Database = 'Server=example-db;Pwd=<secret>;Encrypt=True'", "Database = 'Server=example-db;Pwd=;Encrypt=True'")]
    [InlineData("SqlPassword = ''\nNext = 'kept'", "SqlPassword = ''\nNext = 'kept'")]
    [InlineData("RequirePassword = $true\nNext = 'kept'", "RequirePassword = $true\nNext = 'kept'")]
    public void Merge_RemovesEveryPasswordFormFromADataFile(string content, string expected)
    {
        WriteFile(Current, "hosts/B/package.psd1", content.Replace("<secret>", Secret, StringComparison.Ordinal));

        Program.MergeCurrentPackageData(Current, Generated, Path.Join(Current, "hosts", "A", "bootstrap.json"));

        Assert.Equal(expected, ReadGenerated("hosts/B/package.psd1"));
    }

    [Fact]
    public void Merge_KeepsTheOtherCharactersOfAnAnsiDataFile()
    {
        var source = Path.Join(Current, "hosts", "B", "package.psd1");
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        File.WriteAllText(source, $"User = 'EXEMPEL\\\u00e5\u00e4\u00f6'\nPassword = '{Secret}'\n", System.Text.Encoding.Latin1);

        Program.MergeCurrentPackageData(Current, Generated, Path.Join(Current, "hosts", "A", "bootstrap.json"));

        Assert.Equal(
            "User = 'EXEMPEL\\\u00e5\u00e4\u00f6'\nPassword = ''\n",
            File.ReadAllText(Path.Join(Generated, "hosts", "B", "package.psd1"), System.Text.Encoding.Latin1));
    }

    [Fact]
    public void Merge_KeepsTheCommentsOfAProfileWithoutSecrets()
    {
        const string Profile = "{\n  // Kept.\n  \"sql\": { \"server\": \"example-db\", \"password\": \"\" },\n}\n";
        WriteFile(Current, "hosts/B/bootstrap.json", Profile);

        Program.MergeCurrentPackageData(Current, Generated, Path.Join(Current, "hosts", "A", "bootstrap.json"));

        Assert.Equal(Profile, ReadGenerated("hosts/B/bootstrap.json"));
    }

    [Fact]
    public void Merge_StopsAtAProfileThatCannotBeChecked()
    {
        WriteFile(Current, "hosts/B/bootstrap.json", $$"""{ "sql": { "password": "{{Secret}}" """);

        var failure = Assert.Throws<InvalidOperationException>(() =>
            Program.MergeCurrentPackageData(Current, Generated, Path.Join(Current, "hosts", "A", "bootstrap.json")));

        Assert.Contains("bootstrap.json", failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(Secret, failure.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Merge_KeepsHostDataOfTheActiveConfigBelowTheGeneratedFiles()
    {
        WriteFile(Current, "data/hosts/developer-laptop/artifacts/local.zip", "local");
        WriteFile(Current, "data/hosts/developer-laptop/sql/generated.sql", "old");
        WriteFile(Current, "data/hosts/other/sql/other.sql", "other");
        WriteFile(Generated, "data/hosts/bootstrap.local.sample/sql/generated.sql", "new");

        Program.MergeCurrentPackageData(Current, Generated, Path.Join(Current, "configs", "developer-laptop.json"));

        Assert.Equal("local", ReadGenerated("data/hosts/developer-laptop/artifacts/local.zip"));
        Assert.Equal("new", ReadGenerated("data/hosts/developer-laptop/sql/generated.sql"));
        Assert.Equal("other", ReadGenerated("data/hosts/other/sql/other.sql"));
    }

    [Fact]
    public void Merge_KeepsHostDataWhenTheSampleConfigIsActive()
    {
        WriteFile(Current, "data/hosts/bootstrap.local.sample/files/local.txt", "local");
        WriteFile(Current, "data/hosts/bootstrap.local.sample/sql/generated.sql", "old");
        WriteFile(Generated, "data/hosts/bootstrap.local.sample/sql/generated.sql", "new");

        Program.MergeCurrentPackageData(
            Current,
            Generated,
            Path.Join(Current, "configs", "bootstrap.local.sample.json"));

        Assert.Equal("local", ReadGenerated("data/hosts/bootstrap.local.sample/files/local.txt"));
        Assert.Equal("new", ReadGenerated("data/hosts/bootstrap.local.sample/sql/generated.sql"));
    }

    [Fact]
    public void Merge_KeepsProfileData()
    {
        WriteFile(Current, "data/profiles/developer-laptop/sql/profile.sql", "profile");

        Program.MergeCurrentPackageData(Current, Generated, Path.Join(Current, "configs", "developer-laptop.json"));

        Assert.Equal("profile", ReadGenerated("data/profiles/developer-laptop/sql/profile.sql"));
    }

    [Fact]
    public void Redaction_RemovesEverySecretAndKeepsTheOtherSettings()
    {
        var config = new BootstrapConfig();
        config.Sql.Password = Secret;
        config.Security.PortableEncryptionKey = Secret;
        config.HostAgent.ServiceAccountPassword = Secret;
        config.HostAgent.ServiceAppPassword = Secret;
        config.HostAgent.IisAppPoolPassword = Secret;
        config.HostAgent.IisAppPoolOverrides["portal"] = new IisAppPoolIdentityOptions
        {
            UserName = "example-pool",
            Password = Secret
        };
        config.HostAgent.ServiceAppIdentityOverrides["worker"] = new ServiceAppIdentityOptions
        {
            UserName = "example-worker",
            Password = Secret
        };
        config.HostAgent.AppSettings = JsonNode.Parse(
            $$"""
            {
              "ConnectionStrings": {
                "OmpDb": "Server=example-db;Database=Example;User ID=example;Password={{Secret}}",
                "Trusted": "Server=example-db;Integrated Security=True",
                "Malformed": "Server=example-db;Broken;Pwd={{Secret}}"
              },
              "HostAgent": {
                "RequirePassword": true,
                "SelfUpgrade": { "serviceaccountpassword": "{{Secret}}" },
                "Targets": [ { "Password": "{{Secret}}" }, "Server=other;PWD={{Secret}}" ]
              }
            }
            """);

        var json = Program.RedactRedistributablePackageConfigSecrets(
            JsonSerializer.Serialize(config, InstallationEngine.JsonOptions));

        Assert.DoesNotContain(Secret, json, StringComparison.Ordinal);
        var hostAgent = JsonNode.Parse(json)!["hostAgent"]!;
        Assert.Equal("example-pool", hostAgent["iisAppPoolOverrides"]!["portal"]!["userName"]!.GetValue<string>());
        Assert.Equal("example-worker", hostAgent["serviceAppIdentityOverrides"]!["worker"]!["userName"]!.GetValue<string>());
        var connectionStrings = hostAgent["appSettings"]!["ConnectionStrings"]!;
        Assert.Contains(
            "Server=example-db",
            connectionStrings["OmpDb"]!.GetValue<string>(),
            StringComparison.OrdinalIgnoreCase);
        Assert.Equal(
            "Server=example-db;Integrated Security=True",
            connectionStrings["Trusted"]!.GetValue<string>());
        Assert.True(hostAgent["appSettings"]!["HostAgent"]!["RequirePassword"]!.GetValue<bool>());
    }

    [Theory]
    [InlineData("DbPassword")]
    [InlineData("DbPwd")]
    [InlineData("smtp_PWD")]
    public void Redaction_RemovesPasswordKeysFromTheAppSettings(string key)
    {
        var json = Program.RedactRedistributablePackageConfigSecrets(
            $$"""{"hostAgent":{"appSettings":{"Section":{"{{key}}":"example-value","Server":"example-db" } } } }""");

        var section = JsonNode.Parse(json)!["hostAgent"]!["appSettings"]!["Section"]!;
        Assert.Equal(string.Empty, section[key]!.GetValue<string>());
        Assert.Equal("example-db", section["Server"]!.GetValue<string>());
    }

    [Fact]
    public async Task RefreshRun_LeavesTheCallerFreeAndAsksBeforeClosing()
    {
        using var release = new ManualResetEventSlim();
        var run = new Program.InstallerRefreshRun();

        var refresh = run.RunAsync(() =>
        {
            // Bounded, so a refresh that runs on the calling thread fails the test instead of hanging it.
            release.Wait(TimeSpan.FromSeconds(10));
            return Task.CompletedTask;
        });

        Assert.False(refresh.IsCompleted);
        Assert.False(run.MayClose(static () => false));
        Assert.True(run.MayClose(static () => true));

        release.Set();
        Assert.Null(await refresh);
        Assert.True(run.MayClose(static () => false));
    }

    [Fact]
    public async Task RefreshRun_ReturnsTheFailureAndAllowsClosing()
    {
        var run = new Program.InstallerRefreshRun();

        var failure = await run.RunAsync(static () => throw new InvalidOperationException("build failed"));

        Assert.Equal("build failed", Assert.IsType<InvalidOperationException>(failure).Message);
        Assert.True(run.MayClose(static () => false));
    }

    private static void WriteFile(string root, string relativePath, string content)
    {
        var path = Path.GetFullPath(Path.Join(root, relativePath));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private string ReadGenerated(string relativePath)
        => File.ReadAllText(Path.Join(Generated, relativePath));
}

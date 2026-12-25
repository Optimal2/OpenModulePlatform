namespace OpenModulePlatform.Installation.Tests;

[Collection(InstallOutputTestCollection.Name)]
public sealed class RuntimeAccountAccessTests : IDisposable
{
    private readonly string _directory = Path.Join(Path.GetTempPath(), "omp-account-access-" + Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData(@".\svc-omp")]
    [InlineData("svc-omp")]
    public void Local_account_is_first_tried_by_its_machine_qualified_name(string configuredName)
    {
        var candidates = InstallationEngine.ResolveWindowsAccountNameCandidates(configuredName).ToList();

        Assert.Equal([Environment.MachineName + @"\svc-omp", configuredName], candidates);
    }

    [Theory]
    [InlineData(@"contoso.example\svc-omp")]
    [InlineData("svc-omp@contoso.example")]
    public void Domain_account_keeps_its_domain_candidates(string configuredName)
    {
        var candidates = InstallationEngine.ResolveWindowsAccountNameCandidates(configuredName).ToList();

        Assert.Equal([@"CONTOSO\svc-omp", configuredName], candidates);
    }

    [Theory]
    [InlineData("ApplicationPoolIdentity")]
    [InlineData("LocalSystem")]
    public void Built_in_identity_is_not_treated_as_a_local_account(string configuredName)
    {
        var candidates = InstallationEngine.ResolveWindowsAccountNameCandidates(configuredName).ToList();

        Assert.Equal([configuredName], candidates);
        Assert.Empty(InstallationEngine.GroupAccountNameSpellings([configuredName]));
    }

    [Fact]
    public void Every_configured_account_gets_access()
    {
        var accounts = InstallationEngine.GroupAccountNameSpellings(
            [@"CONTOSO\portal-pool", @"CONTOSO\module-pool", @"contoso\PORTAL-POOL"]);
        var granted = new List<string>();

        InstallationEngine.EnsureDirectoryAccess(_directory, accounts, "M", required: true, (_, arguments) =>
        {
            granted.Add(arguments[2]);
            return new ProcessResult(0, string.Empty, string.Empty);
        });

        Assert.Equal([@"CONTOSO\portal-pool:(OI)(CI)(M)", @"CONTOSO\module-pool:(OI)(CI)(M)"], granted);
    }

    [Fact]
    public void Required_access_fails_when_one_account_cannot_be_granted()
    {
        var accounts = InstallationEngine.GroupAccountNameSpellings([@"CONTOSO\portal-pool", @"CONTOSO\module-pool"]);

        var failure = Assert.Throws<InvalidOperationException>(() => InstallationEngine.EnsureDirectoryAccess(
            _directory,
            accounts,
            "M",
            required: true,
            (_, arguments) => new ProcessResult(
                arguments[2].Contains("module-pool", StringComparison.Ordinal) ? 1332 : 0,
                string.Empty,
                string.Empty)));

        Assert.Contains(@"CONTOSO\module-pool", failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("portal-pool", failure.Message, StringComparison.Ordinal);
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }
}

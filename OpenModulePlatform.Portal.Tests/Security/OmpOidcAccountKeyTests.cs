using System.Security.Claims;
using OpenModulePlatform.Web.Shared.Options;
using OpenModulePlatform.Web.Shared.Security;

namespace OpenModulePlatform.Portal.Tests.Security;

public sealed class OmpOidcAccountKeyTests
{
    [Fact]
    public void Resolve_WhenTwoSubjectsShareADisplayName_SharesNoAccountKey()
    {
        var first = Resolve(new Claim("sub", "subject-1"), new Claim("name", "Anna Example"));
        var second = Resolve(new Claim("sub", "subject-2"), new Claim("name", "Anna Example"));

        Assert.Equal("Anna Example", second.UserName);
        AssertNoSharedKey(first, second);
    }

    [Theory]
    [InlineData("anna@contoso.example", "upn")]
    [InlineData(@"CONTOSO\anna", "unique_name")]
    public void Resolve_WhenDisplayNameLooksLikeAnotherAccount_SharesNoAccountKey(
        string accountName,
        string accountClaimType)
    {
        var owner = Resolve(new Claim("sub", "subject-1"), new Claim(accountClaimType, accountName));
        var other = Resolve(new Claim("sub", "subject-2"), new Claim("name", accountName));

        Assert.Contains(accountName, owner.ProviderUserKeyCandidates);
        AssertNoSharedKey(owner, other);
    }

    [Fact]
    public void Resolve_WhenSamAccountNameClaimIsPresent_BareShortNameIsNotAnAccountKey()
    {
        var resolved = Resolve(new Claim("sub", "subject-1"), new Claim("samaccountname", "jdoe"));

        Assert.DoesNotContain("jdoe", resolved.ProviderUserKeyCandidates);
        Assert.DoesNotContain("name:jdoe", resolved.ProviderUserKeyCandidates);
        // The short name stays available for role matching, not for account selection.
        Assert.Contains("jdoe", resolved.UserPrincipalCandidates);
    }

    [Fact]
    public void Resolve_WhenSamAccountNameClaimIsPresent_KeepsDomainQualifiedFormAsAccountKey()
    {
        var resolved = Resolve(
            new Claim("sub", "subject-1"),
            new Claim("samaccountname", "jdoe"),
            new Claim("domain", "CORP"));

        Assert.Contains(@"CORP\jdoe", resolved.ProviderUserKeyCandidates);
        Assert.Contains(@"name:CORP\jdoe", resolved.ProviderUserKeyCandidates);
    }

    [Fact]
    public void Resolve_WhenTwoSubjectsShareSamAccountNameInDifferentDomains_SharesNoAccountKey()
    {
        var first = Resolve(
            new Claim("sub", "subject-1"),
            new Claim("samaccountname", "jdoe"),
            new Claim("domain", "CORP"));
        var second = Resolve(
            new Claim("sub", "subject-2"),
            new Claim("samaccountname", "jdoe"),
            new Claim("domain", "PARTNER"));

        AssertNoSharedKey(first, second);
    }

    private static void AssertNoSharedKey(OmpOidcResolvedClaims first, OmpOidcResolvedClaims second)
        => Assert.Empty(first.ProviderUserKeyCandidates.Intersect(
            second.ProviderUserKeyCandidates,
            StringComparer.OrdinalIgnoreCase));

    private static OmpOidcResolvedClaims Resolve(params Claim[] claims)
    {
        var identity = new ClaimsIdentity(
            [new Claim("iss", "https://issuer.example"), .. claims],
            "oidc");
        var resolved = OmpOidcClaimResolver.Resolve(new ClaimsPrincipal(identity), new OmpOidcOptions());

        Assert.NotNull(resolved);
        return resolved;
    }
}

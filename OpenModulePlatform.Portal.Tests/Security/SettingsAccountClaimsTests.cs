using System.Security.Claims;
using OpenModulePlatform.Portal.Pages.Account;
using OpenModulePlatform.TestSupport;
using OpenModulePlatform.Web.Shared.Security;
using OpenModulePlatform.Web.Shared.Services;

namespace OpenModulePlatform.Portal.Tests.Security;

public sealed class SettingsAccountClaimsTests
{
    [Fact]
    public void CreatedAccount_WhenSessionIsRefreshed_PassesSessionValidation()
    {
        var stamp = Guid.NewGuid();
        var source = CreateIdentity(new Claim(OmpAuthDefaults.ProviderClaimType, "AD"));

        var refreshed = SettingsModel.BuildRefreshedIdentity(source, "Test User", userId: 42, stamp);

        Assert.Equal("AD", refreshed.FindFirst(OmpAuthDefaults.ProviderClaimType)?.Value);
        AssertAccountClaims(refreshed, "42", stamp);
    }

    [Fact]
    public void CreatedAccount_WhenSessionHasOldAccountClaims_ReplacesThem()
    {
        var stamp = Guid.NewGuid();
        var source = CreateIdentity(
            new Claim(OmpAuthDefaults.UserIdClaimType, "7"),
            new Claim(OmpAuthDefaults.SecurityStampClaimType, Guid.NewGuid().ToString()));

        var refreshed = SettingsModel.BuildRefreshedIdentity(source, "Test User", userId: 42, stamp);

        AssertAccountClaims(refreshed, "42", stamp);
    }

    [Fact]
    public void DisplayNameChange_WhenSessionIsRefreshed_KeepsAccountClaims()
    {
        var stamp = Guid.NewGuid();
        var source = CreateIdentity(
            new Claim(OmpAuthDefaults.UserIdClaimType, "42"),
            new Claim(OmpAuthDefaults.SecurityStampClaimType, stamp.ToString()));

        var refreshed = SettingsModel.BuildRefreshedIdentity(source, "New Name", userId: null, securityStamp: null);

        Assert.Equal("New Name", refreshed.Name);
        AssertAccountClaims(refreshed, "42", stamp);
    }

    [Fact]
    public void AccountCreation_ReadsTheStampOfTheCreatedAccount()
    {
        var body = MethodBody(
            "public async Task<IActionResult> OnPostCreateAccount",
            "public async Task<IActionResult> OnPostSystem");

        Assert.Contains("_accountStates.GetAccountStateAsync(userId, ct)", body, StringComparison.Ordinal);
    }

    [Fact]
    public void ProvisioningMode_DistinguishesReadFailureFromUnset()
    {
        var body = MethodBody(
            "private async Task<ExternalUserProvisioningMode> GetExternalUserProvisioningModeAsync",
            "private async Task<bool> IsAuthenticatedUsersProvisioningTriggerAllowedAsync");

        Assert.Contains("ReadGlobalStringAsync", body, StringComparison.Ordinal);
        Assert.Contains("read.Failed", body, StringComparison.Ordinal);
        Assert.Contains("return ExternalUserProvisioningMode.Unavailable;", body, StringComparison.Ordinal);
    }

    // One claim of each kind, and the session check accepts the stamp.
    private static void AssertAccountClaims(ClaimsIdentity identity, string userId, Guid stamp)
    {
        Assert.Equal(userId, Assert.Single(identity.FindAll(OmpAuthDefaults.UserIdClaimType)).Value);
        var stampClaim = Assert.Single(identity.FindAll(OmpAuthDefaults.SecurityStampClaimType)).Value;
        Assert.Equal(stamp.ToString(), stampClaim);
        Assert.False(OmpSessionRevocationValidator.ShouldReject(
            new OmpSessionAccountState(1, stamp), stampClaim, out _));
    }

    private static ClaimsIdentity CreateIdentity(params Claim[] claims)
        => new([new Claim(ClaimTypes.Name, "Old Name"), .. claims], OmpAuthDefaults.AuthenticationScheme);

    private static string MethodBody(string startMarker, string endMarker)
    {
        var source = OmpRepositoryFiles.ReadRepositoryTextFile(
            "OpenModulePlatform.Portal", "Pages", "Account", "Settings.cshtml.cs");
        var start = source.IndexOf(startMarker, StringComparison.Ordinal);
        Assert.True(start >= 0, startMarker);
        var end = source.IndexOf(endMarker, start, StringComparison.Ordinal);
        Assert.True(end > start, endMarker);
        return source[start..end];
    }
}

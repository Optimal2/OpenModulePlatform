using OpenModulePlatform.Web.Shared.Web;

namespace OpenModulePlatform.Portal.Tests.Security;

public sealed class OmpUrlSafetySanitizeHrefTests
{
    [Theory]
    [InlineData("https://reports.example/view?dept=R%26D&year=2026")]
    [InlineData("https://reports.example/view?phone=%2B46")]
    [InlineData("https://sso.example/login?next=https%3A%2F%2Fapp.example%2F%3Fa%3D1%26b%3D2")]
    public void SanitizeHref_KeepsPercentEncodingInAbsoluteUrls(string url)
        => Assert.Equal(url, OmpUrlSafety.SanitizeHref(url));

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("data:text/html,x")]
    [InlineData("//evil.example/x")]
    public void SanitizeHref_RejectsUnsafeValues(string url)
        => Assert.Null(OmpUrlSafety.SanitizeHref(url));
}

using Microsoft.AspNetCore.Http;
using OpenModulePlatform.Portal.Models;
using OpenModulePlatform.Portal.Services;
using OpenModulePlatform.Web.Shared.Navigation;
using OpenModulePlatform.Web.Shared.OpenDocViewer;
using OpenModulePlatform.Web.Shared.Options;

namespace OpenModulePlatform.Portal.Tests.Web;

public sealed class EscapedAppLinkTests
{
    private const string EscapedUrl = "https://apps.example.test/my%20app/a%2Fb?x=1%262&name=%C3%A5";
    private const string PlainUrl = "https://apps.example.test/app/page?x=1";

    [Theory]
    [InlineData(EscapedUrl)]
    [InlineData(PlainUrl)]
    public void ResolveHref_KeepsTheEscapingOfAnAbsoluteRoutePath(string url)
    {
        var href = AppLinkBuilder.ResolveHref(CreateRequest(), new PortalAppEntry { RoutePath = url });

        Assert.Equal(url, href);
    }

    [Theory]
    [InlineData(EscapedUrl)]
    [InlineData(PlainUrl)]
    public void ResolveHref_KeepsTheEscapingOfAnAbsolutePublicUrl(string url)
    {
        var href = AppLinkBuilder.ResolveHref(CreateRequest(), new PortalAppEntry { PublicUrl = url });

        Assert.Equal(url, href);
    }

    [Theory]
    [InlineData(EscapedUrl)]
    [InlineData(PlainUrl)]
    public void ToAbsoluteUrl_KeepsTheEscapingOfAnAbsoluteUrl(string url)
    {
        Assert.Equal(url, OpenDocViewerExampleBundleFactory.ToAbsoluteUrl(CreateRequest(), url));
        Assert.Equal(url, OpenDocViewerExampleBundleFactory.ToAbsoluteUrl(new Uri("https://portal.example.test/"), url));
    }

    [Fact]
    public void ToAbsoluteUrl_KeepsTheEscapingOfARelativeUrl()
    {
        var url = OpenDocViewerExampleBundleFactory.ToAbsoluteUrl(
            new Uri("https://portal.example.test/app/"),
            "files/my%20sample.pdf");

        Assert.Equal("https://portal.example.test/app/files/my%20sample.pdf", url);
    }

    [WindowsTheory]
    [InlineData("/", "/topbar/notifications/updates")]
    [InlineData("/portal", "/portal/topbar/notifications/updates")]
    public void FallbackTopBar_ConnectsToThePortalHub(string portalBaseUrl, string expected)
    {
        var model = PortalTopBarModelFactory.Create(new WebAppOptions
        {
            PortalTopBar = new PortalTopBarOptions { Enabled = true, PortalBaseUrl = portalBaseUrl }
        });

        Assert.Equal(expected, model.NotificationPushUrl);
    }

    private static HttpRequest CreateRequest()
    {
        var context = new DefaultHttpContext();
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("portal.example.test");
        return context.Request;
    }
}

using Microsoft.AspNetCore.Http;
using OpenModulePlatform.Portal.Options;
using OpenModulePlatform.Portal.Services;

namespace OpenModulePlatform.Portal.Tests.Services;

public sealed class ModuleFragmentRegisteredHttpOriginTests
{
    private const string RegisteredHttpModule = "http://module.example:8090/sample";

    [Fact]
    public void HttpsRequest_DoesNotUseARegisteredHttpOrigin()
    {
        var target = PortalModuleFragmentService.BuildTarget(
            CreateContext("https"), RegisteredHttpModule, "/widgets/overview", new ModuleFragmentWidgetOptions());

        Assert.Null(target);
    }

    [Theory]
    [InlineData("https", true)]
    [InlineData("http", false)]
    public void OptInOrHttpRequest_UsesTheRegisteredHttpOrigin(string scheme, bool allowInsecure)
    {
        var target = PortalModuleFragmentService.BuildTarget(
            CreateContext(scheme),
            RegisteredHttpModule,
            "/widgets/overview",
            new ModuleFragmentWidgetOptions { AllowInsecureInternalBaseUrl = allowInsecure });

        Assert.NotNull(target);
        Assert.Equal("http://module.example:8090/sample/widgets/overview", target.RequestUri.AbsoluteUri);
    }

    private static DefaultHttpContext CreateContext(string scheme)
    {
        var context = new DefaultHttpContext();
        context.Request.Scheme = scheme;
        context.Request.Host = new HostString("portal.example");
        context.Connection.LocalPort = 8088;
        return context;
    }
}

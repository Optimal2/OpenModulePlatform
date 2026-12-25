using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using OpenModulePlatform.Web.Shared.Mvc;

namespace OpenModulePlatform.Portal.Tests.Mvc;

public sealed class AntiforgeryFailureRedirectFilterTests
{
    [Theory]
    [InlineData("X-Requested-With", "XMLHttpRequest")]
    [InlineData("X-Requested-With", "xmlhttprequest")]
    [InlineData("Sec-Fetch-Mode", "cors")]
    [InlineData("Sec-Fetch-Mode", "same-origin")]
    public async Task OnResultExecutionAsync_WhenScriptRequest_KeepsBadRequest(string header, string value)
    {
        var result = await ExecuteAsync(header, value);

        Assert.IsType<AntiforgeryValidationFailedResult>(result);
    }

    [Theory]
    [InlineData("")]
    [InlineData("navigate")]
    public async Task OnResultExecutionAsync_WhenFormPost_RedirectsToPageWithFlag(string fetchMode)
    {
        var result = await ExecuteAsync("Sec-Fetch-Mode", fetchMode);

        var redirect = Assert.IsType<RedirectResult>(result);
        Assert.Equal("/portal/admin/banners?selectedKey=7&ompTokenExpired=1", redirect.Url);
    }

    private static async Task<IActionResult> ExecuteAsync(string header, string value)
    {
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Method = HttpMethods.Post;
        httpContext.Request.PathBase = "/portal";
        httpContext.Request.Path = "/admin/banners";
        httpContext.Request.QueryString = new QueryString("?selectedKey=7&handler=Save");
        if (value.Length > 0)
        {
            httpContext.Request.Headers[header] = value;
        }

        var actionContext = new ActionContext(httpContext, new RouteData(), new ActionDescriptor());
        var filters = new List<IFilterMetadata>();
        var controller = new object();
        var context = new ResultExecutingContext(
            actionContext,
            filters,
            new AntiforgeryValidationFailedResult(),
            controller);

        await new AntiforgeryFailureRedirectFilter().OnResultExecutionAsync(
            context,
            () => Task.FromResult(new ResultExecutedContext(actionContext, filters, context.Result, controller)));

        return context.Result;
    }
}

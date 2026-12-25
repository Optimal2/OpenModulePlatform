using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using OpenModulePlatform.Portal.Pages;
using OpenModulePlatform.Portal.Tests.Pages;
using OpenModulePlatform.TestSupport;
using OpenModulePlatform.Web.Shared.Localization;

namespace OpenModulePlatform.Portal.Tests.Web;

public sealed class StatusPagePostTests
{
    [Theory]
    [InlineData("404", StatusCodes.Status404NotFound)]
    [InlineData("403", StatusCodes.Status403Forbidden)]
    [InlineData("99", StatusCodes.Status500InternalServerError)]
    [InlineData(null, StatusCodes.Status500InternalServerError)]
    public void OnPageHandlerExecuting_WhenNoHandlerMatchesTheMethod_ShowsTheRouteStatusCode(
        string? routeValue,
        int expectedStatusCode)
    {
        using var services = new ServiceCollection()
            .AddLogging()
            .AddLocalization(options => options.ResourcesPath = "Resources")
            .BuildServiceProvider();
        var model = PageHandlerHarness.Prepare(new StatusModel(
            PageHandlerHarness.AnonymousOptions(),
            services.GetRequiredService<IStringLocalizer<SharedResource>>()));
        model.HttpContext.Request.Method = HttpMethods.Post;
        if (routeValue is not null)
        {
            model.PageContext.RouteData.Values["statusCode"] = routeValue;
        }

        model.OnPageHandlerExecuting(new PageHandlerExecutingContext(
            model.PageContext,
            new List<IFilterMetadata>(),
            handlerMethod: null,
            new Dictionary<string, object?>(),
            model));

        Assert.Equal(expectedStatusCode, model.Error.StatusCode);
        Assert.Equal(expectedStatusCode, model.Response.StatusCode);
        Assert.NotEmpty(model.Error.Title);
        Assert.NotEmpty(model.Error.Message);
    }

    [Fact]
    public void StatusModel_WhenReExecutedForAPost_SkipsAntiforgeryValidation()
    {
        Assert.Single(typeof(StatusModel).GetCustomAttributes(
            typeof(IgnoreAntiforgeryTokenAttribute),
            inherit: true));
    }

    [Fact]
    public void FallbackPages_AnswerEveryMethod()
    {
        var source = OmpRepositoryFiles.ReadRepositoryTextFile(
            "OpenModulePlatform.Web.Shared",
            "Extensions",
            "OmpWebHostingExtensions.cs");

        Assert.Contains("app.Map(\"/error\"", source, StringComparison.Ordinal);
        Assert.Contains("app.Map(\"/status/{statusCode:int}\"", source, StringComparison.Ordinal);
    }
}

using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using OpenModulePlatform.Portal.Pages;
using OpenModulePlatform.Web.Shared.Localization;

namespace OpenModulePlatform.Portal.Tests.Pages;

public sealed class ErrorPageReExecutionTests
{
    [Fact]
    public void OnPageHandlerExecuting_WhenNoHandlerMatchesTheMethod_FillsTheErrorModel()
    {
        using var services = new ServiceCollection()
            .AddLogging()
            .AddLocalization(options => options.ResourcesPath = "Resources")
            .BuildServiceProvider();
        var model = PageHandlerHarness.Prepare(new ErrorModel(
            PageHandlerHarness.AnonymousOptions(),
            services.GetRequiredService<IStringLocalizer<SharedResource>>()));
        model.HttpContext.Request.Method = HttpMethods.Post;

        model.OnPageHandlerExecuting(new PageHandlerExecutingContext(
            model.PageContext,
            new List<IFilterMetadata>(),
            handlerMethod: null,
            new Dictionary<string, object?>(),
            model));

        Assert.Equal(StatusCodes.Status500InternalServerError, model.Error.StatusCode);
        Assert.NotEmpty(model.Error.Title);
        Assert.NotEmpty(model.Error.Message);
    }

    [Fact]
    public void ErrorModel_WhenReExecutedForAPost_SkipsAntiforgeryValidation()
    {
        Assert.Single(typeof(ErrorModel).GetCustomAttributes(
            typeof(IgnoreAntiforgeryTokenAttribute),
            inherit: true));
    }
}

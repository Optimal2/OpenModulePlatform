using OpenModulePlatform.Web.Shared.Localization;
using OpenModulePlatform.Web.Shared.Models;
using OpenModulePlatform.Web.Shared.Options;
using OpenModulePlatform.Web.Shared.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;
using System.Globalization;

namespace OpenModulePlatform.Web.Shared.Pages;

[AllowAnonymous]
[IgnoreAntiforgeryToken]
public abstract class OmpStatusPageModelBase : PageModel
{
    private const int MaxHttpErrorStatusCode = 599;

    private readonly IOptions<WebAppOptions> _webAppOptions;
    private readonly IStringLocalizer<SharedResource> _localizer;

    protected OmpStatusPageModelBase(
        IOptions<WebAppOptions> webAppOptions,
        IStringLocalizer<SharedResource> localizer)
    {
        _webAppOptions = webAppOptions;
        _localizer = localizer;
    }

    public OmpErrorDisplayModel Error { get; private set; } = new();

    /// <summary>
    /// The status code middleware re-executes the pipeline with the failed request's own
    /// method, so a failed POST reaches this page without a matching handler.
    /// </summary>
    public override void OnPageHandlerExecuting(PageHandlerExecutingContext context)
    {
        base.OnPageHandlerExecuting(context);
        if (context.HandlerMethod is null)
        {
            // A missing or malformed value leaves zero, which OnGet shows as a server error.
            _ = int.TryParse(
                Convert.ToString(context.RouteData.Values["statusCode"], CultureInfo.InvariantCulture),
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out var statusCode);
            OnGet(statusCode);
        }
    }

    public virtual void OnGet(int statusCode)
    {
        var effectiveStatusCode = statusCode is >= StatusCodes.Status400BadRequest and <= MaxHttpErrorStatusCode
            ? statusCode
            : StatusCodes.Status500InternalServerError;

        Response.StatusCode = effectiveStatusCode;

        var feature = HttpContext.Features.Get<IStatusCodeReExecuteFeature>();
        var requestedUrl = feature is null
            ? null
            : string.Concat(feature.OriginalPathBase, feature.OriginalPath, feature.OriginalQueryString);
        var portalHref = OmpUrlPathHelper.CombinePortalHref(_webAppOptions.Value.PortalTopBar.PortalBaseUrl, "/");
        var appHomeHref = OmpUrlPathHelper.BuildAppHomeHref(HttpContext.Request.PathBase);

        Error = OmpErrorDisplayModelFactory.CreateForStatusCode(
            effectiveStatusCode,
            requestedUrl,
            portalHref,
            appHomeHref,
            _localizer,
            showBackButton: true);

        ViewData["Title"] = effectiveStatusCode switch
        {
            StatusCodes.Status403Forbidden => _localizer["StatusPageTitle403"].Value,
            StatusCodes.Status404NotFound => _localizer["StatusPageTitle404"].Value,
            _ => _localizer["StatusPageTitleDefault"].Value
        };
    }
}

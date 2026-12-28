// File: OpenModulePlatform.Auth/Program.cs
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Negotiate;
using Microsoft.AspNetCore.Localization;
using Microsoft.Extensions.Options;
using OpenModulePlatform.Auth.Services;
using OpenModulePlatform.Web.Shared.ActivityLog;
using OpenModulePlatform.Web.Shared.Extensions;
using OpenModulePlatform.Web.Shared.Localization;
using OpenModulePlatform.Web.Shared.Options;
using OpenModulePlatform.Web.Shared.Security;
using OpenModulePlatform.Web.Shared.Services;
using OpenModulePlatform.Web.Shared.Web;
using System.Globalization;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddOmpTime(builder.Configuration);
// Shared runtime-integrity check: the readiness probe fails when the
// .NET shared framework directory the process loaded is gone or
// incomplete. The same check backs the Portal's /health/ready.
builder.Services.AddOmpRuntimeIntegrityCheck();
var authWebAppOptions = new WebAppOptions
{
    DefaultCulture = "sv-SE",
    SupportedCultures = ["sv-SE", "en-US"]
};

// Bind the shared WebApp section so the forwarded-headers trust settings are configurable
// here too. This app hand-rolls its pipeline rather than using AddOmpWebDefaults, so it
// never picked up the R5-F6 policy -- and it is the only consumer of LoginThrottleService,
// which means the per-client-IP throttle was reading the proxy's address and the whole
// organization shared one lockout bucket (R8-INV-8).
builder.Configuration.GetSection(WebAppOptions.DefaultSectionName).Bind(authWebAppOptions);
builder.Services.AddOmpForwardedHeaders(authWebAppOptions);
var cultureSelectionService = new CultureSelectionService();

builder.AddOmpWebLogging();
builder.Services.AddLocalization(options => options.ResourcesPath = "Resources");
builder.Services.AddRazorPages()
    .AddViewLocalization()
    .AddDataAnnotationsLocalization(options =>
    {
        // App resource first, SharedResource as fallback - the same
        // composite-localizer pattern as OmpWebHostingExtensions so the
        // localized validation defaults stamped by
        // OmpValidationMetadataProvider resolve without duplicating them.
        options.DataAnnotationLocalizerProvider = static (_, factory) =>
            new OmpCompositeStringLocalizer(
                factory.Create(typeof(OpenModulePlatform.Auth.Localization.AuthResource)),
                factory.Create(typeof(SharedResource)));
    });

// DataAnnotations attributes without an explicit ErrorMessage (including the
// implicit Required for non-nullable reference types) get a localizable
// template stamped on, so their messages follow the request culture.
builder.Services.Configure<Microsoft.AspNetCore.Mvc.MvcOptions>(options =>
{
    options.ModelMetadataDetailsProviders.Add(new OmpValidationMetadataProvider());

    // A stale antiforgery token reloads the page instead of surfacing the
    // framework's empty 400 (which middleboxes can re-frame into a lone "0"
    // page) - login tabs left open are the most common way to hit this.
    options.Filters.Add(new OpenModulePlatform.Web.Shared.Mvc.AntiforgeryFailureRedirectFilter());
});
builder.Services.AddHttpContextAccessor();
builder.Services.AddMemoryCache();
builder.Services.AddSingleton<OpenModulePlatform.Auth.Services.LoginThrottleService>();
builder.Services.AddSingleton<SqlConnectionFactory>();
builder.Services.AddScoped<OmpConfigurationService>();
builder.Services.AddScoped<RbacService>();
builder.Services.AddScoped<OmpBrandingService>();
builder.Services.AddSingleton(cultureSelectionService);
builder.Services.AddSingleton<LocalPasswordHasher>();
builder.Services.AddSingleton<OpenModulePlatform.Auth.Services.IOmpLocalPasswordHasher>(sp =>
    new OpenModulePlatform.Auth.Services.OmpLocalPasswordHasher(sp.GetRequiredService<LocalPasswordHasher>()));
builder.Services.AddSingleton<WindowsPrincipalReader>();
builder.Services.Configure<WindowsPasswordAuthenticationOptions>(
    builder.Configuration.GetSection("OmpAuth:AlternateWindows"));
builder.Services.AddSingleton<WindowsPasswordAuthenticator>();
builder.Services.AddScoped<OmpAuthRepository>();
builder.Services.AddScoped<OmpAuthenticationPropertiesFactory>();
// User log: every sign-in and sign-out goes to omp_auth.ActivityLog in the
// shared envelope, read by the Portal's user log across modules. Only events
// with a known OMP user are written: a failed sign-in has no user to attribute.
builder.Services.AddOmpActivityLog(new ActivityLogOptions
{
    SchemaName = "omp_auth",
    ModuleKey = "omp_auth",
    AppKey = "omp-auth-web"
});
builder.Services.AddOmpCookieAuthentication(builder.Configuration);
var oidcProviderStatus = builder.Services.AddOmpOidcAuthentication(builder.Configuration);
var runningUnderIis = !string.IsNullOrWhiteSpace(
    Environment.GetEnvironmentVariable("ASPNETCORE_IIS_PHYSICAL_PATH"));

if (!runningUnderIis)
{
    builder.Services.AddAuthentication()
        .AddNegotiate();
}

builder.Services.AddAuthorization();
builder.Services.Configure<RequestLocalizationOptions>(options =>
{
    var supportedCultures = new[]
    {
        new CultureInfo("sv-SE"),
        new CultureInfo("en-US")
    };

    options.DefaultRequestCulture = new RequestCulture("sv-SE");
    options.SupportedCultures = supportedCultures;
    options.SupportedUICultures = supportedCultures;
    options.RequestCultureProviders =
    [
        new PreferredCultureRequestCultureProvider(authWebAppOptions, cultureSelectionService),
        new CookieRequestCultureProvider(),
        new AcceptLanguageHeaderRequestCultureProvider()
    ];
});

var app = builder.Build();

// R5-F6. AddOmpForwardedHeaders above registers the options, but this app builds its
// pipeline by hand instead of going through OmpWebHostingExtensions, and it never called
// the middleware -- so the options were configured and then read by nobody. Behind a
// reverse proxy every request therefore carried the proxy's address, and
// LoginThrottleService, whose only consumer is this app, keyed its lockout bucket on it:
// one organization, one shared bucket, so a single wrong password anywhere locked
// everyone out and a distributed guess was never throttled at all.
//
// It runs first, before anything reads RemoteIpAddress. Ordering matches the shared
// pipeline in OmpWebHostingExtensions, and the same UseForwardedHeaders flag gates it.
if (authWebAppOptions.UseForwardedHeaders)
{
    app.UseForwardedHeaders();
}

app.UseRequestLocalization(app.Services.GetRequiredService<IOptions<RequestLocalizationOptions>>().Value);
app.UseOmpSecurityHeaders();
// Login/logout round-trips are all redirects; without the explicit
// Content-Length: 0 they get chunk-framed and middleboxes can surface a
// lone "0" page.
app.UseOmpRedirectContentLength();
app.UseStaticFiles();
app.UseAuthentication();
app.UseAuthorization();

app.MapRazorPages();

// CSP violation reports land in the app log (see
// docs/CONTENT_SECURITY_POLICY.md).
app.MapOmpCspReportEndpoint();

// Shared anonymous health endpoints, matching the Portal's:
// /health/live always answers 200 while the process can serve a request,
// /health/ready returns 503 when the runtime-integrity check fails.
app.MapOmpHealthEndpoints();

app.MapGet("/localization/set-language", (
    HttpContext context,
    string culture,
    string? returnUrl,
    CultureSelectionService cultureSelection) =>
{
    var preferredCulture = cultureSelection.NormalizePreferredCulture(culture, authWebAppOptions);
    var effectiveCulture = cultureSelection.ResolveEffectiveCulture(preferredCulture, authWebAppOptions);
    cultureSelection.ApplyCookies(context.Response, preferredCulture, effectiveCulture);

    if (OmpUrlSafety.IsSafeLocalReturnUrl(returnUrl))
    {
        return Results.LocalRedirect(returnUrl);
    }

    return Results.LocalRedirect("/");
}).AllowAnonymous();

if (oidcProviderStatus.IsEnabled)
{
    app.MapGet(OmpAuthDefaults.OidcLoginPath, (HttpContext context, string? returnUrl) =>
    {
        var safeReturnUrl = ResolveSafeReturnUrl(context, returnUrl);
        return Results.Challenge(
            new AuthenticationProperties
            {
                RedirectUri = safeReturnUrl
            },
            [OmpAuthDefaults.OidcAuthenticationScheme]);
    }).AllowAnonymous();
}

app.MapGet("/session-status", (HttpContext context) =>
{
    context.Response.Headers.CacheControl = "no-store";

    return context.User.Identity?.IsAuthenticated == true
        ? Results.Json(new { authenticated = true })
        : Results.Unauthorized();
});

app.MapGet("/runtime-versions", async (HttpContext context, OmpConfigurationService configuration) =>
{
    context.Response.Headers.CacheControl = "no-store";

    var assemblies = OmpRuntimeAssemblyVersionCheck.CreateReport();

    // R7-F17 follow-up: also report the effective self-registration state so
    // an installation running with registration on is discoverable here, not
    // just in the startup log.
    var selfRegistration = OmpSelfRegistrationStatusCheck.Evaluate(
        await configuration.ReadGlobalStringAsync(
            OmpAuthDefaults.ConfigurationCategory,
            OmpAuthDefaults.SelfRegistrationEnabledSetting,
            context.RequestAborted));

    return Results.Json(new
    {
        assemblies.Assemblies,
        assemblies.HasWarnings,
        DotNetRuntime = OmpRuntimeAssemblyVersionCheck.CreateDotNetRuntimeReport(),
        SelfRegistration = selfRegistration
    });
    // Require authentication so the assembly version report is not exposed to
    // anonymous callers for platform fingerprinting (R3-F3).
}).RequireAuthorization();

app.MapPost("/logout", async (
    HttpContext context,
    IOptions<OmpAuthOptions> authOptions,
    OmpOidcProviderStatus currentOidcProviderStatus) =>
{
    var decision = OmpLogoutDecisionFactory.Create(
        context.User,
        authOptions.Value,
        currentOidcProviderStatus);

    // Logged before the cookie goes, while the principal still names the user.
    if (context.User.Identity?.IsAuthenticated == true)
    {
        var provider = context.User.FindFirst(OmpAuthDefaults.ProviderClaimType)?.Value;
        await context.RequestServices.GetRequiredService<ActivityLogWriter>().WriteAsync(new ActivityEntry
        {
            Event = "session.signed_out",
            Summary = string.IsNullOrWhiteSpace(provider) ? "Signed out" : $"Signed out ({provider})",
            Data = new Dictionary<string, object?> { ["provider"] = provider, ["oidcSignOut"] = decision.SignOutOidc }
        }, context.User, CancellationToken.None);
    }

    await context.SignOutAsync(OmpAuthDefaults.AuthenticationScheme);

    if (decision.SignOutOidc)
    {
        return Results.SignOut(
            new AuthenticationProperties
            {
                RedirectUri = decision.RedirectUri
            },
            [OmpAuthDefaults.OidcAuthenticationScheme]);
    }

    return Results.LocalRedirect(decision.RedirectUri);
});

// R7-F17 follow-up: the self-registration seed only inserts its value, so an
// installation seeded while the default was 'true' keeps running with
// registration on. Log the effective state at startup so it is visible; an
// installation that allows self-registration deliberately can silence the
// warning with OmpAuth:SelfRegistrationStartupWarning = false (the default is
// true, because a silently insecure default is what R7-F17 was about).
await LogSelfRegistrationStateAtStartupAsync(app, builder.Configuration);

app.Run();

static async Task LogSelfRegistrationStateAtStartupAsync(
    WebApplication app,
    ConfigurationManager configuration)
{
    if (!configuration.GetValue("OmpAuth:SelfRegistrationStartupWarning", true))
    {
        return;
    }

    var logger = app.Services
        .GetRequiredService<ILoggerFactory>()
        .CreateLogger("OpenModulePlatform.Auth.Startup");

    // Fail-open startup diagnostic: nothing here may keep the application from starting,
    // so the read runs as a task whose fault is observed and logged rather than caught.
    var check = ReadSelfRegistrationStatusAsync(app);
    await check.ContinueWith(
        static _ => { },
        CancellationToken.None,
        TaskContinuationOptions.ExecuteSynchronously,
        TaskScheduler.Default);
    if ((check.Exception?.GetBaseException() ?? (check.IsCanceled ? new TaskCanceledException(check) : null)) is { } ex)
    {
        logger.LogWarning(
            ex,
            "The self-registration state could not be checked at startup; readers fail closed (disabled) until the setting can be read.");
        return;
    }

    var status = check.Result;
    if (status.Warning is not null)
    {
        logger.LogWarning("{SelfRegistrationWarning}", status.Warning);
    }
}

static async Task<OmpSelfRegistrationStatus> ReadSelfRegistrationStatusAsync(WebApplication app)
{
    await using var scope = app.Services.CreateAsyncScope();
    var configurationService = scope.ServiceProvider.GetRequiredService<OmpConfigurationService>();
    var read = await configurationService.ReadGlobalStringAsync(
        OmpAuthDefaults.ConfigurationCategory,
        OmpAuthDefaults.SelfRegistrationEnabledSetting,
        CancellationToken.None);
    return OmpSelfRegistrationStatusCheck.Evaluate(read);
}

static string ResolveSafeReturnUrl(HttpContext context, string? returnUrl)
{
    if (!string.IsNullOrWhiteSpace(returnUrl) &&
        OmpUrlSafety.IsSafeLocalReturnUrl(returnUrl) &&
        !IsCurrentLoginUrl(context, returnUrl))
    {
        return returnUrl;
    }

    return "/";
}

static bool IsCurrentLoginUrl(HttpContext context, string returnUrl)
{
    var returnPath = ExtractPath(returnUrl);
    var currentLoginPath = string.Concat(context.Request.PathBase.Value, "/login");

    return string.Equals(returnPath, currentLoginPath, StringComparison.OrdinalIgnoreCase)
        || string.Equals(returnPath, OmpAuthDefaults.LoginPath, StringComparison.OrdinalIgnoreCase);
}

static string ExtractPath(string returnUrl)
{
    var queryIndex = returnUrl.IndexOfAny(['?', '#']);
    return queryIndex >= 0 ? returnUrl[..queryIndex] : returnUrl;
}

using Microsoft.AspNetCore.Mvc.RazorPages;
// File: OpenModulePlatform.Portal/Program.cs
using Microsoft.AspNetCore.Http.Features;
using OpenModulePlatform.Portal.Localization;
using OpenModulePlatform.Portal.Options;
using OpenModulePlatform.Portal.Services;
using OpenModulePlatform.Web.Shared.ActivityLog;
using OpenModulePlatform.Web.Shared.Extensions;
using OpenModulePlatform.Web.Shared.Security;
using OpenModulePlatform.Web.Shared.Services;

var builder = WebApplication.CreateBuilder(args);
var maxUploadBytes = builder.Configuration.GetValue<long?>(
    $"{ArtifactUploadOptions.SectionName}:MaxUploadBytes") is > 0 and var configuredMaxUploadBytes
        ? configuredMaxUploadBytes
        : ArtifactUploadOptions.DefaultMaxUploadBytes;
var uploadTempRoot = ResolveUploadTempRoot(builder.Configuration);
ConfigureAspNetCoreTempDirectory(uploadTempRoot);

builder.WebHost.ConfigureKestrel(options =>
{
    options.Limits.MaxRequestBodySize = maxUploadBytes;
});

builder.AddOmpWebDefaults<PortalResource>(optionsSectionName: "Portal");
builder.AddOmpPushEventDispatcher();
// Shared runtime-integrity check: the readiness probe combines the
// database/schema probe with a check that the .NET shared framework
// directory the process loaded is still on disk. A Portal started against
// an incomplete framework (the gap during an ASP.NET Core Hosting Bundle
// update) reports unhealthy instead of healthy until the next recycle.
builder.Services.AddOmpRuntimeIntegrityCheck();

builder.Services.AddScoped<AppCatalogService>();
builder.Services.AddSingleton<LocalPasswordHasher>();
builder.Services.AddScoped<OmpAdminRepository>();
builder.Services.AddScoped<IConfigOverlayAdminStore>(services => services.GetRequiredService<OmpAdminRepository>());
builder.Services.AddScoped<ConfigOverlayAdministration>();
builder.Services.AddScoped<ISystemLogReader>(services => services.GetRequiredService<OmpAdminRepository>());
// The Portal's own activity log: admin events (maintenance, roles, package
// imports, host actions) go to omp_portal.ActivityLog in the shared envelope
// and show up in the activity viewer next to every module's entries.
builder.Services.AddOmpActivityLog(new ActivityLogOptions
{
    SchemaName = "omp_portal",
    ModuleKey = "omp_portal",
    AppKey = "omp-portal-web"
});
builder.Services.AddScoped<LinkBoxRepository>();
builder.Services.AddScoped<OmpConfigSettingsAdminRepository>();
builder.Services.AddScoped<OmpUserAdminRepository>();
builder.Services.AddScoped<PortalUserSettingsAdminRepository>();
builder.Services.AddScoped<PortalEntryService>();
builder.Services.AddScoped<PortalEntryIFrameStandaloneHelperService>();
builder.Services.AddScoped<IFrameAdminService>();
builder.Services.AddScoped<PortalDashboardService>();
builder.Services.AddScoped<PortalModuleFragmentService>();
builder.Services.AddMemoryCache();
// Fragments are fetched with the user's shared OMP cookie set explicitly per request:
// the handler must not keep its own cookie jar (it would mix users) and must not follow
// redirects (a module's login redirect means "no fragment", not "fetch the login page").
builder.Services.AddHttpClient(PortalModuleFragmentService.HttpClientName)
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = System.Net.DecompressionMethods.All
    });
builder.Services.AddScoped<PortalBlankWidgetService>();
builder.Services.AddScoped<PortalMusicPlayerService>();
builder.Services.AddScoped<PortalDashboardWidgetPackageService>();
builder.Services.AddScoped<PortalWidgetRuntimeDataPackageService>();
builder.Services.AddScoped<PortalUserSettingsService>();
builder.Services.AddScoped<UserProfileImageService>();
builder.Services.AddScoped<RbacAdminRepository>();
builder.Services.AddScoped<AdRolePrincipalMigrationRepository>();
builder.Services.AddScoped<PortableModulePackageService>();
builder.Services.AddSingleton<PortalDeploymentLockService>();
builder.Services.AddScoped<ConfigOverlayObjectService>();
builder.Services.AddScoped<PortalHealthService>();
// No validation rules (so no ValidateOnStart either): empty roots disable the
// optional import surfaces by design, and a non-positive MaxUploadBytes falls
// back to the default above.
builder.Services.AddOptions<ArtifactUploadOptions>()
    .Bind(builder.Configuration.GetSection(ArtifactUploadOptions.SectionName));

builder.Services.AddOptions<MusicPlayerWidgetOptions>()
    .Bind(builder.Configuration.GetSection(MusicPlayerWidgetOptions.SectionName));
builder.Services.AddModuleFragmentWidgetOptions(builder.Configuration);
builder.Services.Configure<IISServerOptions>(options =>
{
    options.MaxRequestBodySize = maxUploadBytes;
});
builder.Services.Configure<FormOptions>(options =>
{
    options.MultipartBodyLengthLimit = maxUploadBytes;
});

builder.Services.Configure<RazorPagesOptions>(options =>
{
    options.Conventions.AddPageRoute("/Admin/Rbac/Index", "/admin/security");
    options.Conventions.AddPageRoute("/Admin/Rbac/Roles", "/admin/security/roles");
    options.Conventions.AddPageRoute("/Admin/Rbac/Role", "/admin/security/role");
    options.Conventions.AddPageRoute("/Admin/Rbac/Permissions", "/admin/security/permissions");
    options.Conventions.AddPageRoute("/Admin/Rbac/PermissionEdit", "/admin/security/permissionedit");
    options.Conventions.AddPageRoute("/Admin/Rbac/AdPrincipalMigration", "/admin/security/ad-principal-migration");
});

var app = builder.Build();

app.UseOmpWebDefaults(optionsSectionName: "Portal", mapRazorPages: true);

app.MapGet("/health/live", (PortalHealthService healthService) =>
{
    var result = healthService.CheckLive();
    return Results.Json(
        result,
        statusCode: StatusCodes.Status200OK);
}).AllowAnonymous();

app.MapGet("/health/ready", async (PortalHealthService healthService, CancellationToken ct) =>
{
    var result = await healthService.CheckReadyAsync(ct);
    return Results.Json(
        result,
        statusCode: result.IsHealthy
            ? StatusCodes.Status200OK
            : StatusCodes.Status503ServiceUnavailable);
}).AllowAnonymous();

app.Run();

static string ResolveUploadTempRoot(ConfigurationManager configuration)
{
    var configuredPath = configuration.GetValue<string>($"{ArtifactUploadOptions.SectionName}:TempRoot");
    if (!string.IsNullOrWhiteSpace(configuredPath))
    {
        return Path.GetFullPath(Environment.ExpandEnvironmentVariables(configuredPath.Trim()));
    }

    return Path.Join(Path.GetTempPath(), "OpenModulePlatform", "PortalUploads");
}

static void ConfigureAspNetCoreTempDirectory(string tempRoot)
{
    Directory.CreateDirectory(tempRoot);

    var probePath = Path.Join(tempRoot, $".omp-upload-temp-probe-{Guid.NewGuid():N}.tmp");
    using (File.Create(probePath, bufferSize: 1, FileOptions.DeleteOnClose))
    {
    }

    Environment.SetEnvironmentVariable("ASPNETCORE_TEMP", tempRoot);
}

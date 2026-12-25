using OpenModulePlatform.Web.Shared.Localization;
using OpenModulePlatform.Web.Shared.Notifications;
using OpenModulePlatform.Web.Shared.Options;
using OpenModulePlatform.Web.Shared.Runtime;
using OpenModulePlatform.Web.Shared.Security;
using OpenModulePlatform.Web.Shared.Services;
using OpenModulePlatform.Web.Shared.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;
using System.Data;
using System.Globalization;
using System.Security.Claims;

namespace OpenModulePlatform.Web.Shared.Navigation;

/// <summary>
/// Builds the shared portal top bar using the same access logic as the Portal start page.
/// </summary>
public sealed class PortalTopBarService
{
    private const string PortalAdminPermission = PortalAdminNavigation.AdminPermission;
    private const string ContentManagePermission = "ContentWebAppModule.Manage";
    private const string PortalSettingCategory = "Portal";
    private const string TopbarDropdownsOpenOnHoverSetting = "TopbarDropdownsOpenOnHover";
    private const string RuntimeAdvisoryTitleKey = "Older .NET runtime on the server";
    private const string RuntimeAdvisoryContentKey = "The server is running .NET {0}. OMP is built for {1}, which includes the latest security fixes. Update the ASP.NET Core Hosting Bundle on the server.";
    private const string RuntimeAdvisoryWarningIconUrl = "/_content/OpenModulePlatform.Web.Shared/icons/warning.svg";
    private const string TokenExpiredTitleKey = "Your changes were not saved";
    private const string TokenExpiredContentKey = "The page had been open too long, or your sign-in had changed, so the form was rejected. Enter your changes again and save.";
    private const byte BitValueKind = 3;

    /// <summary>The Portal user setting the user menu's Do not disturb row flips (with
    /// sounds); the same one the Portal's settings page edits as Toasts.</summary>
    public const string NotificationToastsMutedSetting = "NotificationToastsMuted";
    public const string NotificationSoundsEnabledSetting = "NotificationSoundsEnabled";
    public const string PortalUserSettingCategory = PortalSettingCategory;

    /// <summary>POST endpoint, mapped in every OMP web app, that stores the mute toggle.</summary>
    public const string NotificationMutePath = "/notifications/mute";
    private const string AppEntryPrefix = "app:";
    private const string AppEntrySuffix = ":home";
    private const string ViewPermissionSuffix = ".View";
    public const string ToggleFavoritePath = "/navigation/favorites/toggle";
    public const string SummaryPath = PortalTopBarModel.DefaultTopBarSummaryPath;

    // The enabled-app list and portal-entry rows are global and near-static; per-user
    // access is still filtered in memory on every render. Cache the raw lists for a
    // short window so a page render stops re-opening a SqlConnection and re-running
    // these joins on every component invocation (R5-E2).
    private const string EnabledWebAppsCacheKey = "omp-topbar:enabled-web-apps";
    private const string PortalEntryRowsCacheKey = "omp-topbar:portal-entry-rows";
    private static readonly TimeSpan NavCacheLifetime = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Scope label the topbar reports under when it is built outside a request.
    /// </summary>
    /// <remarks>
    /// A Blazor circuit has no route pattern and no HttpContext, so the middleware's scope
    /// resolution cannot apply. One fixed label keeps the key space bounded and keeps the
    /// interactive path distinguishable from server-rendered pages, which is useful in its
    /// own right: the two do different amounts of work.
    /// </remarks>
    private const string BlazorCircuitScope = "blazor-circuit";

    private readonly SqlConnectionFactory _db;
    private readonly RbacService _rbac;
    private readonly CultureSelectionService _cultureSelectionService;
    private readonly IOptions<OmpAuthOptions> _authOptions;
    private readonly OmpBrandingService _brandingService;
    private readonly OmpConfigurationService _configuration;
    private readonly NotificationService _notifications;
    private readonly MessageService _messages;
    private readonly BannerService _banners;
    private readonly IMemoryCache _cache;
    private readonly Telemetry.OmpPerformanceTelemetry _telemetry;
    private readonly Telemetry.OmpPerformanceTelemetryOptions _telemetryOptions;
    private readonly ILogger<PortalTopBarService> _log;
    private readonly IStringLocalizer<SharedResource> _localizer;
    private readonly IOmpRuntimeAdvisorySource _runtimeAdvisorySource;
    private static readonly IStringLocalizer<SharedResource> ManualConstructionLocalizer =
        new StringLocalizer<SharedResource>(
            new ResourceManagerStringLocalizerFactory(
                Microsoft.Extensions.Options.Options.Create(new LocalizationOptions { ResourcesPath = "Resources" }),
                Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance));

    // Preserve the original constructor for consumer applications and tests that construct
    // the service manually; it uses the same shared resources without requiring DI registration.
    public PortalTopBarService(
        SqlConnectionFactory db,
        RbacService rbac,
        CultureSelectionService cultureSelectionService,
        IOptions<OmpAuthOptions> authOptions,
        OmpBrandingService brandingService,
        OmpConfigurationService configuration,
        NotificationService notifications,
        MessageService messages,
        BannerService banners,
        IMemoryCache cache,
        Telemetry.OmpPerformanceTelemetry telemetry,
        Telemetry.OmpPerformanceTelemetryOptions telemetryOptions,
        ILogger<PortalTopBarService> log)
        : this(
            db,
            rbac,
            cultureSelectionService,
            authOptions,
            brandingService,
            configuration,
            notifications,
            messages,
            banners,
            cache,
            telemetry,
            telemetryOptions,
            log,
            ManualConstructionLocalizer,
            OmpRuntimeAdvisorySource.Instance)
    {
    }

    public PortalTopBarService(
        SqlConnectionFactory db,
        RbacService rbac,
        CultureSelectionService cultureSelectionService,
        IOptions<OmpAuthOptions> authOptions,
        OmpBrandingService brandingService,
        OmpConfigurationService configuration,
        NotificationService notifications,
        MessageService messages,
        BannerService banners,
        IMemoryCache cache,
        Telemetry.OmpPerformanceTelemetry telemetry,
        Telemetry.OmpPerformanceTelemetryOptions telemetryOptions,
        ILogger<PortalTopBarService> log,
        IStringLocalizer<SharedResource> localizer,
        IOmpRuntimeAdvisorySource runtimeAdvisorySource)
    {
        _db = db;
        _rbac = rbac;
        _cultureSelectionService = cultureSelectionService;
        _authOptions = authOptions;
        _brandingService = brandingService;
        _configuration = configuration;
        _notifications = notifications;
        _messages = messages;
        _banners = banners;
        _cache = cache;
        _telemetry = telemetry;
        _telemetryOptions = telemetryOptions;
        _log = log;
        _localizer = localizer;
        _runtimeAdvisorySource = runtimeAdvisorySource;
    }

    /// <summary>
    /// The parts of a topbar build that differ between the request-bound and the circuit-bound
    /// caller: how the culture is resolved, how a portal entry becomes a link, and how a
    /// platform endpoint becomes an absolute href.
    /// </summary>
    /// <remarks>
    /// R12-E4. There used to be two copies of the build, ninety lines each, differing only in
    /// these three things. They had already drifted: the instrumentation added for R4-E10 sat
    /// in one of them, so the Blazor path was never measured at all, and any future change
    /// would have had to be made twice by someone who knew that. Making the differences into
    /// data leaves exactly one build.
    /// </remarks>
    private sealed record TopBarBuildContext(
        Func<CultureSelectionResult> ResolveCulture,
        Func<TopBarPortalEntryRow, IReadOnlyDictionary<Guid, TopBarAppEntry>, string?> ResolveHref,
        Func<string, string> BuildEndpointHref,
        HttpContext? HttpContext,
        string CurrentHost);

    public async Task<PortalTopBarModel> CreateAsync(
        WebAppOptions options,
        HttpContext context,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);

        var user = await ResolveRequestUserAsync(context);
        return await CreateAsync(options, context.Request, user, ct);
    }

    public Task<PortalTopBarModel> CreateAsync(
        WebAppOptions options,
        HttpRequest request,
        ClaimsPrincipal user,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        return MeasureAsync(
            options,
            user,
            new TopBarBuildContext(
                () => _cultureSelectionService.Resolve(options, request),
                (row, accessibleApps) => ResolvePortalEntryHref(request, row, accessibleApps),
                path => BuildRequestEndpointHref(request, path),
                request.HttpContext,
                request.Host.Host),
            ct);
    }

    public Task<PortalTopBarModel> CreateAsync(
        WebAppOptions options,
        Uri currentUri,
        ClaimsPrincipal user,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(currentUri);

        return MeasureAsync(
            options,
            user,
            new TopBarBuildContext(
                () => _cultureSelectionService.ResolveFromCurrentCulture(options),
                (row, accessibleApps) => ResolvePortalEntryHref(currentUri, row, accessibleApps),
                path => BuildUriEndpointHref(currentUri, path),
                HttpContext: null,
                CurrentHost: currentUri.Host),
            ct);
    }

    /// <summary>
    /// Times one topbar build and counts the database round trips it caused, whichever caller
    /// asked for it.
    /// </summary>
    /// <remarks>
    /// R12-E3. The database figure used to be a field this class incremented next to each
    /// connection it opened itself, which measured connections rather than statements and saw
    /// none of the work done by RbacService, OmpBrandingService, OmpConfigurationService,
    /// NotificationService, MessageService or BannerService -- most of the build. R4-E10 is
    /// decided on this number, so it has to be the number of round trips the whole build
    /// costs. <see cref="Telemetry.OmpDbRoundTripScope"/> collects that from the driver, for
    /// every service involved.
    ///
    /// The measurement is handed to the request middleware through HttpContext.Items where
    /// there is a request; a Blazor circuit has neither middleware nor HttpContext, so there
    /// it is recorded directly rather than -- as before -- dropped.
    /// </remarks>
    private async Task<PortalTopBarModel> MeasureAsync(
        WebAppOptions options,
        ClaimsPrincipal user,
        TopBarBuildContext context,
        CancellationToken ct)
    {
        var topBarStopwatch = System.Diagnostics.Stopwatch.StartNew();
        using var dbRoundTrips = Telemetry.OmpDbRoundTripScope.Begin();
        try
        {
            return await BuildAsync(options, user, context, ct);
        }
        finally
        {
            topBarStopwatch.Stop();

            try
            {
                ReportMeasurement(
                    context.HttpContext,
                    topBarStopwatch.Elapsed.TotalMilliseconds,
                    dbRoundTrips.RoundTrips);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // This runs in a finally. A throw here would replace whatever exception the
                // build was already propagating with one from the measurement of it, and a
                // failed measurement must never become a failed page.
                _log.LogDebug(ex, "Could not report the top bar performance measurement.");
            }
        }
    }

    private void ReportMeasurement(HttpContext? httpContext, double durationMs, int dbRoundTrips)
    {
        var items = httpContext?.Items;
        if (items is not null)
        {
            items[Telemetry.OmpPerformanceTelemetryMiddleware.TopBarDurationItemKey] = durationMs;
            items[Telemetry.OmpPerformanceTelemetryMiddleware.TopBarDbCallsItemKey] = dbRoundTrips;
            return;
        }

        if (!_telemetryOptions.Enabled)
        {
            return;
        }

        var appKey = Telemetry.OmpPerformanceTelemetryMiddleware.ConfiguredAppKey;
        _telemetry.Record(appKey, BlazorCircuitScope, Telemetry.OmpPerformanceTelemetryMiddleware.MetricTopBarDuration, durationMs);
        _telemetry.Record(appKey, BlazorCircuitScope, Telemetry.OmpPerformanceTelemetryMiddleware.MetricTopBarDbCalls, dbRoundTrips);
    }

    private async Task<PortalTopBarModel> BuildAsync(
        WebAppOptions options,
        ClaimsPrincipal user,
        TopBarBuildContext context,
        CancellationToken ct)
    {
        var topBarOptions = options.PortalTopBar ?? new PortalTopBarOptions();
        if (!topBarOptions.Enabled)
        {
            return PortalTopBarModel.Hidden;
        }

        var branding = await _brandingService.GetBrandingAsync(ct);
        var portalLink = new PortalTopBarLink(
            branding.PlatformName,
            PortalTopBarModelFactory.CombinePortalHref(topBarOptions.PortalBaseUrl, "/"));

        var cultureSelection = context.ResolveCulture();

        try
        {
            var roleContext = await _rbac.GetUserRoleContextAsync(user, ct);
            var permissions = roleContext.EffectivePermissions;
            var apps = await GetEnabledWebAppsAsync(ct);
            var accessibleApps = apps
                .Where(app => HasAccess(app, permissions))
                .ToDictionary(app => app.AppInstanceId);
            var portalEntries = await GetPortalEntryRowsAsync(ct);
            var isPortalAdmin = permissions.Contains(PortalAdminPermission);
            var currentUserName = user.Identity?.IsAuthenticated == true
                ? user.Identity?.Name
                : null;

            var navigationGroups = BuildPortalEntryNavigationGroups(
                portalEntries,
                apps,
                accessibleApps,
                permissions,
                GetPortalBasePath(options),
                BuildPlatformHosts(options, apps, context.CurrentHost),
                row => context.ResolveHref(row, accessibleApps));
            var userId = TryGetOmpUserId(user);
            var notificationUpdateOptions = await GetNotificationUpdateOptionsAsync(
                userId,
                roleContext.ActiveRoleId,
                permissions,
                options.TopBarPolling,
                ct);
            var dropdownsOpenOnHover = true;
            var notificationsMuted = false;
            var notificationSoundsMuted = false;
            IReadOnlyList<FavoriteRef> favorites = [];
            IReadOnlyList<PortalTopBarNotification> notifications = [];
            IReadOnlyList<PortalTopBarMessageConversation> messageConversations = [];
            IReadOnlyList<PortalTopBarBanner> banners = [];
            var unreadNotificationCount = 0;
            var unreadMessageCount = 0;
            var messagesEnabled = await _messages.IsEnabledAsync(ct);
            string? currentUserProfileImageUrl = null;
            if (user.Identity?.IsAuthenticated == true)
            {
                banners = await _banners.GetActiveForRolesAsync(GetBannerRoleIds(roleContext), 3, ct);
                // Append after the database query: the synthetic advisory neither replaces nor
                // counts against the three database banners available to every authenticated user.
                banners = AppendRuntimeAdvisoryBanner(
                    banners,
                    isPortalAdmin,
                    _runtimeAdvisorySource,
                    _localizer);
                banners = PrependTokenExpiredBanner(banners, context.HttpContext?.Request, _localizer);
            }

            if (userId is int resolvedUserId)
            {
                var bitSettings = await GetPortalBitSettingsAsync(resolvedUserId, ct);
                dropdownsOpenOnHover = bitSettings.GetValueOrDefault(TopbarDropdownsOpenOnHoverSetting, true);
                notificationsMuted = bitSettings.TryGetValue(NotificationToastsMutedSetting, out var muted) && muted;
                notificationSoundsMuted = bitSettings.TryGetValue(NotificationSoundsEnabledSetting, out var soundsEnabled) && !soundsEnabled;
                favorites = await GetFavoriteRefsAsync(resolvedUserId, ct);
                notifications = await _notifications.GetRecentForUserAsync(resolvedUserId, 10, ct);
                unreadNotificationCount = await _notifications.GetUnreadCountAsync(resolvedUserId, ct);
                if (messagesEnabled)
                {
                    unreadMessageCount = await _messages.GetUnreadMessageCountAsync(resolvedUserId, ct);
                    messageConversations = BuildMessageConversations(
                        await _messages.GetConversationsForUserAsync(resolvedUserId, ct, limit: 10),
                        topBarOptions.PortalBaseUrl);
                }

                currentUserProfileImageUrl = await GetUserProfileImageUrlAsync(
                    resolvedUserId,
                    topBarOptions.PortalBaseUrl,
                    ct);
            }

            ApplyFavorites(navigationGroups, favorites);
            var navigationEntries = FlattenNavigationGroups(navigationGroups);

            return CreateModel(
                topBarOptions,
                portalLink,
                branding.HeroLogoUrl,
                cultureSelection,
                currentUserName,
                currentUserProfileImageUrl,
                roleContext,
                isPortalAdmin,
                permissions,
                moduleLinks: Array.Empty<PortalTopBarLink>(),
                navigationGroups,
                BuildFavoriteEntries(navigationEntries),
                canUsePersistentFavorites: userId.HasValue,
                favoriteToggleUrl: context.BuildEndpointHref(ToggleFavoritePath),
                notifications,
                banners,
                canUseNotifications: userId.HasValue,
                unreadNotificationCount,
                notificationMarkReadUrl: context.BuildEndpointHref(NotificationService.MarkReadPath),
                notificationMarkAllReadUrl: context.BuildEndpointHref(NotificationService.MarkAllReadPath),
                notificationRecentUrl: context.BuildEndpointHref(NotificationService.RecentPath),
                // Only the Portal process dispatches push events, so a hub in any other app
                // would accept the connection and then stay silent.
                notificationPushUrl: PortalTopBarModelFactory.CombinePortalHref(topBarOptions.PortalBaseUrl, TopBarNotificationHub.Path),
                notificationsUrl: PortalTopBarModelFactory.CombinePortalHref(topBarOptions.PortalBaseUrl, "/notifications"),
                canUseMessages: userId.HasValue && messagesEnabled,
                messageConversations,
                unreadMessageCount,
                messageMarkAllReadUrl: context.BuildEndpointHref(MessageService.MarkAllReadPath),
                messagesUrl: PortalTopBarModelFactory.CombinePortalHref(topBarOptions.PortalBaseUrl, "/messages"),
                topBarSummaryUrl: context.BuildEndpointHref(SummaryPath),
                dropdownsOpenOnHover,
                notificationsMuted,
                notificationSoundsMuted,
                notificationMuteUrl: context.BuildEndpointHref(NotificationMutePath),
                notificationUpdateOptions,
                options,
                GetLogoutUrl(),
                GetLoginUrl());
        }
        catch (Exception ex) when (ex is SqlException or InvalidOperationException)
        {
            return CreateFallbackModelAfterTopBarFailure(
                ex,
                topBarOptions,
                portalLink,
                branding.HeroLogoUrl,
                cultureSelection,
                user,
                options);
        }
    }

    public async Task<bool> CanAccessReturnUrlAsync(
        WebAppOptions options,
        string? returnUrl,
        IReadOnlySet<string> permissions,
        CancellationToken ct)
    {
        if (!TryNormalizeRelativeReturnPath(returnUrl, out var normalizedPath))
        {
            return false;
        }

        if (string.Equals(normalizedPath, "/", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var portalBasePath = GetPortalBasePath(options);
        if (IsPortalAdminPath(normalizedPath, portalBasePath))
        {
            return PortalAdminNavigation.CanAccess(GetPortalRelativePath(normalizedPath, portalBasePath), permissions);
        }

        var apps = await GetEnabledWebAppsAsync(ct);
        var app = FindBestMatchingApp(apps, normalizedPath);
        if (app is not null)
        {
            if (!HasAccess(app, permissions))
            {
                return false;
            }

            var appRelativePath = GetAppRelativePath(normalizedPath, app);
            if (!RequiresElevatedAccess(appRelativePath))
            {
                return true;
            }

            return HasInferredAdminAccess(app, permissions);
        }

        return IsPortalRelativePath(normalizedPath, portalBasePath);
    }

    public async Task<PortalFavoriteToggleResult> ToggleFavoriteAsync(
        WebAppOptions options,
        HttpRequest request,
        ClaimsPrincipal user,
        string? entryKey,
        Guid? appInstanceId,
        CancellationToken ct)
    {
        var userId = TryGetOmpUserId(user);
        if (userId is null || string.IsNullOrWhiteSpace(entryKey))
        {
            return new PortalFavoriteToggleResult(false, false, null);
        }

        var roleContext = await _rbac.GetUserRoleContextAsync(user, ct);
        var apps = await GetEnabledWebAppsAsync(ct);
        var accessibleApps = apps
            .Where(app => HasAccess(app, roleContext.EffectivePermissions))
            .ToDictionary(app => app.AppInstanceId);
        var portalEntries = await GetPortalEntryRowsAsync(ct);
        var groups = BuildPortalEntryNavigationGroups(
            portalEntries,
            apps,
            accessibleApps,
            roleContext.EffectivePermissions,
            GetPortalBasePath(options),
            BuildPlatformHosts(options, apps, request.Host.Host),
            row => ResolvePortalEntryHref(request, row, accessibleApps));
        var entries = FlattenNavigationGroups(groups);
        var entry = entries.FirstOrDefault(candidate =>
            string.Equals(candidate.EntryKey, entryKey.Trim(), StringComparison.Ordinal)
            && (!appInstanceId.HasValue || candidate.AppInstanceId == appInstanceId));

        if (entry is null || !entry.IsFavoritable)
        {
            return new PortalFavoriteToggleResult(false, false, null);
        }

        var isFavorite = await ToggleFavoriteRowAsync(userId.Value, entry, ct);
        entry.IsFavorite = isFavorite;
        return new PortalFavoriteToggleResult(true, isFavorite, entry);
    }

    private PortalTopBarModel CreateFallbackModelAfterTopBarFailure(
        Exception ex,
        PortalTopBarOptions topBarOptions,
        PortalTopBarLink portalLink,
        string? heroLogoUrl,
        CultureSelectionResult cultureSelection,
        ClaimsPrincipal user,
        WebAppOptions options)
    {
        _log.LogWarning(
            ex,
            "Failed to build portal top bar dynamically from the database. Falling back to a portal-only top bar.");
        return CreateFallbackModel(topBarOptions, portalLink, heroLogoUrl, cultureSelection, user, options, GetLogoutUrl());
    }

    private static async Task<ClaimsPrincipal> ResolveRequestUserAsync(HttpContext context)
    {
        var currentUser = context.User;
        if (HasOmpAuthContext(currentUser))
        {
            return currentUser;
        }

        var authenticationResult = await context.AuthenticateAsync(OmpAuthDefaults.AuthenticationScheme);
        if (authenticationResult.Succeeded
            && authenticationResult.Principal is { Identity.IsAuthenticated: true } authenticatedUser
            && (HasOmpAuthContext(authenticatedUser) || currentUser.Identity?.IsAuthenticated != true))
        {
            // Razor Pages and Blazor hosts can run with another ambient principal
            // during rendering. The OMP cookie principal is authoritative for
            // favorites, notifications, messages, and Portal RBAC menus.
            return authenticatedUser;
        }

        return currentUser;
    }

    private static bool HasOmpAuthContext(ClaimsPrincipal? user)
        => user?.Identity?.IsAuthenticated == true
           && (user.HasClaim(claim => claim.Type == OmpAuthDefaults.UserIdClaimType)
               || user.HasClaim(claim => claim.Type == OmpAuthDefaults.ProviderClaimType)
               || user.HasClaim(claim => claim.Type == OmpAuthDefaults.PrincipalClaimType));

    /// <summary>
    /// Builds the fail-safe portal-only model used when dynamic app discovery cannot be completed.
    /// </summary>
    /// <remarks>
    /// The top bar should stay usable even when the OMP database is temporarily unavailable.
    /// In that case the shared UI deliberately hides dynamic module links and role data instead of
    /// surfacing an error to every page that renders the component.
    /// </remarks>
    private static PortalTopBarModel CreateFallbackModel(
        PortalTopBarOptions topBarOptions,
        PortalTopBarLink portalLink,
        string? heroLogoUrl,
        CultureSelectionResult cultureSelection,
        ClaimsPrincipal user,
        WebAppOptions options,
        string logoutUrl)
        => CreateModel(
            topBarOptions,
            portalLink,
            heroLogoUrl,
            cultureSelection,
            user.Identity?.IsAuthenticated == true ? user.Identity?.Name : null,
            null,
            UserRoleContext.Empty,
            isPortalAdmin: false,
            permissions: new HashSet<string>(),
            moduleLinks: Array.Empty<PortalTopBarLink>(),
            navigationGroups: Array.Empty<PortalTopBarNavigationGroup>(),
            favoriteEntries: Array.Empty<PortalTopBarNavigationEntry>(),
            canUsePersistentFavorites: false,
            favoriteToggleUrl: ToggleFavoritePath,
            notifications: Array.Empty<PortalTopBarNotification>(),
            banners: Array.Empty<PortalTopBarBanner>(),
            canUseNotifications: false,
            unreadNotificationCount: 0,
            notificationMarkReadUrl: NotificationService.MarkReadPath,
            notificationMarkAllReadUrl: NotificationService.MarkAllReadPath,
            notificationRecentUrl: NotificationService.RecentPath,
            notificationPushUrl: PortalTopBarModelFactory.CombinePortalHref(topBarOptions.PortalBaseUrl, TopBarNotificationHub.Path),
            notificationsUrl: "/notifications",
            canUseMessages: false,
            messageConversations: Array.Empty<PortalTopBarMessageConversation>(),
            unreadMessageCount: 0,
            messageMarkAllReadUrl: MessageService.MarkAllReadPath,
            messagesUrl: "/messages",
            topBarSummaryUrl: SummaryPath,
            dropdownsOpenOnHover: true,
            notificationsMuted: false,
            notificationSoundsMuted: false,
            notificationMuteUrl: NotificationMutePath,
            PortalTopBarNotificationUpdateOptions.FromWebAppOptions(options.TopBarPolling),
            options,
            logoutUrl,
            OmpAuthDefaults.LoginPath);

    private static IReadOnlyList<int> GetBannerRoleIds(UserRoleContext roleContext)
        => roleContext.AvailableRoles
            .Select(role => role.RoleId)
            .Concat(roleContext.EffectiveRoleIds)
            .Distinct()
            .ToArray();

    internal static IReadOnlyList<PortalTopBarBanner> AppendRuntimeAdvisoryBanner(
        IReadOnlyList<PortalTopBarBanner> databaseBanners,
        bool isPortalAdmin,
        IOmpRuntimeAdvisorySource runtimeAdvisorySource,
        IStringLocalizer<SharedResource> localizer)
    {
        if (!isPortalAdmin)
        {
            return databaseBanners;
        }

        try
        {
            var advisory = runtimeAdvisorySource.GetAdvisory();
            if (!advisory.IsOutdated || advisory.Running is null || advisory.Recommended is null)
            {
                return databaseBanners;
            }

            var running = FormatRuntimeVersion(advisory.Running);
            var recommended = FormatRuntimeVersion(advisory.Recommended);
            var warning = new PortalTopBarBanner(
                // Database banner identities are positive, so zero cannot collide with a real row.
                BannerId: 0,
                localizer[RuntimeAdvisoryTitleKey].Value,
                localizer[RuntimeAdvisoryContentKey, running, recommended].Value,
                BannerService.LevelWarning,
                BannerService.LevelName(BannerService.LevelWarning),
                RuntimeAdvisoryWarningIconUrl,
                StartsAtUtc: null,
                ExpiresAtUtc: null);

            // Keep every database banner already limited to three and append this admin-only
            // advisory as a fourth item rather than displacing one of them.
            var banners = new List<PortalTopBarBanner>(databaseBanners.Count + 1);
            banners.AddRange(databaseBanners);
            banners.Add(warning);
            return banners;
        }
        catch (Exception)
        {
            // Version metadata and localization are advisory only; neither may break the top bar.
            return databaseBanners;
        }
    }

    /// <summary>
    /// Tells the user that <see cref="Mvc.AntiforgeryFailureRedirectFilter"/> discarded their
    /// form. Only a GET counts: a form rendered with the page can carry the flag in its own
    /// address, so the next successful POST may have it too. The top bar script removes the
    /// flag from the browser's address once the page is shown.
    /// </summary>
    private static IReadOnlyList<PortalTopBarBanner> PrependTokenExpiredBanner(
        IReadOnlyList<PortalTopBarBanner> banners,
        HttpRequest? request,
        IStringLocalizer<SharedResource> localizer)
    {
        if (request is null
            || !HttpMethods.IsGet(request.Method)
            || !request.Query.ContainsKey(Mvc.AntiforgeryFailureRedirectFilter.TokenExpiredQueryKey))
        {
            return banners;
        }

        var warning = new PortalTopBarBanner(
            // Database identities are positive and zero is the runtime advisory.
            BannerId: -1,
            localizer[TokenExpiredTitleKey].Value,
            localizer[TokenExpiredContentKey].Value,
            BannerService.LevelWarning,
            BannerService.LevelName(BannerService.LevelWarning),
            RuntimeAdvisoryWarningIconUrl,
            StartsAtUtc: null,
            ExpiresAtUtc: null);
        return [warning, .. banners];
    }

    private static string FormatRuntimeVersion(Version version)
        => version.ToString(version.Build < 0 ? 2 : 3);

    private static IReadOnlyList<PortalTopBarMessageConversation> BuildMessageConversations(
        IReadOnlyList<MessageConversationSummary> conversations,
        string portalBaseUrl)
        => conversations
            .Select(row => new PortalTopBarMessageConversation(
                row.ConversationId,
                row.DisplayTitle,
                row.LastMessagePreview,
                row.LastMessageAt,
                row.UnreadCount,
                BuildPortalAvatarUrl(portalBaseUrl, row.OtherUserId, row.OtherProfileImageStorageKey),
                PortalTopBarModelFactory.CombinePortalHref(
                    portalBaseUrl,
                    $"/messages/{row.ConversationId.ToString(CultureInfo.InvariantCulture)}")))
            .ToArray();

    private static string? BuildPortalAvatarUrl(string portalBaseUrl, int? userId, string? storageKey)
    {
        var avatarPath = OmpAvatarHelper.BuildUserAvatarPath(userId, storageKey);
        return string.IsNullOrWhiteSpace(avatarPath)
            ? null
            : PortalTopBarModelFactory.CombinePortalHref(portalBaseUrl, avatarPath);
    }

    private static PortalTopBarModel CreateModel(
        PortalTopBarOptions topBarOptions,
        PortalTopBarLink portalLink,
        string? heroLogoUrl,
        CultureSelectionResult cultureSelection,
        string? currentUserName,
        string? currentUserProfileImageUrl,
        UserRoleContext roleContext,
        bool isPortalAdmin,
        IReadOnlySet<string> permissions,
        IReadOnlyList<PortalTopBarLink> moduleLinks,
        IReadOnlyList<PortalTopBarNavigationGroup> navigationGroups,
        IReadOnlyList<PortalTopBarNavigationEntry> favoriteEntries,
        bool canUsePersistentFavorites,
        string favoriteToggleUrl,
        IReadOnlyList<PortalTopBarNotification> notifications,
        IReadOnlyList<PortalTopBarBanner> banners,
        bool canUseNotifications,
        int unreadNotificationCount,
        string notificationMarkReadUrl,
        string notificationMarkAllReadUrl,
        string notificationRecentUrl,
        string notificationPushUrl,
        string notificationsUrl,
        bool canUseMessages,
        IReadOnlyList<PortalTopBarMessageConversation> messageConversations,
        int unreadMessageCount,
        string messageMarkAllReadUrl,
        string messagesUrl,
        string topBarSummaryUrl,
        bool dropdownsOpenOnHover,
        bool notificationsMuted,
        bool notificationSoundsMuted,
        string notificationMuteUrl,
        PortalTopBarNotificationUpdateOptions notificationUpdateOptions,
        WebAppOptions options,
        string logoutUrl,
        string loginUrl)
    {
        // A user with one page-specific admin permission (the user log) gets an
        // admin menu holding just that page; IsPortalAdmin stays the full right.
        var portalAdminSections = PortalAdminNavigation.CreateSections(
            relativePath => PortalTopBarModelFactory.CombinePortalHref(topBarOptions.PortalBaseUrl, relativePath),
            permissions);

        return new()
        {
            IsVisible = true,
            PortalLink = portalLink,
            HeroLogoUrl = heroLogoUrl,
            ModuleLinks = moduleLinks,
            NavigationGroups = navigationGroups,
            FavoriteEntries = favoriteEntries,
            CanUsePersistentFavorites = canUsePersistentFavorites,
            FavoriteToggleUrl = favoriteToggleUrl,
            Notifications = notifications,
            Banners = banners,
            CanUseNotifications = canUseNotifications,
            UnreadNotificationCount = unreadNotificationCount,
            NotificationMarkReadUrl = notificationMarkReadUrl,
            NotificationMarkAllReadUrl = notificationMarkAllReadUrl,
            NotificationRecentUrl = notificationRecentUrl,
            NotificationPushUrl = notificationPushUrl,
            NotificationsUrl = notificationsUrl,
            CanUseMessages = canUseMessages,
            MessageConversations = messageConversations,
            UnreadMessageCount = unreadMessageCount,
            MessageMarkAllReadUrl = messageMarkAllReadUrl,
            MessagesUrl = messagesUrl,
            NotificationUpdateMode = notificationUpdateOptions.Mode,
            NotificationPollIntervalSeconds = notificationUpdateOptions.PollIntervalSeconds,
            TopBarPollingEnabled = notificationUpdateOptions.UsesPolling,
            TopBarSummaryUrl = topBarSummaryUrl,
            TopBarPollingVisibleIntervalSeconds = notificationUpdateOptions.PollIntervalSeconds,
            TopBarPollingHiddenIntervalSeconds = options.TopBarPolling?.HiddenIntervalSeconds ?? notificationUpdateOptions.PollIntervalSeconds,
            TopBarPollingPushReconnectBaseMs = PositiveOrDefault(options.TopBarPolling?.PushReconnectBaseMs, 2000),
            TopBarPollingPushReconnectMaxMs = PositiveOrDefault(options.TopBarPolling?.PushReconnectMaxMs, 60000),
            ToastPollingVisibleIntervalSeconds = options.ToastPolling?.VisibleIntervalSeconds ?? 60,
            ToastPollingHiddenIntervalSeconds = options.ToastPolling?.HiddenIntervalSeconds ?? 180,
            Links = [portalLink, .. moduleLinks],
            IsPortalAdmin = isPortalAdmin,
            PortalAdminSections = portalAdminSections,
            PortalAdminLinks = portalAdminSections
                .SelectMany(section => section.Items.Select(item => new PortalTopBarLink(item.TextKey, item.Href)))
                .ToArray(),
            LanguageOptions = CreateLanguageOptions(options, cultureSelection),
            PreferredCulture = cultureSelection.PreferredCulture,
            EffectiveCulture = cultureSelection.EffectiveCulture,
            PreferredCultureDisplayText = cultureSelection.PreferredCultureDisplayText,
            EffectiveCultureDisplayText = cultureSelection.EffectiveCultureDisplayText,
            IsCultureFallback = cultureSelection.IsFallback,
            CurrentUserName = currentUserName,
            CurrentUserProfileImageUrl = currentUserProfileImageUrl,
            AvailableRoles = roleContext.AvailableRoles,
            ActiveRoleId = roleContext.ActiveRoleId,
            ActiveRoleName = roleContext.ActiveRoleName,
            OverflowToggleTextKey = "More",
            AllModulesToggleTextKey = "All modules",
            FavoritesToggleTextKey = "Favorites",
            NavigationFilterPlaceholderTextKey = "Search modules",
            NoFavoritesTextKey = "No favorites",
            NotificationsToggleTextKey = "Notifications",
            MessagesToggleTextKey = "Messages",
            NoNotificationsTextKey = "No notifications",
            NoMessagesTextKey = "No conversations",
            MarkAllNotificationsReadTextKey = "Mark all as read",
            MarkAllMessagesReadTextKey = "Mark all as read",
            ViewAllNotificationsTextKey = "View all notifications",
            ViewAllMessagesTextKey = "View all messages",
            AddFavoriteTextKey = "Add favorite",
            RemoveFavoriteTextKey = "Remove favorite",
            PortalAdminToggleTextKey = "Admin",
            LanguageToggleTextKey = "Language",
            LogoutUrl = logoutUrl,
            SettingsUrl = PortalTopBarModelFactory.CombinePortalHref(topBarOptions.PortalBaseUrl, PortalTopBarModel.DefaultSettingsPath),
            ShortcutsEnabled = options.TopbarShortcuts?.Enabled == true,
            AllModulesShortcut = options.TopbarShortcuts?.AllModules ?? "m",
            FavoritesShortcut = options.TopbarShortcuts?.Favorites ?? "f",
            DropdownsOpenOnHover = dropdownsOpenOnHover,
            NotificationsMuted = notificationsMuted,
            NotificationSoundsMuted = notificationSoundsMuted,
            NotificationMuteUrl = notificationMuteUrl,
            SessionStatusCheckEnabled = options.SessionStatusCheck?.Enabled != false,
            SessionStatusUrl = PortalTopBarModel.DefaultSessionStatusPath,
            SessionLoginUrl = loginUrl,
            SessionStatusVisibleIntervalSeconds = PositiveOrDefault(options.SessionStatusCheck?.VisibleIntervalSeconds, 60),
            SessionStatusHiddenIntervalSeconds = PositiveOrDefault(options.SessionStatusCheck?.HiddenIntervalSeconds, 180)
        };
    }

    private static IReadOnlyList<PortalTopBarNavigationGroup> BuildPortalEntryNavigationGroups(
        IReadOnlyList<TopBarPortalEntryRow> rows,
        IReadOnlyList<TopBarAppEntry> apps,
        IReadOnlyDictionary<Guid, TopBarAppEntry> accessibleApps,
        IReadOnlySet<string> permissions,
        string portalBasePath,
        IReadOnlySet<string> platformHosts,
        Func<TopBarPortalEntryRow, string?> resolveHref)
    {
        var nodes = rows
            .Where(row => row.IsEnabled)
            .Select(row =>
            {
                var href = resolveHref(row);
                var canAccess = CanAccessPortalEntry(row, href, apps, accessibleApps, permissions, portalBasePath, platformHosts);
                return new TopBarPortalEntryNode(row, canAccess ? href : null, canAccess);
            })
            .ToArray();

        var enabledEntryIds = nodes.Select(node => node.Row.PortalEntryId).ToHashSet();
        var rowsById = rows.ToDictionary(row => row.PortalEntryId);
        var disabledAncestorIds = new HashSet<int>(
            rows
                .Where(row => !row.IsEnabled)
                .Select(row => row.PortalEntryId));
        nodes = nodes
            .Where(node => !HasDisabledAncestor(node.Row, rowsById, disabledAncestorIds))
            .ToArray();

        var childrenByParentId = nodes
            .Where(node => node.Row.ParentEntryId.HasValue && enabledEntryIds.Contains(node.Row.ParentEntryId.Value))
            .GroupBy(node => node.Row.ParentEntryId!.Value)
            .ToDictionary(group => group.Key, group => group.OrderBy(node => node.Row.DefaultSortOrder).ThenBy(node => node.Row.DisplayName, StringComparer.OrdinalIgnoreCase).ToArray());

        var groups = new List<PortalTopBarNavigationGroup>();
        foreach (var node in nodes
            .Where(node => !node.Row.ParentEntryId.HasValue || !enabledEntryIds.Contains(node.Row.ParentEntryId.Value))
            .OrderBy(node => node.Row.DefaultSortOrder)
            .ThenBy(node => node.Row.DisplayName, StringComparer.OrdinalIgnoreCase))
        {
            var childNodes = childrenByParentId.TryGetValue(node.Row.PortalEntryId, out var children)
                ? children.Where(child => child.CanAccess).ToArray()
                : [];

            if (!node.CanAccess && childNodes.Length == 0)
            {
                continue;
            }

            groups.Add(new PortalTopBarNavigationGroup
            {
                GroupKey = node.Row.EntryKey,
                Title = node.Row.DisplayName,
                EntryKey = node.Row.EntryKey,
                AppInstanceId = GetPortalEntryAppInstanceId(node.Row),
                Href = node.Href ?? string.Empty,
                SortOrder = node.Row.DefaultSortOrder,
                IsFavoritable = node.CanAccess && !string.IsNullOrWhiteSpace(node.Href),
                SearchText = BuildPortalEntrySearchText(node.Row, node.Href),
                Entries = childNodes
                    .Select(child => ToNavigationEntry(child, node.Row))
                    .ToArray()
            });
        }

        return groups;
    }

    private static bool HasDisabledAncestor(
        TopBarPortalEntryRow row,
        IReadOnlyDictionary<int, TopBarPortalEntryRow> rowsById,
        IReadOnlySet<int> disabledEntryIds)
    {
        var visited = new HashSet<int> { row.PortalEntryId };
        var parentId = row.ParentEntryId;
        while (parentId.HasValue)
        {
            if (disabledEntryIds.Contains(parentId.Value))
            {
                return true;
            }

            if (!visited.Add(parentId.Value) || !rowsById.TryGetValue(parentId.Value, out var parent))
            {
                return false;
            }

            parentId = parent.ParentEntryId;
        }

        return false;
    }

    private static IReadOnlyList<PortalTopBarNavigationEntry> FlattenNavigationGroups(
        IReadOnlyList<PortalTopBarNavigationGroup> groups)
    {
        var entries = new List<PortalTopBarNavigationEntry>();
        foreach (var group in groups)
        {
            if (group.IsFavoritable && !string.IsNullOrWhiteSpace(group.EntryKey))
            {
                entries.Add(new PortalTopBarNavigationEntry
                {
                    EntryKey = group.EntryKey,
                    AppInstanceId = group.AppInstanceId,
                    GroupKey = group.GroupKey,
                    GroupTitle = string.Empty,
                    TextKey = group.Title,
                    Href = group.Href,
                    SortOrder = group.SortOrder,
                    IsFavoritable = group.IsFavoritable,
                    IsFavorite = group.IsFavorite,
                    SearchText = group.SearchText
                });
            }

            entries.AddRange(group.Entries);
        }

        return entries;
    }

    private static PortalTopBarNavigationEntry ToNavigationEntry(
        TopBarPortalEntryNode node,
        TopBarPortalEntryRow parent)
        => new()
        {
            EntryKey = node.Row.EntryKey,
            AppInstanceId = GetPortalEntryAppInstanceId(node.Row),
            GroupKey = parent.EntryKey,
            GroupTitle = parent.DisplayName,
            TextKey = node.Row.DisplayName,
            Href = node.Href ?? string.Empty,
            SortOrder = node.Row.DefaultSortOrder,
            IsFavoritable = node.CanAccess && !string.IsNullOrWhiteSpace(node.Href),
            SearchText = BuildPortalEntrySearchText(node.Row, node.Href)
        };

    private static bool CanAccessPortalEntry(
        TopBarPortalEntryRow row,
        string? href,
        IReadOnlyList<TopBarAppEntry> apps,
        IReadOnlyDictionary<Guid, TopBarAppEntry> accessibleApps,
        IReadOnlySet<string> permissions,
        string portalBasePath,
        IReadOnlySet<string> platformHosts)
    {
        if (string.IsNullOrWhiteSpace(href))
        {
            return false;
        }

        if (row.SourceAppInstanceId.HasValue)
        {
            return accessibleApps.ContainsKey(row.SourceAppInstanceId.Value);
        }

        if (TryParseAppInstanceId(row.TargetEntryKey, out var targetAppInstanceId))
        {
            return accessibleApps.ContainsKey(targetAppInstanceId);
        }

        return CanAccessTargetHref(href, apps, accessibleApps, permissions, portalBasePath, platformHosts);
    }

    private static bool CanAccessTargetHref(
        string href,
        IReadOnlyList<TopBarAppEntry> apps,
        IReadOnlyDictionary<Guid, TopBarAppEntry> accessibleApps,
        IReadOnlySet<string> permissions,
        string portalBasePath,
        IReadOnlySet<string> platformHosts)
    {
        var path = href;
        if (Uri.TryCreate(href, UriKind.Absolute, out var absoluteUri))
        {
            // The path rules below describe this platform only; on another host the same
            // path is an unrelated page.
            if (absoluteUri.Scheme is "http" or "https" && !platformHosts.Contains(absoluteUri.Host))
            {
                return true;
            }

            path = absoluteUri.AbsolutePath;
        }

        if (string.IsNullOrWhiteSpace(path) || !path.StartsWith("/", StringComparison.Ordinal))
        {
            return true;
        }

        var normalizedPath = NormalizeAbsolutePath(path);
        if (IsPortalAdminPath(normalizedPath, portalBasePath))
        {
            return PortalAdminNavigation.CanAccess(GetPortalRelativePath(normalizedPath, portalBasePath), permissions);
        }

        var app = FindBestMatchingApp(apps, normalizedPath);
        if (app is not null)
        {
            if (!accessibleApps.ContainsKey(app.AppInstanceId))
            {
                return false;
            }

            var appRelativePath = GetAppRelativePath(normalizedPath, app);
            return !RequiresElevatedAccess(appRelativePath)
                || HasInferredAdminAccess(app, permissions);
        }

        return true;
    }

    private static IReadOnlySet<string> BuildPlatformHosts(
        WebAppOptions options,
        IReadOnlyList<TopBarAppEntry> apps,
        string currentHost)
    {
        var hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { currentHost };
        foreach (var url in apps
            .SelectMany(app => new[] { app.RoutePath, app.PublicUrl, app.HostBaseUrl })
            .Append(options.PortalTopBar?.PortalBaseUrl))
        {
            if (Uri.TryCreate(Clean(url), UriKind.Absolute, out var uri))
            {
                hosts.Add(uri.Host);
            }
        }

        return hosts;
    }

    private static Guid? GetPortalEntryAppInstanceId(TopBarPortalEntryRow row)
    {
        if (row.SourceAppInstanceId.HasValue)
        {
            return row.SourceAppInstanceId.Value;
        }

        return TryParseAppInstanceId(row.TargetEntryKey, out var targetAppInstanceId)
            ? targetAppInstanceId
            : null;
    }

    private static string BuildPortalEntrySearchText(TopBarPortalEntryRow row, string? href)
        => $"{row.DisplayName} {row.Description} {href} {row.EntryKey} {row.TargetEntryKey}".Trim();

    private static void ApplyFavorites(
        IReadOnlyList<PortalTopBarNavigationGroup> groups,
        IReadOnlyList<FavoriteRef> favorites)
    {
        foreach (var group in groups)
        {
            group.IsFavorite = favorites.Any(favorite =>
                string.Equals(favorite.EntryKey, group.EntryKey, StringComparison.Ordinal)
                && (!favorite.AppInstanceId.HasValue || favorite.AppInstanceId == group.AppInstanceId));

            foreach (var entry in group.Entries)
            {
                entry.IsFavorite = favorites.Any(favorite =>
                    string.Equals(favorite.EntryKey, entry.EntryKey, StringComparison.Ordinal)
                    && (!favorite.AppInstanceId.HasValue || favorite.AppInstanceId == entry.AppInstanceId));
            }
        }
    }

    private static IReadOnlyList<PortalTopBarNavigationEntry> BuildFavoriteEntries(
        IReadOnlyList<PortalTopBarNavigationEntry> entries)
        => entries
            .Where(entry => entry.IsFavorite)
            .OrderBy(entry => entry.GroupTitle, StringComparer.OrdinalIgnoreCase)
            .ThenBy(entry => entry.TextKey, StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private static bool IsContentWebApp(TopBarAppEntry app)
        => string.Equals(app.AppKey, "content_webapp_webapp", StringComparison.OrdinalIgnoreCase)
            || string.Equals(app.AppInstanceKey, "content_webapp_webapp", StringComparison.OrdinalIgnoreCase)
            || string.Equals(app.RoutePath?.Trim('/'), "content", StringComparison.OrdinalIgnoreCase);

    private static int? TryGetOmpUserId(ClaimsPrincipal user)
    {
        var claimValue = user.FindFirstValue(OmpAuthDefaults.UserIdClaimType);
        return int.TryParse(claimValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var userId)
            ? userId
            : null;
    }

    private async Task<PortalTopBarNotificationUpdateOptions> GetNotificationUpdateOptionsAsync(
        int? userId,
        int? activeRoleId,
        IReadOnlyCollection<string> effectivePermissions,
        TopBarPollingOptions? topBarPolling,
        CancellationToken ct)
    {
        // An explicit local opt-out wins over the platform default. WebApp:TopBarPolling
        // :Enabled = false was only honored by the DB-failure fallback model, so an
        // operator who set it in an app's appsettings.json saw polling continue
        // unchanged -- and the knob started working only once the OMP database became
        // unreachable. A dead configuration switch (R6-E3).
        if (topBarPolling?.Enabled == false)
        {
            return PortalTopBarNotificationUpdateOptions.FromWebAppOptions(topBarPolling);
        }

        var modeValue = await _configuration.GetEffectiveStringAsync(
            PortalTopBarNotificationUpdateOptions.ConfigCategory,
            PortalTopBarNotificationUpdateOptions.ModeConfigSetting,
            userId,
            activeRoleId,
            effectivePermissions,
            ct);

        var pollIntervalValue = await _configuration.GetEffectiveStringAsync(
            PortalTopBarNotificationUpdateOptions.ConfigCategory,
            PortalTopBarNotificationUpdateOptions.PollIntervalSecondsConfigSetting,
            userId,
            activeRoleId,
            effectivePermissions,
            ct);

        return PortalTopBarNotificationUpdateOptions.FromConfig(modeValue, pollIntervalValue);
    }

    /// <summary>The top bar's bit-backed Portal user settings (hover, mute) in one round
    /// trip: each enabled definition with the user's value or its default. A definition the
    /// installation lacks is simply absent, and the caller falls back to the code default.</summary>
    private async Task<Dictionary<string, bool>> GetPortalBitSettingsAsync(int userId, CancellationToken ct)
    {
        const string sql = @"
SELECT d.setting_name,
       CAST(COALESCE(v.setting_value, d.default_bit_value) AS bit)
FROM omp_portal.user_setting_definitions d
LEFT JOIN omp_portal.user_setting_bit_values v
    ON v.user_setting_definition_id = d.user_setting_definition_id
   AND v.user_id = @user_id
WHERE d.setting_category = @setting_category
  AND d.setting_name IN (@hover_setting_name, @muted_setting_name, @sounds_setting_name)
  AND d.value_kind = @value_kind
  AND d.is_enabled = 1;";

        var values = new Dictionary<string, bool>(StringComparer.Ordinal);
        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.Add("@user_id", SqlDbType.Int).Value = userId;
        cmd.Parameters.Add("@setting_category", SqlDbType.NVarChar, 100).Value = PortalSettingCategory;
        cmd.Parameters.Add("@hover_setting_name", SqlDbType.NVarChar, 200).Value = TopbarDropdownsOpenOnHoverSetting;
        cmd.Parameters.Add("@muted_setting_name", SqlDbType.NVarChar, 200).Value = NotificationToastsMutedSetting;
        cmd.Parameters.Add("@sounds_setting_name", SqlDbType.NVarChar, 200).Value = NotificationSoundsEnabledSetting;
        cmd.Parameters.Add("@value_kind", SqlDbType.TinyInt).Value = BitValueKind;

        await using var rdr = await cmd.ExecuteReaderAsync(ct);
        while (await rdr.ReadAsync(ct))
        {
            // No stored value and no stored default: leave the key out so the
            // caller's code default applies, as the per-setting query did.
            if (!rdr.IsDBNull(1))
            {
                values[rdr.GetString(0)] = rdr.GetBoolean(1);
            }
        }

        return values;
    }

    private async Task<string?> GetUserProfileImageUrlAsync(
        int userId,
        string portalBaseUrl,
        CancellationToken ct)
    {
        const string sql = @"
SELECT profile_image_storage_key
FROM omp.users
WHERE user_id = @user_id
  AND account_status = 1;";

        await using var conn = _db.Create();
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.Add("@user_id", SqlDbType.Int).Value = userId;

        var storageKey = await cmd.ExecuteScalarAsync(ct) as string;
        var avatarPath = OmpAvatarHelper.BuildUserAvatarPath(userId, storageKey);
        return string.IsNullOrWhiteSpace(avatarPath)
            ? null
            : PortalTopBarModelFactory.CombinePortalHref(portalBaseUrl, avatarPath);
    }

    private string GetLogoutUrl()
        => string.IsNullOrWhiteSpace(_authOptions.Value.LogoutPath)
            ? OmpAuthDefaults.LogoutPath
            : _authOptions.Value.LogoutPath;

    private string GetLoginUrl()
        => string.IsNullOrWhiteSpace(_authOptions.Value.LoginPath)
            ? OmpAuthDefaults.LoginPath
            : _authOptions.Value.LoginPath;

    private static int PositiveOrDefault(int? value, int fallback)
        => value is > 0 ? value.Value : fallback;

    private static IReadOnlyList<PortalTopBarCultureOption> CreateLanguageOptions(
        WebAppOptions options,
        CultureSelectionResult cultureSelection)
    {
        var cultures = (options.SupportedCultures ?? Array.Empty<string>())
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(c => c.Trim())
            .ToArray();

        if (cultures.Length == 0)
        {
            cultures = [cultureSelection.EffectiveCulture];
        }

        return cultures
            .Select(c => new PortalTopBarCultureOption(c, ToCultureDisplayText(c), string.Equals(c, cultureSelection.EffectiveCulture, StringComparison.OrdinalIgnoreCase)))
            .ToArray();
    }


    private static bool HasAccess(TopBarAppEntry app, IReadOnlySet<string> permissions)
    {
        if (app.RequiredPermissions.Count == 0)
        {
            return true;
        }

        return app.RequireAll
            ? app.RequiredPermissions.All(permissions.Contains)
            : app.RequiredPermissions.Any(permissions.Contains);
    }

    private static TopBarAppEntry? FindBestMatchingApp(
        IReadOnlyList<TopBarAppEntry> apps,
        string normalizedPath)
    {
        return apps
            .Where(app => !IsPortalApp(app))
            .Select(app => new
            {
                App = app,
                Prefix = GetAppPathPrefix(app)
            })
            .Where(x => !string.IsNullOrWhiteSpace(x.Prefix) && IsPathMatch(normalizedPath, x.Prefix!))
            .OrderByDescending(x => x.Prefix!.Length)
            .Select(x => x.App)
            .FirstOrDefault();
    }

    private static string GetAppRelativePath(string normalizedPath, TopBarAppEntry app)
    {
        var prefix = GetAppPathPrefix(app);
        if (string.IsNullOrWhiteSpace(prefix) || string.Equals(normalizedPath, prefix, StringComparison.OrdinalIgnoreCase))
        {
            return "/";
        }

        var remainder = normalizedPath[prefix.Length..].TrimStart('/');
        return string.IsNullOrWhiteSpace(remainder)
            ? "/"
            : $"/{remainder}";
    }

    private static string? GetAppPathPrefix(TopBarAppEntry app)
    {
        var routePath = Clean(app.RoutePath);
        if (string.IsNullOrWhiteSpace(routePath) || Uri.TryCreate(routePath, UriKind.Absolute, out _))
        {
            return null;
        }

        return NormalizeAbsolutePath($"/{routePath.Trim('/')}");
    }

    private static bool RequiresElevatedAccess(string appRelativePath)
    {
        if (string.IsNullOrWhiteSpace(appRelativePath) || string.Equals(appRelativePath, "/", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // Match whole path segments, not substrings: Contains("/new") also fired
        // for ordinary pages like /news or /editorial, so non-admins lost those
        // nav entries and role-switch return URLs to them were rejected (R4-E14).
        var segments = appRelativePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments.Any(segment =>
            segment.Equals("edit", StringComparison.OrdinalIgnoreCase)
            || segment.Equals("admin", StringComparison.OrdinalIgnoreCase)
            || segment.Equals("create", StringComparison.OrdinalIgnoreCase)
            || segment.Equals("new", StringComparison.OrdinalIgnoreCase)
            || segment.Equals("delete", StringComparison.OrdinalIgnoreCase));
    }

    private static bool HasInferredAdminAccess(TopBarAppEntry app, IReadOnlySet<string> permissions)
    {
        var candidatePermissions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var permission in app.RequiredPermissions.Where(permission => permission.EndsWith(ViewPermissionSuffix, StringComparison.OrdinalIgnoreCase)))
        {
            candidatePermissions.Add($"{permission[..^ViewPermissionSuffix.Length]}.Admin");
        }

        if (!string.IsNullOrWhiteSpace(app.AppKey))
        {
            candidatePermissions.Add($"{app.AppKey}.Admin");
        }

        if (!string.IsNullOrWhiteSpace(app.AppInstanceKey))
        {
            candidatePermissions.Add($"{app.AppInstanceKey}.Admin");
        }

        if (IsContentWebApp(app))
        {
            candidatePermissions.Add(ContentManagePermission);
        }

        return candidatePermissions.Count == 0 || candidatePermissions.Any(permissions.Contains);
    }

    private static string GetPortalBasePath(WebAppOptions options)
    {
        var portalBaseUrl = options.PortalTopBar?.PortalBaseUrl;
        if (string.IsNullOrWhiteSpace(portalBaseUrl))
        {
            return "/";
        }

        if (Uri.TryCreate(portalBaseUrl, UriKind.Absolute, out var absolutePortalUri))
        {
            return NormalizeAbsolutePath(absolutePortalUri.AbsolutePath);
        }

        return portalBaseUrl.StartsWith("/", StringComparison.Ordinal)
            ? NormalizeAbsolutePath(portalBaseUrl)
            : "/";
    }

    private static bool IsPortalRootPath(string normalizedPath, string portalBasePath)
        => string.Equals(normalizedPath, NormalizeAbsolutePath(portalBasePath), StringComparison.OrdinalIgnoreCase);

    private static bool IsPortalAdminPath(string normalizedPath, string portalBasePath)
        => IsPathMatch(normalizedPath, CombineRelativePath(portalBasePath, "admin"));

    /// <summary>The path below the portal base ("/admin/activitylog" for "/portal/admin/activitylog").</summary>
    private static string GetPortalRelativePath(string normalizedPath, string portalBasePath)
    {
        var basePath = NormalizeAbsolutePath(portalBasePath);
        if (string.Equals(basePath, "/", StringComparison.Ordinal))
        {
            return normalizedPath;
        }

        if (string.Equals(normalizedPath, basePath, StringComparison.OrdinalIgnoreCase))
        {
            return "/";
        }

        return normalizedPath.StartsWith($"{basePath}/", StringComparison.OrdinalIgnoreCase)
            ? normalizedPath[basePath.Length..]
            : normalizedPath;
    }

    private static bool IsPortalRelativePath(string normalizedPath, string portalBasePath)
        => IsPortalRootPath(normalizedPath, portalBasePath)
            || !string.Equals(portalBasePath, "/", StringComparison.OrdinalIgnoreCase)
            && IsPathMatch(normalizedPath, portalBasePath);

    private static bool IsPathMatch(string normalizedPath, string normalizedPrefix)
    {
        if (string.Equals(normalizedPrefix, "/", StringComparison.OrdinalIgnoreCase))
        {
            return normalizedPath.StartsWith("/", StringComparison.Ordinal);
        }

        return string.Equals(normalizedPath, normalizedPrefix, StringComparison.OrdinalIgnoreCase)
            || normalizedPath.StartsWith($"{normalizedPrefix}/", StringComparison.OrdinalIgnoreCase);
    }

    private static string CombineRelativePath(string basePath, string relativePath)
    {
        var normalizedBasePath = NormalizeAbsolutePath(basePath);
        var trimmedRelativePath = relativePath.Trim('/');
        if (string.IsNullOrWhiteSpace(trimmedRelativePath))
        {
            return normalizedBasePath;
        }

        return string.Equals(normalizedBasePath, "/", StringComparison.Ordinal)
            ? $"/{trimmedRelativePath}"
            : $"{normalizedBasePath}/{trimmedRelativePath}";
    }

    private static string NormalizeAbsolutePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return "/";
        }

        var normalizedPath = path.Trim();
        var questionMarkIndex = normalizedPath.IndexOf('?');
        var hashIndex = normalizedPath.IndexOf('#');
        var queryIndex = questionMarkIndex >= 0 && hashIndex >= 0
            ? Math.Min(questionMarkIndex, hashIndex)
            : Math.Max(questionMarkIndex, hashIndex);
        if (queryIndex >= 0)
        {
            normalizedPath = normalizedPath[..queryIndex];
        }

        normalizedPath = normalizedPath.Trim('/');
        return string.IsNullOrWhiteSpace(normalizedPath)
            ? "/"
            : $"/{normalizedPath}";
    }

    private static string ExtractPath(string returnUrl)
    {
        var questionMarkIndex = returnUrl.IndexOf('?');
        var hashIndex = returnUrl.IndexOf('#');
        var queryIndex = questionMarkIndex >= 0 && hashIndex >= 0
            ? Math.Min(questionMarkIndex, hashIndex)
            : Math.Max(questionMarkIndex, hashIndex);
        return queryIndex >= 0
            ? returnUrl[..queryIndex]
            : returnUrl;
    }

    private static bool TryNormalizeRelativeReturnPath(string? returnUrl, out string normalizedPath)
    {
        normalizedPath = "/";
        if (string.IsNullOrWhiteSpace(returnUrl)
            || !Uri.IsWellFormedUriString(returnUrl, UriKind.Relative))
        {
            return false;
        }

        var path = ExtractPath(returnUrl);
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        normalizedPath = NormalizeAbsolutePath(path);
        return true;
    }

    private static string ToCultureDisplayText(string culture)
    {
        if (culture.StartsWith("sv", StringComparison.OrdinalIgnoreCase))
        {
            return "Swedish";
        }

        if (culture.StartsWith("en", StringComparison.OrdinalIgnoreCase))
        {
            return "English";
        }

        try
        {
            return CultureInfo.GetCultureInfo(culture).NativeName;
        }
        catch (CultureNotFoundException)
        {
            return culture;
        }
    }

    private async Task<IReadOnlyList<TopBarPortalEntryRow>> GetPortalEntryRowsAsync(CancellationToken ct)
    {
        if (_cache.TryGetValue<IReadOnlyList<TopBarPortalEntryRow>>(PortalEntryRowsCacheKey, out var cached)
            && cached is not null)
        {
            return cached;
        }

        var rows = await LoadPortalEntryRowsAsync(ct);
        _cache.Set(PortalEntryRowsCacheKey, rows, NavCacheLifetime);
        return rows;
    }

    private async Task<IReadOnlyList<TopBarPortalEntryRow>> LoadPortalEntryRowsAsync(CancellationToken ct)
    {
        await using var conn = _db.Create();
        await conn.OpenAsync(ct);

        const string sql = @"
IF OBJECT_ID(N'omp_portal.portal_entries', N'U') IS NULL
BEGIN
    SELECT CAST(NULL AS int) AS portal_entry_id,
           CAST(NULL AS int) AS parent_entry_id,
           CAST(NULL AS nvarchar(200)) AS entry_key,
           CAST(NULL AS nvarchar(200)) AS display_name,
           CAST(NULL AS nvarchar(1000)) AS description,
           CAST(NULL AS nvarchar(600)) AS target_url,
           CAST(NULL AS nvarchar(200)) AS target_entry_key,
           CAST(NULL AS uniqueidentifier) AS source_app_instance_id,
           CAST(NULL AS bit) AS is_enabled,
           CAST(NULL AS int) AS default_sort_order
    WHERE 1 = 0;
END
ELSE
BEGIN
    SELECT portal_entry_id,
           parent_entry_id,
           entry_key,
           display_name,
           description,
           target_url,
           target_entry_key,
           source_app_instance_id,
           is_enabled,
           default_sort_order
    FROM omp_portal.portal_entries
    ORDER BY COALESCE(parent_entry_id, portal_entry_id),
             CASE WHEN parent_entry_id IS NULL THEN 0 ELSE 1 END,
             default_sort_order,
             display_name;
END";

        await using var cmd = new SqlCommand(sql, conn);
        await using var rdr = await cmd.ExecuteReaderAsync(ct);

        var rows = new List<TopBarPortalEntryRow>();
        while (await rdr.ReadAsync(ct))
        {
            rows.Add(new TopBarPortalEntryRow
            {
                PortalEntryId = rdr.GetInt32(0),
                ParentEntryId = rdr.IsDBNull(1) ? null : rdr.GetInt32(1),
                EntryKey = rdr.GetString(2),
                DisplayName = rdr.GetString(3),
                Description = rdr.IsDBNull(4) ? null : rdr.GetString(4),
                TargetUrl = rdr.IsDBNull(5) ? null : rdr.GetString(5),
                TargetEntryKey = rdr.IsDBNull(6) ? null : rdr.GetString(6),
                SourceAppInstanceId = rdr.IsDBNull(7) ? null : rdr.GetGuid(7),
                IsEnabled = rdr.GetBoolean(8),
                DefaultSortOrder = rdr.GetInt32(9)
            });
        }

        return rows;
    }

    private async Task<IReadOnlyList<FavoriteRef>> GetFavoriteRefsAsync(int userId, CancellationToken ct)
    {
        await using var conn = _db.Create();
        await conn.OpenAsync(ct);

        const string sql = @"
IF OBJECT_ID(N'omp_portal.user_navigation_favorites', N'U') IS NULL
BEGIN
    SELECT CAST(NULL AS nvarchar(200)) AS entry_key,
           CAST(NULL AS uniqueidentifier) AS app_instance_id,
           CAST(NULL AS int) AS sort_order
    WHERE 1 = 0;
END
ELSE
BEGIN
    SELECT entry_key,
           app_instance_id,
           sort_order
    FROM omp_portal.user_navigation_favorites
    WHERE user_id = @user_id
    ORDER BY COALESCE(sort_order, 2147483647),
             created_at,
             entry_key;
END";

        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.Add("@user_id", SqlDbType.Int).Value = userId;
        await using var rdr = await cmd.ExecuteReaderAsync(ct);

        var rows = new List<FavoriteRef>();
        while (await rdr.ReadAsync(ct))
        {
            rows.Add(new FavoriteRef(
                rdr.GetString(0),
                rdr.IsDBNull(1) ? null : rdr.GetGuid(1),
                rdr.IsDBNull(2) ? null : rdr.GetInt32(2)));
        }

        return rows;
    }

    private async Task<bool> ToggleFavoriteRowAsync(
        int userId,
        PortalTopBarNavigationEntry entry,
        CancellationToken ct)
    {
        await using var conn = _db.Create();
        await conn.OpenAsync(ct);

        // Serialize the toggle and match the FULL key including app_instance_id:
        // - Without the transaction + UPDLOCK/SERIALIZABLE a double-clicked star
        //   fired two concurrent toggles that both passed EXISTS and both
        //   INSERTed, so the second hit the unique index and 500'd.
        // - Matching on (user_id, entry_key) alone deleted the sibling favorite of
        //   another app instance that shares entry_key (R4-E8).
        const string sql = @"
SET XACT_ABORT ON;
BEGIN TRANSACTION;

IF EXISTS
(
    SELECT 1
    FROM omp_portal.user_navigation_favorites WITH (UPDLOCK, SERIALIZABLE)
    WHERE user_id = @user_id
      AND entry_key = @entry_key
      AND ((app_instance_id = @app_instance_id) OR (app_instance_id IS NULL AND @app_instance_id IS NULL))
)
BEGIN
    DELETE FROM omp_portal.user_navigation_favorites
    WHERE user_id = @user_id
      AND entry_key = @entry_key
      AND ((app_instance_id = @app_instance_id) OR (app_instance_id IS NULL AND @app_instance_id IS NULL));

    COMMIT;
    SELECT CAST(0 AS bit);
END
ELSE
BEGIN
    INSERT INTO omp_portal.user_navigation_favorites(user_id, entry_key, app_instance_id, sort_order)
    VALUES(@user_id, @entry_key, @app_instance_id, @sort_order);

    COMMIT;
    SELECT CAST(1 AS bit);
END";

        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.Add("@user_id", SqlDbType.Int).Value = userId;
        cmd.Parameters.Add("@entry_key", SqlDbType.NVarChar, 200).Value = entry.EntryKey;
        cmd.Parameters.Add("@app_instance_id", SqlDbType.UniqueIdentifier).Value =
            entry.AppInstanceId.HasValue ? entry.AppInstanceId.Value : DBNull.Value;
        cmd.Parameters.Add("@sort_order", SqlDbType.Int).Value = entry.SortOrder;

        return Convert.ToBoolean(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
    }

    // Schema shape is an install-time fact, so probe it once per process instead
    // of on every topbar render/summary poll (R4-E11).
    private static bool? _hostBaseUrlColumnExists;

    private static async Task<bool> HostBaseUrlColumnExistsAsync(SqlConnection conn, CancellationToken ct)
    {
        if (_hostBaseUrlColumnExists is { } cached)
        {
            return cached;
        }

        const string sql = "SELECT CAST(CASE WHEN COL_LENGTH('omp.Hosts', 'BaseUrl') IS NULL THEN 0 ELSE 1 END AS bit);";
        await using var cmd = new SqlCommand(sql, conn);
        var exists = Convert.ToBoolean(await cmd.ExecuteScalarAsync(ct));
        _hostBaseUrlColumnExists = exists;
        return exists;
    }

    private static string? ResolveHref(HttpRequest request, TopBarAppEntry app)
    {
        var routePath = Clean(app.RoutePath);
        if (!string.IsNullOrWhiteSpace(routePath))
        {
            if (Uri.TryCreate(routePath, UriKind.Absolute, out var absoluteRoute))
            {
                // Only http(s) absolute routes are emitted as nav hrefs. R4-E2 added
                // this allowlist to the sibling ResolveTargetUrl but left ResolveHref
                // untouched, so a javascript:/data: RoutePath registered for an app
                // still parsed as an absolute URI and was rendered as href="..." in
                // the shared top bar for every user — script execution in the app's
                // origin from app-registration write access (R5S-E1).
                return absoluteRoute.Scheme is "http" or "https"
                    ? absoluteRoute.AbsoluteUri
                    : null;
            }

            var hostRoot = ResolveHostRoot(request, app);
            return string.IsNullOrWhiteSpace(hostRoot)
                ? null
                : CombineHostRootAndRoute(hostRoot, routePath);
        }

        var publicUrl = Clean(app.PublicUrl);
        if (!string.IsNullOrWhiteSpace(publicUrl))
        {
            // Run PublicUrl through the same scheme/relative validation instead of
            // emitting it verbatim, so a javascript:/data: PublicUrl cannot slip
            // into the href either (R5S-E1).
            return ResolveTargetUrl(request, publicUrl);
        }

        if (IsPortalApp(app))
        {
            var portalPath = request.PathBase.HasValue ? request.PathBase.Value.ToString() : string.Empty;
            return $"{request.GetPublicBaseUrl().TrimEnd('/')}{portalPath}";
        }

        return null;
    }

    private static string? ResolvePortalEntryHref(
        HttpRequest request,
        TopBarPortalEntryRow row,
        IReadOnlyDictionary<Guid, TopBarAppEntry> accessibleApps)
    {
        if (!string.IsNullOrWhiteSpace(row.TargetEntryKey)
            && row.SourceAppInstanceId is Guid sourceAppInstanceId
            && accessibleApps.TryGetValue(sourceAppInstanceId, out var sourceApp))
        {
            return ResolveHref(request, sourceApp);
        }

        if (TryParseAppInstanceId(row.TargetEntryKey, out var targetAppInstanceId)
            && accessibleApps.TryGetValue(targetAppInstanceId, out var targetApp))
        {
            return ResolveHref(request, targetApp);
        }

        return ResolveTargetUrl(request, row.TargetUrl);
    }

    private static string? ResolvePortalEntryHref(
        Uri currentUri,
        TopBarPortalEntryRow row,
        IReadOnlyDictionary<Guid, TopBarAppEntry> accessibleApps)
    {
        if (!string.IsNullOrWhiteSpace(row.TargetEntryKey)
            && row.SourceAppInstanceId is Guid sourceAppInstanceId
            && accessibleApps.TryGetValue(sourceAppInstanceId, out var sourceApp))
        {
            return ResolveHref(currentUri, sourceApp);
        }

        if (TryParseAppInstanceId(row.TargetEntryKey, out var targetAppInstanceId)
            && accessibleApps.TryGetValue(targetAppInstanceId, out var targetApp))
        {
            return ResolveHref(currentUri, targetApp);
        }

        return ResolveTargetUrl(currentUri, row.TargetUrl);
    }

    private static string? ResolveTargetUrl(HttpRequest request, string? targetUrl)
    {
        if (string.IsNullOrWhiteSpace(targetUrl))
        {
            return null;
        }

        var trimmed = targetUrl.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var absoluteUri))
        {
            // Only http(s) absolute URLs are rendered as nav hrefs. Without this
            // an absolute URI parsed successfully for javascript:/data: schemes
            // too, and the value was emitted as href="..." in the shared top bar
            // for every user — so portal-entry write access became script
            // execution in each app's origin (R4-E2).
            return absoluteUri.Scheme is "http" or "https"
                ? absoluteUri.AbsoluteUri
                : null;
        }

        if (trimmed.StartsWith("//", StringComparison.Ordinal) || trimmed.Contains('\\', StringComparison.Ordinal))
        {
            return null;
        }

        // A relative value must not smuggle in a scheme (e.g. "javascript:...")
        // that the browser resolves against the current document.
        if (trimmed.Contains(':', StringComparison.Ordinal)
            && !trimmed.StartsWith("/", StringComparison.Ordinal))
        {
            return null;
        }

        if (trimmed.StartsWith("/", StringComparison.Ordinal))
        {
            return trimmed;
        }

        return $"{request.GetPublicBaseUrl().TrimEnd('/')}/{trimmed.TrimStart('/')}";
    }

    private static string BuildRequestEndpointHref(HttpRequest request, string endpointPath)
    {
        var pathBase = request.PathBase.HasValue
            ? request.PathBase.Value!.TrimEnd('/')
            : string.Empty;

        return string.IsNullOrWhiteSpace(pathBase)
            ? endpointPath
            : $"{pathBase}{endpointPath}";
    }

    private static string? ResolveHref(Uri currentUri, TopBarAppEntry app)
    {
        var routePath = Clean(app.RoutePath);
        if (!string.IsNullOrWhiteSpace(routePath))
        {
            if (Uri.TryCreate(routePath, UriKind.Absolute, out var absoluteRoute))
            {
                // Same http(s) allowlist as the HttpRequest overload. R4-E2 hardened
                // ResolveTargetUrl and R5S-E1 hardened the HttpRequest ResolveHref,
                // but THIS overload -- the one the Blazor render path uses when no
                // HttpContext is available -- was left with the original behaviour, so
                // a javascript:/data: RoutePath still became a clickable top-bar href
                // for every user of a Blazor module (R6-E1).
                return absoluteRoute.Scheme is "http" or "https"
                    ? absoluteRoute.AbsoluteUri
                    : null;
            }

            var hostRoot = ResolveHostRoot(currentUri, app);
            return string.IsNullOrWhiteSpace(hostRoot)
                ? null
                : CombineHostRootAndRoute(hostRoot, routePath);
        }

        var publicUrl = Clean(app.PublicUrl);
        if (!string.IsNullOrWhiteSpace(publicUrl))
        {
            // Was returned verbatim -- weaker even than the pre-R4-E2 state, so
            // javascript:, data: and protocol-relative //evil.host all passed.
            // Validate it exactly like the HttpRequest overload does (R6-E1).
            return ResolveTargetUrl(currentUri, publicUrl);
        }

        if (IsPortalApp(app))
        {
            var authority = currentUri.GetLeftPart(UriPartial.Authority).TrimEnd('/');
            var currentPath = currentUri.AbsolutePath;
            var firstSlash = currentPath.IndexOf('/', 1);
            var basePath = firstSlash > 0 ? currentPath[..firstSlash] : string.Empty;
            return string.IsNullOrWhiteSpace(basePath) ? authority : $"{authority}{basePath}";
        }

        return null;
    }

    private static string? ResolveTargetUrl(Uri currentUri, string? targetUrl)
    {
        if (string.IsNullOrWhiteSpace(targetUrl))
        {
            return null;
        }

        var trimmed = targetUrl.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var absoluteUri))
        {
            // Only http(s) absolute URLs are rendered as nav hrefs. Without this
            // an absolute URI parsed successfully for javascript:/data: schemes
            // too, and the value was emitted as href="..." in the shared top bar
            // for every user — so portal-entry write access became script
            // execution in each app's origin (R4-E2).
            return absoluteUri.Scheme is "http" or "https"
                ? absoluteUri.AbsoluteUri
                : null;
        }

        if (trimmed.StartsWith("//", StringComparison.Ordinal) || trimmed.Contains('\\', StringComparison.Ordinal))
        {
            return null;
        }

        // A relative value must not smuggle in a scheme (e.g. "javascript:...")
        // that the browser resolves against the current document.
        if (trimmed.Contains(':', StringComparison.Ordinal)
            && !trimmed.StartsWith("/", StringComparison.Ordinal))
        {
            return null;
        }

        if (trimmed.StartsWith("/", StringComparison.Ordinal))
        {
            return trimmed;
        }

        return $"{currentUri.GetLeftPart(UriPartial.Authority).TrimEnd('/')}/{trimmed.TrimStart('/')}";
    }

    private static string BuildUriEndpointHref(Uri currentUri, string endpointPath)
    {
        var firstSegment = currentUri.AbsolutePath
            .Trim('/')
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault();
        var basePath = string.IsNullOrWhiteSpace(firstSegment)
            ? string.Empty
            : $"/{firstSegment}";

        return string.IsNullOrWhiteSpace(basePath)
            ? endpointPath
            : $"{basePath.TrimEnd('/')}{endpointPath}";
    }

    private async Task<IReadOnlyList<TopBarAppEntry>> GetEnabledWebAppsAsync(CancellationToken ct)
    {
        if (_cache.TryGetValue<IReadOnlyList<TopBarAppEntry>>(EnabledWebAppsCacheKey, out var cached)
            && cached is not null)
        {
            return cached;
        }

        var apps = await LoadEnabledWebAppsAsync(ct);
        _cache.Set(EnabledWebAppsCacheKey, apps, NavCacheLifetime);
        return apps;
    }

    private async Task<IReadOnlyList<TopBarAppEntry>> LoadEnabledWebAppsAsync(CancellationToken ct)
    {
        await using var conn = _db.Create();
        await conn.OpenAsync(ct);

        var hasHostBaseUrl = await HostBaseUrlColumnExistsAsync(conn, ct);
        var hostBaseUrlSelect = hasHostBaseUrl
            ? "h.BaseUrl"
            : "CAST(NULL AS nvarchar(300)) AS BaseUrl";

        var sql = $@"
SELECT ai.AppInstanceId,
       ai.AppInstanceKey,
       a.AppKey,
       ai.DisplayName,
       ai.RoutePath,
       ai.PublicUrl,
       h.HostKey,
       {hostBaseUrlSelect},
       ai.SortOrder,
       p.Name AS PermissionName,
       ap.RequireAll,
       m.ModuleKey,
       mi.ModuleInstanceKey,
       mi.DisplayName AS ModuleInstanceDisplayName,
       m.DisplayName AS ModuleDisplayName
FROM omp.AppInstances ai
INNER JOIN omp.Apps a ON a.AppId = ai.AppId
INNER JOIN omp.ModuleInstances mi ON mi.ModuleInstanceId = ai.ModuleInstanceId
INNER JOIN omp.Modules m ON m.ModuleId = mi.ModuleId
LEFT JOIN omp.Hosts h ON h.HostId = ai.HostId
LEFT JOIN omp.AppPermissions ap ON ap.AppId = a.AppId
LEFT JOIN omp.Permissions p ON p.PermissionId = ap.PermissionId
WHERE ai.IsEnabled = 1
  AND ai.IsAllowed = 1
  AND mi.IsEnabled = 1
  AND m.IsEnabled = 1
  AND a.AppType = N'WebApp'
ORDER BY ai.SortOrder,
         ai.DisplayName;";

        await using var cmd = new SqlCommand(sql, conn);
        await using var rdr = await cmd.ExecuteReaderAsync(ct);

        var map = new Dictionary<Guid, TopBarAppEntry>();
        while (await rdr.ReadAsync(ct))
        {
            var appInstanceId = rdr.GetGuid(0);
            if (!map.TryGetValue(appInstanceId, out var entry))
            {
                entry = new TopBarAppEntry
                {
                    AppInstanceId = appInstanceId,
                    AppInstanceKey = rdr.GetString(1),
                    AppKey = rdr.GetString(2),
                    DisplayName = rdr.GetString(3),
                    RoutePath = rdr.IsDBNull(4) ? null : rdr.GetString(4),
                    PublicUrl = rdr.IsDBNull(5) ? null : rdr.GetString(5),
                    HostKey = rdr.IsDBNull(6) ? null : rdr.GetString(6),
                    HostBaseUrl = rdr.IsDBNull(7) ? null : rdr.GetString(7),
                    SortOrder = rdr.GetInt32(8),
                    RequireAll = !rdr.IsDBNull(10) && rdr.GetBoolean(10),
                    ModuleKey = rdr.GetString(11),
                    ModuleInstanceKey = rdr.GetString(12),
                    ModuleDisplayName = rdr.IsDBNull(13) ? rdr.GetString(14) : rdr.GetString(13)
                };

                map[appInstanceId] = entry;
            }
            else
            {
                // Permission joins can return multiple rows for the same app instance; keep the strictest
                // RequireAll value so a later permissive row cannot weaken an all-required permission set.
                entry.RequireAll = entry.RequireAll || (!rdr.IsDBNull(10) && rdr.GetBoolean(10));
            }

            if (!rdr.IsDBNull(9))
            {
                entry.RequiredPermissions.Add(rdr.GetString(9));
            }
        }

        return map.Values
            .OrderBy(x => x.SortOrder)
            .ThenBy(x => x.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static bool IsPortalApp(TopBarAppEntry app)
    {
        return string.Equals(app.AppKey, "omp_portal", StringComparison.OrdinalIgnoreCase)
            || string.Equals(app.AppInstanceKey, "omp_portal", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// True for a host base URL we are willing to use as the root of an emitted href.
    /// </summary>
    /// <remarks>
    /// omp.Hosts.BaseUrl was the one DB-supplied value still reaching an href without a
    /// scheme check. R4-E2, R5S-E1 and R6-E1 all stopped at RoutePath/PublicUrl/target_url
    /// and never touched the host root those same paths fall back to. .NET gives unknown
    /// schemes with // an authority, so a BaseUrl of javascript://x survives
    /// GetLeftPart(Authority) and CombineHostRootAndRoute then appends the RoutePath after
    /// it -- a clickable javascript: href. An off-site https value silently repoints every
    /// top-bar entry for that host, platform-wide (R7-E3).
    /// </remarks>
    private static bool IsAllowedHostBaseUrl(Uri uri)
        => uri.Scheme is "http" or "https";

    private static string? ResolveHostRoot(HttpRequest request, TopBarAppEntry app)
    {
        var hostBaseUrl = Clean(app.HostBaseUrl);
        if (!string.IsNullOrWhiteSpace(hostBaseUrl)
            && Uri.TryCreate(hostBaseUrl, UriKind.Absolute, out var absoluteBaseUrl)
            && IsAllowedHostBaseUrl(absoluteBaseUrl))
        {
            return absoluteBaseUrl.GetLeftPart(UriPartial.Authority);
        }

        return request.GetPublicBaseUrl();
    }

    private static string? ResolveHostRoot(Uri currentUri, TopBarAppEntry app)
    {
        var hostBaseUrl = Clean(app.HostBaseUrl);
        if (!string.IsNullOrWhiteSpace(hostBaseUrl)
            && Uri.TryCreate(hostBaseUrl, UriKind.Absolute, out var absoluteBaseUrl)
            && IsAllowedHostBaseUrl(absoluteBaseUrl))
        {
            return absoluteBaseUrl.GetLeftPart(UriPartial.Authority);
        }

        var authority = currentUri.GetLeftPart(UriPartial.Authority).TrimEnd('/');
        return authority;
    }

    private static string CombineHostRootAndRoute(string hostRoot, string routePath)
    {
        var normalizedHostRoot = hostRoot.Trim().TrimEnd('/');
        var trimmedRoute = routePath.Trim();
        var preserveTrailingSlash = trimmedRoute.EndsWith('/');
        var normalizedRoute = trimmedRoute.Trim('/');

        if (string.IsNullOrEmpty(normalizedRoute))
        {
            return normalizedHostRoot + "/";
        }

        return preserveTrailingSlash
            ? $"{normalizedHostRoot}/{normalizedRoute}/"
            : $"{normalizedHostRoot}/{normalizedRoute}";
    }

    private static string? Clean(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static bool TryParseAppInstanceId(string? targetEntryKey, out Guid appInstanceId)
    {
        appInstanceId = default;
        if (string.IsNullOrWhiteSpace(targetEntryKey)
            || !targetEntryKey.StartsWith(AppEntryPrefix, StringComparison.OrdinalIgnoreCase)
            || !targetEntryKey.EndsWith(AppEntrySuffix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var idText = targetEntryKey[AppEntryPrefix.Length..^AppEntrySuffix.Length];
        return Guid.TryParseExact(idText, "N", out appInstanceId);
    }

    private sealed class TopBarPortalEntryRow
    {
        public int PortalEntryId { get; init; }

        public int? ParentEntryId { get; init; }

        public string EntryKey { get; init; } = string.Empty;

        public string DisplayName { get; init; } = string.Empty;

        public string? Description { get; init; }

        public string? TargetUrl { get; init; }

        public string? TargetEntryKey { get; init; }

        public Guid? SourceAppInstanceId { get; init; }

        public bool IsEnabled { get; init; }

        public int DefaultSortOrder { get; init; }
    }

    private sealed record TopBarPortalEntryNode(
        TopBarPortalEntryRow Row,
        string? Href,
        bool CanAccess);

    private sealed class TopBarAppEntry
    {
        public Guid AppInstanceId { get; init; }
        public string ModuleKey { get; init; } = string.Empty;
        public string ModuleInstanceKey { get; init; } = string.Empty;
        public string ModuleDisplayName { get; init; } = string.Empty;
        public string AppInstanceKey { get; init; } = string.Empty;
        public string AppKey { get; init; } = string.Empty;
        public string DisplayName { get; init; } = string.Empty;
        public string? RoutePath { get; init; }
        public string? PublicUrl { get; init; }
        public string? HostKey { get; init; }
        public string? HostBaseUrl { get; init; }
        public int SortOrder { get; init; }
        public bool RequireAll { get; set; }
        public HashSet<string> RequiredPermissions { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private sealed record FavoriteRef(string EntryKey, Guid? AppInstanceId, int? SortOrder);
}

public sealed record PortalFavoriteToggleResult(
    bool Success,
    bool IsFavorite,
    PortalTopBarNavigationEntry? Entry);

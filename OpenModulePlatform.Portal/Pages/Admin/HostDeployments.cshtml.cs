// File: OpenModulePlatform.Portal/Pages/Admin/HostDeployments.cshtml.cs
using System.Data.Common;
using System.Text.Json;
using OpenModulePlatform.Artifacts;
using OpenModulePlatform.Portal.Models;
using OpenModulePlatform.Portal.Localization;
using OpenModulePlatform.Portal.Services;
using OpenModulePlatform.Web.Shared.ActivityLog;
using OpenModulePlatform.Web.Shared.Options;
using OpenModulePlatform.Web.Shared.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace OpenModulePlatform.Portal.Pages.Admin;

public sealed class HostDeploymentsModel : OmpPortalPageModel
{
    private const string PortalDeploymentApplicationKey = "Portal";

    private readonly IHostEnvironment _environment;
    private readonly OmpTime _time;
    private readonly OmpAdminRepository _repo;
    private readonly IStringLocalizer<PortalResource> _portalLocalizer;
    private readonly ILogger<HostDeploymentsModel> _logger;

    private readonly ActivityLogWriter _activityLog;

    public HostDeploymentsModel(
        IOptions<WebAppOptions> options,
        RbacService rbac,
        OmpAdminRepository repo,
        IStringLocalizer<PortalResource> portalLocalizer,
        IHostEnvironment environment,
        ILogger<HostDeploymentsModel> logger,
        ActivityLogWriter activityLog,
        OmpTime time)
        : base(options, rbac)
    {
        _environment = environment;
        _repo = repo;
        _portalLocalizer = portalLocalizer;
        _logger = logger;
        _activityLog = activityLog;
        _time = time;
    }

    public IReadOnlyList<HostAppDeploymentStateRow> AppDeploymentStates { get; private set; } = [];

    public IReadOnlyList<HostArtifactStateRow> ArtifactStates { get; private set; } = [];

    public IReadOnlyList<HostAgentUpgradeRow> HostAgentRows { get; private set; } = [];

    public IReadOnlyList<HostAgentArtifactOption> HostAgentArtifactOptions { get; private set; } = [];

    public IReadOnlyList<HostDriftSummaryRow> HostDriftSummaries { get; private set; } = [];

    public IReadOnlyDictionary<Guid, IReadOnlyList<HostDriftDetailRow>> HostDriftDetailsByHost { get; private set; }
        = new Dictionary<Guid, IReadOnlyList<HostDriftDetailRow>>();

    public DeploymentLockStatus? PortalDeploymentLockStatus { get; private set; }

    public IReadOnlyList<WebAppHealthStateRow> WebAppHealthStates { get; private set; } = [];

    public IReadOnlyList<HostOmpAuthComparisonHostRow> OmpAuthComparisons { get; private set; } = [];

    public IReadOnlyList<AppWorkerRuntimeRow> WorkerRuntimeRows { get; private set; } = [];

    public bool CanRecyclePortalAppPool
        => PortalDeploymentLockStatus is null || !PortalDeploymentLockStatus.IsLocked;

    public string GetWorkerObservedStateLabel(byte observedState)
        => observedState switch
        {
            1 => T("Starting"),
            2 => T("Running"),
            3 => T("Stopping"),
            4 => T("Stopped"),
            5 => T("Failed"),
            6 => T("Draining"),
            _ => T("Unknown")
        };

    public string GetWorkerDesiredStateLabel(byte desiredState, bool isAllowed)
    {
        if (!isAllowed)
        {
            return T("Blocked");
        }

        return desiredState switch
        {
            1 => T("Should run"),
            2 => T("Should stop"),
            _ => T("Unmanaged")
        };
    }

    public async Task<IActionResult> OnGet(CancellationToken ct)
    {
        var guard = await RequirePortalAdminAsync(ct);
        if (guard is not null)
            return guard;

        await LoadAsync(ct);
        return Page();
    }

    public async Task<IActionResult> OnPostRequestIdentityRepair(Guid hostId, Guid appInstanceId, CancellationToken ct)
    {
        var guard = await RequirePortalAdminAsync(ct);
        if (guard is not null)
            return guard;

        var requestedBy = User.Identity?.Name ?? "PortalAdmin";
        await _repo.RequestServiceIdentityRepairAsync(hostId, appInstanceId, requestedBy, ct);
        await TryWriteAuditLogAsync(
            "RequestServiceIdentityRepair",
            "ServiceAppDeploymentState",
            appInstanceId.ToString(),
            new
            {
                hostId,
                appInstanceId,
                requestedBy
            },
            ct);
        TempData["StatusMessage"] = P("Service identity repair was requested. HostAgent will apply it during its next cycle when credential automation is set to PortalAdminApproved.");
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostRequestHostAgentUpgrade(Guid hostId, int artifactId, CancellationToken ct)
    {
        var guard = await RequirePortalAdminAsync(ct);
        if (guard is not null)
            return guard;

        if (hostId == Guid.Empty || artifactId <= 0)
        {
            TempData["StatusMessage"] = P("Select a host and HostAgent artifact before requesting an upgrade.");
            return RedirectToPage();
        }

        var changedRows = await _repo.RequestHostAgentUpgradeAsync(hostId, artifactId, ct);
        if (changedRows > 0)
        {
            await _activityLog.WriteAsync(new ActivityEntry
            {
                Event = "hostagent.upgrade_requested",
                MessageKey = "hostagent.upgrade_requested",
                Summary = $"Requested HostAgent upgrade to artifact #{artifactId} on host {hostId:N}",
                Subject = new ActivitySubject("host", hostId.ToString("N")),
                Data = new Dictionary<string, object?> { ["artifactId"] = artifactId },
                Args = new Dictionary<string, object?> { ["artifactId"] = artifactId, ["hostId"] = hostId.ToString("N") }
            }, User, ct);
        }
        await TryWriteAuditLogAsync(
            "RequestHostAgentUpgrade",
            "HostAgentDesiredState",
            hostId.ToString(),
            new
            {
                hostId,
                artifactId,
                changedRows
            },
            ct);
        TempData["StatusMessage"] = changedRows > 0
            ? P("HostAgent upgrade was requested. The active HostAgent will install and start the selected version during its next cycle.")
            : P("HostAgent desired version already matched the selected artifact, or the selected host/artifact was not valid.");
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostProbeWebAppHealth(Guid hostId, string healthKey, CancellationToken ct)
    {
        var guard = await RequirePortalAdminAsync(ct);
        if (guard is not null)
            return guard;

        if (hostId == Guid.Empty)
        {
            TempData["StatusMessage"] = P("Select a host before requesting a web app health probe.");
            return RedirectToPage();
        }

        var jobId = await _repo.QueueWebAppHealthProbeAsync(
            hostId,
            healthKey,
            recycleIfUnhealthy: false,
            User.Identity?.Name,
            ct);
        await TryWriteAuditLogAsync(
            "QueueWebAppHealthProbe",
            "HostAgentJob",
            jobId.ToString(),
            new
            {
                jobId,
                hostId,
                healthKey = NormalizeHealthKey(healthKey)
            },
            ct);
        TempData["StatusMessage"] = _portalLocalizer["Web app health probe job {0} was queued.", jobId].Value;
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostRecycleWebAppAppPool(
        Guid hostId,
        string healthKey,
        string? appPoolName,
        CancellationToken ct)
    {
        var guard = await RequirePortalAdminAsync(ct);
        if (guard is not null)
            return guard;

        if (hostId == Guid.Empty)
        {
            TempData["StatusMessage"] = P("Select a host before requesting an application-pool recycle.");
            return RedirectToPage();
        }

        var lockStatus = GetPortalDeploymentLockStatus();
        if (lockStatus.IsLocked)
        {
            await TryWriteAuditLogAsync(
                "BlockWebAppAppPoolRecycle",
                "PortalDeploymentLock",
                hostId.ToString(),
                new
                {
                    hostId,
                    healthKey = NormalizeHealthKey(healthKey),
                    appPoolName = NormalizeOptionalValue(appPoolName),
                    lockId = lockStatus.Document?.LockId,
                    diagnostic = lockStatus.Diagnostic
                },
                ct);
            TempData["StatusMessage"] = DescribePortalDeploymentLock(lockStatus);
            return RedirectToPage();
        }

        var jobId = await _repo.QueueWebAppAppPoolRecycleAsync(
            hostId,
            healthKey,
            appPoolName,
            User.Identity?.Name,
            ct);
        await _activityLog.WriteAsync(new ActivityEntry
        {
            Event = "web_app.app_pool_recycle_queued",
            MessageKey = "web_app.app_pool_recycle_queued",
            Summary = $"Queued application-pool recycle job {jobId} for '{NormalizeHealthKey(healthKey)}' on host {hostId:N}",
            Subject = new ActivitySubject("hostagent_job", jobId.ToString(System.Globalization.CultureInfo.InvariantCulture), NormalizeHealthKey(healthKey)),
            Data = new Dictionary<string, object?> { ["hostId"] = hostId.ToString("N"), ["healthKey"] = NormalizeHealthKey(healthKey), ["appPoolName"] = NormalizeOptionalValue(appPoolName) },
            Args = new Dictionary<string, object?> { ["jobId"] = jobId, ["healthKey"] = NormalizeHealthKey(healthKey), ["hostId"] = hostId.ToString("N") }
        }, User, ct);
        await TryWriteAuditLogAsync(
            "QueueWebAppAppPoolRecycle",
            "HostAgentJob",
            jobId.ToString(),
            new
            {
                jobId,
                hostId,
                healthKey = NormalizeHealthKey(healthKey),
                appPoolName = NormalizeOptionalValue(appPoolName)
            },
            ct);
        TempData["StatusMessage"] = _portalLocalizer["Web app application-pool recycle job {0} was queued.", jobId].Value;
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostCollectWebAppLogs(Guid hostId, string healthKey, CancellationToken ct)
    {
        var guard = await RequirePortalAdminAsync(ct);
        if (guard is not null)
            return guard;

        if (hostId == Guid.Empty)
        {
            TempData["StatusMessage"] = P("Select a host before requesting web app logs.");
            return RedirectToPage();
        }

        var jobId = await _repo.QueueWebAppLogCollectionAsync(
            hostId,
            healthKey,
            User.Identity?.Name,
            ct);
        await TryWriteAuditLogAsync(
            "QueueWebAppLogCollection",
            "HostAgentJob",
            jobId.ToString(),
            new
            {
                jobId,
                hostId,
                healthKey = NormalizeHealthKey(healthKey)
            },
            ct);
        TempData["StatusMessage"] = _portalLocalizer["Web app log collection job {0} was queued.", jobId].Value;
        return RedirectToPage();
    }

    private async Task LoadAsync(CancellationToken ct)
    {
        SetTitles("Operations");
        PortalDeploymentLockStatus = GetPortalDeploymentLockStatus();
        HostDriftSummaries = await _repo.GetHostDriftSummariesAsync(ct);
        HostDriftDetailsByHost = (await _repo.GetHostDriftDetailsAsync(ct))
            .GroupBy(row => row.HostId)
            .ToDictionary(
                group => group.Key,
                group => (IReadOnlyList<HostDriftDetailRow>)group.ToList());
        HostAgentRows = await _repo.GetHostAgentUpgradeRowsAsync(ct);
        WebAppHealthStates = await _repo.GetWebAppHealthStatesAsync(ct);
        var hostAgentArtifactOptions = (await _repo.GetHostAgentArtifactOptionsAsync(ct)).ToList();
        hostAgentArtifactOptions.Sort(CompareHostAgentArtifactOptions);
        HostAgentArtifactOptions = hostAgentArtifactOptions;
        AppDeploymentStates = await _repo.GetHostAppDeploymentStatesAsync(ct);
        ArtifactStates = await _repo.GetHostArtifactStatesAsync(ct);
        WorkerRuntimeRows = await _repo.GetAppWorkerRuntimeAsync(ct);

        try
        {
            var ompAuthRawRows = await _repo.GetHostOmpAuthComparisonsAsync(ct);
            OmpAuthComparisons = BuildHostOmpAuthComparisons(ompAuthRawRows);
        }
        // The OmpAuth consistency section is optional page data: any failure
        // loading it must not break the whole page. The filter still lets a
        // request cancellation propagate instead of rendering a partial page.
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(
                ex,
                "Failed to load OmpAuth cross-app comparison data for HostDeployments. The page will render without the OmpAuth consistency section.");
            OmpAuthComparisons = [];
        }
    }

    public static string FormatHostDeploymentStatus(byte status)
        => status switch
        {
            0 => "Pending",
            1 => "Running",
            2 => "Succeeded",
            3 => "Failed",
            4 => "Warning",
            _ => "Unknown"
        };

    public static string FormatArtifactProvisioningStatus(byte status)
        => status switch
        {
            0 => "Unknown",
            1 => "Pending",
            2 => "Succeeded",
            3 => "Failed",
            4 => "Hash mismatch",
            _ => "Unknown"
        };

    public static bool IsInterestingAppDeployment(HostAppDeploymentStateRow row)
        => row.DeploymentState != 2
           || !string.IsNullOrWhiteSpace(row.LastError)
           || !string.IsNullOrWhiteSpace(HostDeploymentWarningLocalizer.SplitDiagnostics(row.LastWarning).Warnings)
           || string.Equals(row.IdentityCheckStatus, "ManualActionRequired", StringComparison.OrdinalIgnoreCase)
           || string.Equals(row.IdentityCheckStatus, "WaitingForPortalAdminApproval", StringComparison.OrdinalIgnoreCase);

    public static string? LocalizeDiagnosticWarning(string? storedWarning, IStringLocalizer localizer)
        => HostDeploymentWarningLocalizer.Localize(
            HostDeploymentWarningLocalizer.SplitDiagnostics(storedWarning).Warnings, localizer);

    public static IEnumerable<string> HostSqlInformation(IEnumerable<HostAppDeploymentStateRow> rows, IStringLocalizer localizer)
    {
        var entries = rows.SelectMany(row => HostDeploymentWarningLocalizer.SplitDiagnostics(row.LastWarning).Information,
            (row, info) => new { row.HostId, row.HostKey, row.AppInstanceId, info.Cause, info.Line });
        foreach (var group in entries.GroupBy(entry => (entry.HostId, entry.Cause)))
        {
            var first = group.First();
            var count = group.Select(entry => entry.AppInstanceId).Distinct().Count();
            var reason = HostDeploymentWarningLocalizer.Localize(first.Line, localizer);
            yield return localizer["{0} · Affected apps: {1}. Example: {2}", first.HostKey, count, reason!].Value;
        }
    }

    public static bool IsInterestingArtifactState(HostArtifactStateRow row)
        => row.ProvisioningState != 2
           || !string.IsNullOrWhiteSpace(row.LastError);

    public static string FormatHostDriftStatus(HostDriftSummaryRow row)
    {
        if (row.FailedAppCount > 0)
        {
            return "Failed";
        }

        if (row.RunningAppCount > 0)
        {
            return "Running";
        }

        if (row.HostAgentUpgradePending || row.PendingAppCount > 0 || row.MaterializationPendingCount > 0)
        {
            return "Pending";
        }

        if (row.WarningAppCount > 0)
        {
            return "Warning";
        }

        if (row.DesiredAppCount == 0)
        {
            return "No desired apps";
        }

        return "In sync";
    }

    public static string FormatWebAppHealthStatus(byte status)
        => status switch
        {
            0 => "Unknown",
            1 => "Healthy",
            2 => "Degraded",
            3 => "Unhealthy",
            _ => "Unknown"
        };

    public int GetSelectedHostAgentArtifactId(HostAgentUpgradeRow row)
    {
        if (row.DesiredArtifactId is int desiredArtifactId
            && HostAgentArtifactOptions.Any(option => option.ArtifactId == desiredArtifactId))
        {
            return desiredArtifactId;
        }

        return HostAgentArtifactOptions.FirstOrDefault()?.ArtifactId ?? 0;
    }

    public static bool IsHostAgentUpgradePending(HostAgentUpgradeRow row)
        => !string.IsNullOrWhiteSpace(row.DesiredVersion)
           && !string.Equals(row.CurrentVersion, row.DesiredVersion, StringComparison.OrdinalIgnoreCase);

    public static long ToUnixTimeMilliseconds(DateTime? value)
        => value.HasValue
            ? new DateTimeOffset(DateTime.SpecifyKind(value.Value, DateTimeKind.Utc)).ToUnixTimeMilliseconds()
            : 0;

    private string P(string key)
        => _portalLocalizer[key].Value;

    private DeploymentLockStatus GetPortalDeploymentLockStatus()
        => DeploymentLockFile.ReadStatus(_environment.ContentRootPath, DateTimeOffset.UtcNow);

    private string DescribePortalDeploymentLock(DeploymentLockStatus lockStatus)
    {
        var owner = lockStatus.Document?.Owner;
        var reason = lockStatus.Document?.Reason;
        var expires = lockStatus.Document is { } document ? _time.Format(document.ExpiresUtc) : null;

        if (!string.IsNullOrWhiteSpace(owner)
            && !string.IsNullOrWhiteSpace(reason)
            && !string.IsNullOrWhiteSpace(expires))
        {
            return _portalLocalizer[
                "Application-pool recycle is blocked because a deployment lock is active for {0}. Owner: {1}. Reason: {2}. Expires: {3}.",
                PortalDeploymentApplicationKey,
                owner,
                reason,
                expires].Value;
        }

        if (!string.IsNullOrWhiteSpace(lockStatus.Diagnostic))
        {
            return _portalLocalizer[
                "Application-pool recycle is blocked because the deployment lock state could not be cleared safely for {0}. {1}",
                PortalDeploymentApplicationKey,
                lockStatus.Diagnostic].Value;
        }

        return _portalLocalizer[
            "Application-pool recycle is blocked because a deployment lock is active for {0}. Wait for the current deployment to finish or for the lock to expire.",
            PortalDeploymentApplicationKey].Value;
    }

    private static int CompareHostAgentArtifactOptions(HostAgentArtifactOption left, HostAgentArtifactOption right)
    {
        var versionComparison = ArtifactVersionComparer.Compare(left.Version, right.Version);
        if (versionComparison != 0)
        {
            return -versionComparison;
        }

        var createdComparison = left.CreatedUtc.CompareTo(right.CreatedUtc);
        if (createdComparison != 0)
        {
            return -createdComparison;
        }

        return right.ArtifactId.CompareTo(left.ArtifactId);
    }

    private async Task TryWriteAuditLogAsync(
        string action,
        string targetType,
        string targetId,
        object details,
        CancellationToken ct)
    {
        var actor = User.Identity?.Name ?? "PortalAdmin";

        try
        {
            await _repo.WriteAuditLogAsync(
                actor,
                action,
                targetType,
                targetId,
                beforeJson: null,
                afterJson: JsonSerializer.Serialize(details),
                ct);
        }
        catch (Exception ex) when (IsAuditLogFailure(ex))
        {
            // Audit write failures must not block the operator action that already completed.
            _logger.LogWarning(
                ex,
                "Failed to write HostDeployments audit log entry. Action={Action}, TargetType={TargetType}, TargetId={TargetId}",
                action,
                targetType,
                targetId);
        }
    }

    private static bool IsAuditLogFailure(Exception exception)
        => exception is DbException
            or InvalidOperationException
            or JsonException
            or NotSupportedException
            or TimeoutException;

    private static string NormalizeHealthKey(string? healthKey)
        => string.IsNullOrWhiteSpace(healthKey)
            ? "portal"
            : healthKey.Trim();

    private static string? NormalizeOptionalValue(string? value)
        => string.IsNullOrWhiteSpace(value)
            ? null
            : value.Trim();

    private static IReadOnlyList<HostOmpAuthComparisonHostRow> BuildHostOmpAuthComparisons(
        IReadOnlyList<HostOmpAuthComparisonRawRow> rawRows)
    {
        var hosts = new List<HostOmpAuthComparisonHostRow>();

        foreach (var hostGroup in rawRows.GroupBy(row => row.HostId))
        {
            var apps = hostGroup.ToList();
            var referenceApp = apps.FirstOrDefault(app =>
                app.AppInstanceKey.EndsWith("_portal", StringComparison.OrdinalIgnoreCase));

            if (referenceApp is null)
            {
                var nonNullApps = apps.Where(app =>
                    app.EffectiveOmpAuthCookieName is not null
                    || app.EffectiveOmpAuthApplicationName is not null
                    || app.EffectiveOmpAuthDataProtectionKeyPath is not null).ToList();

                if (nonNullApps.Count == 0)
                {
                    continue;
                }

                referenceApp = nonNullApps
                    .GroupBy(app =>
                        (app.EffectiveOmpAuthCookieName,
                         app.EffectiveOmpAuthApplicationName,
                         app.EffectiveOmpAuthDataProtectionKeyPath))
                    .OrderByDescending(group => group.Count())
                    .ThenBy(group => group.First().AppInstanceKey, StringComparer.OrdinalIgnoreCase)
                    .First()
                    .First();
            }

            var appRows = new List<HostOmpAuthComparisonAppRow>();
            foreach (var app in apps)
            {
                var isReference = app.AppInstanceId == referenceApp.AppInstanceId;
                appRows.Add(new HostOmpAuthComparisonAppRow
                {
                    AppInstanceId = app.AppInstanceId,
                    AppInstanceKey = app.AppInstanceKey,
                    AppDisplayName = app.AppDisplayName,
                    ArtifactVersion = app.ArtifactVersion,
                    EffectiveOmpAuthCookieName = app.EffectiveOmpAuthCookieName,
                    EffectiveOmpAuthApplicationName = app.EffectiveOmpAuthApplicationName,
                    EffectiveOmpAuthDataProtectionKeyPath = app.EffectiveOmpAuthDataProtectionKeyPath,
                    IsReferenceApp = isReference,
                    CookieNameMatches = string.Equals(
                        app.EffectiveOmpAuthCookieName,
                        referenceApp.EffectiveOmpAuthCookieName),
                    ApplicationNameMatches = string.Equals(
                        app.EffectiveOmpAuthApplicationName,
                        referenceApp.EffectiveOmpAuthApplicationName),
                    DataProtectionKeyPathMatches = string.Equals(
                        app.EffectiveOmpAuthDataProtectionKeyPath,
                        referenceApp.EffectiveOmpAuthDataProtectionKeyPath)
                });
            }

            hosts.Add(new HostOmpAuthComparisonHostRow
            {
                HostId = hostGroup.Key,
                HostKey = apps.First().HostKey,
                HostDisplayName = apps.First().HostDisplayName,
                ReferenceAppKey = referenceApp.AppInstanceKey,
                ReferenceAppDisplayName = referenceApp.AppDisplayName,
                Apps = appRows,
                MismatchAppCount = appRows.Count(app => app.HasMismatch)
            });
        }

        return hosts;
    }
}

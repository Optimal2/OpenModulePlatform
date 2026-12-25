using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenModulePlatform.Artifacts;
using OpenModulePlatform.HostAgent.Runtime.Models;

namespace OpenModulePlatform.HostAgent.Runtime.Services;

public sealed class WebAppHealthMonitor
{
    public const string PortalHealthHttpClientName = "PortalHealth";

    public const string PortalHealthAllowInvalidTlsHttpClientName = "PortalHealthAllowInvalidTls";

    /// <summary>
    /// Recorded as the web-app health action message when a runtime-integrity
    /// failure is observed but the machine has no complete .NET 10 shared
    /// framework on disk, so recycling the application pool cannot help.
    /// </summary>
    public const string RecycleRefusedNoCompleteFrameworkMessage = "no complete .NET 10 framework on disk; recycle refused";

    private static readonly string[] RuntimeIntegrityFrameworkPrefixes =
    [
        "Microsoft.NETCore.App",
        "Microsoft.AspNetCore.App"
    ];

    // The ASP.NET Core Module gives an application 120 seconds to start by default.
    private static readonly TimeSpan DeploymentStartupDeadline = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan DeploymentReadinessPollDelay = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Waits for a newly started application to report ready. A timeout, a connection
    /// failure or an error status is expected while it starts and is retried until the
    /// startup deadline; an answer that waiting cannot change fails at once.
    /// </summary>
    internal static async Task WaitForDeploymentReadinessAsync(Uri url, int timeoutSeconds, CancellationToken ct,
        string? hostHeader = null)
    {
        var started = TimeProvider.System.GetTimestamp();
        while (await TryProbeDeploymentAsync(url, timeoutSeconds, ct, handler: null, hostHeader) is { } failure)
        {
            if (!failure.MayRecover || TimeProvider.System.GetElapsedTime(started) >= DeploymentStartupDeadline)
                throw failure.ToException();
            await Task.Delay(DeploymentReadinessPollDelay, ct);
        }
    }

    internal static async Task ProbeDeploymentAsync(Uri url, int timeoutSeconds, CancellationToken ct,
        HttpMessageHandler? handler = null, string? hostHeader = null)
    {
        if (await TryProbeDeploymentAsync(url, timeoutSeconds, ct, handler, hostHeader) is { } failure)
            throw failure.ToException();
    }

    private static async Task<DeploymentProbeFailure?> TryProbeDeploymentAsync(Uri url, int timeoutSeconds, CancellationToken ct,
        HttpMessageHandler? handler, string? hostHeader)
    {
        if (url.Scheme != Uri.UriSchemeHttp && url.Scheme != Uri.UriSchemeHttps)
            throw new InvalidOperationException("Deployment readiness URL must use HTTP or HTTPS.");
        using var client = handler is null
            ? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
            : new HttpClient(handler, disposeHandler: false);
        client.Timeout = TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 1, 120));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (!string.IsNullOrWhiteSpace(hostHeader)) request.Headers.Host = hostHeader;
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.IsSuccessStatusCode)
                return null;

            var status = (int)response.StatusCode;
            var requiresSignIn = status is (>= 300 and < 400) or 401 or 403;
            var hint = requiresSignIn
                ? " The readiness URL must answer 2xx without authentication; a redirect or challenge to a login page is not ready."
                : string.Empty;
            return new DeploymentProbeFailure(
                $"Deployment readiness probe failed: HTTP {status}.{hint}", MayRecover: !requiresSignIn);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or TaskCanceledException)
        {
            return new DeploymentProbeFailure(
                "Deployment readiness probe failed: " + ex.Message, MayRecover: true, ex);
        }
    }

    private sealed record DeploymentProbeFailure(string Message, bool MayRecover, Exception? Cause = null)
    {
        public InvalidOperationException ToException() => new(Message, Cause);
    }

    private readonly IOptionsMonitor<HostAgentSettings> _settings;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IOmpHostArtifactRepository _repository;
    private readonly ILogger<WebAppHealthMonitor> _logger;
    private readonly IDotNetSharedFrameworkInspector _frameworkInspector;
    private readonly IWebAppAppPoolRecycler _appPoolRecycler;
    private readonly TimeProvider _clock;
    private readonly object _integrityStateLock = new();
    private readonly Dictionary<string, ReadinessIntegrityState> _readinessIntegrityStates = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _integrityRecycleAttempted = new(StringComparer.OrdinalIgnoreCase);

    public WebAppHealthMonitor(
        IOptionsMonitor<HostAgentSettings> settings,
        IHttpClientFactory httpClientFactory,
        IOmpHostArtifactRepository repository,
        ILogger<WebAppHealthMonitor> logger,
        IDotNetSharedFrameworkInspector? frameworkInspector = null,
        IWebAppAppPoolRecycler? appPoolRecycler = null,
        TimeProvider? clock = null)
    {
        _settings = settings;
        _httpClientFactory = httpClientFactory;
        _repository = repository;
        _logger = logger;
        _frameworkInspector = frameworkInspector ?? new DotNetSharedFrameworkInspector();
        _appPoolRecycler = appPoolRecycler ?? IisWebAppAppPoolRecycler.Instance;
        _clock = clock ?? TimeProvider.System;
    }

    private sealed record ReadinessIntegrityState(bool Unhealthy, string? Directory, string? Version);

    public async Task<WebAppHealthProbeResult?> ProbePortalAsync(
        Guid hostId,
        bool recycleIfUnhealthy,
        CancellationToken cancellationToken)
    {
        var settings = _settings.CurrentValue;
        var healthSettings = settings.PortalHealthCheck;
        if (!settings.DeployWebApps || !healthSettings.Enabled)
        {
            return null;
        }

        var result = await ExecutePortalProbeAsync(settings, cancellationToken);
        result = await _repository.UpsertWebAppHealthStateAsync(hostId, result, cancellationToken);
        LogReadinessIntegrityStateChange(result);

        if (result.HasRuntimeIntegrityFailure)
        {
            // The readiness endpoint answered with a shared-framework integrity
            // reason (WP1's 503 body). This path owns the recycle decision for the
            // failure: once per unhealthy episode, inside the cooldown, and only
            // when a complete .NET 10 framework pair exists on disk.
            await HandleRuntimeIntegrityFailureAsync(
                hostId,
                settings,
                result,
                operatorRequested: recycleIfUnhealthy,
                cancellationToken);
            return result;
        }

        if (result.IsHealthy)
        {
            lock (_integrityStateLock)
            {
                _integrityRecycleAttempted.Remove(result.HealthKey);
            }
        }

        var shouldRecycle = recycleIfUnhealthy
            || ShouldAutoRecycle(settings, result);
        if (shouldRecycle && !result.IsHealthy)
        {
            // The generic auto-recycle behaves exactly as before the
            // runtime-integrity work: only HandleRuntimeIntegrityFailureAsync
            // above applies the complete-.NET-10 precondition. A database,
            // schema or other non-integrity failure recycles without
            // consulting the shared-framework inventory.
            var lockStatus = GetActivePortalDeploymentLock(settings);
            if (lockStatus is not null)
            {
                _logger.LogInformation(
                    "Skipped Portal app-pool recycle because a deployment lock is active. HealthKey={HealthKey}, AppPoolName={AppPoolName}, LockPath={LockPath}, LockId={LockId}",
                    result.HealthKey,
                    result.AppPoolName,
                    lockStatus.Path,
                    lockStatus.Document?.LockId);
                return result;
            }

            string message;
            try
            {
                message = _appPoolRecycler.Recycle(result.AppPoolName);
            }
            catch (Exception ex) when (!recycleIfUnhealthy && DeploymentFaults.IsRecordable(ex))
            {
                await RecordAutomaticRecycleFailureAsync(hostId, result, ex, cancellationToken);
                return result;
            }

            await _repository.RecordWebAppHealthActionAsync(
                hostId,
                result.HealthKey,
                message,
                cancellationToken);
            result.LastActionUtc = _clock.GetUtcNow().UtcDateTime;
            _logger.LogWarning(
                "Recycled web app application pool after failed health probe. HealthKey={HealthKey}, AppPoolName={AppPoolName}, Message={Message}",
                result.HealthKey,
                result.AppPoolName,
                message);
        }

        return result;
    }

    private async Task HandleRuntimeIntegrityFailureAsync(
        Guid hostId,
        HostAgentSettings settings,
        WebAppHealthProbeResult result,
        bool operatorRequested,
        CancellationToken cancellationToken)
    {
        var healthKey = result.HealthKey;

        lock (_integrityStateLock)
        {
            if (_integrityRecycleAttempted.Contains(healthKey))
            {
                // One recycle per unhealthy episode; cleared when the probe is healthy again.
                return;
            }
        }

        if (IsWithinRecycleCooldown(settings, result))
        {
            return;
        }

        var lockStatus = GetActivePortalDeploymentLock(settings);
        if (lockStatus is not null)
        {
            _logger.LogInformation(
                "Skipped runtime-integrity app-pool recycle because a deployment lock is active. HealthKey={HealthKey}, AppPoolName={AppPoolName}, LockPath={LockPath}, LockId={LockId}",
                healthKey,
                result.AppPoolName,
                lockStatus.Path,
                lockStatus.Document?.LockId);
            return;
        }

        var availability = _frameworkInspector.Inspect();
        if (!availability.HasCompleteDotNet10Framework)
        {
            await RecordRecycleRefusedAsync(hostId, result, cancellationToken);
            return;
        }

        lock (_integrityStateLock)
        {
            if (!_integrityRecycleAttempted.Add(healthKey))
            {
                return;
            }
        }

        string message;
        try
        {
            message = _appPoolRecycler.Recycle(result.AppPoolName);
        }
        catch (Exception ex)
        {
            // A failed IIS call must not consume the one attempt for this episode.
            lock (_integrityStateLock)
            {
                _integrityRecycleAttempted.Remove(healthKey);
            }

            if (operatorRequested || !DeploymentFaults.IsRecordable(ex))
            {
                throw;
            }

            await RecordAutomaticRecycleFailureAsync(hostId, result, ex, cancellationToken);
            return;
        }

        await _repository.RecordWebAppHealthActionAsync(
            hostId,
            healthKey,
            message,
            cancellationToken);
        result.LastActionUtc = _clock.GetUtcNow().UtcDateTime;
        _logger.LogWarning(
            "Recycled web app application pool after .NET runtime integrity failure. HealthKey={HealthKey}, AppPoolName={AppPoolName}, Message={Message}, FrameworkDirectory={FrameworkDirectory}, FrameworkVersion={FrameworkVersion}, NetCoreAppVersion={NetCoreAppVersion}, AspNetCoreAppVersion={AspNetCoreAppVersion}",
            healthKey,
            result.AppPoolName,
            message,
            result.RuntimeIntegrityDirectory,
            result.RuntimeIntegrityVersion,
            availability.NetCoreAppVersion,
            availability.AspNetCoreAppVersion);
    }

    /// <summary>
    /// Records a failed automatic recycle as an action, so the cooldown spaces the retries
    /// and the rest of the HostAgent cycle still runs.
    /// </summary>
    private async Task RecordAutomaticRecycleFailureAsync(
        Guid hostId,
        WebAppHealthProbeResult result,
        Exception exception,
        CancellationToken cancellationToken)
    {
        await _repository.RecordWebAppHealthActionAsync(
            hostId,
            result.HealthKey,
            $"Automatic recycle of IIS application pool '{result.AppPoolName}' failed: {exception.Message}",
            cancellationToken);
        result.LastActionUtc = _clock.GetUtcNow().UtcDateTime;
        _logger.LogWarning(
            exception,
            "Automatic web app application pool recycle failed; it is retried after the recycle cooldown. HealthKey={HealthKey}, AppPoolName={AppPoolName}",
            result.HealthKey,
            result.AppPoolName);
    }

    private async Task RecordRecycleRefusedAsync(
        Guid hostId,
        WebAppHealthProbeResult result,
        CancellationToken cancellationToken)
    {
        await _repository.RecordWebAppHealthActionAsync(
            hostId,
            result.HealthKey,
            RecycleRefusedNoCompleteFrameworkMessage,
            cancellationToken);
        _logger.LogWarning(
            "Refused to recycle web app application pool because {Message}. HealthKey={HealthKey}, AppPoolName={AppPoolName}, FrameworkDirectory={FrameworkDirectory}, FrameworkVersion={FrameworkVersion}, Reason={Reason}",
            RecycleRefusedNoCompleteFrameworkMessage,
            result.HealthKey,
            result.AppPoolName,
            result.RuntimeIntegrityDirectory,
            result.RuntimeIntegrityVersion,
            result.RuntimeIntegrityReason);
    }

    private void LogReadinessIntegrityStateChange(WebAppHealthProbeResult result)
    {
        var isUnhealthy = result.HasRuntimeIntegrityFailure;
        var logUnhealthy = false;
        var logRecovered = false;
        ReadinessIntegrityState? previous = null;

        lock (_integrityStateLock)
        {
            _readinessIntegrityStates.TryGetValue(result.HealthKey, out previous);
            var wasUnhealthy = previous?.Unhealthy == true;
            if (isUnhealthy && !wasUnhealthy)
            {
                _readinessIntegrityStates[result.HealthKey] = new ReadinessIntegrityState(
                    Unhealthy: true,
                    result.RuntimeIntegrityDirectory,
                    result.RuntimeIntegrityVersion);
                logUnhealthy = true;
            }
            else if (!isUnhealthy && wasUnhealthy && result.IsHealthy)
            {
                _readinessIntegrityStates[result.HealthKey] = new ReadinessIntegrityState(false, null, null);
                logRecovered = true;
            }
        }

        if (logUnhealthy)
        {
            _logger.LogError(
                "Web app readiness reported a missing or incomplete .NET shared framework. Process={Process}, HealthKey={HealthKey}, AppPoolName={AppPoolName}, FrameworkDirectory={FrameworkDirectory}, FrameworkVersion={FrameworkVersion}, Reason={Reason}",
                result.DisplayName,
                result.HealthKey,
                result.AppPoolName,
                result.RuntimeIntegrityDirectory ?? "<unknown>",
                result.RuntimeIntegrityVersion ?? "<unknown>",
                result.RuntimeIntegrityReason);
        }
        else if (logRecovered)
        {
            _logger.LogInformation(
                "Web app readiness recovered after a .NET shared framework integrity failure. Process={Process}, HealthKey={HealthKey}, AppPoolName={AppPoolName}, FrameworkDirectory={FrameworkDirectory}, FrameworkVersion={FrameworkVersion}",
                result.DisplayName,
                result.HealthKey,
                result.AppPoolName,
                previous?.Directory ?? "<unknown>",
                previous?.Version ?? "<unknown>");
        }
    }

    public async Task<RecycleWebAppAppPoolJobResult> RecyclePortalAppPoolAsync(
        Guid hostId,
        string? healthKey,
        string? appPoolName,
        CancellationToken cancellationToken)
    {
        var settings = _settings.CurrentValue;
        var resolvedHealthKey = string.IsNullOrWhiteSpace(healthKey)
            ? settings.PortalHealthCheck.HealthKey
            : healthKey.Trim();
        var resolvedAppPoolName = string.IsNullOrWhiteSpace(appPoolName)
            ? ResolvePortalAppPoolName(settings)
            : appPoolName.Trim();
        var lockStatus = GetActivePortalDeploymentLock(settings);
        if (lockStatus is not null)
        {
            return new RecycleWebAppAppPoolJobResult
            {
                HealthKey = resolvedHealthKey,
                AppPoolName = resolvedAppPoolName,
                Message = BuildPortalRecycleLockedMessage(lockStatus)
            };
        }

        // An operator-initiated recycle behaves exactly as before the
        // runtime-integrity work: it never consults the shared-framework
        // inventory. Only the automatic runtime-integrity recovery above
        // applies the complete-.NET-10 precondition.
        var message = _appPoolRecycler.Recycle(resolvedAppPoolName);

        await _repository.RecordWebAppHealthActionAsync(
            hostId,
            resolvedHealthKey,
            message,
            cancellationToken);

        return new RecycleWebAppAppPoolJobResult
        {
            HealthKey = resolvedHealthKey,
            AppPoolName = resolvedAppPoolName,
            Message = message
        };
    }

    public CollectWebAppLogsJobResult CollectPortalLogTail(string? healthKey, int maxLines)
    {
        var settings = _settings.CurrentValue;
        var resolvedHealthKey = string.IsNullOrWhiteSpace(healthKey)
            ? settings.PortalHealthCheck.HealthKey
            : healthKey.Trim();
        var logDirectory = string.IsNullOrWhiteSpace(settings.PortalPhysicalPath)
            ? Path.Join(AppContext.BaseDirectory, "logs")
            : Path.Join(settings.PortalPhysicalPath.Trim(), "logs");

        if (!Directory.Exists(logDirectory))
        {
            return new CollectWebAppLogsJobResult
            {
                HealthKey = resolvedHealthKey,
                LogDirectory = logDirectory,
                Message = "Portal log directory does not exist."
            };
        }

        FileInfo? logFile;
        try
        {
            logFile = Directory
                .EnumerateFiles(logDirectory, "*.log", SearchOption.TopDirectoryOnly)
                .Select(path => new FileInfo(path))
                .OrderByDescending(file => file.LastWriteTimeUtc)
                .FirstOrDefault();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new CollectWebAppLogsJobResult
            {
                HealthKey = resolvedHealthKey,
                LogDirectory = logDirectory,
                Message = $"Could not enumerate Portal log files: {ex.Message}"
            };
        }

        if (logFile is null)
        {
            return new CollectWebAppLogsJobResult
            {
                HealthKey = resolvedHealthKey,
                LogDirectory = logDirectory,
                Message = "No Portal log files were found."
            };
        }

        try
        {
            var content = ReadTail(logFile.FullName, Math.Clamp(maxLines, 20, 500));
            return new CollectWebAppLogsJobResult
            {
                HealthKey = resolvedHealthKey,
                LogDirectory = logDirectory,
                LogFile = logFile.FullName,
                LineCount = content.LineCount,
                Content = content.Text,
                Message = $"Read {content.LineCount} line(s) from the latest Portal log file."
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new CollectWebAppLogsJobResult
            {
                HealthKey = resolvedHealthKey,
                LogDirectory = logDirectory,
                LogFile = logFile.FullName,
                Message = $"Could not read Portal log file: {ex.Message}"
            };
        }
    }

    private async Task<WebAppHealthProbeResult> ExecutePortalProbeAsync(
        HostAgentSettings settings,
        CancellationToken cancellationToken)
    {
        var healthSettings = settings.PortalHealthCheck;
        var probeUrl = BuildPortalHealthUrl(settings);
        var appPoolName = ResolvePortalAppPoolName(settings);
        var timeout = TimeSpan.FromSeconds(Math.Clamp(healthSettings.TimeoutSeconds, 1, 120));

        using var client = _httpClientFactory.CreateClient(healthSettings.AllowInvalidTlsCertificate
            ? PortalHealthAllowInvalidTlsHttpClientName
            : PortalHealthHttpClientName);
        client.Timeout = timeout;

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, probeUrl);
            var hostHeader = ResolveHostHeader(settings);
            if (!string.IsNullOrWhiteSpace(hostHeader))
            {
                request.Headers.Host = hostHeader;
            }

            using var response = await client.SendAsync(request, cancellationToken);
            var text = await response.Content.ReadAsStringAsync(cancellationToken);
            var isHealthy = (int)response.StatusCode is >= 200 and < 400;
            var readinessReason = isHealthy ? null : TryExtractReadinessReason(text);
            var runtimeIntegrityReason = LooksLikeRuntimeIntegrityReason(readinessReason) ? readinessReason : null;
            var runtimeIntegrityDirectory = TryExtractFrameworkDirectory(runtimeIntegrityReason);
            var error = isHealthy
                ? null
                : $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}".Trim();
            if (!isHealthy && runtimeIntegrityReason is not null)
            {
                error = string.IsNullOrWhiteSpace(error)
                    ? runtimeIntegrityReason
                    : $"{error}: {runtimeIntegrityReason}";
            }

            return new WebAppHealthProbeResult
            {
                HealthKey = CleanHealthKey(healthSettings.HealthKey),
                DisplayName = CleanDisplayName(healthSettings.DisplayName),
                ProbeUrl = probeUrl.ToString(),
                AppPoolName = appPoolName,
                Status = isHealthy ? WebAppHealthStatuses.Healthy : WebAppHealthStatuses.Unhealthy,
                HttpStatusCode = (int)response.StatusCode,
                ResponseSummary = Summarize(text),
                Error = error,
                RuntimeIntegrityReason = runtimeIntegrityReason,
                RuntimeIntegrityDirectory = runtimeIntegrityDirectory,
                RuntimeIntegrityVersion = TryExtractFrameworkVersion(runtimeIntegrityDirectory)
            };
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested
                                   && ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            return new WebAppHealthProbeResult
            {
                HealthKey = CleanHealthKey(healthSettings.HealthKey),
                DisplayName = CleanDisplayName(healthSettings.DisplayName),
                ProbeUrl = probeUrl.ToString(),
                AppPoolName = appPoolName,
                Status = WebAppHealthStatuses.Unhealthy,
                Error = ex.Message
            };
        }
    }

    private bool ShouldAutoRecycle(
        HostAgentSettings settings,
        WebAppHealthProbeResult result)
    {
        var healthSettings = settings.PortalHealthCheck;
        if (!healthSettings.AutoRecycleAppPool
            || result.IsHealthy
            || result.ConsecutiveFailures < healthSettings.FailureThreshold)
        {
            return false;
        }

        return !IsWithinRecycleCooldown(settings, result);
    }

    private bool IsWithinRecycleCooldown(
        HostAgentSettings settings,
        WebAppHealthProbeResult result)
    {
        if (!result.LastActionUtc.HasValue)
        {
            return false;
        }

        var lastActionUtc = DateTime.SpecifyKind(result.LastActionUtc.Value, DateTimeKind.Utc);
        var cooldown = TimeSpan.FromMinutes(Math.Max(1, settings.PortalHealthCheck.AutoRecycleCooldownMinutes));
        return _clock.GetUtcNow().UtcDateTime - lastActionUtc < cooldown;
    }

    internal static Uri BuildPortalHealthUrl(HostAgentSettings settings)
    {
        var healthSettings = settings.PortalHealthCheck;
        var scheme = string.IsNullOrWhiteSpace(healthSettings.Scheme)
            ? CleanScheme(settings.IisBindingProtocol)
            : CleanScheme(healthSettings.Scheme);
        var host = ResolvePortalHealthHostName(settings);
        var port = healthSettings.Port.GetValueOrDefault(settings.IisBindingPort);
        var path = healthSettings.Path.Trim();
        if (!path.StartsWith('/'))
        {
            path = "/" + path;
        }

        var builder = new UriBuilder(scheme, host, port, path);
        if ((scheme == "http" && port == 80) || (scheme == "https" && port == 443))
        {
            builder.Port = -1;
        }

        return builder.Uri;
    }

    private static string ResolveHostHeader(HostAgentSettings settings)
    {
        if (!string.IsNullOrWhiteSpace(settings.PortalHealthCheck.HostHeader))
        {
            return settings.PortalHealthCheck.HostHeader.Trim();
        }

        return string.Empty;
    }

    private static string ResolvePortalHealthHostName(HostAgentSettings settings)
    {
        if (!string.IsNullOrWhiteSpace(settings.PortalHealthCheck.HostName))
        {
            return settings.PortalHealthCheck.HostName.Trim();
        }

        return settings.ResolveHostKey();
    }

    private static string ResolvePortalAppPoolName(HostAgentSettings settings)
        => IisAppCmd.BuildAppPoolName(settings, "portal");

    private static DeploymentLockStatus? GetActivePortalDeploymentLock(HostAgentSettings settings)
    {
        if (string.IsNullOrWhiteSpace(settings.PortalPhysicalPath))
        {
            return null;
        }

        var lockStatus = DeploymentLockFile.ReadStatus(settings.PortalPhysicalPath.Trim(), DateTimeOffset.UtcNow);
        return lockStatus.IsLocked ? lockStatus : null;
    }

    private static string BuildPortalRecycleLockedMessage(DeploymentLockStatus lockStatus)
    {
        var message = "Skipped Portal app-pool recycle because a deployment lock is active.";
        if (lockStatus.Document is null)
        {
            return message;
        }

        return $"{message} LockId={lockStatus.Document.LockId}; ExpiresUtc={lockStatus.Document.ExpiresUtc.UtcDateTime:u}.";
    }

    private static string? TryExtractReadinessReason(string? body)
    {
        var text = body?.Trim();
        if (string.IsNullOrEmpty(text) || text[0] != '{')
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(text);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            if (document.RootElement.TryGetProperty("isHealthy", out var isHealthy)
                && isHealthy.ValueKind == JsonValueKind.True)
            {
                return null;
            }

            // Auth and the other Web.Shared apps answer { isHealthy, reason };
            // Portal serializes PortalReadinessResult with an "error" property.
            foreach (var propertyName in new[] { "reason", "error" })
            {
                if (document.RootElement.TryGetProperty(propertyName, out var value)
                    && value.ValueKind == JsonValueKind.String)
                {
                    var reason = value.GetString();
                    if (!string.IsNullOrWhiteSpace(reason))
                    {
                        return reason.Trim();
                    }
                }
            }
        }
        catch (JsonException)
        {
            // A non-JSON readiness body is not an integrity reason.
        }

        return null;
    }

    private static bool LooksLikeRuntimeIntegrityReason(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            return false;
        }

        foreach (var prefix in RuntimeIntegrityFrameworkPrefixes)
        {
            if (reason.StartsWith(prefix, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static string? TryExtractFrameworkDirectory(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            return null;
        }

        const string marker = "directory '";
        var markerIndex = reason.IndexOf(marker, StringComparison.Ordinal);
        if (markerIndex < 0)
        {
            return null;
        }

        var start = markerIndex + marker.Length;
        var end = reason.IndexOf('\'', start);
        return end > start ? reason[start..end] : null;
    }

    private static string? TryExtractFrameworkVersion(string? frameworkDirectory)
    {
        if (string.IsNullOrWhiteSpace(frameworkDirectory))
        {
            return null;
        }

        // Parse both '\' and '/' explicitly: the directory comes from the
        // remote readiness body and the test suite runs on Windows and Linux.
        var trimmed = frameworkDirectory.Trim().TrimEnd('/', '\\');
        var lastSeparator = trimmed.LastIndexOfAny(['/', '\\']);
        var name = lastSeparator >= 0 ? trimmed[(lastSeparator + 1)..] : trimmed;
        return string.IsNullOrWhiteSpace(name) ? null : name;
    }

    private static LogTailResult ReadTail(string path, int maxLines)
    {
        const int maxBytes = 128 * 1024;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var bytesToRead = (int)Math.Min(stream.Length, maxBytes);
        if (bytesToRead == 0)
        {
            return new LogTailResult(string.Empty, 0);
        }

        stream.Seek(-bytesToRead, SeekOrigin.End);
        var buffer = new byte[bytesToRead];
        var totalRead = 0;
        while (totalRead < bytesToRead)
        {
            var read = stream.Read(buffer, totalRead, bytesToRead - totalRead);
            if (read == 0)
            {
                break;
            }

            totalRead += read;
        }

        var text = System.Text.Encoding.UTF8.GetString(buffer, 0, totalRead);
        var lines = text
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var selected = lines
            .Skip(Math.Max(0, lines.Length - maxLines))
            .Select(static line => line.Length <= 2000 ? line : line[..2000])
            .ToArray();
        return new LogTailResult(string.Join(Environment.NewLine, selected), selected.Length);
    }

    private static string CleanScheme(string? value)
        => string.Equals(value?.Trim(), "https", StringComparison.OrdinalIgnoreCase)
            ? "https"
            : "http";

    private static string CleanHealthKey(string? value)
        => string.IsNullOrWhiteSpace(value) ? "portal" : value.Trim();

    private static string CleanDisplayName(string? value)
        => string.IsNullOrWhiteSpace(value) ? "OMP Portal" : value.Trim();

    private static string? Summarize(string? value)
    {
        var text = value?.Trim();
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        text = text.Replace('\r', ' ').Replace('\n', ' ');
        return text.Length <= 1000 ? text : text[..1000];
    }

    private sealed record LogTailResult(string Text, int LineCount);
}

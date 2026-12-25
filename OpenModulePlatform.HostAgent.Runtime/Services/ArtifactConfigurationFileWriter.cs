using OpenModulePlatform.Artifacts;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;
using OpenModulePlatform.HostAgent.Runtime.Models;

namespace OpenModulePlatform.HostAgent.Runtime.Services;

internal static class ArtifactConfigurationFileWriter
{
    private const string AppSettingsRelativePath = "appsettings.json";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static IReadOnlyList<ArtifactConfigurationFileDescriptor> WithBuiltInWebAppConfiguration(
        IReadOnlyList<ArtifactConfigurationFileDescriptor> files,
        WebAppDeploymentDescriptor deployment,
        string ompConnectionString,
        HostAgentSettings settings)
        => WithBuiltInWebAppConfiguration(files, deployment, ompConnectionString, settings, out _);

    /// <param name="replacedArtifactOmpConnectionString">
    /// True when the artifact configuration carried a <c>ConnectionStrings:OmpDb</c> value
    /// other than the live connection or its placeholder, and that value was replaced.
    /// </param>
    public static IReadOnlyList<ArtifactConfigurationFileDescriptor> WithBuiltInWebAppConfiguration(
        IReadOnlyList<ArtifactConfigurationFileDescriptor> files,
        WebAppDeploymentDescriptor deployment,
        string ompConnectionString,
        HostAgentSettings settings,
        out bool replacedArtifactOmpConnectionString)
    {
        replacedArtifactOmpConnectionString = false;
        var builtInFile = CreateBuiltInWebAppConfigurationFile(deployment, ompConnectionString, settings);
        if (!HasAppSettingsJson(files))
        {
            return
            [
                builtInFile,
                .. files
            ];
        }

        // The artifact's appsettings.json wins the merge for everything except the OMP
        // connection, which is host-owned. A literal OmpDb baked into an artifact is the
        // database it was packaged against, so letting it win pointed the web app at the
        // wrong database on every host whose database differs from the packaging one.
        var replaced = false;
        var result = files
            .Select(file =>
            {
                if (!IsAppSettingsJson(file))
                {
                    return file;
                }

                var content = MergeJsonConfiguration(
                    builtInFile.FileContent,
                    file.FileContent,
                    file.RelativePath,
                    ompConnectionString,
                    out var replacedInFile);
                replaced |= replacedInFile;
                return new ArtifactConfigurationFileDescriptor
                {
                    ArtifactConfigurationFileId = file.ArtifactConfigurationFileId,
                    ArtifactId = file.ArtifactId,
                    RelativePath = file.RelativePath,
                    FileContent = content
                };
            })
            .ToArray();

        replacedArtifactOmpConnectionString = replaced;
        return result;
    }

    public static IReadOnlyList<ArtifactConfigurationFileDescriptor> WithBuiltInServiceAppConfiguration(
        IReadOnlyList<ArtifactConfigurationFileDescriptor> files,
        ServiceAppDeploymentDescriptor deployment,
        string ompConnectionString,
        HostAgentSettings settings)
        => WithBuiltInServiceAppConfiguration(files, deployment, ompConnectionString, settings, out _);

    /// <param name="replacedArtifactOmpConnectionString">
    /// True when a replacing service-app configuration carried a <c>ConnectionStrings:OmpDb</c>
    /// value other than the live connection or its placeholder, and that value was replaced.
    /// </param>
    public static IReadOnlyList<ArtifactConfigurationFileDescriptor> WithBuiltInServiceAppConfiguration(
        IReadOnlyList<ArtifactConfigurationFileDescriptor> files,
        ServiceAppDeploymentDescriptor deployment,
        string ompConnectionString,
        HostAgentSettings settings,
        out bool replacedArtifactOmpConnectionString)
    {
        replacedArtifactOmpConnectionString = false;
        if (HasAppSettingsJson(files))
        {
            // A service-app overlay replaces the built-in configuration (no merge,
            // unlike web apps), but the Worker identity must always come from the
            // live deployment. A stale Worker.AppInstanceId captured in an overlay
            // would otherwise make the worker heartbeat a phantom AppInstance.
            if (IsWorkerManagerDeployment(deployment))
            {
                // A WorkerManager overlay replaces the built-in configuration, but the
                // host identity must always come from the live deployment and settings.
                // A stale WorkerManager.HostKey makes the OmpDatabase worker catalog
                // lookup return nothing and stops all workers on the host; a stale
                // HostAgentRpc.PipeName breaks the RPC channel; a stale
                // ConnectionStrings.OmpDb is inherited by every spawned worker process.
                return files
                    .Select(file => IsAppSettingsJson(file)
                        ? new ArtifactConfigurationFileDescriptor
                        {
                            ArtifactConfigurationFileId = file.ArtifactConfigurationFileId,
                            ArtifactId = file.ArtifactId,
                            RelativePath = file.RelativePath,
                            FileContent = WithLiveWorkerManagerIdentity(
                                file.FileContent, deployment, ompConnectionString, settings, file.RelativePath)
                        }
                        : file)
                    .ToArray();
            }

            // The OMP connection is host-owned for the same reason. A literal OmpDb in a
            // replacing configuration is replaced with the live connection instead of
            // failing the deployment: the live value is the only correct one on this host
            // (WorkerManager already forces it), whereas failing would block every upgrade
            // of an already-shipped artifact until it is rebuilt. The caller logs a warning.
            var replaced = false;
            var result = files
                .Select(file =>
                {
                    if (!IsAppSettingsJson(file))
                    {
                        return file;
                    }

                    var content = WithLiveWorkerAppInstanceId(
                        file.FileContent,
                        deployment.AppInstanceId,
                        ompConnectionString,
                        file.RelativePath,
                        out var replacedInFile);
                    replaced |= replacedInFile;
                    return new ArtifactConfigurationFileDescriptor
                    {
                        ArtifactConfigurationFileId = file.ArtifactConfigurationFileId,
                        ArtifactId = file.ArtifactId,
                        RelativePath = file.RelativePath,
                        FileContent = content
                    };
                })
                .ToArray();

            replacedArtifactOmpConnectionString = replaced;
            return result;
        }

        return
        [
            IsWorkerManagerDeployment(deployment)
                ? CreateBuiltInWorkerManagerConfigurationFile(deployment, ompConnectionString, settings)
                : CreateBuiltInServiceAppConfigurationFile(deployment, ompConnectionString),
            .. files
        ];
    }

    public static bool AreApplied(
        string targetRoot,
        IReadOnlyList<ArtifactConfigurationFileDescriptor> files,
        IReadOnlyDictionary<string, string> variables)
    {
        if (files.Count == 0)
        {
            return true;
        }

        foreach (var file in files)
        {
            var path = ResolveTargetPath(targetRoot, file);

            // ApplyAsync checks both the directory and the file for reparse points with the
            // R5S-D1 rationale; this method -- the gate that decides whether ApplyAsync even
            // runs -- checked neither. A symlinked target makes FileContentEquals read the
            // link's destination with no size bound, which is both an OOM vector as
            // LocalSystem and a read oracle. Treat it as not-applied so ApplyAsync's own
            // guard produces the real error (R8-P2-14).
            if (IsReparsePoint(path))
            {
                return false;
            }

            var expectedContent = Render(file.FileContent, variables);
            if (!File.Exists(path) || !FileContentEquals(path, expectedContent))
            {
                return false;
            }
        }

        return true;
    }

    // R10-T2: delegates to the shared guard. R8-P2-11..13 moved this to
    // OmpReparsePointGuard so every writer could reach one implementation; these
    // private copies were left behind, which is how R6-D7 found one of them had
    // quietly become a no-op in the first place.
    private static bool IsReparsePoint(string path)
        => OmpReparsePointGuard.IsReparsePoint(path);

    public static async Task ApplyAsync(
        string targetRoot,
        IReadOnlyList<ArtifactConfigurationFileDescriptor> files,
        IReadOnlyDictionary<string, string> variables,
        CancellationToken cancellationToken)
    {
        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var path = ResolveTargetPath(targetRoot, file);
            var fileContent = Render(file.FileContent, variables);

            // ResolveTargetPath confines the path lexically, but that does not
            // resolve reparse points: a symlink planted at the target file (or a
            // junction in its parent chain) would make this write escape targetRoot
            // and overwrite an arbitrary file as the LocalSystem host agent —
            // e.g. replacing appsettings.json with a link to a SYSTEM-owned file
            // (R5S-D1). Refuse to follow a link at write time.
            var directory = Path.GetDirectoryName(path)!;
            if (IsReparsePoint(directory))
            {
                throw new IOException(
                    $"Refusing to write a configuration file through a reparse point directory: '{directory}'.");
            }

            Directory.CreateDirectory(directory);

            if (File.Exists(path))
            {
                if (IsReparsePoint(path))
                {
                    throw new IOException(
                        $"Refusing to overwrite a configuration file that is a reparse point (symlink): '{path}'.");
                }

                if (FileContentEquals(path, fileContent))
                {
                    continue;
                }
            }

            await File.WriteAllTextAsync(path, fileContent, Utf8NoBom, cancellationToken);
        }
    }

    public static IReadOnlyDictionary<string, string> CreateVariables(
        WebAppDeploymentDescriptor deployment,
        string ompConnectionString,
        HostAgentSettings settings)
        => CreateVariables(
            deployment.HostId,
            deployment.HostKey,
            deployment.AppInstanceId,
            deployment.AppInstanceKey,
            deployment.ArtifactId,
            deployment.Version,
            deployment.TargetName,
            ompConnectionString,
            settings);

    public static IReadOnlyDictionary<string, string> CreateVariables(
        ServiceAppDeploymentDescriptor deployment,
        string ompConnectionString,
        HostAgentSettings settings)
        => CreateVariables(
            deployment.HostId,
            deployment.HostKey,
            deployment.AppInstanceId,
            deployment.AppInstanceKey,
            deployment.ArtifactId,
            deployment.Version,
            deployment.TargetName,
            ompConnectionString,
            settings);

    private static string ResolveTargetPath(
        string targetRoot,
        ArtifactConfigurationFileDescriptor file)
    {
        if (string.IsNullOrWhiteSpace(file.RelativePath))
        {
            throw new InvalidOperationException(
                $"Artifact configuration file '{file.ArtifactConfigurationFileId}' has no relative path.");
        }

        // The writer target uses the same canonical identity as the reserved-path,
        // payload-collision and inventory checks: './x', 'x//y' and 'x/y' are one file,
        // and an unsafe or ambiguous path is rejected before any write.
        var canonical = CanonicalRelativePath.TryCanonicalize(file.RelativePath);
        if (canonical is null)
        {
            throw new InvalidOperationException(
                $"Artifact configuration file '{file.ArtifactConfigurationFileId}' has an unsafe or ambiguous relative path.");
        }

        return DeploymentPath.CombineUnderRoot(
            targetRoot,
            CanonicalRelativePath.ToOsPath(canonical),
            $"Artifact configuration file '{file.ArtifactConfigurationFileId}' RelativePath");
    }

    private static ArtifactConfigurationFileDescriptor CreateBuiltInWebAppConfigurationFile(
        WebAppDeploymentDescriptor deployment,
        string ompConnectionString,
        HostAgentSettings settings)
    {
        var dataProtectionKeyPath = ResolveWebAppDataProtectionKeyPath(settings);
        var forwardedHeadersKnownProxies = settings.WebAppForwardedHeadersKnownProxies ?? Array.Empty<string>();
        var forwardedHeadersKnownNetworks = settings.WebAppForwardedHeadersKnownNetworks ?? Array.Empty<string>();
        var webAppOptions = new
        {
            Title = deployment.DisplayName,
            DefaultCulture = "sv-SE",
            SupportedCultures = new[] { "sv-SE", "en-US" },
            PortalTopBar = new
            {
                Enabled = true,
                PortalBaseUrl = "/"
            },
            AllowAnonymous = false,
            UseForwardedHeaders = settings.WebAppUseForwardedHeaders,
            ForwardedHeadersTrustAllProxies = settings.WebAppForwardedHeadersTrustAllProxies,
            ForwardedHeadersKnownProxies = forwardedHeadersKnownProxies,
            ForwardedHeadersKnownNetworks = forwardedHeadersKnownNetworks,
            PermissionMode = "Any"
        };
        var content = JsonSerializer.Serialize(
            new
            {
                // OMP-hosted web apps historically used Portal, while shared web defaults use WebApp.
                // Keep both sections aligned so external modules can use either convention.
                Portal = webAppOptions,
                WebApp = webAppOptions,
                ConnectionStrings = new
                {
                    OmpDb = ompConnectionString
                },
                OmpAuth = new
                {
                    CookieName = ".OpenModulePlatform.Auth",
                    LoginPath = "/auth/login",
                    LogoutPath = "/auth/logout",
                    AccessDeniedPath = "/status/403",
                    ApplicationName = "OpenModulePlatform",
                    DataProtectionKeyPath = dataProtectionKeyPath
                },
                // Top bars connect to the Portal's hub, so a hosted web app reaches them only
                // through the outbox that the Portal dispatches.
                PushEvents = new
                {
                    Producers = new
                    {
                        UseOutboxForNotificationStateChanges = true
                    }
                },
                Logging = new
                {
                    LogLevel = new Dictionary<string, string>
                    {
                        ["Default"] = "Information",
                        ["Microsoft.AspNetCore"] = "Warning"
                    }
                }
            },
            new JsonSerializerOptions { WriteIndented = true });

        return new ArtifactConfigurationFileDescriptor
        {
            ArtifactConfigurationFileId = 0,
            ArtifactId = deployment.ArtifactId,
            RelativePath = AppSettingsRelativePath,
            FileContent = content
        };
    }

    private static ArtifactConfigurationFileDescriptor CreateBuiltInServiceAppConfigurationFile(
        ServiceAppDeploymentDescriptor deployment,
        string ompConnectionString)
    {
        var content = JsonSerializer.Serialize(
            new
            {
                ConnectionStrings = new
                {
                    OmpDb = ompConnectionString
                },
                Worker = new
                {
                    AppInstanceId = deployment.AppInstanceId,
                    PollSeconds = 5,
                    ConfigRefreshSeconds = 15,
                    HeartbeatSeconds = 10
                },
                Logging = new
                {
                    LogLevel = new Dictionary<string, string>
                    {
                        ["Default"] = "Information",
                        ["Microsoft.Hosting.Lifetime"] = "Information"
                    }
                }
            },
            new JsonSerializerOptions { WriteIndented = true });

        return new ArtifactConfigurationFileDescriptor
        {
            ArtifactConfigurationFileId = 0,
            ArtifactId = deployment.ArtifactId,
            RelativePath = AppSettingsRelativePath,
            FileContent = content
        };
    }

    private static ArtifactConfigurationFileDescriptor CreateBuiltInWorkerManagerConfigurationFile(
        ServiceAppDeploymentDescriptor deployment,
        string ompConnectionString,
        HostAgentSettings settings)
    {
        var content = JsonSerializer.Serialize(
            new
            {
                ConnectionStrings = new
                {
                    OmpDb = ompConnectionString
                },
                WorkerManager = new
                {
                    CatalogMode = "OmpDatabase",
                    HostKey = deployment.HostKey,
                    HostName = Environment.MachineName,
                    RefreshSeconds = 15,
                    WorkerProcessPath = string.Empty,
                    StopTimeoutSeconds = 15,
                    RestartDelaySeconds = 5,
                    RestartWindowSeconds = 300,
                    MaxRestartsPerWindow = 5,
                    OmpDatabase = new
                    {
                        RuntimeKind = "windows-worker-plugin",
                        RunningDesiredState = 1,
                        UseHostArtifactCache = true
                    },
                    HostAgentRpc = new
                    {
                        Enabled = settings.EnableRpc,
                        PipeName = settings.ResolveRpcPipeName(),
                        TimeoutSeconds = settings.RpcRequestTimeoutSeconds
                    },
                    Workers = Array.Empty<object>()
                },
                Logging = new
                {
                    LogLevel = new Dictionary<string, string>
                    {
                        ["Default"] = "Information",
                        ["Microsoft.Hosting.Lifetime"] = "Information"
                    }
                },
                NLog = new
                {
                    autoReload = true,
                    throwConfigExceptions = true,
                    variables = new
                    {
                        appName = "OpenModulePlatform.WorkerManager.WindowsService",
                        logDirectory = "${basedir}/logs"
                    },
                    targets = new Dictionary<string, object>
                    {
                        ["logfile"] = new
                        {
                            type = "File",
                            fileName = "${var:logDirectory}/${var:appName}-${shortdate}.log",
                            // The same limit as every other platform file target. This
                            // template is what a host actually runs with: the checked-in
                            // appsettings.json, which has the limit, never reaches it.
                            maxArchiveDays = 14,
                            layout = "${longdate}|${uppercase:${level}}|${logger}|${message}${onexception:inner= ${exception:format=tostring}}"
                        },
                        ["console"] = new
                        {
                            type = "Console",
                            layout = "${longdate}|${uppercase:${level}}|${logger}|${message}${onexception:inner= ${exception:format=tostring}}"
                        }
                    },
                    rules = new object[]
                    {
                        new
                        {
                            logger = "Microsoft.Hosting.Lifetime",
                            minLevel = "Info",
                            writeTo = "console,logfile",
                            final = true
                        },
                        new
                        {
                            logger = "Microsoft.*",
                            maxLevel = "Info",
                            final = true
                        },
                        new
                        {
                            logger = "*",
                            minLevel = "Info",
                            writeTo = "console,logfile"
                        }
                    }
                }
            },
            new JsonSerializerOptions { WriteIndented = true });

        return new ArtifactConfigurationFileDescriptor
        {
            ArtifactConfigurationFileId = 0,
            ArtifactId = deployment.ArtifactId,
            RelativePath = AppSettingsRelativePath,
            FileContent = content
        };
    }

    private static IReadOnlyDictionary<string, string> CreateVariables(
        Guid hostId,
        string hostKey,
        Guid appInstanceId,
        string appInstanceKey,
        int artifactId,
        string artifactVersion,
        string? targetName,
        string ompConnectionString,
        HostAgentSettings settings)
    {
        var variables = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Omp.HostId"] = hostId.ToString("D"),
            ["Omp.HostKey"] = hostKey,
            ["Omp.AppInstanceId"] = appInstanceId.ToString("D"),
            ["Omp.AppInstanceKey"] = appInstanceKey,
            ["Omp.ArtifactId"] = artifactId.ToString(CultureInfo.InvariantCulture),
            ["Omp.ArtifactVersion"] = artifactVersion,
            ["Omp.TargetName"] = targetName ?? string.Empty,
            ["Omp.ConnectionStrings.OmpDb"] = ompConnectionString,
            ["Omp.ConnectionStrings.OmpDb.DatabaseName"] = ResolveDatabaseName(ompConnectionString),
            ["Omp.HostAgent.CentralArtifactRoot"] = settings.CentralArtifactRoot,
            ["Omp.HostAgent.LocalArtifactCacheRoot"] = settings.LocalArtifactCacheRoot,
            ["Omp.HostAgent.WebAppsRoot"] = settings.WebAppsRoot,
            ["Omp.HostAgent.PortalPhysicalPath"] = settings.PortalPhysicalPath,
            ["Omp.HostAgent.ServicesRoot"] = settings.ServicesRoot,
            ["Omp.HostAgent.WebAppDataProtectionKeyPath"] = ResolveWebAppDataProtectionKeyPath(settings),
            ["Omp.HostAgent.WebAppUseForwardedHeaders"] = settings.WebAppUseForwardedHeaders.ToString(CultureInfo.InvariantCulture),
            ["Omp.HostAgent.WebAppForwardedHeadersTrustAllProxies"] = settings.WebAppForwardedHeadersTrustAllProxies.ToString(CultureInfo.InvariantCulture),
            ["Omp.HostAgent.WebAppForwardedHeadersKnownProxies"] = string.Join(",", settings.WebAppForwardedHeadersKnownProxies ?? Array.Empty<string>()),
            ["Omp.HostAgent.WebAppForwardedHeadersKnownNetworks"] = string.Join(",", settings.WebAppForwardedHeadersKnownNetworks ?? Array.Empty<string>())
        };

        foreach (var item in variables.ToArray())
        {
            variables["Omp.Json." + item.Key[4..]] = JsonStringContent(item.Value);
        }

        return variables;
    }

    internal static string Render(string content, IReadOnlyDictionary<string, string> variables)
    {
        if (string.IsNullOrEmpty(content) || !content.Contains("{{Omp.", StringComparison.Ordinal))
        {
            return content;
        }

        var rendered = content;
        foreach (var variable in variables)
        {
            rendered = rendered.Replace(
                "{{" + variable.Key + "}}",
                variable.Value,
                StringComparison.Ordinal);
        }

        return rendered;
    }

    private static string JsonStringContent(string value)
    {
        var serialized = JsonSerializer.Serialize(value);
        return serialized.Length < 2 ? string.Empty : serialized[1..^1];
    }

    private static bool FileContentEquals(string path, string expectedContent)
    {
        var expectedBytes = Utf8NoBom.GetBytes(expectedContent);

        // R9-B1: length first. This file lives in a web root that application-pool
        // identities can write, so it can be swapped for an arbitrarily large one, and
        // reading it whole to answer "is it equal?" pulled that into memory as LocalSystem
        // -- a denial of service against the agent, from a check that never needed the
        // bytes at all. A file of a different length cannot be equal, and the common case
        // (a file that IS equal) still reads exactly as much as before.
        FileInfo info;
        try
        {
            info = new FileInfo(path);
            if (!info.Exists || info.Length != expectedBytes.LongLength)
            {
                return false;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        var actualBytes = File.ReadAllBytes(path);
        return actualBytes.AsSpan().SequenceEqual(expectedBytes);
    }

    private static bool HasAppSettingsJson(IReadOnlyList<ArtifactConfigurationFileDescriptor> files)
        => files.Any(IsAppSettingsJson);

    private static bool IsAppSettingsJson(ArtifactConfigurationFileDescriptor file)
        => CanonicalRelativePath.AreEqual(file.RelativePath, AppSettingsRelativePath);

    // appsettings.json and appsettings.{Environment}.json are read by .NET configuration,
    // which ignores key case. Any other JSON file may use keys that differ only in case.
    private static bool IsAppSettingsFileName(string relativePath)
    {
        var fileName = Path.GetFileName(relativePath.Trim().Replace('\\', '/'));
        return fileName.StartsWith("appsettings.", StringComparison.OrdinalIgnoreCase)
            && fileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Effective merge behavior for an overlay configuration file: an explicit
    /// <paramref name="mergeMode"/> wins; when it is null the file merges onto the
    /// artifact-owned base for <c>.json</c> paths and replaces otherwise.
    /// </summary>
    internal static bool ShouldMergeOverlayConfiguration(string? mergeMode, string relativePath)
    {
        if (!string.IsNullOrWhiteSpace(mergeMode))
        {
            return string.Equals(mergeMode.Trim(), "merge", StringComparison.OrdinalIgnoreCase);
        }

        return relativePath.Trim().EndsWith(".json", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Deep-merges a merge-mode overlay file (override) onto the artifact-owned
    /// configuration row (base) with the same semantics as the built-in web app
    /// configuration merge. Throws when either side is not a JSON object -- a
    /// merge-mode overlay on non-JSON content is a configuration error and must
    /// fail the deployment loudly rather than silently dropping the base.
    /// </summary>
    internal static string MergeOverlayJsonConfiguration(
        string baseContent,
        string overrideContent,
        string relativePath)
    {
        try
        {
            var baseObject = ParseJsonObject(baseContent, $"artifact configuration base for '{relativePath}'");
            var overrideObject = ParseJsonObject(overrideContent, relativePath);
            var merged = MergeJsonObjects(baseObject, overrideObject, IsAppSettingsFileName(relativePath));

            return merged.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException(
                $"Config overlay file '{relativePath}' is merge-mode but the overlay content or the artifact-owned base is not a valid JSON object. " +
                "Set mergeMode to \"replace\" to overwrite the file instead.",
                ex);
        }
    }

    private static string MergeJsonConfiguration(
        string baseContent,
        string overrideContent,
        string relativePath,
        string ompConnectionString,
        out bool replacedOmpConnectionString)
    {
        try
        {
            var baseObject = ParseJsonObject(baseContent, "built-in web app configuration");
            var overrideObject = ParseJsonObject(overrideContent, relativePath);

            // The artifact may write this setting with a flat key, which the merge does not
            // match with the nested default. The provider rejects a file that has both.
            if (SuppliesConfigurationKey(overrideObject, "PushEvents:Producers:UseOutboxForNotificationStateChanges"))
            {
                baseObject.Remove("PushEvents");
            }

            var merged = MergeJsonObjects(baseObject, overrideObject, ignoreKeyCase: true);
            replacedOmpConnectionString = ForceLiveOmpConnectionString(merged, ompConnectionString, ensurePresent: true);

            return merged.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException(
                $"Web app configuration file '{relativePath}' must contain a valid JSON object.",
                ex);
        }
    }

    private static string WithLiveWorkerAppInstanceId(
        string content,
        Guid appInstanceId,
        string ompConnectionString,
        string relativePath,
        out bool replacedOmpConnectionString)
    {
        try
        {
            var root = ParseJsonObject(content, relativePath);

            // A service that does not use the OMP database need not declare it, so only an
            // existing OmpDb entry is replaced; none is added.
            replacedOmpConnectionString = ForceLiveOmpConnectionString(root, ompConnectionString, ensurePresent: false);
            RemoveConfigurationKey(root, "Worker:AppInstanceId");
            SetConfigurationValue(ResolveSection(root, "Worker"), "AppInstanceId", appInstanceId.ToString("D"));

            return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException(
                $"Service app configuration file '{relativePath}' must contain a valid JSON object.",
                ex);
        }
    }

    private static string WithLiveWorkerManagerIdentity(
        string content,
        ServiceAppDeploymentDescriptor deployment,
        string ompConnectionString,
        HostAgentSettings settings,
        string relativePath)
    {
        try
        {
            var root = ParseJsonObject(content, relativePath);
            RemoveConfigurationKey(root, "WorkerManager:HostKey");
            RemoveConfigurationKey(root, "WorkerManager:HostName");
            RemoveConfigurationKey(root, "WorkerManager:HostAgentRpc:PipeName");
            var workerManager = ResolveSection(root, "WorkerManager");
            SetConfigurationValue(workerManager, "HostKey", deployment.HostKey);
            SetConfigurationValue(workerManager, "HostName", Environment.MachineName);
            SetConfigurationValue(
                ResolveSection(workerManager, "HostAgentRpc"),
                "PipeName",
                settings.ResolveRpcPipeName());
            ForceLiveOmpConnectionString(root, ompConnectionString, ensurePresent: true);

            return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException(
                $"WorkerManager configuration file '{relativePath}' must contain a valid JSON object.",
                ex);
        }
    }

    /// <summary>
    /// Sets <c>ConnectionStrings:OmpDb</c> to the live OMP connection. Keys are matched
    /// case-insensitively and also in the flat <c>"ConnectionStrings:OmpDb"</c> root form, as
    /// .NET configuration binds them. Only one entry is kept: the configuration provider
    /// rejects a file that supplies the same key twice. Returns true when an entry held
    /// anything other than the live value or its placeholder; the value itself is never
    /// returned, so a caller cannot log it.
    /// </summary>
    private static bool ForceLiveOmpConnectionString(JsonObject root, string ompConnectionString, bool ensurePresent)
    {
        var replacedForeignValue = false;
        var present = false;

        foreach (var section in root.Where(static item => IsConfigurationKey(item.Key, "ConnectionStrings")).ToArray())
        {
            if (section.Value is not JsonObject connectionStrings)
            {
                // A non-object ConnectionStrings would hide the live OmpDb entirely.
                if (ensurePresent)
                {
                    replacedForeignValue |= section.Value is not null;
                    root.Remove(section.Key);
                }

                continue;
            }

            foreach (var entry in connectionStrings.Where(static item => IsConfigurationKey(item.Key, "OmpDb")).ToArray())
            {
                SetLiveOrRemoveDuplicate(connectionStrings, entry);
            }
        }

        foreach (var entry in root.Where(static item => IsConfigurationKey(item.Key, "ConnectionStrings:OmpDb")).ToArray())
        {
            SetLiveOrRemoveDuplicate(root, entry);
        }

        if (ensurePresent && !present)
        {
            if (root["ConnectionStrings"] is not JsonObject connectionStrings)
            {
                connectionStrings = new JsonObject();
                root["ConnectionStrings"] = connectionStrings;
            }

            connectionStrings["OmpDb"] = ompConnectionString;
        }

        return replacedForeignValue;

        void SetLiveOrRemoveDuplicate(JsonObject container, KeyValuePair<string, JsonNode?> entry)
        {
            replacedForeignValue |= !IsLiveOmpConnectionStringValue(entry.Value, ompConnectionString);
            if (present)
            {
                container.Remove(entry.Key);
                return;
            }

            present = true;
            container[entry.Key] = ompConnectionString;
        }
    }

    private static bool IsConfigurationKey(string key, string expected)
        => string.Equals(key, expected, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True when <paramref name="section"/> supplies <paramref name="key"/> in nested form, in
    /// flat <c>"Section:Key"</c> form or in a mix of both, as .NET configuration binds them.
    /// </summary>
    private static bool SuppliesConfigurationKey(JsonObject section, string key)
        => section.Any(entry => IsConfigurationKey(entry.Key, key)
            || (entry.Value is JsonObject child
                && key.StartsWith(entry.Key + ":", StringComparison.OrdinalIgnoreCase)
                && SuppliesConfigurationKey(child, key[(entry.Key.Length + 1)..])));

    /// <summary>
    /// Removes <paramref name="key"/> in every form <see cref="SuppliesConfigurationKey"/>
    /// recognizes. The configuration provider rejects a file that supplies a key twice.
    /// </summary>
    private static void RemoveConfigurationKey(JsonObject section, string key)
    {
        foreach (var entry in section.ToArray())
        {
            if (IsConfigurationKey(entry.Key, key))
            {
                section.Remove(entry.Key);
            }
            else if (entry.Value is JsonObject child
                && key.StartsWith(entry.Key + ":", StringComparison.OrdinalIgnoreCase))
            {
                RemoveConfigurationKey(child, key[(entry.Key.Length + 1)..]);
            }
        }
    }

    private static bool IsLiveOmpConnectionStringValue(JsonNode? value, string ompConnectionString)
    {
        // Explicit null and empty entries are foreign values, matching the packaging
        // guard. Older packages are repaired here; omitting the key is the opt-out.
        if (value is not JsonValue jsonValue || !jsonValue.TryGetValue<string>(out var text))
        {
            return false;
        }

        return string.Equals(text, ompConnectionString, StringComparison.Ordinal)
            || string.Equals(text, "{{Omp.Json.ConnectionStrings.OmpDb}}", StringComparison.Ordinal)
            || string.Equals(text, "{{Omp.ConnectionStrings.OmpDb}}", StringComparison.Ordinal);
    }

    private static JsonObject ParseJsonObject(string content, string sourceName)
    {
        var node = JsonNode.Parse(content);
        return node as JsonObject
            ?? throw new JsonException($"Configuration source '{sourceName}' is not a JSON object.");
    }

    /// <summary>
    /// Deep-merges two JSON objects; the override wins. With <paramref name="ignoreKeyCase"/>
    /// an override entry that supplies the same .NET configuration key as a differently cased
    /// base entry is written to the base entry, because the JSON configuration provider
    /// rejects a file that supplies one key twice. Differently cased sections without a key in
    /// common are valid configuration and stay as they are.
    /// </summary>
    private static JsonObject MergeJsonObjects(JsonObject baseObject, JsonObject overrideObject, bool ignoreKeyCase)
    {
        var result = new JsonObject();

        foreach (var item in baseObject)
        {
            result[item.Key] = item.Value?.DeepClone();
        }

        foreach (var item in overrideObject)
        {
            var targetKeys = result
                .Where(entry => string.Equals(entry.Key, item.Key, StringComparison.Ordinal)
                    || (ignoreKeyCase
                        && IsConfigurationKey(entry.Key, item.Key)
                        && SupplySameConfigurationKey(entry.Value, item.Value)))
                .Select(static entry => entry.Key)
                .ToArray();
            var targetKey = targetKeys.Length > 0 ? targetKeys[0] : item.Key;
            var current = result[targetKey];
            foreach (var duplicateKey in targetKeys.Skip(1))
            {
                current = MergeJsonNodes(current, result[duplicateKey], ignoreKeyCase);
                result.Remove(duplicateKey);
            }

            result[targetKey] = MergeJsonNodes(current, item.Value, ignoreKeyCase);
        }

        return result;
    }

    private static JsonNode? MergeJsonNodes(JsonNode? baseNode, JsonNode? overrideNode, bool ignoreKeyCase)
        => baseNode is JsonObject baseObject && overrideNode is JsonObject overrideObject
            ? MergeJsonObjects(baseObject, overrideObject, ignoreKeyCase)
            : overrideNode?.DeepClone();

    // For two values whose own keys are equal ignoring case: two sections share a
    // configuration key only through their children, anything else is the key itself.
    private static bool SupplySameConfigurationKey(JsonNode? first, JsonNode? second)
        => first is not JsonObject firstSection
            || second is not JsonObject secondSection
            || firstSection.Any(firstEntry => secondSection.Any(secondEntry =>
                IsConfigurationKey(firstEntry.Key, secondEntry.Key)
                && SupplySameConfigurationKey(firstEntry.Value, secondEntry.Value)));

    /// <summary>
    /// The section <paramref name="name"/> as one object, created when it is missing or not an
    /// object. Differently cased duplicates are merged into the first one.
    /// </summary>
    private static JsonObject ResolveSection(JsonObject parent, string name)
    {
        var keys = parent
            .Select(static entry => entry.Key)
            .Where(key => IsConfigurationKey(key, name))
            .ToArray();
        if (keys.Length == 1 && parent[keys[0]] is JsonObject existing)
        {
            return existing;
        }

        var section = new JsonObject();
        foreach (var key in keys)
        {
            if (parent[key] is JsonObject child)
            {
                section = MergeJsonObjects(section, child, ignoreKeyCase: true);
            }
        }

        foreach (var duplicateKey in keys.Skip(1))
        {
            parent.Remove(duplicateKey);
        }

        parent[keys.Length > 0 ? keys[0] : name] = section;
        return section;
    }

    /// <summary>Sets one value and removes differently cased duplicates of its key.</summary>
    private static void SetConfigurationValue(JsonObject section, string name, string value)
    {
        var keys = section
            .Select(static entry => entry.Key)
            .Where(key => IsConfigurationKey(key, name))
            .ToArray();
        foreach (var duplicateKey in keys.Skip(1))
        {
            section.Remove(duplicateKey);
        }

        section[keys.Length > 0 ? keys[0] : name] = value;
    }

    private static bool IsWorkerManagerDeployment(ServiceAppDeploymentDescriptor deployment)
        => string.Equals(deployment.AppInstanceKey, "omp_workermanager", StringComparison.OrdinalIgnoreCase)
            || string.Equals(deployment.TargetName, "omp-workermanager", StringComparison.OrdinalIgnoreCase);

    private static string ResolveDatabaseName(string connectionString)
    {
        try
        {
            return new SqlConnectionStringBuilder(connectionString).InitialCatalog;
        }
        catch (ArgumentException)
        {
            return string.Empty;
        }
    }

    /// <summary>
    /// The one place the shared data-protection key folder is resolved: configured
    /// <c>HostAgent:WebAppDataProtectionKeyPath</c>, else <c>&lt;runtimeRoot&gt;\DataProtectionKeys</c>
    /// next to <c>WebAppsRoot</c>. <see cref="WebAppDeploymentService"/> validates against the same value.
    /// </summary>
    internal static string ResolveWebAppDataProtectionKeyPath(HostAgentSettings settings)
    {
        if (!string.IsNullOrWhiteSpace(settings.WebAppDataProtectionKeyPath))
        {
            return settings.WebAppDataProtectionKeyPath.Trim();
        }

        if (string.IsNullOrWhiteSpace(settings.WebAppsRoot))
        {
            return string.Empty;
        }

        var webAppsRoot = Path.GetFullPath(settings.WebAppsRoot.Trim());
        var runtimeRoot = Directory.GetParent(webAppsRoot)?.FullName;
        return string.IsNullOrWhiteSpace(runtimeRoot)
            ? string.Empty
            : Path.Join(runtimeRoot, "DataProtectionKeys");
    }
}

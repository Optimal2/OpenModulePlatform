// File: shared/RuntimeIntegrity.cs
// Framework-agnostic core for RuntimeIntegrityCheck. Linked into multiple OMP
// projects (Portal/Auth via OpenModulePlatform.Web.Shared; HostAgent.Runtime
// from WP2) so a process whose loaded shared framework directory is missing
// or incomplete on disk is never reported as healthy. The core takes plain
// directory paths in and a result out, so it can be unit-tested against
// synthetic directories and reused outside an ASP.NET Core hosting process.

namespace OpenModulePlatform.Shared.RuntimeIntegrity;

/// <summary>
/// Directories the check should verify. Both are optional: a worker process
/// that only loads the .NET runtime can pass only <see cref="NetCoreAppDirectory"/>;
/// an ASP.NET Core web application should pass both.
/// </summary>
public sealed record RuntimeIntegrityCheckInput(
    string? NetCoreAppDirectory,
    string? AspNetCoreAppDirectory);

/// <summary>
/// Result of a single integrity scan. <see cref="Reason"/> names the framework,
/// the version directory and the first few missing files plus a count so an
/// operator can see at a glance why the process is being reported unhealthy.
/// </summary>
public sealed record RuntimeIntegrityCheckResult(
    bool IsHealthy,
    string? Reason);

/// <summary>
/// Verifies that the shared framework directories a process loaded still exist
/// on disk and that every runtime assembly listed in their companion
/// <c>.deps.json</c> file is present. Cached for a short window so a busy
/// readiness endpoint does not re-scan the framework directories on every call.
/// </summary>
/// <remarks>
/// <para>
/// The check never loads an assembly that is not already loaded in the
/// calling process. The deps.json parser uses only types from
/// <c>System.Private.CoreLib</c>; it deliberately avoids <c>System.Text.Json</c>
/// because <c>System.Text.Json</c> is not necessarily loaded by every consumer
/// (HostAgent.Runtime, WorkerManager, the worker process host) and the check
/// would otherwise force the assembly to load on first call.
/// </para>
/// <para>
/// The check never throws: a missing directory, a missing or unreadable
/// <c>.deps.json</c>, or a malformed <c>.deps.json</c> all return an unhealthy
/// result with a descriptive reason rather than propagating the exception.
/// </para>
/// </remarks>
public sealed class RuntimeIntegrityCheck
{
    public static readonly TimeSpan DefaultCacheDuration = TimeSpan.FromSeconds(30);

    private readonly TimeProvider _clock;
    private readonly TimeSpan _cacheDuration;
    private readonly Func<RuntimeIntegrityCheckInput, DateTimeOffset, RuntimeIntegrityCheckResult> _scan;

    private readonly object _cacheLock = new();
    private RuntimeIntegrityCheckInput? _cachedInput;
    private RuntimeIntegrityCheckResult? _cachedResult;
    private DateTimeOffset _cachedAt;
    private bool _hasCachedResult;

    /// <summary>
    /// Creates a check with the default 30-second cache. Tests inject a clock
    /// (and optionally an explicit <paramref name="cacheDuration"/>) so they
    /// can advance time without sleeping.
    /// </summary>
    public RuntimeIntegrityCheck(TimeProvider clock)
        : this(clock, DefaultCacheDuration)
    {
    }

    public RuntimeIntegrityCheck(TimeProvider clock, TimeSpan cacheDuration)
        : this(clock, cacheDuration, RuntimeIntegrityScanner.Scan)
    {
    }

    /// <summary>
    /// Test seam: inject a custom scan delegate (for example a stub that
    /// returns a predetermined unhealthy reason) while keeping the public
    /// <see cref="Check"/> cache semantics intact.
    /// </summary>
    internal RuntimeIntegrityCheck(
        TimeProvider clock,
        TimeSpan cacheDuration,
        Func<RuntimeIntegrityCheckInput, DateTimeOffset, RuntimeIntegrityCheckResult> scan)
    {
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        if (cacheDuration <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(cacheDuration), "Cache duration must be positive.");
        }

        _cacheDuration = cacheDuration;
        _scan = scan ?? throw new ArgumentNullException(nameof(scan));
    }

    /// <summary>
    /// Returns the cached result when the cached input equals
    /// <paramref name="input"/> by value (the input is a record, so two
    /// separately constructed inputs with the same directories share the
    /// cache) and the cache is still fresh; otherwise re-scans and caches
    /// the new result.
    /// </summary>
    public RuntimeIntegrityCheckResult Check(RuntimeIntegrityCheckInput input)
    {
        var now = _clock.GetUtcNow();

        lock (_cacheLock)
        {
            if (_hasCachedResult
                && now - _cachedAt < _cacheDuration
                && Equals(_cachedInput, input))
            {
                return _cachedResult!;
            }

            var result = _scan(input, now);
            _cachedInput = input;
            _cachedAt = now;
            _cachedResult = result;
            _hasCachedResult = true;
            return result;
        }
    }
}

/// <summary>
/// Performs one scan over the framework directories. Public so the test suite
/// can call it without going through the caching wrapper.
/// </summary>
public static class RuntimeIntegrityScanner
{
    private const int MaxMissingReported = 5;

    /// <summary>The deps.json companion file for <c>Microsoft.NETCore.App</c>.</summary>
    public const string NetCoreDepsFileName = "Microsoft.NETCore.App.deps.json";

    /// <summary>The deps.json companion file for <c>Microsoft.AspNetCore.App</c>.</summary>
    public const string AspNetCoreDepsFileName = "Microsoft.AspNetCore.App.deps.json";

    /// <summary>The shared core library whose location identifies the NETCoreApp directory.</summary>
    public const string CoreLibraryFileName = "System.Private.CoreLib.dll";

    /// <summary>
    /// The library whose loaded location identifies the AspNetCoreApp directory.
    /// Chosen because <c>HttpContext</c> lives in <c>Microsoft.AspNetCore.dll</c>
    /// and is loaded by hosting as soon as a request enters the pipeline.
    /// </summary>
    public const string AspNetCoreLibraryFileName = "Microsoft.AspNetCore.dll";

    public static RuntimeIntegrityCheckResult Scan(RuntimeIntegrityCheckInput input, DateTimeOffset now)
    {
        if (input is null)
        {
            throw new ArgumentNullException(nameof(input));
        }

        var netCoreReason = ScanFramework(
            input.NetCoreAppDirectory,
            NetCoreDepsFileName,
            "Microsoft.NETCore.App",
            CoreLibraryFileName);

        if (netCoreReason is not null)
        {
            return new RuntimeIntegrityCheckResult(IsHealthy: false, Reason: netCoreReason);
        }

        var aspNetCoreReason = ScanFramework(
            input.AspNetCoreAppDirectory,
            AspNetCoreDepsFileName,
            "Microsoft.AspNetCore.App",
            AspNetCoreLibraryFileName);

        if (aspNetCoreReason is not null)
        {
            return new RuntimeIntegrityCheckResult(IsHealthy: false, Reason: aspNetCoreReason);
        }

        return new RuntimeIntegrityCheckResult(IsHealthy: true, Reason: null);
    }

    private static string? ScanFramework(
        string? directory,
        string depsFileName,
        string frameworkName,
        string probeAssemblyFileName)
    {
        // When the framework is not loaded (a console worker that does not
        // reference ASP.NET Core, say) the caller may pass null. Skipping a
        // null directory is the "not configured for this framework" case, not
        // an unhealthy one.
        if (string.IsNullOrEmpty(directory))
        {
            return null;
        }

        if (!Directory.Exists(directory))
        {
            return $"{frameworkName} directory '{directory}' is missing.";
        }

        // The probe assembly may legitimately live elsewhere (a self-contained
        // deployment, a NativeAOT build), so the check never fails on the
        // probe itself -- only on the deps.json scan below.
        var probePath = Path.Combine(directory, probeAssemblyFileName);

        var depsPath = Path.Combine(directory, depsFileName);
        if (!File.Exists(depsPath))
        {
            return $"{frameworkName} directory '{directory}' has no '{depsFileName}' companion file.";
        }

        IReadOnlyList<string> listedFiles;
        try
        {
            listedFiles = DepsJsonRuntimePaths.Extract(depsPath);
        }
        catch (Exception ex)
        {
            return $"{frameworkName} directory '{directory}' has an unreadable '{depsFileName}' companion file ({ex.GetType().Name}: {ex.Message}).";
        }

        if (listedFiles.Count == 0)
        {
            return $"{frameworkName} directory '{directory}' has a '{depsFileName}' companion file with no runtime entries.";
        }

        var missing = new List<string>(capacity: MaxMissingReported);
        var missingCount = 0;
        foreach (var relativePath in listedFiles)
        {
            var fullPath = Path.Combine(directory, relativePath);
            if (!File.Exists(fullPath))
            {
                missingCount++;
                if (missing.Count < MaxMissingReported)
                {
                    missing.Add(relativePath);
                }
            }
        }

        if (missingCount == 0)
        {
            return null;
        }

        var sample = string.Join(", ", missing);
        var suffix = missingCount > MaxMissingReported
            ? $", and {missingCount - MaxMissingReported} more"
            : string.Empty;
        var probeSuffix = File.Exists(probePath)
            ? string.Empty
            : $" (probe assembly '{probeAssemblyFileName}' is also missing)";

        return $"{frameworkName} directory '{directory}' is incomplete: {missingCount} of {listedFiles.Count} runtime files are missing (first: {sample}{suffix}){probeSuffix}.";
    }
}

/// <summary>
/// Extracts the relative runtime file paths from a framework's
/// <c>.deps.json</c> companion file. The framework's own deps.json contains a
/// single <c>targets</c> entry whose <c>runtime</c> (and <c>native</c>) sub-objects
/// list the relative path of every file the framework installed in the same
/// directory.
/// </summary>
internal static class DepsJsonRuntimePaths
{
    public static IReadOnlyList<string> Extract(string depsJsonPath)
    {
        using var stream = new FileStream(depsJsonPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return ExtractFromStream(stream);
    }

    public static IReadOnlyList<string> ExtractFromStream(Stream stream)
    {
        using var reader = new StreamReader(stream, detectEncodingFromByteOrderMarks: true);
        var paths = new List<string>();
        var walker = new DepsJsonWalker(paths);
        walker.Run(reader);
        return paths;
    }

    /// <summary>
    /// Walks the deps.json tokens. When a <c>"runtime"</c> or <c>"native"</c>
    /// key is consumed as a key, the matching value object is marked: every
    /// string token at the key position inside that object is a file path the
    /// framework installed in the same directory. The walker is intentionally
    /// tolerant of unrelated JSON it does not understand -- the framework's
    /// own deps.json is regular and well-formed, but other deps.json files may
    /// have unexpected shapes, and the check must return a "no runtime entries"
    /// result rather than throw.
    /// </summary>
    private sealed class DepsJsonWalker
    {
        private readonly List<string> _paths;

        // Stack mirroring the open containers. Each entry records whether the
        // container is an array and whether its keys should be collected as
        // runtime file paths. A pending flag (collected when a "runtime" or
        // "native" key is consumed) is applied to the very next object opened.
        private readonly Stack<Container> _stack = new();

        // Set to true after a "runtime" or "native" key was consumed. The next
        // '{' (the value object) inherits the flag and is collected from.
        private bool _pendingCollect;
        private bool _expectKey;

        public DepsJsonWalker(List<string> paths)
        {
            _paths = paths;
        }

        public void Run(TextReader reader)
        {
            int next;
            while ((next = reader.Read()) != -1)
            {
                var c = (char)next;

                if (IsWhitespace(c))
                {
                    continue;
                }

                switch (c)
                {
                    case '{':
                        HandleOpenBrace();
                        break;
                    case '}':
                        HandleCloseBrace();
                        break;
                    case '[':
                        HandleOpenBracket();
                        break;
                    case ']':
                        HandleCloseBracket();
                        break;
                    case ',':
                        HandleComma();
                        break;
                    case ':':
                        HandleColon();
                        break;
                    case '"':
                        HandleString(reader);
                        break;
                    default:
                        // Numbers, true/false/null. Consume the literal; the
                        // value itself is not relevant to the runtime path
                        // collection.
                        SkipLiteral(reader);
                        break;
                }
            }
        }

        private void HandleOpenBrace()
        {
            var collect = _pendingCollect;
            // The flag is one-shot: it only labels the next object opened as
            // the value of a "runtime"/"native" key. Nested objects inside
            // that value (the metadata { "assemblyVersion": ... }) are not
            // collected themselves; we only care about their KEYS.
            _pendingCollect = false;
            _stack.Push(new Container(isArray: false, collectKeys: collect));
            _expectKey = true;
        }

        private void HandleCloseBrace()
        {
            if (_stack.Count > 0)
            {
                _stack.Pop();
            }

            // After the close brace, the next non-whitespace token inside the
            // parent container is either a comma or another close brace -- a
            // key never appears immediately after a value.
            _expectKey = false;
        }

        private void HandleOpenBracket()
        {
            _pendingCollect = false;
            _stack.Push(new Container(isArray: true, collectKeys: false));
            _expectKey = false;
        }

        private void HandleCloseBracket()
        {
            if (_stack.Count > 0)
            {
                _stack.Pop();
            }

            _expectKey = false;
        }

        private void HandleComma()
        {
            // After a comma inside an object, the next token is a key.
            _expectKey = _stack.Count > 0 && !_stack.Peek().isArray;
        }

        private void HandleColon()
        {
            // After a colon the next token is a value, not a key.
            _expectKey = false;
        }

        private void HandleString(TextReader reader)
        {
            var value = ReadString(reader);

            var inCollectingContainer = _stack.Count > 0
                && !_stack.Peek().isArray
                && _stack.Peek().collectKeys;

            if (_expectKey)
            {
                // This string is a key. If we are inside a runtime/native
                // collection object, every key is a file path the framework
                // installed in the same directory -- record it.
                if (inCollectingContainer)
                {
                    _paths.Add(value);
                }
                else if (value is "runtime" or "native")
                {
                    // Outside a collecting object, "runtime"/"native" names
                    // the next object to collect from. Mark it pending.
                    _pendingCollect = true;
                }

                _expectKey = false;
            }
        }

        private static void SkipLiteral(TextReader reader)
        {
            // Numbers, true/false/null. Read until we hit a JSON delimiter or end.
            int next;
            while ((next = reader.Peek()) != -1)
            {
                var c = (char)next;
                if (IsWhitespace(c) || c is ',' or ']' or '}')
                {
                    break;
                }

                reader.Read();
            }
        }

        private static bool IsWhitespace(char c)
            => c is ' ' or '\t' or '\n' or '\r';

        private static string ReadString(TextReader reader)
        {
            var builder = new System.Text.StringBuilder();
            int next;
            while ((next = reader.Read()) != -1)
            {
                var c = (char)next;
                if (c == '\\')
                {
                    var escaped = reader.Read();
                    if (escaped == -1)
                    {
                        break;
                    }

                    switch ((char)escaped)
                    {
                        case '"': builder.Append('"'); break;
                        case '\\': builder.Append('\\'); break;
                        case '/': builder.Append('/'); break;
                        case 'b': builder.Append('\b'); break;
                        case 'f': builder.Append('\f'); break;
                        case 'n': builder.Append('\n'); break;
                        case 'r': builder.Append('\r'); break;
                        case 't': builder.Append('\t'); break;
                        case 'u':
                            var hex = new char[4];
                            var read = reader.Read(hex, 0, 4);
                            if (read == 4
                                && ushort.TryParse(new string(hex), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out var code))
                            {
                                builder.Append((char)code);
                            }
                            break;
                        default: builder.Append((char)escaped); break;
                    }
                }
                else if (c == '"')
                {
                    return builder.ToString();
                }
                else
                {
                    builder.Append(c);
                }
            }

            return builder.ToString();
        }

        private readonly struct Container
        {
            public readonly bool isArray;
            public readonly bool collectKeys;

            public Container(bool isArray, bool collectKeys)
            {
                this.isArray = isArray;
                this.collectKeys = collectKeys;
            }
        }
    }
}

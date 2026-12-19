using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using OpenModulePlatform.Installation;
using FILETIME = System.Runtime.InteropServices.ComTypes.FILETIME;

namespace OpenModulePlatform.Bootstrapper;

// One sequential refresh or runner check owns each instance.
internal sealed class ScopedHashCache
{
    internal readonly record struct Identity(long Length, long WriteTicks, long ChangeTime, uint Volume, ulong Index);
    private sealed record Entry(Identity Key, string Sha256);
    private sealed record Document(int SchemaVersion, Dictionary<string, Entry> Entries, string Checksum);

    private readonly string? _path;
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly HashSet<string> _touched = new(StringComparer.Ordinal);
    internal int Hits { get; private set; }
    internal int Misses { get; private set; }
    internal int Unusable { get; private set; }
    internal string Summary => $"> [source-hashes] hits={Hits} misses={Misses} unusable={Unusable}";

    // Runner checks are synchronous. Concurrent checks must never share their memo.
    [ThreadStatic] private static ScopedHashCache? _checkMemo;
    private ScopedHashCache() { }
    internal static ScopedHashCache CheckMemo => _checkMemo ??= new ScopedHashCache();
    internal static void ClearCheckMemo() => _checkMemo = null;

    internal ScopedHashCache(string payloadRoot, bool releaseSigning)
    {
        if (releaseSigning)
            return;

        try
        {
            var data = new DirectoryInfo(Path.Combine(payloadRoot, "data"));
            var path = Path.Combine(data.FullName, "scoped-source-hashes.json");
            for (var dir = data; dir != null; dir = dir.Parent)
            {
                if (Path.Exists(Path.Combine(dir.FullName, ".git")))
                {
                    if (!IsIgnored(dir.FullName, path))
                        return;
                    break;
                }
            }

            _path = path;
            if (!File.Exists(_path))
                return;

            var doc = JsonSerializer.Deserialize<Document>(File.ReadAllBytes(_path));
            if (doc is not { SchemaVersion: 1, Entries: not null }
                || doc.Checksum != Checksum(doc.Entries)
                || doc.Entries.Any(pair => !Path.IsPathFullyQualified(pair.Key)
                    || pair.Value?.Sha256 is not { Length: 64 } hash || !hash.All(Uri.IsHexDigit)))
            {
                Unusable++;
                return;
            }
            _entries = doc.Entries;
        }
        catch (Exception ex) when (IsCacheError(ex))
        {
            Unusable++;
        }
    }

    private static bool IsIgnored(string root, string path)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = root,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            ArgumentList = { "check-ignore", "-q", "--", Path.GetRelativePath(root, path) }
        };
        // A hook can pass the calling repository's index and work tree to child processes.
        foreach (var name in new[] { "GIT_DIR", "GIT_WORK_TREE", "GIT_INDEX_FILE", "GIT_COMMON_DIR" })
            start.Environment.Remove(name);
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        try
        {
            using var git = Process.Start(start);
            if (git == null)
                return false;
            if (git.WaitForExit(2000))
                return git.ExitCode == 0;
            git.Kill();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException)
        {
            // Missing Git or an inconclusive check disables persistence.
        }
        return false;
    }

    // Detect accidental corruption even when the file is still valid JSON.
    private static string Checksum(Dictionary<string, Entry> entries)
        => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(entries)));

    private static bool IsCacheError(Exception ex)
        => ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException;

    internal void Save()
    {
        if (_path == null)
            return;
        try
        {
            var live = _entries.Where(p => _touched.Contains(p.Key) && File.Exists(p.Key))
                .ToDictionary(StringComparer.Ordinal);
            AtomicJsonFile.Write(_path, JsonSerializer.Serialize(new Document(1, live, Checksum(live))));
        }
        catch (Exception ex) when (IsCacheError(ex))
        {
            Unusable++;
        }
    }

    internal static string ContentStamp(string file, ScopedHashCache? cache)
    {
        cache ??= CheckMemo;
        var path = Path.GetFullPath(file);
        using var stream = File.OpenRead(path);
        var length = stream.Length;
        var hash = cache.GetHash(path, stream, length);
        return FormattableString.Invariant($"{length}\t{hash}");
    }

    private static string Hash(Stream stream) => Convert.ToHexStringLower(SHA256.HashData(stream));

    private string GetHash(string path, FileStream stream, long length)
    {
        var identity = ReadIdentity(stream.SafeFileHandle, length);
        // Only a memory-only run may use the original length/write-time memo.
        if (identity == null && _path == null)
            identity = new Identity(length, File.GetLastWriteTimeUtc(stream.SafeFileHandle).Ticks, 0, 0, 0);
        if (identity is not { } key)
        {
            Unusable++;
            Misses++;
            _entries.Remove(path);
            return Hash(stream);
        }

        if (_path != null)
            _touched.Add(path);
        if (_entries.TryGetValue(path, out var entry) && entry.Key == key)
        {
            Hits++;
            return entry.Sha256;
        }

        Misses++;
        var hash = Hash(stream);
        _entries[path] = new Entry(key, hash);
        return hash;
    }

    // File.OpenRead denies writing and replacement while we identify and hash the same handle.
    private static Identity? ReadIdentity(SafeFileHandle handle, long length)
    {
        if (!OperatingSystem.IsWindows()
            || !GetFileInformationByHandle(handle, out var info)
            || !GetFileInformationByHandleEx(handle, 0 /* FileBasicInfo */, out var basic, Marshal.SizeOf<BasicInfo>())
            || basic.ChangeTime <= 0 || basic.LastWriteTime <= 0
            || basic.LastWriteTime > DateTime.MaxValue.Ticks - DateTime.FromFileTimeUtc(0).Ticks
            || (info.IndexHigh == 0 && info.IndexLow == 0))
            return null;

        var fs = new char[32];
        if (!GetVolumeInformationByHandleW(handle, IntPtr.Zero, 0, out _, out _, out _, fs, fs.Length)
            || !fs.AsSpan(0, 5).SequenceEqual("NTFS\0"))
            return null;

        return new Identity(length, DateTime.FromFileTimeUtc(basic.LastWriteTime).Ticks,
            basic.ChangeTime, info.Volume, ((ulong)info.IndexHigh << 32) | info.IndexLow);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicInfo
    {
        public long CreationTime, LastAccessTime, LastWriteTime, ChangeTime;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HandleInfo
    {
        public uint Attributes;
        public FILETIME Creation, Access, Write;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out HandleInfo info);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int kind, out BasicInfo info, int size);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern bool GetVolumeInformationByHandleW(SafeFileHandle file, IntPtr name, int capacity,
        out uint serial, out uint maxComponent, out uint flags, [Out] char[] fileSystem, int length);
}

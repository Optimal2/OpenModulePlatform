using System.Security.Cryptography;
using System.Text.Json;

namespace OpenModulePlatform.Bootstrapper;

internal static class NpmRestore
{
    internal const string StampName = ".omp-npm-ci.json";
    private sealed record Inputs(string Lock, string Package, string Node, string Npm);
    private sealed record Stamp(Inputs Inputs, string HiddenLock);

    internal static void Ensure(string directory, Func<(string Node, string Npm)> versions,
        Action install, Action<string> log)
    {
        var modules = Path.Join(directory, "node_modules");
        var path = Path.Join(modules, StampName);
        var hidden = Path.Join(modules, ".package-lock.json");
        Inputs? inputs = null;
        string reason;
        try
        {
            var (node, npm) = versions();
            if (string.IsNullOrWhiteSpace(node) || string.IsNullOrWhiteSpace(npm))
                throw new InvalidOperationException("Missing tool version.");
            inputs = ReadInputs(directory, node, npm);
            if (!Directory.Exists(modules))
                reason = "missing node_modules";
            else if (!File.Exists(path))
                reason = "missing restore stamp";
            else if (!File.Exists(hidden))
                reason = "missing npm hidden lockfile";
            else
            {
                var stamp = JsonSerializer.Deserialize<Stamp>(File.ReadAllText(path));
                if (stamp == new Stamp(inputs, Hash(hidden)))
                {
                    log("skipping npm ci (manifests, tool versions and hidden lockfile match).");
                    return;
                }
                reason = "restore inputs or hidden lockfile changed";
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
            or InvalidOperationException or System.ComponentModel.Win32Exception or TimeoutException)
        {
            reason = $"cannot verify restore inputs or stamp ({ex.GetType().Name})";
        }

        log($"running npm ci ({reason}).");
        // Fail closed if an existing stamp cannot be invalidated.
        try { File.Delete(path); }
        catch (DirectoryNotFoundException) { }
        install();

        if (inputs is null)
            return;
        try
        {
            // Lifecycle scripts can modify the manifests during installation.
            if (ReadInputs(directory, inputs.Node, inputs.Npm) == inputs)
            {
                var stamp = new Stamp(inputs, Hash(hidden));
                using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                JsonSerializer.Serialize(output, stamp);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log($"npm restore stamp unavailable ({ex.GetType().Name}).");
        }
    }

    private static Inputs ReadInputs(string directory, string node, string npm) =>
        new(Hash(Path.Join(directory, "package-lock.json")), Hash(Path.Join(directory, "package.json")), node, npm);

    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }
}

namespace OpenModulePlatform.HostAgent.Runtime.Services;

public interface IRuntimeDirectoryProbe
{
    string? GetMissingDirectory();
}

public sealed class RuntimeDirectoryProbe : IRuntimeDirectoryProbe
{
    private readonly string _coreLibraryPath;
    private readonly string? _runtimeDirectory;

    public RuntimeDirectoryProbe() : this(typeof(object).Assembly.Location)
    {
    }

    internal RuntimeDirectoryProbe(string coreLibraryPath)
    {
        _coreLibraryPath = coreLibraryPath;
        _runtimeDirectory = Path.GetDirectoryName(coreLibraryPath);
    }

    public string? GetMissingDirectory()
    {
        // A bundled core library may have no on-disk assembly location to check.
        if (string.IsNullOrEmpty(_runtimeDirectory))
        {
            return null;
        }

        return Directory.Exists(_runtimeDirectory) && File.Exists(_coreLibraryPath)
            ? null
            : _runtimeDirectory;
    }
}

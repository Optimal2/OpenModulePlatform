namespace OpenModulePlatform.TestSupport;

/// <summary>
/// A test of behavior that exists only on Windows: services, IIS, named pipe owners, Win32
/// calls or Windows' reading of a rooted path as relative. Local CI may run the test projects
/// on Linux, where the test is reported as skipped.
/// </summary>
public sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute()
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip = "The tested behavior exists only on Windows.";
        }
    }
}

/// <inheritdoc cref="WindowsFactAttribute"/>
public sealed class WindowsTheoryAttribute : TheoryAttribute
{
    public WindowsTheoryAttribute()
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip = "The tested behavior exists only on Windows.";
        }
    }
}

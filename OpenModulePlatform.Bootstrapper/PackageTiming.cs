using System.Diagnostics;

namespace OpenModulePlatform.Bootstrapper;

// Keep nested measurements on the current invocation, including across awaits.
internal sealed class PackageTiming : IDisposable
{
    private static readonly AsyncLocal<Action<string>?> Current = new();
    private readonly Action<string>? _previous;
    private readonly Action<string>? _report;
    private readonly string _step;
    private readonly long _start;

    internal PackageTiming(string step, Action<string>? report = null)
    {
        _previous = Current.Value;
        _report = report ?? _previous;
        _step = step;
        _report?.Invoke($"> [timing] {DateTime.UtcNow:O} start {step}");
        if (report != null)
            Current.Value = report;
        _start = Stopwatch.GetTimestamp();
    }

    public void Dispose()
    {
        var elapsed = Stopwatch.GetElapsedTime(_start);
        if (_report != _previous)
            Current.Value = _previous;
        _report?.Invoke(FormattableString.Invariant(
            $"> [timing] {DateTime.UtcNow:O} end {_step} {elapsed.TotalSeconds:F3}s"));
    }

    internal static T Measure<T>(string step, Func<T> action)
    {
        using var timing = new PackageTiming(step);
        return action();
    }

    internal static async Task<T> MeasureAsync<T>(string step, Func<Task<T>> action)
    {
        using var timing = new PackageTiming(step);
        return await action();
    }
}

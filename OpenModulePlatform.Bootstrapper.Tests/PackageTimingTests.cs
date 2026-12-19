namespace OpenModulePlatform.Bootstrapper.Tests;

public class PackageTimingTests
{
    [Fact]
    public async Task NestedStepsCloseOnFailureAndRestoreTheCaller()
    {
        var lines = new List<string>();
        using (new PackageTiming("verb", lines.Add))
        {
            await Assert.ThrowsAsync<IOException>(() =>
                PackageTiming.MeasureAsync<int>("refresh", async () =>
                {
                    await Task.Yield();
                    using var build = new PackageTiming("build");
                    throw new IOException();
                }));
            Assert.Equal(42, PackageTiming.Measure("gate", () => 42));
        }

        using var outside = new PackageTiming("outside");
        string[] expected = ["start verb", "start refresh", "start build", "end build",
            "end refresh", "start gate", "end gate", "end verb"];
        Assert.Equal(expected.Length, lines.Count);
        for (var i = 0; i < expected.Length; i++)
        {
            var duration = expected[i].StartsWith("end", StringComparison.Ordinal) ? @" \d+\.\d{3}s" : "";
            Assert.Matches(@"^> \[timing\] \S+Z " + expected[i] + duration + "$", lines[i]);
        }
    }
}

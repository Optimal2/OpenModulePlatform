using Microsoft.Playwright;
using OpenModulePlatform.TestSupport.Ui;

namespace OpenModulePlatform.UiTests;

// Database-free browser coverage for typing over a filled part of the shared date field.
[Trait("Category", "Ui")]
public sealed class DateTimeSegmentEntryTests(PlaywrightSessionFixture playwright)
    : IClassFixture<PlaywrightSessionFixture>
{
    [SkippableFact]
    public async Task One_digit_typed_over_a_filled_day_is_that_day()
    {
        var page = await NewPageAsync("""<input id="field" data-omp-datetime="date" name="at" value="2026-05-08">""");
        await using var context = page.Context;

        await SelectSegmentAsync(page, "#field", 2);
        await page.Keyboard.PressAsync("2");
        await page.Keyboard.PressAsync("Tab");
        await SettleAsync(page);

        Assert.Equal("2026-05-02", await ValueAsync(page, "at"));
    }

    [SkippableFact]
    public async Task Typing_again_after_the_last_part_is_complete_starts_it_over()
    {
        var page = await NewPageAsync("""<input id="field" data-omp-datetime="date" name="at" value="2026-05-08">""");
        await using var context = page.Context;

        await SelectSegmentAsync(page, "#field", 2);
        await page.Keyboard.PressAsync("2");
        await page.Keyboard.PressAsync("8");
        Assert.Equal("2026-05-28", await ValueAsync(page, "at"));

        await page.Keyboard.PressAsync("1");
        await page.Keyboard.PressAsync("5");

        Assert.Equal("2026-05-15", await ValueAsync(page, "at"));
    }

    [SkippableFact]
    public async Task Changing_the_hour_never_commits_a_mix_of_old_and_new_digits()
    {
        var page = await NewPageAsync("""<input id="field" data-omp-datetime="datetime" name="at" value="2026-05-08T19:00">""");
        await using var context = page.Context;
        await page.EvaluateAsync(
            "() => { window.changes = []; document.addEventListener('change', event => window.changes.push(event.target.value)); }");

        await SelectSegmentAsync(page, "#field", 3);
        await page.Keyboard.PressAsync("2");
        Assert.Equal("2026-05-08T19:00", await ValueAsync(page, "at"));

        await page.Keyboard.PressAsync("0");

        Assert.Equal("2026-05-08T20:00", await ValueAsync(page, "at"));
        Assert.Equal("2026-05-08T20:00", Assert.Single(await page.EvaluateAsync<string[]>("() => window.changes")));
    }

    [SkippableFact]
    public async Task An_impossible_time_is_never_a_value()
    {
        var page = await NewPageAsync("""<input id="field" data-omp-datetime="datetime" name="at" value="2026-05-08T19:00">""");
        await using var context = page.Context;

        await page.EvaluateAsync(
            """
            () => {
                const input = document.getElementById("field");
                input.value = "2026-05-08 29:00";
                input.dispatchEvent(new Event("omp-datetime-restore"));
            }
            """);

        Assert.Equal("", await ValueAsync(page, "at"));
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Period_popup_applies_the_single_digit_day(bool withEnter)
    {
        var page = await NewPageAsync(
            """
            <span id="range" data-omp-daterange data-range-name="range" data-from-name="from" data-to-name="to">
                <input type="hidden" name="range" value="custom">
                <input type="hidden" name="from" value="2026-09-20">
                <input type="hidden" name="to" value="2026-09-21">
            </span>
            """);
        await using var context = page.Context;

        await page.Locator("#range .omp-daterange__field").ClickAsync();
        await SelectSegmentAsync(page, "#range .omp-daterange-panel__row .omp-datetime__input >> nth=0", 2);
        await page.Keyboard.PressAsync("1");
        if (withEnter)
        {
            await page.Keyboard.PressAsync("Enter");
        }
        else
        {
            await page.Locator("#range .omp-daterange-panel__apply").ClickAsync();
        }

        Assert.Equal("2026-09-01", await page.Locator("#range > input[name='from']").InputValueAsync());
        Assert.Equal("2026-09-21", await page.Locator("#range > input[name='to']").InputValueAsync());
    }

    private static async Task SelectSegmentAsync(IPage page, string selector, int index)
    {
        // Focus starts at the first part; each arrow key moves one part to the right.
        await page.Locator(selector).FocusAsync();
        for (var step = 0; step < index; step++)
        {
            await page.Keyboard.PressAsync("ArrowRight");
        }
    }

    // The field commits on a zero-delay timer after it loses focus.
    private static Task SettleAsync(IPage page)
        => page.EvaluateAsync("() => new Promise(resolve => setTimeout(resolve, 20))");

    private static Task<string> ValueAsync(IPage page, string name)
        => page.Locator($"input[type='hidden'][name='{name}']").InputValueAsync();

    private async Task<IPage> NewPageAsync(string body)
    {
        Skip.IfNot(playwright.Available, playwright.UnavailableReason);
        var context = await playwright.Browser!.NewContextAsync();
        var page = await context.NewPageAsync();
        await page.SetContentAsync(
            $"""
            <!doctype html>
            <html lang="en-GB">
            <head><meta name="omp-calendar-time-zone" content="Europe/Stockholm"></head>
            <body>{body}<button type="button">after</button></body>
            </html>
            """);
        await page.AddScriptTagAsync(new PageAddScriptTagOptions
        {
            Content = await File.ReadAllTextAsync(Path.Join(
                UiTestPaths.FindRepoRoot("OpenModulePlatform.slnx"),
                "OpenModulePlatform.Web.Shared", "wwwroot", "js", "omp-datetime.js"))
        });
        return page;
    }
}

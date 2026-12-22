using Microsoft.Playwright;
using OpenModulePlatform.TestSupport.Ui;

namespace OpenModulePlatform.UiTests;

// Database-free browser coverage for the shared range picker's opt-in To/Today action.
[Trait("Category", "Ui")]
public sealed class RangePickerToTodayTests(PlaywrightSessionFixture playwright)
    : IClassFixture<PlaywrightSessionFixture>
{
    private const string Today = "2026-09-25";

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Opt_in_to_today_click_changes_only_to_date(bool minutePrecision)
    {
        var from = minutePrecision ? "2026-09-20T08:15" : "2026-09-20";
        var initialTo = minutePrecision ? "2026-09-21T23:59" : "2026-09-21";
        var expectedTo = minutePrecision ? Today + "T23:59" : Today;
        var fixture = await NewPickerPageAsync(minutePrecision: minutePrecision, from: from, to: initialTo);
        await using var context = fixture.Context;
        var page = fixture.Page;

        await OpenPanelAsync(page);
        var control = ToToday(page);
        Assert.Equal("button", await control.GetAttributeAsync("type"));
        Assert.Equal("I dag", await control.InnerTextAsync());
        Assert.Equal("Sätt slutdatum till i dag", await control.GetAttributeAsync("aria-label"));

        await control.ClickAsync();

        Assert.Equal(from, await DraftValueAsync(page, 0));
        Assert.Equal(expectedTo, await DraftValueAsync(page, 1));
        Assert.Equal(from, await HostValueAsync(page, "from"));
        Assert.Equal(initialTo, await HostValueAsync(page, "to"));

        await ApplyAsync(page);

        Assert.Equal(from, await HostValueAsync(page, "from"));
        Assert.Equal(expectedTo, await HostValueAsync(page, "to"));
        Assert.Equal("custom", await HostValueAsync(page, "range"));
    }

    [SkippableFact]
    public async Task To_today_uses_existing_reversed_range_swap_on_apply()
    {
        var fixture = await NewPickerPageAsync(from: "2026-09-30", to: "2026-09-20");
        await using var context = fixture.Context;
        var page = fixture.Page;

        await OpenPanelAsync(page);
        await ToToday(page).ClickAsync();
        Assert.Equal(0, await page.Locator("#range .omp-datetime__input--invalid").CountAsync());
        await ApplyAsync(page);

        Assert.Equal(Today, await HostValueAsync(page, "from"));
        Assert.Equal("2026-09-30", await HostValueAsync(page, "to"));
        Assert.Equal("custom", await HostValueAsync(page, "range"));
    }

    [SkippableFact]
    public async Task Without_opt_in_control_is_absent_and_existing_today_preset_sets_both_dates()
    {
        var fixture = await NewPickerPageAsync(optIn: false, language: "en-GB");
        await using var context = fixture.Context;
        var page = fixture.Page;

        await OpenPanelAsync(page);
        Assert.Equal(0, await ToToday(page).CountAsync());
        var todayPreset = page.Locator("#range .omp-daterange-panel__preset--today");
        Assert.Equal("Today", await todayPreset.InnerTextAsync());
        await todayPreset.ClickAsync();

        Assert.Equal(Today, await DraftValueAsync(page, 0));
        Assert.Equal(Today, await DraftValueAsync(page, 1));
        await ApplyAsync(page);

        Assert.Equal(Today, await HostValueAsync(page, "from"));
        Assert.Equal(Today, await HostValueAsync(page, "to"));
    }

    [SkippableTheory]
    [InlineData("Enter")]
    [InlineData("Space")]
    public async Task To_today_is_reachable_with_tab_and_activates_with_keyboard(string key)
    {
        var fixture = await NewPickerPageAsync();
        await using var context = fixture.Context;
        var page = fixture.Page;

        var trigger = page.Locator("#range .omp-daterange__field");
        await trigger.FocusAsync();
        await page.Keyboard.PressAsync("Enter");
        var control = ToToday(page);
        await page.GetByLabel("Till", new PageGetByLabelOptions { Exact = true }).FocusAsync();

        // To input -> quick-clear -> later day -> earlier day -> To/Today.
        for (var tab = 0; tab < 4; tab++)
        {
            await page.Keyboard.PressAsync("Tab");
        }

        Assert.True(await control.EvaluateAsync<bool>("element => element === document.activeElement"));
        var focusStyle = await control.EvaluateAsync<string[]>(
            "element => { const style = getComputedStyle(element); return [style.outlineStyle, style.outlineWidth]; }");
        Assert.NotEqual("none", focusStyle[0]);
        Assert.NotEqual("0px", focusStyle[1]);

        await page.Keyboard.PressAsync(key);

        Assert.Equal("2026-09-20", await DraftValueAsync(page, 0));
        Assert.Equal(Today, await DraftValueAsync(page, 1));
    }

    [SkippableFact]
    public async Task To_today_respects_the_panel_min_and_max_limits()
    {
        var fixture = await NewPickerPageAsync(extraAttributes: "data-min=\"today+1\" data-max=\"today+2\"");
        await using var context = fixture.Context;
        var page = fixture.Page;

        await OpenPanelAsync(page);
        await ToToday(page).ClickAsync();

        Assert.Equal("2026-09-20", await DraftValueAsync(page, 0));
        Assert.Equal("2026-09-26", await DraftValueAsync(page, 1));
    }

    private static ILocator ToToday(IPage page) => page.Locator("#range .omp-daterange-panel__to-today");

    private static async Task OpenPanelAsync(IPage page)
        => await page.Locator("#range .omp-daterange__field").ClickAsync();

    private static async Task ApplyAsync(IPage page)
        => await page.Locator("#range .omp-daterange-panel__apply").ClickAsync();

    private static async Task<string> DraftValueAsync(IPage page, int row)
        => await page.Locator("#range .omp-daterange-panel__row").Nth(row)
            .Locator("input[type='hidden']").InputValueAsync();

    private static async Task<string> HostValueAsync(IPage page, string name)
        => await page.Locator($"#range > input[name='{name}']").InputValueAsync();

    private async Task<(IBrowserContext Context, IPage Page)> NewPickerPageAsync(
        bool optIn = true,
        bool minutePrecision = false,
        string language = "sv-SE",
        string from = "2026-09-20",
        string to = "2026-09-21",
        string extraAttributes = "")
    {
        Skip.IfNot(playwright.Available, playwright.UnavailableReason);
        var context = await playwright.Browser!.NewContextAsync();
        var page = await context.NewPageAsync();
        var optInAttribute = optIn ? "data-to-today=\"true\"" : "";
        var precisionAttribute = minutePrecision ? "data-precision=\"minute\"" : "";
        await page.SetContentAsync(
            $$"""
            <!doctype html>
            <html lang="{{language}}">
            <head><meta name="omp-calendar-time-zone" content="Europe/Stockholm"></head>
            <body>
                <span id="range" data-omp-daterange data-range-name="range"
                      data-from-name="from" data-to-name="to" data-from-text="Från" data-to-text="Till"
                      {{optInAttribute}} {{precisionAttribute}} {{extraAttributes}}>
                    <input type="hidden" name="range" value="custom">
                    <input type="hidden" name="from" value="{{from}}">
                    <input type="hidden" name="to" value="{{to}}">
                </span>
            </body>
            </html>
            """);
        await page.AddStyleTagAsync(new PageAddStyleTagOptions
        {
            Content = await File.ReadAllTextAsync(AssetPath("css", "omp-datetime.css"))
        });
        await page.EvaluateAsync(
            """
            () => {
                const RealDate = Date;
                const fixed = new RealDate("2026-09-24T22:30:00Z").getTime();
                window.Date = class extends RealDate {
                    constructor(...args) { super(...(args.length === 0 ? [fixed] : args)); }
                    static now() { return fixed; }
                };
            }
            """);
        await page.AddScriptTagAsync(new PageAddScriptTagOptions
        {
            Content = await File.ReadAllTextAsync(AssetPath("js", "omp-datetime.js"))
        });
        return (context, page);
    }

    private static string AssetPath(string folder, string file)
        => Path.Join(
            UiTestPaths.FindRepoRoot("OpenModulePlatform.slnx"),
            "OpenModulePlatform.Web.Shared", "wwwroot", folder, file);
}

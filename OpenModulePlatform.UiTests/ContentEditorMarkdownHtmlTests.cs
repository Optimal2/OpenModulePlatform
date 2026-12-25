namespace OpenModulePlatform.UiTests;

/// <summary>
/// Markdown pages with raw HTML: the visual editor drops what it does not
/// know, so such a page is edited in the source tab.
/// </summary>
public sealed partial class ContentEditorRoundTripTests
{
    private const string MarkdownWithHtmlBody =
        "# Title\n\n<style>.note { color: #123456; }</style>\n\n<div class=\"note\">Hello</div>\n\nSome text.";

    [Fact]
    public async Task Markdown_page_with_raw_html_opens_in_source_with_warning()
    {
        PageState? state = null;
        var result = await SubmitAsync(MarkdownWithHtmlBody, "markdown", async page =>
        {
            state = await ReadStateAsync(page);
        });

        Assert.Empty(result.PageErrors);
        Assert.Equal("source", state!.ActiveTab);
        Assert.True(state.WarningVisible);
        Assert.NotNull(result.PostedBody);
        Assert.Equal(MarkdownWithHtmlBody, NormalizeLineEndings(result.PostedBody!));
    }

    [Fact]
    public async Task Markdown_source_edited_to_raw_html_keeps_the_source_tab()
    {
        PageState? state = null;
        var result = await SubmitAsync(MarkdownBody, "markdown", async page =>
        {
            await page.ClickAsync("[data-editor-mode=\"source\"]");
            await page.FillAsync("#Input_Body", MarkdownWithHtmlBody);
            await page.ClickAsync("[data-editor-mode=\"visual\"]");
            state = await ReadStateAsync(page);
        });

        Assert.Empty(result.PageErrors);
        Assert.Equal("source", state!.ActiveTab);
        Assert.True(state.WarningVisible);
        Assert.NotNull(result.PostedBody);
        Assert.Equal(MarkdownWithHtmlBody, NormalizeLineEndings(result.PostedBody!));
    }

    [Fact]
    public async Task Markdown_autolink_is_not_raw_html_and_keeps_the_visual_tab()
    {
        const string body = "See <https://example.test/guide> and 1 < 2.";
        PageState? state = null;
        var result = await SubmitAsync(body, "markdown", async page =>
        {
            state = await ReadStateAsync(page);
        });

        Assert.Empty(result.PageErrors);
        Assert.Equal("visual", state!.ActiveTab);
        Assert.False(state.WarningVisible);
        Assert.NotNull(result.PostedBody);
        Assert.Equal(body, NormalizeLineEndings(result.PostedBody!));
    }
}

using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.FileProviders;
using OpenModulePlatform.Web.ContentWebAppModule.Models;
using OpenModulePlatform.Web.ContentWebAppModule.Options;
using OpenModulePlatform.Web.ContentWebAppModule.Services;

namespace OpenModulePlatform.Portal.Tests;

/// <summary>
/// Pins which server reports a content page refers to, so a save can be checked
/// against what the editor may read before the page is rendered.
/// </summary>
public sealed class ContentRendererReportKeysTests : IDisposable
{
    private readonly string _contentRoot = Directory.CreateTempSubdirectory("omp-content-report-keys-").FullName;

    public void Dispose() => Directory.Delete(_contentRoot, recursive: true);

    [Theory]
    [InlineData(ContentTypes.Markdown)]
    [InlineData(ContentTypes.Html)]
    public async Task Body_YieldsEveryShortcodeSpellingOnce(string contentType)
    {
        const string body = """
            [DB_JSON="first"] [db\_json = 'second'] [DB_JSON_SCRIPT="third" variable="rows"] [DB_JSON="FIRST"]
            """;

        var keys = await CreateRenderer().GetReferencedReportKeysAsync(body, contentType, contentKey: null, CancellationToken.None);

        Assert.Equal(["first", "second", "third"], keys.Order(StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public async Task ServerReportPage_YieldsItsOwnKey()
    {
        var keys = await CreateRenderer().GetReferencedReportKeysAsync(
            string.Empty, ContentTypes.ServerReport, " sales ", CancellationToken.None);

        Assert.Equal("sales", Assert.Single(keys));
    }

    [Fact]
    public async Task HtmlFilePage_YieldsTheShortcodesInTheFile()
    {
        var directory = Directory.CreateDirectory(Path.Join(_contentRoot, "ContentPages")).FullName;
        await File.WriteAllTextAsync(Path.Join(directory, "overview.html"), "<p>[DB_JSON=\"stock\"]</p>");

        var keys = await CreateRenderer().GetReferencedReportKeysAsync(
            string.Empty, ContentTypes.HtmlFile, "overview", CancellationToken.None);

        Assert.Equal("stock", Assert.Single(keys));
    }

    [Fact]
    public async Task MissingHtmlFile_YieldsNothing()
    {
        var keys = await CreateRenderer().GetReferencedReportKeysAsync(
            string.Empty, ContentTypes.HtmlFile, "missing", CancellationToken.None);

        Assert.Empty(keys);
    }

    // Finding the keys runs no report and shows no text, so neither service is used.
    private ContentRenderer CreateRenderer()
        => new(
            new HtmlContentFileLoader(
                new TestEnvironment(_contentRoot),
                Microsoft.Extensions.Options.Options.Create(new ContentWebAppModuleOptions())),
            serverReportRenderer: null!,
            localizer: null!);

    private sealed class TestEnvironment(string contentRootPath) : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "Tests";

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();

        public string ContentRootPath { get; set; } = contentRootPath;

        public string EnvironmentName { get; set; } = "Tests";

        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();

        public string WebRootPath { get; set; } = contentRootPath;
    }
}

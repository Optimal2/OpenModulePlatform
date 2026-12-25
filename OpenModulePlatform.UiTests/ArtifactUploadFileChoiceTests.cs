using Microsoft.Playwright;
using OpenModulePlatform.TestSupport.Ui;

namespace OpenModulePlatform.UiTests;

// Database-free browser coverage for the metadata the upload page reads from the file name.
[Trait("Category", "Ui")]
public sealed class ArtifactUploadFileChoiceTests(PlaywrightSessionFixture playwright)
    : IClassFixture<PlaywrightSessionFixture>
{
    [SkippableFact]
    public async Task Choosing_another_file_replaces_the_first_files_metadata()
    {
        var fixture = await NewUploadPageAsync();
        await using var context = fixture.Context;
        var page = fixture.Page;

        await ChooseAsync(page, "alpha__alpha_web__web-app__alpha-web__1.0.0.zip");
        await AssertFieldsAsync(page, "1", "web-app", "alpha-web", "1.0.0", "alpha/web/1.0.0");

        await ChooseAsync(page, "beta__beta_service__service-app__beta-service__1.0.1.zip");
        await AssertFieldsAsync(page, "2", "service-app", "beta-service", "1.0.1", "beta/service/1.0.1");
    }

    [SkippableFact]
    public async Task Choosing_another_file_keeps_the_users_own_edit()
    {
        var fixture = await NewUploadPageAsync();
        await using var context = fixture.Context;
        var page = fixture.Page;

        await ChooseAsync(page, "alpha__alpha_web__web-app__alpha-web__1.0.0.zip");
        await page.Locator("#Input_TargetName").FillAsync("custom-target");
        await ChooseAsync(page, "alpha__alpha_web__web-app__alpha-web__1.0.1.zip");

        Assert.Equal("custom-target", await ValueAsync(page, "TargetName"));
        Assert.Equal("1.0.1", await ValueAsync(page, "Version"));
    }

    [SkippableFact]
    public async Task Choosing_a_file_after_a_rejected_upload_keeps_only_the_users_own_edit()
    {
        var fixture = await NewUploadPageAsync();
        await using var context = fixture.Context;
        var page = fixture.Page;

        await ChooseAsync(page, "alpha__alpha_web__web-app__alpha-web__1.0.0.zip");
        await page.Locator("#Input_TargetName").FillAsync("custom-target");
        await page.Locator("button").ClickAsync();
        await page.Locator("#rejected").WaitForAsync();
        Assert.Equal("1.0.0", await ValueAsync(page, "Version"));

        await ChooseAsync(page, "alpha__alpha_web__web-app__alpha-web__1.0.1.zip");

        Assert.Equal("custom-target", await ValueAsync(page, "TargetName"));
        Assert.Equal("1.0.1", await ValueAsync(page, "Version"));

        await ChooseAsync(page, "other.zip");

        await AssertFieldsAsync(page, "", "", "custom-target", "", "");
    }

    [SkippableFact]
    public async Task Choosing_a_file_without_metadata_clears_the_first_files_values()
    {
        var fixture = await NewUploadPageAsync();
        await using var context = fixture.Context;
        var page = fixture.Page;

        await ChooseAsync(page, "alpha__alpha_web__web-app__alpha-web__1.0.0.zip");
        await ChooseAsync(page, "other.zip");

        await AssertFieldsAsync(page, "", "", "", "", "");
    }

    private static async Task ChooseAsync(IPage page, string fileName)
        => await page.Locator("#Input_ZipFile").SetInputFilesAsync(new FilePayload
        {
            Name = fileName,
            MimeType = "application/zip",
            Buffer = [0x50, 0x4B]
        });

    private static async Task<string> ValueAsync(IPage page, string field)
        => await page.Locator($"#Input_{field}").InputValueAsync();

    private static async Task AssertFieldsAsync(
        IPage page, string appId, string packageType, string targetName, string version, string relativePath)
    {
        Assert.Equal(appId, await ValueAsync(page, "AppId"));
        Assert.Equal(packageType, await ValueAsync(page, "PackageType"));
        Assert.Equal(targetName, await ValueAsync(page, "TargetName"));
        Assert.Equal(version, await ValueAsync(page, "Version"));
        Assert.Equal(relativePath, await ValueAsync(page, "RelativePath"));
    }

    // Requests are answered here, so the page has an origin (and session storage) without a server.
    private async Task<(IBrowserContext Context, IPage Page)> NewUploadPageAsync()
    {
        Skip.IfNot(playwright.Available, playwright.UnavailableReason);
        var script = await File.ReadAllTextAsync(Path.Join(
            UiTestPaths.FindRepoRoot("OpenModulePlatform.slnx"),
            "OpenModulePlatform.Portal", "wwwroot", "js", "admin-artifact-upload.js"));
        var context = await playwright.Browser!.NewContextAsync();
        var page = await context.NewPageAsync();
        await page.RouteAsync("**/*", async route =>
        {
            await route.FulfillAsync(new RouteFulfillOptions
            {
                Status = 200,
                ContentType = "text/html; charset=utf-8",
                Body = UploadPageHtml(script, rejected: route.Request.Method == "POST")
            });
        });
        await page.GotoAsync("http://upload.example/");
        return (context, page);
    }

    // The rejected page shows the values that the third test posts.
    private static string UploadPageHtml(string script, bool rejected)
        => $"""
            <!doctype html>
            <html lang="en">
            <body>
                <form method="post" enctype="multipart/form-data">
                    <input id="Input_ZipFile" type="file">
                    <select id="Input_AppId">
                        <option value="">Select app</option>
                        <option value="1" data-module-key="alpha" data-app-key="alpha_web" {(rejected ? "selected" : "")}>Alpha</option>
                        <option value="2" data-module-key="beta" data-app-key="beta_service">Beta</option>
                    </select>
                    <select id="Input_PackageType">
                        <option value="">Select package type</option>
                        <option value="web-app" selected>Web app</option>
                        <option value="service-app">Service app</option>
                    </select>
                    <input id="Input_TargetName" value="{(rejected ? "custom-target" : "")}">
                    <input id="Input_Version" value="{(rejected ? "1.0.0" : "")}">
                    <input id="Input_RelativePath" value="{(rejected ? "alpha/web/1.0.0" : "")}">
                    <button type="submit">Upload</button>
                </form>
                <script>{script}</script>
                {(rejected ? "<p id=\"rejected\">Rejected</p>" : "")}
            </body>
            </html>
            """;
}

using System.Reflection;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.RazorPages;
using OpenModulePlatform.Portal.Pages.Admin;
using OpenModulePlatform.Portal.Services;
using OpenModulePlatform.Portal.Tests.Services;
using OpenModulePlatform.TestSupport;
using OpenModulePlatform.Web.Shared.Services;

namespace OpenModulePlatform.Portal.Tests.Pages;

/// <summary>What the admin forms show must match what is stored and what a button does.</summary>
public sealed class AdminFormStateTests
{
    [Fact]
    public void ArtifactDeleteTextSaysThatReferencesAreCleared()
    {
        var page = OmpRepositoryFiles.ReadRepositoryTextFile(
            "OpenModulePlatform.Portal", "Pages", "Admin", "ArtifactEdit.cshtml");

        Assert.DoesNotContain("Delete is blocked while app instances", page, StringComparison.Ordinal);
        Assert.DoesNotContain("must be updated first", page, StringComparison.Ordinal);
        Assert.Contains("loses its selected version", page, StringComparison.Ordinal);
    }

    [Fact]
    public void BannerWithoutTargetsNeedsAnExplicitTargetChoice()
    {
        var model = CreateBannerModel();
        model.Input = ToInput(model, []);

        Assert.Equal("roles", model.Input.TargetMode);
        typeof(BannersModel).GetMethod("ValidateInput", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(model, null);
        Assert.True(model.ModelState.ContainsKey(nameof(BannersModel.InputModel.SelectedRoleIds)));
        Assert.False(model.ModelState.IsValid);
    }

    [Fact]
    public void BannerKeepsItsStoredTargetMode()
    {
        var model = CreateBannerModel();

        var everyone = ToInput(model, [new BannerTargetRequest(BannerService.TargetGlobal, null)]);
        Assert.Equal("global", everyone.TargetMode);

        var roles = ToInput(model, [new BannerTargetRequest(BannerService.TargetRole, 7)]);
        Assert.Equal("roles", roles.TargetMode);
        Assert.Equal(7, Assert.Single(roles.SelectedRoleIds));
    }

    [Fact]
    public async Task OverlayUploadRendersTheMergedDraftInsteadOfThePostedText()
    {
        const string posted = """{"configurationFiles":[]}""";
        var store = new OverlayAdminFakeStore();
        var model = PageHandlerHarness.Prepare(new ConfigOverlaysModel(
            PageHandlerHarness.AnonymousOptions(), null!, store, new ConfigOverlayAdministration(store)));
        model.Draft.Json = posted;
        model.ModelState.SetModelValue("Draft.Json", posted, posted);
        model.DraftFileRelativePath = "appsettings.Site.json";
        var bytes = Encoding.UTF8.GetBytes("""{"Synthetic":"value"}""");
        model.UploadedFile = new FormFile(new MemoryStream(bytes), 0, bytes.Length, "UploadedFile", "appsettings.Site.json")
        {
            Headers = new HeaderDictionary(),
            ContentType = "application/json"
        };

        var result = await model.OnPostUploadFileAsync(CancellationToken.None);

        Assert.IsType<PageResult>(result);
        Assert.Contains("appsettings.Site.json", model.Draft.Json, StringComparison.Ordinal);
        // The textarea tag helper prefers a ModelState value over the model.
        Assert.False(model.ModelState.ContainsKey("Draft.Json"));
    }

    private static BannersModel CreateBannerModel()
        => PageHandlerHarness.Prepare(new BannersModel(
            PageHandlerHarness.AnonymousOptions(),
            null!,
            null!,
            new OmpTime("Europe/Stockholm"),
            PageHandlerHarness.PortalLocalizer()));

    private static BannersModel.InputModel ToInput(BannersModel model, BannerTargetRequest[] targets)
        => (BannersModel.InputModel)typeof(BannersModel)
            .GetMethod("ToInput", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(model, [new BannerEditData(
                1, "t", "c", BannerService.StatusActive, BannerService.LevelAnnouncement, null, null, targets)])!;
}

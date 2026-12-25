using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using OpenModulePlatform.Web.ExampleServiceAppModule.Pages.AppInstances;
using OpenModulePlatform.Web.ExampleServiceAppModule.Services;
using OpenModulePlatform.Web.Shared.Options;
using OpenModulePlatform.Web.Shared.Services;

namespace OpenModulePlatform.UiTests;

/// <summary>
/// Calls the example service app's instance edit handler directly, without a browser or a
/// database. The repository has no connection string, so reaching it throws: a post whose
/// values did not bind must return the page before anything is saved.
/// </summary>
public sealed class ExampleServiceAppInstanceEditValidationTests
{
    [Theory]
    [InlineData("Input.DesiredState")]
    [InlineData("Input.ConfigId")]
    [InlineData("Input.ArtifactId")]
    public async Task Post_with_a_value_that_did_not_bind_returns_the_page_without_saving(string field)
    {
        using var services = CreateServices();
        var model = CreateModel(services);
        model.ModelState.AddModelError(field, "The value is not valid.");

        var result = await model.OnPost(CancellationToken.None);

        Assert.IsType<PageResult>(result);
        Assert.Null(model.StatusMessage);
    }

    [Fact]
    public async Task Post_with_valid_values_reaches_the_repository()
    {
        using var services = CreateServices();
        var model = CreateModel(services);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => model.OnPost(CancellationToken.None));

        Assert.Contains("ConnectionStrings:OmpDb", error.Message, StringComparison.Ordinal);
    }

    private static ServiceProvider CreateServices()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddLocalization();
        return services.BuildServiceProvider();
    }

    private static EditModel CreateModel(IServiceProvider services)
    {
        var repository = new ExampleServiceAppModuleAdminRepository(
            new SqlConnectionFactory(new ConfigurationBuilder().Build()),
            NullLogger<ExampleServiceAppModuleAdminRepository>.Instance);

        // Anonymous access skips the permission lookup, and the user log is only written
        // for a signed-in user, so neither service is used here.
        var model = new EditModel(
            Microsoft.Extensions.Options.Options.Create(new WebAppOptions { AllowAnonymous = true }),
            rbac: null!,
            repository,
            activityLog: null!);

        var modelState = new ModelStateDictionary();
        var actionContext = new ActionContext(
            new DefaultHttpContext { RequestServices = services },
            new RouteData(),
            new CompiledPageActionDescriptor(),
            modelState);
        model.PageContext = new PageContext(actionContext)
        {
            ViewData = new ViewDataDictionary(new EmptyModelMetadataProvider(), modelState)
        };
        return model;
    }
}

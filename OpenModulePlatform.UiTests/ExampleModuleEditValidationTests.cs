using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using OpenModulePlatform.Web.ExampleServiceAppModule.Services;
using OpenModulePlatform.Web.ExampleWorkerAppModule.Services;
using OpenModulePlatform.Web.Shared.Options;
using OpenModulePlatform.Web.Shared.Services;
using ServiceConfigurationEdit = OpenModulePlatform.Web.ExampleServiceAppModule.Pages.Configurations.EditModel;
using WorkerConfigurationEdit = OpenModulePlatform.Web.ExampleWorkerAppModule.Pages.Configurations.EditModel;
using WorkerInstanceEdit = OpenModulePlatform.Web.ExampleWorkerAppModule.Pages.AppInstances.EditModel;

namespace OpenModulePlatform.UiTests;

/// <summary>
/// Calls the example modules' edit handlers directly, without a browser or a database. The
/// repositories have no connection string, so reaching them throws: a refused post must return
/// the page before anything is saved.
/// </summary>
public sealed class ExampleModuleEditValidationTests
{
    private const string ConfigJsonField = "Input.ConfigJson";

    [Theory]
    [InlineData("{\"scanBatchSize\": 1")]
    [InlineData("{\"scanBatchSize\": 1,}")]
    [InlineData("{} // comment")]
    [InlineData("[]")]
    [InlineData("null")]
    public async Task Configuration_post_without_a_json_object_returns_the_page_with_the_typed_text(string json)
    {
        using var services = CreateServices();
        var service = CreateServiceConfigurationEdit(services, json);
        var worker = CreateWorkerConfigurationEdit(services, json);

        Assert.IsType<PageResult>(await service.OnPost(CancellationToken.None));
        Assert.IsType<PageResult>(await worker.OnPost(CancellationToken.None));

        Assert.True(service.ModelState.ContainsKey(ConfigJsonField));
        Assert.Equal(json, service.Input.ConfigJson);
        Assert.Null(service.StatusMessage);
        Assert.True(worker.ModelState.ContainsKey(ConfigJsonField));
        Assert.Equal(json, worker.Input.ConfigJson);
        Assert.Null(worker.StatusMessage);
    }

    [Fact]
    public async Task Configuration_post_with_a_json_object_reaches_the_repository()
    {
        using var services = CreateServices();
        var service = CreateServiceConfigurationEdit(services, "{\"scanBatchSize\": 1}");
        var worker = CreateWorkerConfigurationEdit(services, "{\"scanBatchSize\": 1}");

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.OnPost(CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => worker.OnPost(CancellationToken.None));

        Assert.True(service.ModelState.IsValid);
        Assert.True(worker.ModelState.IsValid);
    }

    [Fact]
    public async Task Worker_instance_post_with_a_value_that_did_not_bind_returns_the_page_without_saving()
    {
        using var services = CreateServices();
        var model = WithPageContext(
            new WorkerInstanceEdit(AnonymousOptions(), rbac: null!, CreateWorkerRepository(), activityLog: null!),
            services);
        model.ModelState.AddModelError("Input.DesiredState", "The value is not valid.");

        Assert.IsType<PageResult>(await model.OnPost(CancellationToken.None));

        Assert.Null(model.StatusMessage);
    }

    private static ServiceProvider CreateServices()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddLocalization();
        return services.BuildServiceProvider();
    }

    // Anonymous access skips the permission lookup, and the user log is only written for a
    // signed-in user, so the page models get neither service.
    private static Microsoft.Extensions.Options.IOptions<WebAppOptions> AnonymousOptions()
        => Microsoft.Extensions.Options.Options.Create(new WebAppOptions { AllowAnonymous = true });

    private static SqlConnectionFactory CreateConnectionFactory()
        => new(new ConfigurationBuilder().Build());

    private static ExampleWorkerAppModuleAdminRepository CreateWorkerRepository()
        => new(CreateConnectionFactory(), NullLogger<ExampleWorkerAppModuleAdminRepository>.Instance);

    private static ServiceConfigurationEdit CreateServiceConfigurationEdit(IServiceProvider services, string json)
    {
        var repository = new ExampleServiceAppModuleAdminRepository(
            CreateConnectionFactory(),
            NullLogger<ExampleServiceAppModuleAdminRepository>.Instance);
        var model = new ServiceConfigurationEdit(AnonymousOptions(), rbac: null!, repository, activityLog: null!);
        model.Input.ConfigJson = json;
        return WithPageContext(model, services);
    }

    private static WorkerConfigurationEdit CreateWorkerConfigurationEdit(IServiceProvider services, string json)
    {
        var model = new WorkerConfigurationEdit(
            AnonymousOptions(),
            rbac: null!,
            CreateWorkerRepository(),
            activityLog: null!);
        model.Input.ConfigJson = json;
        return WithPageContext(model, services);
    }

    private static TModel WithPageContext<TModel>(TModel model, IServiceProvider services)
        where TModel : PageModel
    {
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

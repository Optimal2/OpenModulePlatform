using Microsoft.AspNetCore.Mvc.ModelBinding.Validation;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.DependencyInjection;
using OpenModulePlatform.Portal.Pages.Admin.Users;

namespace OpenModulePlatform.Portal.Tests.Pages;

/// <summary>
/// The local login on the create user page is optional. An empty form field binds as null,
/// so the model validation that runs before the handler must accept null.
/// </summary>
public sealed class UserCreateLocalLoginTests
{
    [Fact]
    public void EmptyLocalLogin_PassesModelValidation()
    {
        using var services = new ServiceCollection()
            .AddLogging()
            .AddMvcCore()
            .AddDataAnnotations()
            .Services
            .BuildServiceProvider();
        var model = CreatePage();
        model.LocalLogin = new CreateModel.LocalLoginInputModel
        {
            UserName = null,
            Password = null,
            ConfirmPassword = null
        };

        services.GetRequiredService<IObjectModelValidator>()
            .Validate(model.PageContext, validationState: null, prefix: "LocalLogin", model: model.LocalLogin);

        Assert.True(model.ModelState.IsValid);
        Assert.False(model.LocalLogin.HasAnyInput());
    }

    [Fact]
    public Task UserNameWithoutPassword_IsStillRefused()
        => PageHandlerHarness.InEnglishAsync(async () =>
        {
            var model = CreatePage();
            model.Input = new CreateModel.InputModel { DisplayName = "Test user", AccountStatus = 1 };
            model.LocalLogin = new CreateModel.LocalLoginInputModel { UserName = "test-user" };

            Assert.IsType<PageResult>(await model.OnPost(CancellationToken.None));

            var error = Assert.Single(model.ModelState["LocalLogin.Password"]!.Errors);
            Assert.Equal("Password is required.", error.ErrorMessage);
        });

    // Neither test gets as far as the repository.
    private static CreateModel CreatePage()
        => PageHandlerHarness.Prepare(new CreateModel(PageHandlerHarness.AnonymousOptions(), null!, null!));
}

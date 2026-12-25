// File: OpenModulePlatform.WorkerManager.WindowsService.Tests/WorkerManagerSettingsReloadTests.cs
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OpenModulePlatform.TestSupport;
using OpenModulePlatform.WorkerManager.WindowsService.Models;
using OpenModulePlatform.WorkerManager.WindowsService.Services;

namespace OpenModulePlatform.WorkerManager.WindowsService.Tests;

/// <summary>
/// The settings file is reloaded while the service runs. An invalid edit must not reach the
/// reconcile loop as an exception, because the workers stop together with the service.
/// </summary>
public sealed class WorkerManagerSettingsReloadTests
{
    private const string RefreshSecondsKey = "WorkerManager:RefreshSeconds";

    [Theory]
    [InlineData("0")]
    [InlineData("not-a-number")]
    public void An_invalid_reload_keeps_the_last_valid_settings_until_it_is_corrected(string invalidValue)
    {
        var configuration = CreateConfiguration("15");
        using var provider = CreateProvider(configuration);
        var monitor = provider.GetRequiredService<IOptionsMonitor<WorkerManagerSettings>>();
        Assert.Equal(15, monitor.CurrentValue.RefreshSeconds);

        Reload(configuration, invalidValue);

        Assert.Equal(15, monitor.CurrentValue.RefreshSeconds);
        Assert.Equal(15, monitor.CurrentValue.RefreshSeconds);

        Reload(configuration, "30");

        Assert.Equal(30, monitor.CurrentValue.RefreshSeconds);
    }

    [Fact]
    public void Settings_that_are_invalid_at_startup_are_still_rejected()
    {
        using var provider = CreateProvider(CreateConfiguration("0"));

        Assert.Throws<OptionsValidationException>(
            () => provider.GetRequiredService<IStartupValidator>().Validate());
        Assert.Throws<OptionsValidationException>(
            () => provider.GetRequiredService<IOptionsMonitor<WorkerManagerSettings>>().CurrentValue);
    }

    [Fact]
    public void The_service_registers_its_settings_through_the_tested_method()
        => Assert.Contains(
            "services.AddWorkerManagerSettings(context.Configuration);",
            OmpRepositoryFiles.ReadRepositoryTextFile("OpenModulePlatform.WorkerManager.WindowsService", "Program.cs"),
            StringComparison.Ordinal);

    private static IConfigurationRoot CreateConfiguration(string refreshSeconds)
        => new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["WorkerManager:CatalogMode"] = WorkerCatalogModes.OmpDatabase,
                [RefreshSecondsKey] = refreshSeconds
            })
            .Build();

    private static ServiceProvider CreateProvider(IConfiguration configuration)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWorkerManagerSettings(configuration);
        return services.BuildServiceProvider();
    }

    private static void Reload(IConfigurationRoot configuration, string refreshSeconds)
    {
        configuration[RefreshSecondsKey] = refreshSeconds;
        try
        {
            configuration.Reload();
        }
        catch (Exception ex) when (ex is AggregateException or OptionsValidationException or InvalidOperationException)
        {
            // The options cache validates inside the change callback. In the service that
            // callback runs on the file watcher, where the failure does not reach a reader.
        }
    }
}

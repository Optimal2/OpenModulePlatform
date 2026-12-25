using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OpenModulePlatform.Web.ContextGuardModule.Models;
using OpenModulePlatform.Web.ContextGuardModule.Options;
using OpenModulePlatform.Web.ContextGuardModule.Services;
using OpenModulePlatform.Web.ContextGuardModule.Stores;

namespace OpenModulePlatform.Web.ContextGuardModule.Tests;

public sealed class ContextGuardProfileKeyCasingTests
{
    private const string Correlation = "synthetic-correlation-0001";

    [Fact]
    public void End_WithDifferentProfileKeyCasing_EndsRedeemedContext()
    {
        var service = CreateService();
        var created = service.Receive("Radiology", Fields(), 0);
        var redeemed = service.Redeem(created.Key!, 42, "");

        var ended = service.End("radiology", Correlation);

        Assert.Equal(1, ended);
        Assert.Equal(
            ContextLifecycle.Ended,
            service.GetState(redeemed.Redeemed!.Context.ContextId, 42).State);
    }

    [Fact]
    public void End_WithDifferentProfileKeyCasing_CancelsPendingHandoff()
    {
        var service = CreateService();
        var created = service.Receive("radiology", Fields(), 0);

        var ended = service.End("RADIOLOGY", Correlation);

        Assert.Equal(1, ended);
        Assert.Equal(HandoffRedemptionStatus.Ended, service.Redeem(created.Key!, 42, "").Status);
    }

    [Fact]
    public void End_WithOtherProfile_DoesNotEndContext()
    {
        var service = CreateService();
        var created = service.Receive("Radiology", Fields(), 0);
        var redeemed = service.Redeem(created.Key!, 42, "");

        Assert.Equal(0, service.End("Pathology", Correlation));
        Assert.Equal(
            ContextLifecycle.Current,
            service.GetState(redeemed.Redeemed!.Context.ContextId, 42).State);
    }

    private static ContextGuardField[] Fields() => [new ContextGuardField("correlation", Correlation)];

    private static ContextGuardService CreateService()
    {
        var time = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var options = new ContextGuardOptions();
        options.Profiles.Add("Radiology", Profile());
        options.Profiles.Add("Pathology", Profile());
        return new ContextGuardService(
            new InMemoryHandoffStore(time),
            new InMemoryContextStore(time),
            new FixedOptionsMonitor(options),
            NullLogger<ContextGuardService>.Instance);
    }

    private static ContextGuardProfileOptions Profile() => new()
    {
        TargetUrl = "https://target.example/result",
        AllowedFieldNames = ["correlation"],
        CorrelationFieldName = "correlation"
    };

    private sealed class FixedOptionsMonitor(ContextGuardOptions value) : IOptionsMonitor<ContextGuardOptions>
    {
        public ContextGuardOptions CurrentValue => value;
        public ContextGuardOptions Get(string? name) => value;
        public IDisposable? OnChange(Action<ContextGuardOptions, string?> listener) => null;
    }
}

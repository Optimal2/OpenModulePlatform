using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.DependencyInjection;
using OpenModulePlatform.Web.Shared.Telemetry;

namespace OpenModulePlatform.Portal.Tests.Telemetry;

/// <summary>The scope label must stay bounded whatever paths clients ask for.</summary>
public sealed class OmpPerformanceTelemetryScopeTests
{
    [Fact]
    public async Task Requests_without_a_route_share_one_scope()
    {
        var scopes = await RecordAsync(
            CreateContext("/first-unknown"),
            CreateContext("/second-unknown/12345"),
            CreateContext("/third-unknown"));

        Assert.Equal("(unmatched)", Assert.Single(scopes));
    }

    [Fact]
    public async Task Root_and_routed_requests_keep_their_own_scope()
    {
        var routed = CreateContext("/Admin/Artifacts/12345");
        routed.SetEndpoint(new RouteEndpoint(
            static _ => Task.CompletedTask,
            RoutePatternFactory.Parse("/Admin/Artifacts/{id}"),
            order: 0,
            EndpointMetadataCollection.Empty,
            displayName: "test"));

        var scopes = await RecordAsync(CreateContext("/"), routed);

        Assert.Equal(new[] { "/", "/Admin/Artifacts/{id}" }, scopes);
    }

    private static DefaultHttpContext CreateContext(string path)
    {
        var context = new DefaultHttpContext();
        context.Request.Path = path;
        return context;
    }

    private static async Task<string[]> RecordAsync(params HttpContext[] contexts)
    {
        var telemetry = new OmpPerformanceTelemetry();
        await using var services = new ServiceCollection()
            .AddSingleton(telemetry)
            .AddSingleton(new OmpPerformanceTelemetryOptions())
            .BuildServiceProvider();
        var app = new ApplicationBuilder(services);
        // The current key, so that the process-wide value is left as it was.
        app.UseOmpPerformanceTelemetry(OmpPerformanceTelemetryMiddleware.ConfiguredAppKey);
        app.Run(static context =>
        {
            context.Response.StatusCode = StatusCodes.Status302Found;
            return Task.CompletedTask;
        });
        var pipeline = app.Build();

        foreach (var context in contexts)
        {
            context.RequestServices = services;
            await pipeline(context);
        }

        return telemetry.Drain()
            .Select(sample => sample.Scope)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
    }
}

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OpenModulePlatform.Shared.RuntimeIntegrity;
using OpenModulePlatform.Web.Shared.Runtime;

namespace OpenModulePlatform.Portal.Tests.Integration;

/// <summary>
/// Integration tests for the readiness endpoint that now combines the
/// Portal's database/schema probe with the shared runtime-integrity check.
/// The factory swaps the production <see cref="IOmpRuntimeIntegrityProbe"/>
/// for one whose <see cref="Resolve"/> result is decided by the test, so
/// the test does not need a missing framework directory on disk to prove
/// that the 503 path is wired up correctly.
/// </summary>
[Collection(PushEventPipelineTestCollection.Name)]
public sealed class PortalRuntimeIntegrityHealthEndpointTests
{
    private readonly PushEventPipelineTestFixture _fixture;

    public PortalRuntimeIntegrityHealthEndpointTests(PushEventPipelineTestFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task Liveness_endpoint_returns_200_even_when_the_integrity_check_fails()
    {
        var factory = CreateFactoryWithIntegrityProbe(new RuntimeIntegrityCheckInput(null, null));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        using var response = await client.GetAsync("/health/live");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Readiness_endpoint_returns_503_with_reason_when_the_integrity_check_fails()
    {
        var factory = CreateFactoryWithIntegrityProbe(new RuntimeIntegrityCheckInput(
            NetCoreAppDirectory: @"C:\dotnet\shared\Microsoft.NETCore.App\missing",
            AspNetCoreAppDirectory: null));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        using var response = await client.GetAsync("/health/ready");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var payload = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(payload.GetProperty("isHealthy").GetBoolean());
        // Portal's readiness response uses PortalReadinessResult which carries
        // the integrity reason in the "error" field; the shared readiness
        // endpoint exposes it as "reason". Both must carry the integrity
        // detail so an operator can act on the 503.
        var reason = payload.GetProperty("error").GetString();
        Assert.NotNull(reason);
        Assert.Contains("Microsoft.NETCore.App", reason, StringComparison.Ordinal);
        Assert.Contains("missing", reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Readiness_endpoint_does_not_surface_the_integrity_reason_when_the_probe_says_intact()
    {
        // Null directories on both sides tell the check "self-contained
        // deployment, nothing to verify" -- the integrity check short-circuits
        // to healthy. The fixture provisions an empty database, so the
        // database probe fails with "schema repair needed" -- but the
        // integrity reason must NOT appear in the response body.
        var factory = CreateFactoryWithIntegrityProbe(new RuntimeIntegrityCheckInput(null, null));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        using var response = await client.GetAsync("/health/ready");
        var body = await response.Content.ReadAsStringAsync();

        Assert.DoesNotContain("Microsoft.NETCore.App", body, StringComparison.Ordinal);
        Assert.DoesNotContain("Microsoft.AspNetCore.App", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Readiness_endpoint_returns_503_with_the_integrity_reason_even_when_the_database_probe_also_fails()
    {
        // Whichever probe fires first wins. The integrity probe runs before
        // the database probe, so an unhealthy framework reports the
        // integrity reason even if the database is also unreachable.
        var factory = CreateFactoryWithIntegrityProbe(new RuntimeIntegrityCheckInput(
            NetCoreAppDirectory: @"C:\dotnet\shared\Microsoft.NETCore.App\missing",
            AspNetCoreAppDirectory: null));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        using var response = await client.GetAsync("/health/ready");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var payload = await response.Content.ReadFromJsonAsync<JsonElement>();
        var error = payload.GetProperty("error").GetString();
        Assert.NotNull(error);
        Assert.Contains("Microsoft.NETCore.App", error, StringComparison.Ordinal);
    }

    private PortalWebApplicationFactory CreateFactoryWithIntegrityProbe(
        RuntimeIntegrityCheckInput input)
    {
        return new IntegrityProbePortalFactory(_fixture, _ => input);
    }

    private sealed class IntegrityProbePortalFactory : PortalWebApplicationFactory
    {
        private readonly Func<IServiceProvider, RuntimeIntegrityCheckInput> _resolve;

        public IntegrityProbePortalFactory(
            PushEventPipelineTestFixture fixture,
            Func<IServiceProvider, RuntimeIntegrityCheckInput> resolve)
            : base(fixture)
        {
            _resolve = resolve;
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IOmpRuntimeIntegrityProbe>();
                services.AddSingleton<IOmpRuntimeIntegrityProbe>(_ => new TestProbe(_resolve));
            });
        }
    }

    private sealed class TestProbe : IOmpRuntimeIntegrityProbe
    {
        private readonly Func<IServiceProvider, RuntimeIntegrityCheckInput> _resolve;

        public TestProbe(Func<IServiceProvider, RuntimeIntegrityCheckInput> resolve)
        {
            _resolve = resolve;
        }

        public RuntimeIntegrityCheckInput Resolve() => _resolve(null!);
    }
}

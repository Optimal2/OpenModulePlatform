using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using OpenModulePlatform.Shared.RuntimeIntegrity;
using OpenModulePlatform.Web.Shared.Extensions;
using OpenModulePlatform.Web.Shared.Runtime;

namespace OpenModulePlatform.Portal.Tests.Integration;

/// <summary>
/// End-to-end contract for a web process: when a loaded shared framework is
/// missing or incomplete on disk, the public readiness endpoint is never healthy.
/// Portal's database composition is covered by PortalRuntimeIntegrityHealthEndpointTests;
/// this suite drives the real scanner through MapOmpHealthEndpoints without a database.
/// </summary>
public sealed class RuntimeIntegrityContractTests : IDisposable
{
    private const string FrameworkVersion = "10.0.7";
    private readonly string _dotnetRoot = Directory.CreateTempSubdirectory("omp-web-runtime-contract-").FullName;
    private readonly ContractClock _clock = new(new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero));

    [Fact]
    public async Task CompleteLoadedFrameworks_ReadinessReturns200()
    {
        var input = CreateCompleteFrameworkPair();
        var host = await StartReadinessAppAsync(new StaticFrameworkProbe(input));
        await using var app = host.App;
        using var client = host.Client;

        using var response = await client.GetAsync("/health/ready");
        var payload = await response.Content.ReadFromJsonAsync<JsonElement>();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(payload.GetProperty("isHealthy").GetBoolean());
        Assert.Equal(JsonValueKind.Null, payload.GetProperty("reason").ValueKind);
    }

    [Theory]
    [InlineData("Microsoft.NETCore.App")]
    [InlineData("Microsoft.AspNetCore.App")]
    public async Task MissingLoadedFrameworkDirectory_ReadinessIsNeverHealthy(string frameworkName)
    {
        var input = CreateCompleteFrameworkPair();
        var directory = frameworkName == "Microsoft.NETCore.App"
            ? input.NetCoreAppDirectory!
            : input.AspNetCoreAppDirectory!;
        Directory.Delete(directory, recursive: true);
        var host = await StartReadinessAppAsync(new StaticFrameworkProbe(input));
        await using var app = host.App;
        using var client = host.Client;

        await AssertReadinessRemainsUnhealthyAsync(client, frameworkName, directory, "missing");
    }

    [Fact]
    public async Task PartlyRemovedLoadedFramework_ReadinessIsNeverHealthy()
    {
        var input = CreateCompleteFrameworkPair();
        File.Delete(Path.Combine(input.NetCoreAppDirectory!, "System.Runtime.dll"));
        var host = await StartReadinessAppAsync(new StaticFrameworkProbe(input));
        await using var app = host.App;
        using var client = host.Client;

        await AssertReadinessRemainsUnhealthyAsync(
            client,
            "Microsoft.NETCore.App",
            input.NetCoreAppDirectory!,
            "System.Runtime.dll",
            "incomplete");
    }

    [Fact]
    public async Task DeletedDepsJson_ReadinessIsNeverHealthy()
    {
        var input = CreateCompleteFrameworkPair();
        File.Delete(Path.Combine(
            input.AspNetCoreAppDirectory!,
            RuntimeIntegrityScanner.AspNetCoreDepsFileName));
        var host = await StartReadinessAppAsync(new StaticFrameworkProbe(input));
        await using var app = host.App;
        using var client = host.Client;

        await AssertReadinessRemainsUnhealthyAsync(
            client,
            "Microsoft.AspNetCore.App",
            input.AspNetCoreAppDirectory!,
            RuntimeIntegrityScanner.AspNetCoreDepsFileName,
            "no");
    }

    private async Task AssertReadinessRemainsUnhealthyAsync(
        HttpClient client,
        params string[] expectedReasonParts)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (attempt > 0)
            {
                // Move beyond the scanner cache instead of sleeping. The second
                // response must still be unhealthy after a fresh disk scan.
                _clock.Advance(RuntimeIntegrityCheck.DefaultCacheDuration + TimeSpan.FromSeconds(1));
            }

            using var response = await client.GetAsync("/health/ready");
            var payload = await response.Content.ReadFromJsonAsync<JsonElement>();

            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.False(payload.GetProperty("isHealthy").GetBoolean());
            var reason = payload.GetProperty("reason").GetString();
            Assert.NotNull(reason);
            foreach (var expected in expectedReasonParts)
            {
                Assert.Contains(expected, reason, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    [Fact]
    public async Task LivenessAnswersHealthyWithoutRunningIntegrityCheck()
    {
        // The loaded framework directory is missing, so readiness must be
        // unhealthy. Liveness still answers 200 with a constant healthy body
        // without running the integrity check at all: the probe counts its
        // resolutions and must see none from the liveness request.
        var input = CreateCompleteFrameworkPair();
        Directory.Delete(input.NetCoreAppDirectory!, recursive: true);
        var probe = new StaticFrameworkProbe(input);
        var host = await StartReadinessAppAsync(probe);
        await using var app = host.App;
        using var client = host.Client;

        using var live = await client.GetAsync("/health/live");
        var livePayload = await live.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(HttpStatusCode.OK, live.StatusCode);
        Assert.True(livePayload.GetProperty("isHealthy").GetBoolean());
        Assert.Equal(0, probe.Calls);

        using var ready = await client.GetAsync("/health/ready");
        var readyPayload = await ready.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(HttpStatusCode.ServiceUnavailable, ready.StatusCode);
        Assert.False(readyPayload.GetProperty("isHealthy").GetBoolean());
    }

    private async Task<(WebApplication App, HttpClient Client)> StartReadinessAppAsync(
        IOmpRuntimeIntegrityProbe probe)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<TimeProvider>(_clock);
        builder.Services.AddSingleton(probe);
        builder.Services.AddOmpRuntimeIntegrityCheck();

        var app = builder.Build();
        app.MapOmpHealthEndpoints();
        await app.StartAsync();
        return (app, app.GetTestClient());
    }

    private RuntimeIntegrityCheckInput CreateCompleteFrameworkPair()
        => new(
            CreateFrameworkDirectory(
                "Microsoft.NETCore.App",
                RuntimeIntegrityScanner.NetCoreDepsFileName,
                ["System.Private.CoreLib.dll", "System.Runtime.dll"]),
            CreateFrameworkDirectory(
                "Microsoft.AspNetCore.App",
                RuntimeIntegrityScanner.AspNetCoreDepsFileName,
                ["Microsoft.AspNetCore.dll", "Microsoft.AspNetCore.Hosting.dll"]));

    private string CreateFrameworkDirectory(
        string frameworkName,
        string depsFileName,
        IReadOnlyList<string> runtimeFiles)
    {
        var directory = Path.Combine(_dotnetRoot, "shared", frameworkName, FrameworkVersion);
        Directory.CreateDirectory(directory);
        var runtimeEntries = string.Join(
            ",\n",
            runtimeFiles.Select(file => $"\"{file}\": {{ \"assemblyVersion\": \"10.0.0.0\" }}"));
        File.WriteAllText(
            Path.Combine(directory, depsFileName),
            $$"""
            {
              "targets": {
                ".NETCoreApp,Version=v10.0": {
                  "{{frameworkName}}/10.0.7": {
                    "runtime": {
                      {{runtimeEntries}}
                    }
                  }
                }
              }
            }
            """);
        foreach (var file in runtimeFiles)
        {
            File.WriteAllBytes(Path.Combine(directory, file), []);
        }

        return directory;
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dotnetRoot, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup of the test-owned temporary directory.
        }
    }

    private sealed class StaticFrameworkProbe(RuntimeIntegrityCheckInput input) : IOmpRuntimeIntegrityProbe
    {
        public int Calls { get; private set; }

        public RuntimeIntegrityCheckInput Resolve()
        {
            Calls++;
            return input;
        }
    }

    private sealed class ContractClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan duration) => _now = _now.Add(duration);
    }
}

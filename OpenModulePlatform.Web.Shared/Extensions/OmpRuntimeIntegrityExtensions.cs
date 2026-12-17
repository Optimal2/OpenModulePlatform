// File: OpenModulePlatform.Web.Shared/Extensions/OmpRuntimeIntegrityExtensions.cs
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OpenModulePlatform.Web.Shared.Runtime;

namespace OpenModulePlatform.Web.Shared.Extensions;

/// <summary>
/// Maps the shared <c>/health/live</c> and <c>/health/ready</c> endpoints so
/// every OMP web application can opt into the same readiness semantics with
/// a single line. The endpoints are anonymous: a load balancer cannot present
/// credentials, and the answers carry no application secrets.
/// </summary>
public static class OmpRuntimeIntegrityExtensions
{
    /// <summary>
    /// Registers the runtime-integrity check services. Call from
    /// <c>Program.cs</c> alongside the other <c>AddOmp*</c> registrations;
    /// the readiness endpoint extension below looks them up from DI.
    /// </summary>
    public static IServiceCollection AddOmpRuntimeIntegrityCheck(this IServiceCollection services)
    {
        services.TryAddSingleton<IOmpRuntimeIntegrityProbe, OmpRuntimeIntegrityProbe>();
        services.TryAddSingleton<OmpRuntimeIntegrityChecker>();
        return services;
    }

    /// <summary>
    /// Maps the shared health endpoints. The liveness endpoint always returns
    /// 200 with a constant body and never runs the integrity check; the
    /// readiness endpoint returns 200 only when the runtime-integrity check
    /// is healthy, otherwise 503 with the integrity reason in the same
    /// response shape Portal already uses.
    /// </summary>
    /// <param name="endpoints">The route builder to map the endpoints on.</param>
    /// <param name="livenessFactory">
    /// Optional factory for the liveness body. Portal's liveness names the
    /// machine and timestamps the probe; other web apps that already had no
    /// health endpoints can pass <c>null</c> to use the minimal default
    /// (only <c>isHealthy</c> and <c>checkedUtc</c>). The factory must
    /// return an anonymous object or a record that ASP.NET Core can serialize.
    /// It receives no integrity report because liveness never runs the check.
    /// </param>
    public static IEndpointRouteBuilder MapOmpHealthEndpoints(
        this IEndpointRouteBuilder endpoints,
        Func<object>? livenessFactory = null)
    {
        var liveFactory = livenessFactory ?? DefaultLivenessFactory;

        endpoints.MapGet("/health/live", () =>
        {
            // Liveness only proves the process can answer a request. It never
            // runs the runtime-integrity check: a process whose loaded shared
            // framework is missing or incomplete still answers here with a
            // constant healthy body, and only /health/ready reports unhealthy.
            return Results.Json(
                liveFactory(),
                statusCode: StatusCodes.Status200OK);
        }).AllowAnonymous();

        endpoints.MapGet("/health/ready", (OmpRuntimeIntegrityChecker checker) =>
        {
            var report = checker.Check();
            return Results.Json(
                new
                {
                    isHealthy = report.IsHealthy,
                    reason = report.Reason,
                    checkedUtc = report.CheckedUtc
                },
                statusCode: report.IsHealthy
                    ? StatusCodes.Status200OK
                    : StatusCodes.Status503ServiceUnavailable);
        }).AllowAnonymous();

        return endpoints;
    }

    private static object DefaultLivenessFactory() => new
    {
        isHealthy = true,
        machineName = Environment.MachineName,
        checkedUtc = DateTime.UtcNow
    };
}

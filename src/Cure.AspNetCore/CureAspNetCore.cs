using Cure.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;

namespace Cure.AspNetCore;

/// <summary>
/// Default API di atas ASP.NET Core dan Kestrel. Tidak ada pipeline HTTP sendiri:
/// yang ditambahkan hanyalah layanan dan endpoint standar.
/// </summary>
public static class CureAspNetCoreExtensions
{
    public const string LivePath = "/health/live";
    public const string ReadyPath = "/health/ready";
    public const string ReadyTag = "ready";

    public static WebApplicationBuilder AddCureApiDefaults(this WebApplicationBuilder builder, Action<CureHostOptions>? configure = null)
    {
        builder.AddCureDefaults(configure);
        // Tanpa ini ASP.NET Core menulis dua baris log per request. Terukur 2026-12-20: 8.500 rps
        // dengan log per request vs 27.300 rps tanpa, pada endpoint JSON yang sama. Templat resmi
        // menyetel hal yang sama lewat appsettings.json; konfigurasi pengguna tetap menang.
        if (builder.Configuration["Logging:LogLevel:Microsoft.AspNetCore"] is null)
            builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
        builder.Services.AddHealthChecks();
        builder.Services.AddProblemDetails();
        return builder;
    }

    /// <summary>
    /// <c>/health/live</c>: proses hidup (tanpa pemeriksaan dependensi).
    /// <c>/health/ready</c>: pemeriksaan bertag "ready" lulus. Tidak membuka rincian ke publik.
    /// </summary>
    public static IEndpointRouteBuilder MapCureHealthEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapHealthChecks(LivePath, new HealthCheckOptions { Predicate = static _ => false });
        endpoints.MapHealthChecks(ReadyPath, new HealthCheckOptions
        {
            Predicate = static check => check.Tags.Contains(ReadyTag),
            ResultStatusCodes =
            {
                [HealthStatus.Healthy] = StatusCodes.Status200OK,
                [HealthStatus.Degraded] = StatusCodes.Status200OK,
                [HealthStatus.Unhealthy] = StatusCodes.Status503ServiceUnavailable,
            },
        });
        return endpoints;
    }
}

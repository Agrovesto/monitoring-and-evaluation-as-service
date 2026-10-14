using Agrovesto.Backend.API.Configuration;
using Agrovesto.Backend.API.Observability;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Agrovesto.Backend.API.Health;

/// <summary>
/// Registers and maps the platform health contract:
///
///  GET /health/live   — process responsiveness only ("live" checks, no
///                       dependencies). 200 when alive, 503 otherwise.
///  GET /health/ready  — ability to serve traffic: every check tagged
///                       "ready" (SQL Server + required configuration,
///                       plus Vault when required). 200 Healthy/Degraded,
///                       503 Unhealthy.
///  GET /health        — compatibility summary of live + ready checks.
///  GET /status        — operator report (guarded): always 200 once
///                       authorized, explicit live/ready flags, sanitized
///                       per-check detail, process/runtime information.
///
/// Tags: "live" (self), "ready" (traffic-gating), "diagnostics"
/// (informational only, e.g. optional Vault). Empty selections are
/// impossible by design — every endpoint has at least one concrete check
/// registered in the REAL application startup (unlike the reference,
/// where Add*/Use* drifted apart).
/// </summary>
public static class HealthServiceExtensions
{
    /// <summary>Keys whose presence is mandatory for a serving instance.</summary>
    public static readonly string[] RequiredConfigurationKeys =
    [
        "ConnectionStrings:DefaultConnection",
        "Jwt:Key",
        "Jwt:Issuer",
        "Jwt:Audience"
    ];

    public static IServiceCollection AddPlatformHealthChecks(
        this IServiceCollection services,
        IConfiguration configuration,
        IHostEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(environment);

        services.Configure<InternalAccessOptions>(configuration.GetSection(InternalAccessOptions.SectionName));
        services.TryAddSingleton<InternalEndpointGuard>();

        services.TryAddSingleton<ISqlConnectionProbe, SqlConnectionProbe>();
        services.TryAddSingleton<IVaultProbe>(_ => new VaultProbe(new HttpClient
        {
            Timeout = VaultHealthCheck.DefaultTimeout
        }));

        var checks = services.AddHealthChecks()
            .AddCheck<SelfHealthCheck>(
                "self",
                HealthStatus.Unhealthy,
                tags: [StatusReportBuilder.LiveTag])
            .AddCheck<SqlServerReadyHealthCheck>(
                "sql-server",
                HealthStatus.Unhealthy,
                tags: [StatusReportBuilder.ReadyTag, "database", "critical"],
                timeout: SqlServerReadyHealthCheck.DefaultTimeout)
            .Add(new HealthCheckRegistration(
                "configuration",
                _ => new RequiredConfigurationHealthCheck(configuration, RequiredConfigurationKeys),
                HealthStatus.Unhealthy,
                tags: [StatusReportBuilder.ReadyTag, "configuration"],
                timeout: TimeSpan.FromSeconds(5)));

        var vault = VaultSettings.FromConfiguration(configuration, environment);
        if (vault.Enabled && vault.HasAllCredentials)
        {
            checks.Add(new HealthCheckRegistration(
                "vault",
                serviceProvider => new VaultHealthCheck(
                    serviceProvider.GetRequiredService<IVaultProbe>(),
                    new Uri(vault.Address!, UriKind.Absolute),
                    vault.Required),
                vault.Required ? HealthStatus.Unhealthy : HealthStatus.Degraded,
                tags: vault.Required
                    ? [StatusReportBuilder.ReadyTag, "vault", "critical"]
                    : [StatusReportBuilder.DiagnosticsTag, "vault"],
                timeout: VaultHealthCheck.DefaultTimeout));
        }

        return services;
    }

    public static WebApplication MapPlatformHealthEndpoints(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var service = app.Services.GetRequiredService<PlatformServiceInfo>();

        // Liveness: self only, minimal body, 200/503.
        app.MapHealthChecks("/health/live", new HealthCheckOptions
        {
            Predicate = registration => registration.Tags.Contains(StatusReportBuilder.LiveTag),
            ResultStatusCodes =
            {
                [HealthStatus.Healthy] = StatusCodes.Status200OK,
                [HealthStatus.Degraded] = StatusCodes.Status503ServiceUnavailable,
                [HealthStatus.Unhealthy] = StatusCodes.Status503ServiceUnavailable
            },
            ResponseWriter = HealthResponseWriter.WriteMinimalAsync
        }).AllowAnonymous();

        // Readiness: traffic admission gate (ready-tagged checks).
        app.MapHealthChecks("/health/ready", new HealthCheckOptions
        {
            Predicate = registration => registration.Tags.Contains(StatusReportBuilder.ReadyTag),
            ResultStatusCodes = Copy(HealthResponseWriter.GatingStatusCodes),
            ResponseWriter = (context, report) => HealthResponseWriter.WriteDetailedAsync(context, report, service)
        }).AllowAnonymous();

        // Compatibility summary. Runs every platform check (live + ready +
        // diagnostics) — matching the pre-existing /health consumer
        // contract — while the gating status codes keep a Degraded optional
        // dependency at 200 and reserve 503 for genuine Unhealthy results.
        app.MapHealthChecks("/health", new HealthCheckOptions
        {
            Predicate = registration =>
                registration.Tags.Contains(StatusReportBuilder.LiveTag) ||
                registration.Tags.Contains(StatusReportBuilder.ReadyTag) ||
                registration.Tags.Contains(StatusReportBuilder.DiagnosticsTag),
            ResultStatusCodes = Copy(HealthResponseWriter.GatingStatusCodes),
            ResponseWriter = (context, report) => HealthResponseWriter.WriteDetailedAsync(context, report, service)
        }).AllowAnonymous();

        // Operator status: guarded, never a traffic gate.
        app.MapGet("/status", async (HttpContext context, HealthCheckService healthChecks) =>
            {
                var report = await healthChecks.CheckHealthAsync(context.RequestAborted)
                    .ConfigureAwait(false);
                var model = StatusReportBuilder.Build(report, service);
                HealthResponseWriter.SetNoStoreHeaders(context);
                return Results.Json(model, statusCode: StatusCodes.Status200OK);
            })
            .AllowAnonymous() // authorization is performed by the internal-access guard
            .AddEndpointFilter<InternalEndpointGuard>();

        return app;

        static IDictionary<HealthStatus, int> Copy(IReadOnlyDictionary<HealthStatus, int> source) =>
            new Dictionary<HealthStatus, int>(source);
    }
}

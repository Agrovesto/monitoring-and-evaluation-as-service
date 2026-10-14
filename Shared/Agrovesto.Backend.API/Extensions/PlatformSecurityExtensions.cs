using Microsoft.Extensions.Primitives;

namespace Agrovesto.Backend.API.Extensions;

/// <summary>
/// Cross-cutting secure headers for the API surface. Idempotent (never
/// overwrites a header already set by a controller) and deliberately
/// conservative: no CSP on a JSON API (Swagger UI carries its own assets),
/// HSTS only on HTTPS requests outside Development.
/// </summary>
public sealed class PlatformSecureHeadersMiddleware
{
    private readonly RequestDelegate _next;
    private readonly IHostEnvironment _environment;

    public PlatformSecureHeadersMiddleware(RequestDelegate next, IHostEnvironment environment)
    {
        _next = next;
        _environment = environment;
    }

    public Task InvokeAsync(HttpContext context)
    {
        var headers = context.Response.Headers;
        SetIfMissing(headers, "X-Content-Type-Options", "nosniff");
        SetIfMissing(headers, "X-Frame-Options", "DENY");
        SetIfMissing(headers, "Referrer-Policy", "no-referrer");
        SetIfMissing(headers, "Cross-Origin-Resource-Policy", "same-site");

        if (!_environment.IsDevelopment() && context.Request.IsHttps)
            SetIfMissing(headers, "Strict-Transport-Security", "max-age=2592000");

        return _next(context);
    }

    private static void SetIfMissing(IHeaderDictionary headers, string name, string value)
    {
        if (StringValues.IsNullOrEmpty(headers[name]))
            headers[name] = value;
    }
}

public static class PlatformSecurityExtensions
{
    public static IApplicationBuilder UsePlatformSecureHeaders(this IApplicationBuilder app) =>
        app.UseMiddleware<PlatformSecureHeadersMiddleware>();

    /// <summary>
    /// Applies config-driven forwarded-header trust. Trust is EMPTY by
    /// default (no unrestricted proxy trust — unlike the reference's cleared
    /// KnownNetworks/KnownProxies). Proxies/networks must be listed in
    /// ForwardedHeaders:KnownProxies / KnownNetworks (the Compose env files
    /// pin the edge network subnet).
    /// </summary>
    public static IServiceCollection AddPlatformForwardedHeaders(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.Configure<Microsoft.AspNetCore.HttpOverrides.ForwardedHeadersOptions>(options =>
        {
            var section = configuration.GetSection(PlatformForwardedHeadersOptions.SectionName);
            var config = section.Get<PlatformForwardedHeadersOptions>() ?? new PlatformForwardedHeadersOptions();

            if (!config.Enabled)
            {
                options.ForwardedHeaders = Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.None;
                return;
            }

            options.ForwardedHeaders =
                Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedFor |
                Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedProto;

            foreach (var proxy in config.KnownProxies)
            {
                if (System.Net.IPAddress.TryParse(proxy, out var address))
                    options.KnownProxies.Add(address);
            }

            foreach (var network in config.KnownNetworks)
            {
                if (Health.CidrRange.TryParse(network, out var range) && range is not null)
                    options.KnownNetworks.Add(new Microsoft.AspNetCore.HttpOverrides.IPNetwork(
                        ParseNetworkAddress(network!), ParsePrefixLength(network!)));
            }
        });

        return services;
    }

    private static System.Net.IPAddress ParseNetworkAddress(string cidr) =>
        System.Net.IPAddress.Parse(cidr.Split('/')[0].Trim());

    private static int ParsePrefixLength(string cidr)
    {
        var parts = cidr.Split('/');
        if (parts.Length == 2 && int.TryParse(parts[1], out var prefix))
            return prefix;
        return parts[0].Contains(':') ? 128 : 32;
    }
}

public sealed class PlatformForwardedHeadersOptions
{
    public const string SectionName = "ForwardedHeaders";

    public bool Enabled { get; set; }
    public string[] KnownProxies { get; set; } = [];
    public string[] KnownNetworks { get; set; } = [];
}

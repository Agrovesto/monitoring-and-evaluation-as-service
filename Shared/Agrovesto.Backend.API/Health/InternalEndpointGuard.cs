using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;

namespace Agrovesto.Backend.API.Health;

/// <summary>
/// Endpoint filter enforcing <see cref="InternalAccessOptions"/> on the
/// detailed operational surface (/status and /internal/telemetry/demo).
/// Fails closed in non-development environments. The API key comparison is
/// constant-time; keys are never logged.
/// </summary>
public sealed class InternalEndpointGuard : IEndpointFilter
{
    private readonly InternalAccessOptions _options;
    private readonly IHostEnvironment _environment;

    public InternalEndpointGuard(IOptions<InternalAccessOptions> options, IHostEnvironment environment)
    {
        _options = options?.Value ?? new InternalAccessOptions();
        _environment = environment ?? throw new ArgumentNullException(nameof(environment));
    }

    public async ValueTask<object?> InvokeAsync(
        EndpointFilterInvocationContext context,
        EndpointFilterDelegate next)
    {
        if (!IsRequestAllowed(context.HttpContext, _options, _environment))
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            return Results.Json(
                new { error = "forbidden", message = "This endpoint is restricted to internal/operator access." },
                statusCode: StatusCodes.Status403Forbidden);
        }

        return await next(context).ConfigureAwait(false);
    }

    internal static bool IsRequestAllowed(
        HttpContext httpContext,
        InternalAccessOptions options,
        IHostEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(environment);

        if (!options.Enabled)
            return true;

        if (HasValidApiKey(httpContext, options))
            return true;

        var remoteIp = httpContext.Connection.RemoteIpAddress;
        if (remoteIp is not null)
        {
            if (options.AllowLoopback && IPAddress.IsLoopback(remoteIp))
                return true;
            if (IsInAllowedRange(remoteIp, options.AllowedCidrs))
                return true;
        }

        // Development convenience; production with no key/CIDRs denies.
        return environment.IsDevelopment();
    }

    internal static bool HasValidApiKey(HttpContext httpContext, InternalAccessOptions options)
    {
        if (string.IsNullOrEmpty(options.ApiKey))
            return false;

        var headerName = string.IsNullOrWhiteSpace(options.HeaderName)
            ? "X-Internal-Api-Key"
            : options.HeaderName;

        if (!httpContext.Request.Headers.TryGetValue(headerName, out var provided) || provided.Count == 0)
            return false;

        var expected = Encoding.UTF8.GetBytes(options.ApiKey);
        var actual = Encoding.UTF8.GetBytes(provided[^1].ToString());
        if (expected.Length != actual.Length)
            return false;

        return CryptographicOperations.FixedTimeEquals(expected, actual);
    }

    internal static bool IsInAllowedRange(IPAddress remoteIp, string[]? cidrs)
    {
        if (cidrs is null)
            return false;
        foreach (var cidr in cidrs)
        {
            if (CidrRange.TryParse(cidr, out var range) && range is not null && range.Contains(remoteIp))
                return true;
        }
        return false;
    }
}

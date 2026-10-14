using System.Diagnostics;
using System.Net;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Agrovesto.Backend.API.Health;

/// <summary>
/// Lightweight, unauthenticated Vault liveness probe against
/// <c>GET /v1/sys/health</c>. Consul-like codes are mapped with HA
/// awareness: 200 (active), 429 (standby), 472 (DR secondary) and 473
/// (performance standby) all indicate a live, serving Vault node; 501
/// (uninitialized), 502 (sealed) and 503 (not initialized) indicate a
/// genuine problem.
///
/// NOTE (documented contract): a healthy, unauthenticated sys/health does
/// NOT prove the application's AppRole permissions or that the required KV
/// payload is readable. When Vault is marked required, authenticated access
/// is additionally validated at startup (see VaultConfigurationExtensions).
/// </summary>
public interface IVaultProbe
{
    Task<VaultProbeResult> ProbeAsync(Uri vaultAddress, TimeSpan timeout, CancellationToken cancellationToken);
}

public sealed record VaultProbeResult(bool Alive, HttpStatusCode? StatusCode, TimeSpan Duration, string? Description);

public sealed class VaultProbe : IVaultProbe
{
    internal static readonly HttpStatusCode[] HealthyCodes =
    [
        (HttpStatusCode)200, // active
        (HttpStatusCode)429, // standby
        (HttpStatusCode)472, // disaster recovery secondary
        (HttpStatusCode)473  // performance standby
    ];

    private readonly HttpClient _httpClient;

    public VaultProbe(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    public async Task<VaultProbeResult> ProbeAsync(Uri vaultAddress, TimeSpan timeout, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(vaultAddress);
        var started = Stopwatch.GetTimestamp();
        try
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            linkedCts.CancelAfter(timeout);
            var address = new Uri(vaultAddress, "/v1/sys/health");
            using var response = await _httpClient.GetAsync(address, linkedCts.Token).ConfigureAwait(false);
            var alive = HealthyCodes.Contains(response.StatusCode);
            var description = alive
                ? $"Vault node responding (sys/health {(int)response.StatusCode})."
                : $"Vault sys/health returned {(int)response.StatusCode}.";
            return new VaultProbeResult(alive, response.StatusCode, Stopwatch.GetElapsedTime(started), description);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            return new VaultProbeResult(
                Alive: false,
                StatusCode: null,
                Duration: Stopwatch.GetElapsedTime(started),
                Description: $"Vault sys/health unreachable: {Observability.SensitiveDataRedactor.Redact(exception.Message)}");
        }
    }
}

/// <summary>
/// Optional Vault dependency check. Registered only when Vault integration
/// is enabled for the service. Optional by default (Degraded on failure,
/// tagged <c>diagnostics</c>); when <c>Vault:Required=true</c> it is also
/// tagged <c>ready</c> with Unhealthy failure semantics so a broken secret
/// source correctly blocks traffic admission.
/// </summary>
public sealed class VaultHealthCheck : IHealthCheck
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(5);

    private readonly IVaultProbe _probe;
    private readonly Uri _vaultAddress;
    private readonly bool _required;

    public VaultHealthCheck(IVaultProbe probe, Uri vaultAddress, bool required)
    {
        _probe = probe;
        _vaultAddress = vaultAddress;
        _required = required;
    }

    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        var timeout = context.Registration.Timeout > TimeSpan.Zero
            ? context.Registration.Timeout
            : DefaultTimeout;

        var result = await _probe.ProbeAsync(_vaultAddress, timeout, cancellationToken).ConfigureAwait(false);
        var data = new Dictionary<string, object>
        {
            ["dependency"] = "vault",
            ["required"] = _required,
            ["durationMs"] = Math.Round(result.Duration.TotalMilliseconds, 2)
        };
        if (result.StatusCode is not null)
            data["statusCode"] = (int)result.StatusCode.Value;

        if (result.Alive)
            return HealthCheckResult.Healthy(result.Description, data);

        return _required
            ? HealthCheckResult.Unhealthy(result.Description, exception: null, data)
            : HealthCheckResult.Degraded(result.Description, exception: null, data);
    }
}

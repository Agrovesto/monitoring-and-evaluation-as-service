using System.Diagnostics;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Agrovesto.Backend.API.Health;

/// <summary>
/// Minimal, side-effect-free SQL Server probe abstraction
/// (<c>SELECT 1</c> with an explicit timeout, honoring cancellation).
/// Kept injectable so destination tests exercise identical check logic
/// without a live database.
/// </summary>
public interface ISqlConnectionProbe
{
    Task<SqlProbeResult> ProbeAsync(string connectionString, TimeSpan timeout, CancellationToken cancellationToken);
}

public sealed record SqlProbeResult(bool Succeeded, TimeSpan Duration, string? SanitizedError);

public sealed class SqlConnectionProbe : ISqlConnectionProbe
{
    public const string HealthQuery = "SELECT 1";

    public async Task<SqlProbeResult> ProbeAsync(
        string connectionString,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        try
        {
            var builder = new SqlConnectionStringBuilder(connectionString)
            {
                ConnectTimeout = Math.Max(1, (int)Math.Ceiling(timeout.TotalSeconds))
            };

            await using var connection = new SqlConnection(builder.ConnectionString);
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = new SqlCommand(HealthQuery, connection)
            {
                CommandTimeout = Math.Max(1, (int)Math.Ceiling(timeout.TotalSeconds))
            };
            await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            return new SqlProbeResult(true, Stopwatch.GetElapsedTime(started), null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            // The raw exception may contain server names/credential hints;
            // keep only a sanitized, pattern-scrubbed message.
            return new SqlProbeResult(false, Stopwatch.GetElapsedTime(started), Sanitize(exception.Message));
        }
    }

    internal static string Sanitize(string? message) =>
        Observability.SensitiveDataRedactor.Redact(message);
}

/// <summary>
/// Required readiness check against the application's primary SQL Server
/// database (tagged <c>ready</c>). Bounded to five seconds by default (the
/// reference dependency timeout), side-effect free (<c>SELECT 1</c>) and
/// honoring the caller's cancellation token. A missing connection string is
/// an immediate Unhealthy — a required dependency must never collapse into
/// a passing "Degraded".
/// </summary>
public sealed class SqlServerReadyHealthCheck : IHealthCheck
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(5);

    private readonly ISqlConnectionProbe _probe;
    private readonly IConfiguration _configuration;

    public SqlServerReadyHealthCheck(ISqlConnectionProbe probe, IConfiguration configuration)
    {
        _probe = probe;
        _configuration = configuration;
    }

    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        var connectionString = _configuration.GetConnectionString("DefaultConnection");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return HealthCheckResult.Unhealthy(
                "SQL Server connection string 'ConnectionStrings:DefaultConnection' is not configured.");
        }

        var timeout = context.Registration.Timeout > TimeSpan.Zero
            ? context.Registration.Timeout
            : DefaultTimeout;

        var result = await _probe.ProbeAsync(connectionString, timeout, cancellationToken).ConfigureAwait(false);
        var data = new Dictionary<string, object>
        {
            ["dependency"] = "sql-server",
            ["required"] = true,
            ["durationMs"] = Math.Round(result.Duration.TotalMilliseconds, 2)
        };

        return result.Succeeded
            ? HealthCheckResult.Healthy($"SQL Server responded to '{SqlConnectionProbe.HealthQuery}'.", data)
            : HealthCheckResult.Unhealthy(
                $"SQL Server probe failed: {result.SanitizedError}", exception: null, data);
    }
}

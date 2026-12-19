using Agrovesto.Backend.MonitoringEvaluation.API.Configuration;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Agrovesto.Backend.MonitoringEvaluation.API.HealthChecks;

/// <summary>
/// Verifies that secrets were successfully pulled from Vault (or that Vault is disabled, in
/// which case the probe reports Healthy with a clear description so nobody hunts a ghost).
/// </summary>
public sealed class VaultSecretAvailabilityHealthCheck(
    Microsoft.Extensions.Options.IOptions<VaultOptions> options,
    IConfiguration configuration) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var settings = options.Value;

        if (!settings.Enabled)
        {
            return Task.FromResult(HealthCheckResult.Healthy(
                "Vault loading is disabled (Vault:Enabled = false)."));
        }

        if (!settings.IsConfigured)
        {
            var missingSettings = new List<string>();

            if (string.IsNullOrWhiteSpace(settings.Uri))
            {
                missingSettings.Add("Vault:Uri / VAULT_ADDR");
            }

            if (string.IsNullOrWhiteSpace(settings.SecretPath))
            {
                missingSettings.Add("Vault:SecretPath");
            }

            if (string.IsNullOrWhiteSpace(settings.Token)
                && string.IsNullOrWhiteSpace(settings.TokenFile)
                && (string.IsNullOrWhiteSpace(settings.RoleId)
                    || string.IsNullOrWhiteSpace(settings.SecretId)))
            {
                missingSettings.Add(
                    "VAULT_ROLE_ID and VAULT_SECRET_ID (or Vault:Token / Vault:TokenFile)");
            }

            return Task.FromResult(HealthCheckResult.Unhealthy(
                "Vault is enabled but not fully configured. Missing: "
                + string.Join("; ", missingSettings) + "."));
        }

        var snapshot = OptionsTracker.Snapshot();
        var data = new Dictionary<string, object>
        {
            ["secret_path"] = settings.SecretPath,
            ["mount_point"] = settings.MountPoint,
            ["last_success"] = snapshot.LastSuccess?.ToString("O") ?? "never",
            ["last_attempt"] = snapshot.LastAttempt?.ToString("O") ?? "never",
            ["last_duration_ms"] = snapshot.LastDuration?.TotalMilliseconds ?? 0,
            ["secret_count"] = snapshot.SecretCount
        };

        if (snapshot.LastError is not null)
        {
            data["last_error"] = "Vault secret loading failed; inspect application logs.";
        }

        if (snapshot.LastSuccess is null)
        {
            return Task.FromResult(HealthCheckResult.Unhealthy(
                "Secrets have never been loaded from Vault.", data: data));
        }

        var missing = RequiredKeyValidator.FindMissing(configuration, settings.RequiredKeysArray);
        if (missing.Count > 0)
        {
            data["missing_keys"] = missing;
            return Task.FromResult(HealthCheckResult.Unhealthy(
                "Required configuration keys are missing after Vault load: " + string.Join(", ", missing),
                data: data));
        }

        if (!snapshot.IsRecentSuccess)
        {
            return Task.FromResult(HealthCheckResult.Degraded(
                "Last successful Vault load is older than the health cache window.", data: data));
        }

        return Task.FromResult(HealthCheckResult.Healthy(
            $"Secrets loaded from {settings.MountPoint}/{settings.SecretPath}.", data));
    }
}

namespace Agrovesto.Backend.MonitoringEvaluation.API.Configuration;

/// <summary>
/// Bound from the <c>Vault</c> configuration section. The secret path is expected to be
/// set per environment in <c>appsettings.json</c> / <c>appsettings.{Environment}.json</c>
/// (or supplied as <c>NOMAOS_Vault__SecretPath</c>) so nothing is hardcoded.
/// </summary>
public sealed class VaultOptions
{
    public const string SectionName = "Vault";

    /// <summary>Turn Vault loading on or off (health check still reports the state).</summary>
    public bool Enabled { get; set; }

    /// <summary>Vault base address, e.g. <c>https://dev-vault.agrovesto.com</c>.</summary>
    public string Uri { get; set; } = string.Empty;

    /// <summary>Base64-encoded UTF-8 AppRole role id. Preferred source: <c>VAULT_ROLE_ID</c>.</summary>
    public string RoleId { get; set; } = string.Empty;

    /// <summary>Base64-encoded UTF-8 AppRole secret id. Preferred source: <c>VAULT_SECRET_ID</c>.</summary>
    public string SecretId { get; set; } = string.Empty;

    /// <summary>Vault authentication method: approle (default) or aws.</summary>
    public string AuthMethod { get; set; } = "approle";

    /// <summary>Vault AWS auth role mapped to this ECS task role.</summary>
    public string AwsRole { get; set; } = string.Empty;

    /// <summary>Region used to sign the regional STS GetCallerIdentity request.</summary>
    public string AwsRegion { get; set; } = string.Empty;

    /// <summary>Anti-replay server ID configured on the Vault AWS auth mount.</summary>
    public string AwsIamServerId { get; set; } = string.Empty;

    /// <summary>Optional token; replaces AppRole login when supplied (local debugging / CI).</summary>
    public string? Token { get; set; }

    /// <summary>Optional path to a file containing the token (injected by the platform).</summary>
    public string? TokenFile { get; set; }

    /// <summary>KV mount point.</summary>
    public string MountPoint { get; set; } = "kv";

    /// <summary>
    /// Secret path within the mount, e.g. <c>moneval/staging/appsettings</c>.
    /// Must not include the mount point.
    /// </summary>
    public string SecretPath { get; set; } = string.Empty;

    /// <summary>This service requires KV v2; its API nests values under <c>data.data</c>.</summary>
    public int KvVersion { get; set; } = 2;

    /// <summary>Abort startup when secrets cannot be loaded. Recommended in staging/prod.</summary>
    public bool FailOnError { get; set; }

    /// <summary>Optional <c>HashiCorp.Vault</c> namespace header, for Vault Enterprise.</summary>
    public string? Namespace { get; set; }

    /// <summary>How long a successful load stays valid for the health check.</summary>
    public int HealthCacheSeconds { get; set; } = 30;

    /// <summary>Configuration keys that must exist, e.g. <c>Jwt:Key</c>. Format <c>a;b;c</c>.</summary>
    public string? RequiredKeys { get; set; }

    public string[] RequiredKeysArray =>
        (RequiredKeys ?? string.Empty)
        .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    internal void EnsureSupportedKvVersion()
    {
        if (KvVersion != 2)
        {
            throw new VaultConfigurationException(
                "Moneval requires a Vault KV v2 mount (Vault:KvVersion must be 2).");
        }
    }

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(Uri)
        && !string.IsNullOrWhiteSpace(SecretPath)
        && (!string.IsNullOrWhiteSpace(Token)
            || !string.IsNullOrWhiteSpace(TokenFile)
            || (AuthMethod.Equals("aws", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(AwsRole)
                && !string.IsNullOrWhiteSpace(AwsRegion)
                && !string.IsNullOrWhiteSpace(AwsIamServerId))
            || (AuthMethod.Equals("approle", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(RoleId)
                && !string.IsNullOrWhiteSpace(SecretId)));
}

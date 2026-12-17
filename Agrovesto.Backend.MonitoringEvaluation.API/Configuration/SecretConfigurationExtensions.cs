using Microsoft.Extensions.Configuration;

namespace Agrovesto.Backend.MonitoringEvaluation.API.Configuration;

/// <summary>
/// Adds a reloadable in-memory configuration source so secrets fetched from Vault can be
/// merged into configuration without rebuilding it. Values added through this provider win
/// over appsettings*.json but lose to environment variables added by the host.
/// </summary>
public static class SecretConfigurationExtensions
{
    /// <summary>
    /// Merges flattened secret values into <paramref name="configuration"/>. Non-empty
    /// existing values remain authoritative; empty appsettings placeholders are treated as unset.
    /// </summary>
    /// <remarks>
    /// Takes ConfigurationManager specifically because merging has to mutate the live
    /// configuration the host is using: ConfigurationManager is both the built
    /// configuration and an IConfigurationBuilder, so AddInMemoryCollection appends to
    /// the same instance. Rebuilding an IConfigurationRoot instead would hand back a new
    /// object that the caller never sees, and Vault secrets would silently never apply.
    /// </remarks>
    public static void MergeSecrets(this ConfigurationManager configuration,
        IEnumerable<KeyValuePair<string, string?>> secrets)
    {
        var overlay = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

        foreach (var (key, value) in secrets)
        {
            if (string.IsNullOrWhiteSpace(key))
            {
                continue;
            }

            // Treat empty appsettings placeholders as unset so Vault can provide
            // real values (for example CorsOrigins or an OTLP endpoint). Non-empty
            // environment/command-line values remain authoritative.
            if (string.IsNullOrWhiteSpace(configuration[key]))
            {
                overlay[key] = value;
            }
        }

        if (overlay.Count == 0)
        {
            return;
        }

        configuration.AddInMemoryCollection(overlay);
    }

    /// <summary>Returns the first non-empty value for any of the supplied keys.</summary>
    public static string? FirstValue(this IConfiguration configuration, params string[] keys)
        => keys.Select(configuration.GetNonEmpty).FirstOrDefault(value => value is not null);

    private static string? GetNonEmpty(this IConfiguration configuration, string key)
        => string.IsNullOrWhiteSpace(configuration[key]) ? null : configuration[key];
}

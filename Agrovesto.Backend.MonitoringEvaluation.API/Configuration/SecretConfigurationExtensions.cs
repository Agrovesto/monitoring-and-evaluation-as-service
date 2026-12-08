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
    /// Merges flattened secret values into <paramref name="configuration"/>. Existing keys are
    /// never overwritten: local overrides stay authoritative.
    /// </summary>
    /// <remarks>
    /// Takes <see cref="IConfigurationBuilder"/> — not the concrete ConfigurationManager —
    /// because the only members used are the indexer and AddInMemoryCollection. That also
    /// lets tests pass a root built by ConfigurationBuilder.
    /// </remarks>
    public static void MergeSecrets(this IConfigurationBuilder configuration,
        IEnumerable<KeyValuePair<string, string?>> secrets)
    {
        var overlay = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

        foreach (var (key, value) in secrets)
        {
            if (string.IsNullOrWhiteSpace(key))
            {
                continue;
            }

            // IConfiguration has no HasKey member; probing the value gives the same
            // answer (a present-but-empty secret still wins over the base config).
            if (configuration[key] is null)
            {
                overlay[key] = value;
            }
        }

        if (overlay.Count > 0)
        {
            configuration.AddInMemoryCollection(overlay);
        }
    }

    /// <summary>Returns the first non-empty value for any of the supplied keys.</summary>
    public static string? FirstValue(this IConfiguration configuration, params string[] keys)
        => keys.Select(configuration.GetNonEmpty).FirstOrDefault(value => value is not null);

    private static string? GetNonEmpty(this IConfiguration configuration, string key)
        => string.IsNullOrWhiteSpace(configuration[key]) ? null : configuration[key];
}

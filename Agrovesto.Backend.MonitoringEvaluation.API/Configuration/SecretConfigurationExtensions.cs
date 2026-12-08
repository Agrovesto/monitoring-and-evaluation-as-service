using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Memory;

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
    /// Built on <see cref="IConfigurationRoot"/> rather than the concrete
    /// ConfigurationManager: a root exposes both the indexer needed to detect existing
    /// keys and <see cref="IConfigurationRoot.Providers"/> — appending a provider source
    /// is equivalent to AddInMemoryCollection. That also lets tests pass a root built by
    /// ConfigurationBuilder.
    /// </remarks>
    public static void MergeSecrets(this IConfigurationRoot configuration,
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

        if (overlay.Count == 0)
        {
            return;
        }

        // Append a source at the end so the overlay wins over appsettings, matching what
        // AddInMemoryCollection would do. Providers takes provider *sources*, not
        // providers, so hand it a source rather than a built configuration.
        configuration.Providers.Add(new MemoryConfigurationSource { InitialData = overlay });
        configuration.Reload();
    }

    /// <summary>Returns the first non-empty value for any of the supplied keys.</summary>
    public static string? FirstValue(this IConfiguration configuration, params string[] keys)
        => keys.Select(configuration.GetNonEmpty).FirstOrDefault(value => value is not null);

    private static string? GetNonEmpty(this IConfiguration configuration, string key)
        => string.IsNullOrWhiteSpace(configuration[key]) ? null : configuration[key];
}

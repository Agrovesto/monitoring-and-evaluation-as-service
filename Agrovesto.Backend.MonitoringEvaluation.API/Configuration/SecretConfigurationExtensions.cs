using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.CommandLine;
using Microsoft.Extensions.Configuration.EnvironmentVariables;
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
    /// Inserts Vault values after JSON defaults and user secrets, but before environment
    /// variables and command-line arguments. Explicit runtime overrides therefore win.
    /// </summary>
    public static void MergeSecrets(this ConfigurationManager configuration,
        IEnumerable<KeyValuePair<string, string?>> secrets)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(secrets);

        var overlay = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in secrets)
        {
            if (!string.IsNullOrWhiteSpace(key))
            {
                overlay[key] = value;
            }
        }

        if (overlay.Count == 0)
        {
            return;
        }

        var insertionIndex = configuration.Sources.Count;
        for (var index = 0; index < configuration.Sources.Count; index++)
        {
            var source = configuration.Sources[index];
            var isUserSecretsSource = string.Equals(
                source.GetType().Name,
                "UserSecretsConfigurationSource",
                StringComparison.Ordinal);

            if (isUserSecretsSource
                || source is EnvironmentVariablesConfigurationSource
                || source is CommandLineConfigurationSource)
            {
                insertionIndex = index;
                break;
            }
        }

        configuration.Sources.Insert(insertionIndex, new MemoryConfigurationSource
        {
            InitialData = overlay
        });
    }

    /// <summary>Returns the first non-empty value for any of the supplied keys.</summary>
    public static string? FirstValue(this IConfiguration configuration, params string[] keys)
        => keys.Select(configuration.GetNonEmpty).FirstOrDefault(value => value is not null);

    private static string? GetNonEmpty(this IConfiguration configuration, string key)
        => string.IsNullOrWhiteSpace(configuration[key]) ? null : configuration[key];
}

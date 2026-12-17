using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.CommandLine;
using Microsoft.Extensions.Configuration.EnvironmentVariables;
using Microsoft.Extensions.Configuration.Memory;
using Microsoft.Extensions.Configuration.UserSecrets;

namespace Agrovesto.Backend.MonitoringEvaluation.API.Configuration;

/// <summary>
/// Inserts a reloadable in-memory configuration source for Vault secrets. Precedence is
/// appsettings*.json < Vault < user-secrets < environment variables < command-line values.
/// </summary>
public static class SecretConfigurationExtensions
{
    /// <summary>
    /// Adds flattened Vault values after JSON defaults but before user-secrets, environment
    /// variables and command-line values. This preserves the intended precedence:
    /// explicit local/runtime overrides win, Vault wins over JSON defaults and empty placeholders.
    /// </summary>
    /// <remarks>
    /// ConfigurationManager rebuilds its providers when a source is inserted. Inserting
    /// rather than appending is important: appsettings commonly contains empty values such
    /// as OpenTelemetry:Endpoint and CorsOrigins which Vault must be allowed to populate.
    /// </remarks>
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

        // The default WebApplication configuration order puts JSON first, followed by
        // user-secrets (Development), environment variables, and command-line values.
        // Insert before the first explicit override provider so all of them keep precedence.
        var insertionIndex = configuration.Sources.Count;
        for (var index = 0; index < configuration.Sources.Count; index++)
        {
            if (configuration.Sources[index] is UserSecretsConfigurationSource
                or EnvironmentVariablesConfigurationSource
                or CommandLineConfigurationSource)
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

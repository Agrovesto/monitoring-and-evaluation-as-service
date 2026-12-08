using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Memory;

namespace Agrovesto.Backend.MonitoringEvaluation.API.Configuration;

/// <summary>
/// A reloadable in-memory configuration provider whose values can be swapped atomically.
/// Used by the optional background Vault refresher.
/// </summary>
public sealed class SecretConfigurationProvider : ConfigurationProvider
{
    private readonly IReadOnlyDictionary<string, string?> _initial;

    public SecretConfigurationProvider(string prefix, IReadOnlyDictionary<string, string?> initial)
    {
        _initial = initial;
        Prefix = prefix;

        foreach (var pair in initial)
        {
            Data[pair.Key] = pair.Value;
        }
    }

    /// <summary>Optional key prefix (empty in normal use).</summary>
    public string Prefix { get; }

    public void Replace(IReadOnlyDictionary<string, string?> values)
    {
        Data = new Dictionary<string, string?>(values, StringComparer.OrdinalIgnoreCase);
        OnReload();
    }
}

/// <summary>Extension point used by the reloadable Vault refresher.</summary>
public static class SecretConfigurationBuilderExtensions
{
    public static IConfigurationBuilder AddSecretConfigurationSource(
        this IConfigurationBuilder builder,
        IReadOnlyDictionary<string, string?> secrets)
    {
        return builder.Add(new SecretConfigurationSource(secrets));
    }

    internal sealed class SecretConfigurationSource(IReadOnlyDictionary<string, string?> secrets)
        : IConfigurationSource
    {
        public IConfigurationProvider Build(IConfigurationBuilder builder)
            => new SecretConfigurationProvider(ConfigurationPath.Empty, secrets);
    }
}

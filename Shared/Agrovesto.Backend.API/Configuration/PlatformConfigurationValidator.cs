namespace Agrovesto.Backend.API.Configuration;

/// <summary>
/// Fail-fast validation of required startup configuration, with safe,
/// actionable errors (key names only — values never appear in messages or
/// logs) and bounded behavior (one pass, immediate stop — no retries).
/// Development is warning-free by design: local/CI runs must work without
/// live cloud dependencies, while production must never boot with fake or
/// missing mandatory configuration.
/// </summary>
public static class PlatformConfigurationValidator
{
    public static readonly string[] ProductionRequiredKeys =
    [
        "ConnectionStrings:DefaultConnection",
        "Jwt:Key",
        "Jwt:Issuer",
        "Jwt:Audience"
    ];

    public static IReadOnlyList<string> FindMissingKeys(IConfiguration configuration, IEnumerable<string> requiredKeys)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var missing = new List<string>();
        foreach (var key in requiredKeys)
        {
            if (string.IsNullOrWhiteSpace(configuration[key]))
                missing.Add(key);
        }
        return missing;
    }

    public static void ValidateRequiredConfiguration(IConfiguration configuration, IHostEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(environment);

        if (environment.IsDevelopment())
            return;

        var missing = FindMissingKeys(configuration, ProductionRequiredKeys);
        if (missing.Count > 0)
        {
            throw new InvalidOperationException(
                "Missing required configuration for a non-development environment: " +
                string.Join(", ", missing) + ". Provide the values via environment variables " +
                "(NOMAOS_*-prefixed or standard), the container env file, or the Vault KV payload. " +
                "See docs/operations.md#configuration.");
        }
    }
}

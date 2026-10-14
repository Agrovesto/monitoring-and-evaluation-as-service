using Agrovesto.Backend.API.Observability;
using VaultSharp;
using VaultSharp.Extensions.Configuration;
using VaultSharp.V1.AuthMethods.AppRole;

namespace Agrovesto.Backend.API.Configuration;

/// <summary>
/// Effective Vault integration settings for this service. Vault is an
/// environment-scoped, opt-in configuration source:
///  - Development: disabled by default (explicit <c>Vault:Enabled=true</c>
///    required) so local/CI runs never need live cloud dependencies.
///  - Other environments: enabled when all four VAULT_* variables are
///    present (VAULT_ADDR / VAULT_ROLE_ID / VAULT_SECRET_ID /
///    VAULT_SECRET_PATH), matching the platform's operating contract.
/// <c>Vault:Required</c> (default: true outside Development) turns a broken
/// Vault integration into a bounded startup failure instead of a silently
/// half-configured service.
/// </summary>
public sealed record VaultSettings
{
    public const string SectionName = "Vault";
    public const string DefaultKvMount = "kv";
    public const int DefaultReloadIntervalSeconds = 60;

    public bool Enabled { get; init; }
    public bool ExplicitlyEnabled { get; init; }
    public bool Required { get; init; }
    public string? Address { get; init; }
    public string? RoleId { get; init; }
    public string SecretId { get; init; } = "";
    public string? SecretPath { get; init; }
    public string KvMount { get; init; } = DefaultKvMount;
    public int ReloadIntervalSeconds { get; init; } = DefaultReloadIntervalSeconds;

    public bool HasAnyCredential =>
        !string.IsNullOrWhiteSpace(Address) || !string.IsNullOrWhiteSpace(RoleId) ||
        !string.IsNullOrWhiteSpace(SecretId) || !string.IsNullOrWhiteSpace(SecretPath);

    public bool HasAllCredentials =>
        !string.IsNullOrWhiteSpace(Address) && !string.IsNullOrWhiteSpace(RoleId) &&
        !string.IsNullOrWhiteSpace(SecretId) && !string.IsNullOrWhiteSpace(SecretPath);

    public IReadOnlyList<string> MissingVariables()
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(Address)) missing.Add("VAULT_ADDR");
        if (string.IsNullOrWhiteSpace(RoleId)) missing.Add("VAULT_ROLE_ID");
        if (string.IsNullOrWhiteSpace(SecretId)) missing.Add("VAULT_SECRET_ID");
        if (string.IsNullOrWhiteSpace(SecretPath)) missing.Add("VAULT_SECRET_PATH");
        return missing;
    }

    public static VaultSettings FromConfiguration(IConfiguration configuration, IHostEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(environment);

        var section = configuration.GetSection(SectionName);
        var explicitlyEnabled = section.GetValue<bool?>("Enabled");
        var required = section.GetValue<bool?>("Required") ?? !environment.IsDevelopment();

        var settings = new VaultSettings
        {
            ExplicitlyEnabled = explicitlyEnabled == true,
            Required = required,
            Address = EmptyToNull(configuration["VAULT_ADDR"]),
            RoleId = EmptyToNull(configuration["VAULT_ROLE_ID"]),
            SecretId = EmptyToNull(configuration["VAULT_SECRET_ID"]) ?? "",
            SecretPath = EmptyToNull(configuration["VAULT_SECRET_PATH"]),
            KvMount = EmptyToNull(configuration["VAULT_KV_MOUNT"]) ?? DefaultKvMount,
            ReloadIntervalSeconds = Math.Max(5,
                section.GetValue<int?>("ReloadIntervalSeconds") ?? DefaultReloadIntervalSeconds)
        };

        return settings with
        {
            Enabled = explicitlyEnabled ?? (!environment.IsDevelopment() && settings.HasAllCredentials)
        };

        static string? EmptyToNull(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
    }
}

public sealed record VaultLoadReport(
    VaultSettings Settings,
    bool ProviderAdded,
    int LoadedKeyCount,
    string? ValidationMessage);

public static class VaultConfigurationExtensions
{
    /// <summary>
    /// Adds the Vault KV provider (AppRole auth, KV v2) as the LAST
    /// configuration source, so Vault values win over appsettings and
    /// process environment variables — the documented precedence contract.
    /// The provider reloads on a 60-second poll by default
    /// (<c>Vault:ReloadIntervalSeconds</c>).
    ///
    /// When Vault is "required" the payload is additionally read once with
    /// the application's own AppRole at startup: a healthy anonymous
    /// sys/health endpoint alone does not prove the role can authenticate
    /// or read the required path. Failures are sanitized (no credential
    /// material) and bounded by an HTTP timeout.
    /// </summary>
    public static VaultLoadReport AddVaultConfigurationIfEnabled(
        this WebApplicationBuilder builder,
        Serilog.ILogger bootstrapLogger)
    {
        ArgumentNullException.ThrowIfNull(builder);

        var settings = VaultSettings.FromConfiguration(builder.Configuration, builder.Environment);

        if (!settings.Enabled && !settings.ExplicitlyEnabled)
        {
            return new VaultLoadReport(settings, ProviderAdded: false, LoadedKeyCount: 0,
                ValidationMessage: "Vault integration is not enabled for this environment.");
        }

        if (!settings.HasAllCredentials)
        {
            var missing = string.Join(", ", settings.MissingVariables());
            var message = $"Vault integration is enabled but these variables are missing: {missing}. " +
                          "Configuration falls back to appsettings/environment sources only.";
            if (settings.Required)
            {
                throw new InvalidOperationException(
                    message + " Vault is required in this environment (Vault:Required). " +
                    "Set all VAULT_* variables or explicitly disable Vault (Vault:Enabled=false).");
            }

            bootstrapLogger.Warning("Vault: {Message}", message);
            return new VaultLoadReport(settings, ProviderAdded: false, LoadedKeyCount: 0, ValidationMessage: message);
        }

        if (settings.Required)
        {
            var keyCount = ValidateStartupAccess(settings);
            builder.Configuration.AddVaultConfiguration(
                () => new VaultOptions(
                    settings.Address,
                    new AppRoleAuthMethodInfo(settings.RoleId, settings.SecretId),
                    reloadOnChange: true,
                    reloadCheckIntervalSeconds: settings.ReloadIntervalSeconds),
                settings.SecretPath,
                settings.KvMount);

            return new VaultLoadReport(settings, ProviderAdded: true, LoadedKeyCount: keyCount,
                ValidationMessage: $"Vault KV '{settings.KvMount}/{settings.SecretPath}' validated and loaded ({keyCount} keys).");
        }

        builder.Configuration.AddVaultConfiguration(
            () => new VaultOptions(
                settings.Address,
                new AppRoleAuthMethodInfo(settings.RoleId, settings.SecretId),
                reloadOnChange: true,
                reloadCheckIntervalSeconds: settings.ReloadIntervalSeconds),
            settings.SecretPath,
            settings.KvMount);

        return new VaultLoadReport(settings, ProviderAdded: true, LoadedKeyCount: 0,
            ValidationMessage: "Vault provider added (not required — startup payload validation skipped).");
    }

    /// <summary>
    /// Performs a single authenticated KV v2 read with the service AppRole,
    /// bounded by the Vault client's service timeout. Returns the number of
    /// top-level keys found. Throws <see cref="InvalidOperationException"/>
    /// with a sanitized message when access fails.
    /// </summary>
    internal static int ValidateStartupAccess(VaultSettings settings)
    {
        try
        {
            var clientSettings = new VaultClientSettings(
                settings.Address,
                new AppRoleAuthMethodInfo(settings.RoleId, settings.SecretId))
            {
                VaultServiceTimeout = TimeSpan.FromSeconds(15)
            };
            IVaultClient client = new VaultClient(clientSettings);
            var secret = client.V1.Secrets.KeyValue.V2
                .ReadSecretAsync(path: settings.SecretPath, mountPoint: settings.KvMount)
                .GetAwaiter().GetResult();

            if (secret?.Data?.Data is null)
            {
                throw new InvalidOperationException(
                    $"Vault path '{settings.KvMount}/{settings.SecretPath}' is empty or not a KV v2 secret.");
            }

            return secret.Data.Data.Keys.Count;
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw new InvalidOperationException(
                "Vault startup validation failed: the service AppRole could not read " +
                $"'{settings.KvMount}/{settings.SecretPath}'. " +
                SensitiveDataRedactor.Redact(exception.Message),
                exception);
        }
    }
}

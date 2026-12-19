using Agrovesto.Backend.MonitoringEvaluation.API.Observability;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using VaultSharp;
using VaultSharp.V1.AuthMethods.AppRole;
using VaultSharp.V1.AuthMethods.Token;

namespace Agrovesto.Backend.MonitoringEvaluation.API.Configuration;

/// <summary>
/// Loads secrets from HashiCorp Vault KV v2 into <see cref="IConfiguration"/> before the
/// rest of the host is built.
///
/// Precedence, highest wins:
///   1. anything already present in configuration (env vars, command line, user secrets),
///   2. Vault values,
///   3. appsettings*.json.
///
/// That ordering means a developer can always override one key locally with
/// <c>NOMAOS_Jwt__Key=...</c> without chasing Vault.
/// </summary>
public static class VaultConfigurationExtensions
{
    /// <summary>
    /// Binds <see cref="VaultOptions"/> from configuration, merges the secret into
    /// <paramref name="configuration"/>, and returns the options that were used so they can be
    /// re-registered with the DI container.
    /// </summary>
    public static async Task<VaultOptions> BindAndLoadVaultAsync(
        this ConfigurationManager configuration,
        IHostEnvironment environment)
    {
        var options = configuration.GetSection(VaultOptions.SectionName).Get<VaultOptions>()
                      ?? new VaultOptions();

        ApplyEnvironmentOverrides(options);

        if (!options.Enabled)
        {
            // moneval.vault.enabled is documented as "1 when Vault loading is enabled",
            // so the disabled path records 0, not 1.
            MonevalTelemetry.VaultEnabled.Add(0,
                new KeyValuePair<string, object?>("vault.path", "disabled"));
            return options;
        }

        options.EnsureSupportedKvVersion();

        if (!options.IsConfigured)
        {
            var message = options.AuthMethod.Equals("aws", StringComparison.OrdinalIgnoreCase)
                ? "AWS IAM role, region, server ID, address or secret path"
                : options.SecretId is "" ? "role/secret credentials" : "credentials";
            throw new VaultConfigurationException(
                $"Vault is enabled but not configured ({message} missing). " +
                "Set VAULT_ADDR / VAULT_ROLE_ID / VAULT_SECRET_ID (or Vault:Uri, Vault:SecretPath) " +
                "or disable Vault:Enabled.");
        }

        MonevalTelemetry.VaultEnabled.Add(1,
            new KeyValuePair<string, object?>("vault.path", options.SecretPath));

        var started = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var client = VaultClientFactory.Create(options);
            var secrets = await ReadSecretAsync(client, options, cancellationToken: default);
            configuration.MergeSecrets(secrets);
            OptionsTracker.Update(options, success: true, started.Elapsed, secrets.Count,
                error: null);
        }
        catch (Exception ex) when (!options.FailOnError)
        {
            // Fail soft: log loudly, keep serving with appsettings/env values.
            OptionsTracker.Update(options, success: false, started.Elapsed, 0, ex);
            Console.Error.WriteLine(
                $"[vault] Unable to load kv/{options.MountPoint}/{options.SecretPath}: {ex.Message}. " +
                "Continuing with local configuration (Vault:FailOnError = false).");
        }

        return options;
    }

    /// <summary>
    /// Applies the conventional environment-variable overrides used by every Agrovesto service.
    /// Explicit <c>Vault:*</c> configuration always wins; these only fill blanks.
    /// </summary>
    public static void ApplyEnvironmentOverrides(VaultOptions options)
    {
        options.Uri = FirstNonEmpty(
            options.Uri,
            Environment.GetEnvironmentVariable("VAULT_ADDR"));

        options.RoleId = FirstNonEmpty(
            options.RoleId,
            Environment.GetEnvironmentVariable("VAULT_ROLE_ID"));

        options.SecretId = FirstNonEmpty(
            options.SecretId,
            Environment.GetEnvironmentVariable("VAULT_SECRET_ID"));

        options.Token = FirstNonEmpty(
            options.Token,
            Environment.GetEnvironmentVariable("VAULT_TOKEN"));

        options.AuthMethod = FirstNonEmpty(
            options.AuthMethod,
            Environment.GetEnvironmentVariable("VAULT_AUTH_METHOD"),
            Environment.GetEnvironmentVariable("NOMAOS_Vault__AuthMethod"));

        options.AwsRole = FirstNonEmpty(
            options.AwsRole,
            Environment.GetEnvironmentVariable("VAULT_AWS_ROLE"),
            Environment.GetEnvironmentVariable("NOMAOS_Vault__AwsRole"));

        options.AwsRegion = FirstNonEmpty(
            options.AwsRegion,
            Environment.GetEnvironmentVariable("VAULT_AWS_REGION"),
            Environment.GetEnvironmentVariable("NOMAOS_Vault__AwsRegion"),
            Environment.GetEnvironmentVariable("AWS_REGION"));

        options.AwsIamServerId = FirstNonEmpty(
            options.AwsIamServerId,
            Environment.GetEnvironmentVariable("VAULT_AWS_IAM_SERVER_ID"),
            Environment.GetEnvironmentVariable("NOMAOS_Vault__AwsIamServerId"));
    }


    /// <summary>
    /// Registers the complete Vault configuration resolved and used during startup.
    /// Health checks must observe the same URI, credentials and policy options as the
    /// successful startup read.
    /// </summary>
    public static IServiceCollection ConfigureResolvedVaultOptions(
        this IServiceCollection services,
        VaultOptions resolvedOptions)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(resolvedOptions);

        services.Configure<VaultOptions>(options =>
        {
            options.Enabled = resolvedOptions.Enabled;
            options.Uri = resolvedOptions.Uri;
            options.RoleId = resolvedOptions.RoleId;
            options.SecretId = resolvedOptions.SecretId;
            options.AuthMethod = resolvedOptions.AuthMethod;
            options.AwsRole = resolvedOptions.AwsRole;
            options.AwsRegion = resolvedOptions.AwsRegion;
            options.AwsIamServerId = resolvedOptions.AwsIamServerId;
            options.Token = resolvedOptions.Token;
            options.TokenFile = resolvedOptions.TokenFile;
            options.MountPoint = resolvedOptions.MountPoint;
            options.SecretPath = resolvedOptions.SecretPath;
            options.KvVersion = resolvedOptions.KvVersion;
            options.FailOnError = resolvedOptions.FailOnError;
            options.Namespace = resolvedOptions.Namespace;
            options.HealthCacheSeconds = resolvedOptions.HealthCacheSeconds;
            options.RequiredKeys = resolvedOptions.RequiredKeys;
        });

        return services;
    }

    /// <summary>Reads the configured secret and flattens it into configuration key/value pairs.</summary>
    public static async Task<Dictionary<string, string?>> ReadSecretAsync(
        IVaultClient client,
        VaultOptions options,
        CancellationToken cancellationToken)
    {
        var path = options.SecretPath.TrimStart('/');
        var mount = options.MountPoint.Trim('/');

        if (path.StartsWith(mount + "/", StringComparison.OrdinalIgnoreCase))
        {
            path = path[(mount.Length + 1)..];
        }

        // VaultSharp's V2.ReadSecretAsync has no cancellationToken parameter, so the
        // 10s budget is enforced by racing the read against Task.Delay instead.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));

        var readTask = client.V1.Secrets.KeyValue.V2.ReadSecretAsync(path, mountPoint: mount);
        var secret = await readTask
            .WaitAsync(TimeSpan.FromSeconds(10), timeout.Token)
            .ConfigureAwait(false);

        var raw = secret?.Data?.Data
            ?? throw new VaultConfigurationException(
                $"Vault returned no data for kv/{mount}/{path}.");

        return ConfigurationFlattener.Flatten(raw);
    }

    private static string FirstNonEmpty(params string?[] values)
        => values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? string.Empty;
}

/// <summary>
/// Flattens nested Vault JSON into <c>:</c>-separated configuration keys, e.g.
/// <c>{ "Jwt": { "Key": "x" } }</c> becomes <c>Jwt:Key</c>. Arrays use index keys so
/// <c>CorsOrigins</c> style lists can be expressed either as a comma string or an array.
/// </summary>
public static class ConfigurationFlattener
{
    // VaultSharp's kv/v2 payload is an IDictionary<string, object>, not the readonly
    // interface, so accept the broadest shape callers actually have.
    public static Dictionary<string, string?> Flatten(IEnumerable<KeyValuePair<string, object>> source)
    {
        var result = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in source)
        {
            FlattenValue(pair.Key, pair.Value, result);
        }

        return result;
    }

    private static void FlattenValue(string prefix, object? value, IDictionary<string, string?> result)
    {
        switch (value)
        {
            case null:
                result[prefix] = null;
                break;
            // VaultSharp hands nested objects back as IDictionary, not the readonly
            // interface, so match both or nested secrets flatten to a type name.
            case IDictionary<string, object> mutable:
                foreach (var pair in mutable)
                {
                    FlattenValue($"{prefix}:{pair.Key}", pair.Value, result);
                }

                break;
            case IReadOnlyDictionary<string, object> dictionary:
                foreach (var pair in dictionary)
                {
                    FlattenValue($"{prefix}:{pair.Key}", pair.Value, result);
                }

                break;
            case string text:
                result[prefix] = text;
                break;
            case bool flag:
                result[prefix] = flag ? "true" : "false";
                break;
            case System.Text.Json.JsonElement element:
                FlattenJsonElement(prefix, element, result);
                break;
            case IEnumerable<object> list:
                var index = 0;
                foreach (var item in list)
                {
                    FlattenValue($"{prefix}:{index++}", item, result);
                }

                break;
            default:
                result[prefix] = Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture);
                break;
        }
    }

    private static void FlattenJsonElement(string prefix, System.Text.Json.JsonElement element,
        IDictionary<string, string?> result)
    {
        switch (element.ValueKind)
        {
            case System.Text.Json.JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    FlattenJsonElement($"{prefix}:{property.Name}", property.Value, result);
                }

                break;
            case System.Text.Json.JsonValueKind.Array:
                var index = 0;
                foreach (var item in element.EnumerateArray())
                {
                    FlattenJsonElement($"{prefix}:{index++}", item, result);
                }

                break;
            case System.Text.Json.JsonValueKind.Null:
                result[prefix] = null;
                break;
            case System.Text.Json.JsonValueKind.True:
                result[prefix] = "true";
                break;
            case System.Text.Json.JsonValueKind.False:
                result[prefix] = "false";
                break;
            default:
                result[prefix] = element.ToString();
                break;
        }
    }
}

/// <summary>Verifies that the keys this service cannot boot without are present.</summary>
public static class RequiredKeyValidator
{
    public static IReadOnlyList<string> FindMissing(IConfiguration configuration, IEnumerable<string> keys)
        => keys.Where(key => string.IsNullOrWhiteSpace(configuration[key])).ToList();

    public static void EnsurePresent(IConfiguration configuration, IEnumerable<string> keys)
    {
        var missing = FindMissing(configuration, keys);
        if (missing.Count > 0)
        {
            throw new VaultConfigurationException(
                "Required configuration keys are missing: " + string.Join(", ", missing) +
                ". Check the Vault secret (kv/moneval/<env>/appsettings) or the NOMAOS_ environment variables.");
        }
    }
}

public sealed class VaultConfigurationException(string message) : Exception(message);

internal static class VaultClientFactory
{
    public static IVaultClient Create(VaultOptions options)
    {
        if (!string.IsNullOrWhiteSpace(options.Token))
        {
            return new VaultClient(new VaultClientSettings(options.Uri,
                new TokenAuthMethodInfo(options.Token)) { Namespace = options.Namespace });
        }

        if (!string.IsNullOrWhiteSpace(options.TokenFile))
        {
            var token = File.ReadAllText(options.TokenFile).Trim();
            return new VaultClient(new VaultClientSettings(options.Uri,
                new TokenAuthMethodInfo(token)) { Namespace = options.Namespace });
        }

        if (options.AuthMethod.Equals("aws", StringComparison.OrdinalIgnoreCase))
        {
            var awsAuth = VaultAwsIamAuth.Create(options.Uri, options.AwsRole, options.AwsRegion, options.AwsIamServerId);
            return new VaultClient(new VaultClientSettings(options.Uri, awsAuth) { Namespace = options.Namespace });
        }

        var roleId = VaultAppRoleCredentialDecoder.DecodeBase64(options.RoleId, "VAULT_ROLE_ID");
        var secretId = VaultAppRoleCredentialDecoder.DecodeBase64(options.SecretId, "VAULT_SECRET_ID");
        var auth = new AppRoleAuthMethodInfo(roleId, secretId);
        return new VaultClient(new VaultClientSettings(options.Uri, auth) { Namespace = options.Namespace });
    }
}

/// <summary>
/// Decodes the Base64-encoded UTF-8 AppRole credentials documented by this service.
/// The encoded values stay in the runtime environment; only the decoded values are
/// passed to VaultSharp. Errors deliberately identify the setting, never its value.
/// </summary>
public static class VaultAppRoleCredentialDecoder
{
    private static readonly System.Text.UTF8Encoding StrictUtf8 = new(
        encoderShouldEmitUTF8Identifier: false,
        throwOnInvalidBytes: true);

    public static string DecodeBase64(string? encodedValue, string settingName)
    {
        if (string.IsNullOrWhiteSpace(settingName))
        {
            throw new ArgumentException("A setting name is required.", nameof(settingName));
        }

        if (string.IsNullOrWhiteSpace(encodedValue))
        {
            throw new VaultConfigurationException(
                $"{settingName} is required and must be Base64-encoded UTF-8.");
        }

        try
        {
            var bytes = Convert.FromBase64String(encodedValue.Trim());
            var decoded = StrictUtf8.GetString(bytes);

            if (string.IsNullOrWhiteSpace(decoded))
            {
                throw new VaultConfigurationException(
                    $"{settingName} decodes to an empty value.");
            }

            return decoded;
        }
        catch (FormatException)
        {
            throw new VaultConfigurationException(
                $"{settingName} must contain a valid Base64-encoded UTF-8 value.");
        }
        catch (System.Text.DecoderFallbackException)
        {
            throw new VaultConfigurationException(
                $"{settingName} must decode to a valid UTF-8 value.");
        }
    }
}

/// <summary>
/// Remembers the outcome of the last Vault read so the health probe and the status endpoint
/// can report it without hammering Vault on every request.
/// </summary>
public static class OptionsTracker
{
    private static readonly object Gate = new();
    private static DateTimeOffset? _lastSuccess;
    private static DateTimeOffset? _lastAttempt;
    private static TimeSpan _lastDuration;
    private static string? _lastError;
    private static int _secretCount;
    private static int _cacheSeconds = 30;

    public static void Update(VaultOptions options, bool success, TimeSpan duration, int secretCount,
        Exception? error)
    {
        lock (Gate)
        {
            _cacheSeconds = options.HealthCacheSeconds;
            _lastAttempt = DateTimeOffset.UtcNow;
            _lastDuration = duration;

            if (success)
            {
                _lastSuccess = _lastAttempt;
                _lastError = null;
                _secretCount = secretCount;
                MonevalTelemetry.RecordSecretCount(secretCount);
            }
            else
            {
                _lastError = error?.Message ?? "unknown error";
            }
        }
    }

    /// <summary>Clears tracked state. Test hook.</summary>
    internal static void Reset()
    {
        lock (Gate)
        {
            _lastSuccess = null;
            _lastAttempt = null;
            _lastDuration = TimeSpan.Zero;
            _lastError = null;
            _secretCount = 0;
        }
    }

    public static (bool IsRecentSuccess, DateTimeOffset? LastSuccess, DateTimeOffset? LastAttempt,
        TimeSpan? LastDuration, string? LastError, int SecretCount) Snapshot()
    {
        lock (Gate)
        {
            var recent = _lastSuccess is not null
                         && DateTimeOffset.UtcNow - _lastSuccess < TimeSpan.FromSeconds(_cacheSeconds);

            return (recent, _lastSuccess, _lastAttempt, _lastDuration, _lastError, _secretCount);
        }
    }
}

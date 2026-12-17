using Agrovesto.Backend.MonitoringEvaluation.API.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Agrovesto.Backend.MonitoringEvaluation.API.Tests.Configuration;

/// <summary>
/// Vault wiring is easy to get subtly wrong (path double-mounting, env precedence bug,
/// silently missing keys). These tests pin that contract without talking to a real Vault.
/// </summary>
public sealed class VaultConfigurationTests
{

    [Fact]
    public void ConfigureResolvedVaultOptions_PreservesAppRoleCredentialsAndAllHealthSettings()
    {
        var resolved = new VaultOptions
        {
            Enabled = true,
            Uri = "http://agrovesto-vault:8200",
            RoleId = "cm9sZS1pZA==",
            SecretId = "c2VjcmV0LWlk",
            MountPoint = "kv",
            SecretPath = "moneval/staging/appsettings",
            KvVersion = 2,
            FailOnError = true,
            HealthCacheSeconds = 45,
            RequiredKeys = "Jwt:Key;ConnectionStrings:DefaultConnection"
        };

        var services = new ServiceCollection();
        services.ConfigureResolvedVaultOptions(resolved);

        using var provider = services.BuildServiceProvider();
        var registered = provider.GetRequiredService<IOptions<VaultOptions>>().Value;

        Assert.True(registered.IsConfigured);
        Assert.Equal(resolved.RoleId, registered.RoleId);
        Assert.Equal(resolved.SecretId, registered.SecretId);
        Assert.Equal(resolved.Uri, registered.Uri);
        Assert.Equal(resolved.SecretPath, registered.SecretPath);
        Assert.Equal(resolved.RequiredKeys, registered.RequiredKeys);
        Assert.Equal(resolved.HealthCacheSeconds, registered.HealthCacheSeconds);
        Assert.True(registered.FailOnError);
    }

    [Fact]
    public void Flatten_NestsObjectsIntoColonSeparatedKeys()
    {
        var source = new Dictionary<string, object>
        {
            ["Jwt"] = new Dictionary<string, object>
            {
                ["Key"] = "super-secret",
                ["Issuer"] = "nomaos",
                ["Audience"] = "nomaos-clients"
            }
        };

        var flattened = ConfigurationFlattener.Flatten(source);

        Assert.Equal("super-secret", flattened["Jwt:Key"]);
        Assert.Equal("nomaos", flattened["Jwt:Issuer"]);
        Assert.Equal("nomaos-clients", flattened["Jwt:Audience"]);
    }

    [Fact]
    public void Flatten_MapsConnectionStringKey()
    {
        var source = new Dictionary<string, object>
        {
            ["ConnectionStrings"] = new Dictionary<string, object>
            {
                ["DefaultConnection"] = "Server=.;Database=moneval;Trusted_Connection=True;"
            }
        };

        var flattened = ConfigurationFlattener.Flatten(source);

        Assert.Equal("Server=.;Database=moneval;Trusted_Connection=True;",
            flattened["ConnectionStrings:DefaultConnection"]);
    }

    [Fact]
    public void Flatten_ConvertsBooleansAndNumbers()
    {
        var source = new Dictionary<string, object>
        {
            ["Feature"] = new Dictionary<string, object>
            {
                ["Enabled"] = true,
                ["Disabled"] = false,
                ["Retries"] = 3
            }
        };

        var flattened = ConfigurationFlattener.Flatten(source);

        Assert.Equal("true", flattened["Feature:Enabled"]);
        Assert.Equal("false", flattened["Feature:Disabled"]);
        Assert.Equal("3", flattened["Feature:Retries"]);
    }

    [Fact]
    public void Flatten_IndexesArrays()
    {
        var source = new Dictionary<string, object>
        {
            ["CorsOrigins"] = new List<object> { "https://a.example", "https://b.example" }
        };

        var flattened = ConfigurationFlattener.Flatten(source);

        Assert.Equal("https://a.example", flattened["CorsOrigins:0"]);
        Assert.Equal("https://b.example", flattened["CorsOrigins:1"]);
    }

    [Fact]
    public void MergeSecrets_VaultOverridesJsonDefaultsAndEmptyPlaceholders()
    {
        var configuration = new ConfigurationManager();
        configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Jwt:Key"] = "json-placeholder",
            ["OpenTelemetry:Endpoint"] = "",
            ["CorsOrigins"] = ""
        });

        configuration.MergeSecrets(new Dictionary<string, string?>
        {
            ["Jwt:Key"] = "vault-key",
            ["OpenTelemetry:Endpoint"] = "http://alloy:4317",
            ["CorsOrigins"] = "https://app.example"
        });

        Assert.Equal("vault-key", configuration["Jwt:Key"]);
        Assert.Equal("http://alloy:4317", configuration["OpenTelemetry:Endpoint"]);
        Assert.Equal("https://app.example", configuration["CorsOrigins"]);
    }

    [Fact]
    public void MergeSecrets_EnvironmentVariablesRemainHigherPriorityThanVault()
    {
        const string variableName = "MONEVAL_TEST_JWT_KEY";
        var originalValue = Environment.GetEnvironmentVariable(variableName);

        try
        {
            Environment.SetEnvironmentVariable(variableName, "from-environment");
            var configuration = new ConfigurationManager();
            configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Jwt:Key"] = "from-appsettings"
            });
            configuration.AddEnvironmentVariables(prefix: "MONEVAL_TEST_");

            configuration.MergeSecrets(new Dictionary<string, string?>
            {
                ["Jwt:Key"] = "from-vault",
                ["Jwt:Issuer"] = "from-vault"
            });

            Assert.Equal("from-environment", configuration["Jwt:Key"]);
            Assert.Equal("from-vault", configuration["Jwt:Issuer"]);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variableName, originalValue);
        }
    }

    [Theory]
    [InlineData("moneval/staging/appsettings", "moneval/staging/appsettings")]
    [InlineData("/moneval/dev/appsetting", "moneval/dev/appsetting")]
    [InlineData("kv/moneval/prod/appsettings", "moneval/prod/appsetting")]
    public void SecretPath_NeverDoubleMountsTheMountPoint(string configured, string expected)
    {
        // Mirrors the normalisation in VaultConfigurationExtensions.ReadSecretAsync.
        const string mount = "kv";
        var path = configured.TrimStart('/');
        if (path.StartsWith(mount + "/", StringComparison.OrdinalIgnoreCase))
        {
            path = path[(mount.Length + 1)..];
        }

        Assert.Equal(expected, path);
    }

    [Fact]
    public void ApplyEnvironmentOverrides_FillsBlankValuesFromEnvironment()
    {
        var originalUri = Environment.GetEnvironmentVariable("VAULT_ADDR");
        try
        {
            Environment.SetEnvironmentVariable("VAULT_ADDR", "https://vault.example:8200");
            var options = new VaultOptions { Uri = "", SecretPath = "moneval/staging/appsettings" };

            VaultConfigurationExtensions.ApplyEnvironmentOverrides(options);

            Assert.Equal("https://vault.example:8200", options.Uri);
        }
        finally
        {
            Environment.SetEnvironmentVariable("VAULT_ADDR", originalUri);
        }
    }

    [Fact]
    public void ApplyEnvironmentOverrides_KeepsExplicitConfiguration()
    {
        var originalUri = Environment.GetEnvironmentVariable("VAULT_ADDR");
        try
        {
            Environment.SetEnvironmentVariable("VAULT_ADDR", "https://env.example:8200");
            var options = new VaultOptions { Uri = "https://explicit.example:8200" };

            VaultConfigurationExtensions.ApplyEnvironmentOverrides(options);

            Assert.Equal("https://explicit.example:8200", options.Uri);
        }
        finally
        {
            Environment.SetEnvironmentVariable("VAULT_ADDR", originalUri);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void IsConfigured_RequiresUriPathAndCredentials(bool withCredentials, bool expected)
    {
        var options = new VaultOptions
        {
            Uri = "https://vault.example:8200",
            SecretPath = "moneval/dev/appsetting",
            Token = withCredentials ? "token" : string.Empty,
            RoleId = string.Empty,
            SecretId = string.Empty
        };

        Assert.Equal(expected, options.IsConfigured);
    }

    [Fact]
    public void IsConfigured_FalseWhenPathMissing()
    {
        var options = new VaultOptions { Uri = "https://vault.example:8200", Token = "token" };

        Assert.False(options.IsConfigured);
    }

    [Fact]
    public void RequiredKeys_AreSplitAndTrimmed()
    {
        var options = new VaultOptions
        {
            RequiredKeys = " Jwt:Key ; ConnectionStrings:DefaultConnection ;; "
        };

        Assert.Equal(["Jwt:Key", "ConnectionStrings:DefaultConnection"], options.RequiredKeysArray);
    }

    [Fact]
    public void RequiredKeyValidator_RejectsJwtKeyShorterThanHmacSha256Minimum()
    {
        var configuration = TestConfiguration.With(("Jwt:Key", "short-key"));

        var exception = Assert.Throws<VaultConfigurationException>(() =>
            RequiredKeyValidator.EnsureMinimumUtf8Length(configuration, "Jwt:Key", 32));

        Assert.Contains("at least 32 UTF-8 bytes", exception.Message);
    }

    [Fact]
    public void RequiredKeyValidator_AcceptsJwtKeyAtHmacSha256Minimum()
    {
        var configuration = TestConfiguration.With(
            ("Jwt:Key", "12345678901234567890123456789012"));

        var exception = Record.Exception(() =>
            RequiredKeyValidator.EnsureMinimumUtf8Length(configuration, "Jwt:Key", 32));

        Assert.Null(exception);
    }

    [Fact]
    public void RequiredKeyValidator_ReportsMissingKeys()
    {
        var configuration = TestConfiguration.With(("Jwt:Key", "present"));

        var missing = RequiredKeyValidator.FindMissing(configuration,
            ["Jwt:Key", "ConnectionStrings:DefaultConnection"]);

        Assert.Equal(["ConnectionStrings:DefaultConnection"], missing);
    }

    [Fact]
    public void RequiredKeyValidator_ThrowsListingMissingKeys()
    {
        var configuration = TestConfiguration.Empty();

        var exception = Assert.Throws<VaultConfigurationException>(() =>
            RequiredKeyValidator.EnsurePresent(configuration, ["Jwt:Key"]));

        Assert.Contains("Jwt:Key", exception.Message);
        Assert.Contains("moneval", exception.Message);
    }

    [Fact]
    public void RequiredKeyValidator_PassesWhenAllPresent()
    {
        var configuration = TestConfiguration.With(("Jwt:Key", "x"), ("ConnectionStrings:DefaultConnection", "y"));

        var exception = Record.Exception(() =>
            RequiredKeyValidator.EnsurePresent(configuration, ["Jwt:Key", "ConnectionStrings:DefaultConnection"]));

        Assert.Null(exception);
    }

    [Fact]
    public void FirstValue_ReturnsFirstNonEmptyCandidate()
    {
        var configuration = TestConfiguration.With(("A", ""), ("B", " "), ("C", "chosen"));

        Assert.Equal("chosen", configuration.FirstValue("A", "B", "C"));
    }

    [Fact]
    public void SecretConfigurationProvider_ReplaceRefreshesValues()
    {
        var provider = new SecretConfigurationProvider("", new Dictionary<string, string?>
        {
            ["Jwt:Key"] = "v1"
        });

        provider.Load();
        Assert.True(provider.TryGet("Jwt:Key", out var before));
        Assert.Equal("v1", before);

        provider.Replace(new Dictionary<string, string?> { ["Jwt:Key"] = "v2" });

        Assert.True(provider.TryGet("Jwt:Key", out var after));
        Assert.Equal("v2", after);
    }

    [Fact]
    public void VaultAppRoleCredentialDecoder_DecodesBase64Utf8Credential()
    {
        const string expected = "moneval-staging-role-id";
        var encoded = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(expected));

        var decoded = VaultAppRoleCredentialDecoder.DecodeBase64(encoded, "VAULT_ROLE_ID");

        Assert.Equal(expected, decoded);
    }

    [Fact]
    public void VaultAppRoleCredentialDecoder_RejectsMalformedBase64WithoutExposingValue()
    {
        const string settingName = "VAULT_SECRET_ID";
        const string invalidValue = "not-a-valid-base64-value!";

        var exception = Assert.Throws<VaultConfigurationException>(() =>
            VaultAppRoleCredentialDecoder.DecodeBase64(invalidValue, settingName));

        Assert.Contains(settingName, exception.Message);
        Assert.DoesNotContain(invalidValue, exception.Message);
    }

    [Fact]
    public void VaultAppRoleCredentialDecoder_RejectsEmptyDecodedCredential()
    {
        var encoded = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("   "));

        var exception = Assert.Throws<VaultConfigurationException>(() =>
            VaultAppRoleCredentialDecoder.DecodeBase64(encoded, "VAULT_ROLE_ID"));

        Assert.Contains("empty", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void VaultAppRoleCredentialDecoder_RejectsInvalidUtf8()
    {
        var encoded = Convert.ToBase64String([0xC3, 0x28]);

        var exception = Assert.Throws<VaultConfigurationException>(() =>
            VaultAppRoleCredentialDecoder.DecodeBase64(encoded, "VAULT_SECRET_ID"));

        Assert.Contains("UTF-8", exception.Message);
    }

}

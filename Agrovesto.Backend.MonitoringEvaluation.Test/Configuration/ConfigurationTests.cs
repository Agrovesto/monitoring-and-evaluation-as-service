using Agrovesto.Backend.API.Configuration;
using Agrovesto.Backend.MonitoringEvaluation.Test.Observability;
using Microsoft.Extensions.Configuration;

namespace Agrovesto.Backend.MonitoringEvaluation.Test.Configuration;

public sealed class VaultSettingsTests
{
    private static IConfiguration Config(IDictionary<string, string?> values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values).Build();

    private static readonly Dictionary<string, string?> FullCredentials = new()
    {
        ["VAULT_ADDR"] = "https://vault.test:8200",
        ["VAULT_ROLE_ID"] = "role-1",
        ["VAULT_SECRET_ID"] = "secret-1",
        ["VAULT_SECRET_PATH"] = "nomaos/monitoring-evaluation/staging/appsettings"
    };

    [Fact]
    public void Development_is_disabled_by_default_even_with_credentials()
    {
        var settings = VaultSettings.FromConfiguration(
            Config(FullCredentials), new TestHostEnvironment("Development"));

        Assert.False(settings.Enabled);
        Assert.True(settings.HasAllCredentials);
    }

    [Fact]
    public void Non_development_enables_with_complete_credentials()
    {
        var settings = VaultSettings.FromConfiguration(
            Config(FullCredentials), new TestHostEnvironment("Staging"));

        Assert.True(settings.Enabled);
        Assert.True(settings.Required); // default: required outside Development
        Assert.Equal("kv", settings.KvMount);
        Assert.Equal(60, settings.ReloadIntervalSeconds); // reference polling interval
    }

    [Fact]
    public void Stdin_never_enables_without_secret_path()
    {
        var values = new Dictionary<string, string?>(FullCredentials)
        {
            ["VAULT_SECRET_PATH"] = null
        };
        var settings = VaultSettings.FromConfiguration(
            Config(values), new TestHostEnvironment("Staging"));

        Assert.False(settings.Enabled);
        Assert.False(settings.HasAllCredentials);
        Assert.Contains("VAULT_SECRET_PATH", settings.MissingVariables());
    }

    [Fact]
    public void Explicit_opt_in_wins_in_development()
    {
        var values = new Dictionary<string, string?>(FullCredentials)
        {
            ["Vault:Enabled"] = "true",
            ["Vault:Required"] = "true",
            ["Vault:ReloadIntervalSeconds"] = "30",
            ["VAULT_KV_MOUNT"] = "secret"
        };
        var settings = VaultSettings.FromConfiguration(
            Config(values), new TestHostEnvironment("Development"));

        Assert.True(settings.Enabled);
        Assert.True(settings.Required);
        Assert.Equal("secret", settings.KvMount);
        Assert.Equal(30, settings.ReloadIntervalSeconds);
    }

    [Fact]
    public void Partial_credentials_report_all_missing_names()
    {
        var settings = VaultSettings.FromConfiguration(
            Config(new Dictionary<string, string?> { ["VAULT_ADDR"] = "https://v" }),
            new TestHostEnvironment("Staging"));

        Assert.True(settings.HasAnyCredential);
        Assert.False(settings.HasAllCredentials);
        Assert.Equal(3, settings.MissingVariables().Count);
        Assert.DoesNotContain("VAULT_ADDR", settings.MissingVariables());
    }
}

public sealed class PlatformConfigurationValidatorTests
{
    [Fact]
    public void Development_never_throws()
    {
        var configuration = new ConfigurationBuilder().Build();
        PlatformConfigurationValidator.ValidateRequiredConfiguration(
            configuration, new TestHostEnvironment("Development"));
    }

    [Fact]
    public void Production_with_complete_configuration_passes()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                PlatformConfigurationValidator.ProductionRequiredKeys.ToDictionary(k => k, k => (string?)"present"))
            .Build();

        PlatformConfigurationValidator.ValidateRequiredConfiguration(
            configuration, new TestHostEnvironment("Production"));
    }

    [Fact]
    public void Production_missing_keys_throw_with_names_only()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Jwt:Key"] = "present"
            })
            .Build();

        var exception = Assert.Throws<InvalidOperationException>(() =>
            PlatformConfigurationValidator.ValidateRequiredConfiguration(
                configuration, new TestHostEnvironment("Production")));

        Assert.Contains("ConnectionStrings:DefaultConnection", exception.Message);
        Assert.Contains("Jwt:Issuer", exception.Message);
        Assert.DoesNotContain("present\"", exception.Message); // values never leak
    }

    [Fact]
    public void FindMissing_reports_exact_names()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["A"] = " ", ["B"] = "ok" })
            .Build();

        var missing = PlatformConfigurationValidator.FindMissingKeys(configuration, ["A", "B", "C"]);

        Assert.Equal(["A", "C"], missing);
    }
}

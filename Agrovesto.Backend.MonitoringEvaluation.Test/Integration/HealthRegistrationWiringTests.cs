using Agrovesto.Backend.API.Health;
using Agrovesto.Backend.MonitoringEvaluation.Test.Observability;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace Agrovesto.Backend.MonitoringEvaluation.Test.Integration;

/// <summary>
/// Asserts at the registration level that AddPlatformHealthChecks always
/// produces a non-empty, correctly-tagged check set — the exact failure
/// mode the reference implementation suffered (endpoint mappings existed
/// but checks were never registered, and the "ready" tag was missing).
/// </summary>
public sealed class HealthRegistrationWiringTests
{
    private static HealthCheckServiceOptions RunRegistration(
        Dictionary<string, string?> configuration, string environment)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(configuration).Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddLogging();

        services.AddPlatformHealthChecks(config, new TestHostEnvironment(environment));

        using var provider = services.BuildServiceProvider();
        return provider.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value;
    }

    private static readonly Dictionary<string, string?> VaultCredentials = new()
    {
        ["VAULT_ADDR"] = "https://vault.test:8200",
        ["VAULT_ROLE_ID"] = "role",
        ["VAULT_SECRET_ID"] = "secret",
        ["VAULT_SECRET_PATH"] = "nomaos/monitoring-evaluation/staging/appsettings"
    };

    [Fact]
    public void Always_registers_live_ready_and_configuration_checks_with_tags()
    {
        var options = RunRegistration(new Dictionary<string, string?>(), "Production");

        var self = Assert.Single(options.Registrations, r => r.Name == "self");
        Assert.Contains("live", self.Tags);

        var sql = Assert.Single(options.Registrations, r => r.Name == "sql-server");
        Assert.Contains("ready", sql.Tags);
        Assert.Contains("database", sql.Tags);
        Assert.Equal(HealthStatus.Unhealthy, sql.FailureStatus);
        Assert.Equal(TimeSpan.FromSeconds(5), sql.Timeout); // reference dependency timeout

        var config = Assert.Single(options.Registrations, r => r.Name == "configuration");
        Assert.Contains("ready", config.Tags);
    }

    [Fact]
    public void Development_without_vault_credentials_skips_vault_check()
    {
        var options = RunRegistration(new Dictionary<string, string?>(VaultCredentials), "Development");
        Assert.DoesNotContain(options.Registrations, r => r.Name == "vault");
    }

    [Fact]
    public void Complete_vault_credentials_skip_vault_when_not_enabled_by_default_in_dev()
    {
        var options = RunRegistration(new Dictionary<string, string?>(), "Development");
        Assert.DoesNotContain(options.Registrations, r => r.Name == "vault");
    }

    [Fact]
    public void Non_dev_with_credentials_and_not_required_registers_vault_as_diagnostics()
    {
        var config = new Dictionary<string, string?>(VaultCredentials)
        {
            ["Vault:Required"] = "false"
        };
        var options = RunRegistration(config, "Staging");

        var vault = Assert.Single(options.Registrations, r => r.Name == "vault");
        Assert.Contains("diagnostics", vault.Tags);
        Assert.DoesNotContain("ready", vault.Tags);
        Assert.Equal(HealthStatus.Degraded, vault.FailureStatus);
        Assert.Equal(TimeSpan.FromSeconds(5), vault.Timeout);
    }

    [Fact]
    public void Required_vault_registers_as_ready_critical()
    {
        // Required is the default outside Development.
        var options = RunRegistration(new Dictionary<string, string?>(VaultCredentials), "Production");

        var vault = Assert.Single(options.Registrations, r => r.Name == "vault");
        Assert.Contains("ready", vault.Tags);
        Assert.Contains("critical", vault.Tags);
        Assert.Equal(HealthStatus.Unhealthy, vault.FailureStatus);
    }

    [Fact]
    public void Partial_vault_credentials_never_register_vault()
    {
        var config = new Dictionary<string, string?>
        {
            ["VAULT_ADDR"] = "https://vault.test:8200",
            // role/secret id and secret path missing
        };
        var options = RunRegistration(config, "Staging");
        Assert.DoesNotContain(options.Registrations, r => r.Name == "vault");
    }
}

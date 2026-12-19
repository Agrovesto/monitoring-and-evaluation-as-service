using Agrovesto.Backend.MonitoringEvaluation.API.Configuration;
using Agrovesto.Backend.MonitoringEvaluation.API.Controllers.V2.Public;
using Microsoft.AspNetCore.Authorization;
using Agrovesto.Backend.MonitoringEvaluation.API.HealthChecks;
using Agrovesto.Backend.MonitoringEvaluation.API.Observability;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace Agrovesto.Backend.MonitoringEvaluation.API.Tests.HealthChecks;

[Collection(ProcessStateCollection.Name)]
public sealed class HealthCheckTests
{
    private static IOptions<T> OptionsOf<T>(T value) where T : class
        => Microsoft.Extensions.Options.Options.Create(value);

    private static HealthCheckContext Context(string name) => new()
    {
        Registration = new HealthCheckRegistration(name, Mock.Of<IHealthCheck>(), null, null)
    };

    private static DatabaseConnectivityHealthCheck DbCheck(bool degradedOnFailure = false)
    {
        // No DataContext registered -> the probe catches the failure and reports it.
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        return new DatabaseConnectivityHealthCheck(
            services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            OptionsOf(new ProbeOptions { DatabaseFailureIsDegraded = degradedOnFailure }),
            NullLogger<DatabaseConnectivityHealthCheck>.Instance);
    }

    [Fact]
    public void MonevalBusinessController_RequiresAuthenticatedUser()
    {
        var attributes = typeof(Agrovesto.Backend.API.Controllers.V2.Public.MandEController)
            .GetCustomAttributes(typeof(AuthorizeAttribute), inherit: true);

        Assert.NotEmpty(attributes);
    }

    [Fact]
    public void MonevalHealthController_AllowsAnonymousProbes()
    {
        var attributes = typeof(MandEHealthController)
            .GetCustomAttributes(typeof(AllowAnonymousAttribute), inherit: true);

        Assert.NotEmpty(attributes);
    }

    // ---- Database --------------------------------------------------------------------

    [Fact]
    public async Task Database_ReportsUnhealthyWhenContextIsNotRegistered()
    {
        var result = await DbCheck().CheckHealthAsync(Context("database"));

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Contains("probe failed", result.Description, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("No service for type", result.Description, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Database_CanDowngradeToDegraded()
    {
        var result = await DbCheck(degradedOnFailure: true).CheckHealthAsync(Context("database"));

        Assert.Equal(HealthStatus.Degraded, result.Status);
    }

    // ---- Vault -----------------------------------------------------------------------

    [Fact]
    public async Task Vault_ReportsHealthyWhenDisabled()
    {
        var check = new VaultSecretAvailabilityHealthCheck(
            OptionsOf(new VaultOptions { Enabled = false }), TestConfiguration.Empty());

        var result = await check.CheckHealthAsync(Context("vault"));

        Assert.Equal(HealthStatus.Healthy, result.Status);
        Assert.Contains("disabled", result.Description, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Vault_ReportsUnhealthyWhenEnabledButNotConfigured()
    {
        var check = new VaultSecretAvailabilityHealthCheck(
            OptionsOf(new VaultOptions { Enabled = true, Uri = "https://vault.example:8200" }),
            TestConfiguration.Empty());

        var result = await check.CheckHealthAsync(Context("vault"));

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Contains("not fully configured", result.Description);
        Assert.Contains("Vault:SecretPath", result.Description);
        Assert.Contains("VAULT_ROLE_ID", result.Description);
        Assert.Contains("VAULT_SECRET_ID", result.Description);
    }

    [Fact]
    public async Task Vault_ReportsUnhealthyWhenSecretsWereNeverLoaded()
    {
        OptionsTracker.Reset();
        var check = new VaultSecretAvailabilityHealthCheck(OptionsOf(ConfiguredVault()),
            TestConfiguration.With(("Jwt:Key", "x")));

        var result = await check.CheckHealthAsync(Context("vault"));

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Contains("never", result.Description, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Vault_HealthResponseDoesNotExposeLastExceptionMessage()
    {
        OptionsTracker.Reset();
        var options = ConfiguredVault();
        OptionsTracker.Update(options, success: false, TimeSpan.FromMilliseconds(5), 0,
            new InvalidOperationException("sensitive-vault-host-or-response-detail"));

        var check = new VaultSecretAvailabilityHealthCheck(OptionsOf(options), TestConfiguration.Empty());
        var result = await check.CheckHealthAsync(Context("vault"));

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Contains("inspect application logs", Assert.IsType<string>(result.Data["last_error"]));
        Assert.DoesNotContain("sensitive-vault-host-or-response-detail", result.Description);
        Assert.DoesNotContain("sensitive-vault-host-or-response-detail", result.Data["last_error"] as string);
    }

    [Fact]
    public async Task Vault_ReportsHealthyAfterSuccessfulLoad()
    {
        var options = ConfiguredVault();
        OptionsTracker.Update(options, success: true, TimeSpan.FromMilliseconds(12), 7, null);

        var check = new VaultSecretAvailabilityHealthCheck(OptionsOf(options),
            TestConfiguration.With(
                ("Jwt:Key", "x"),
                ("Jwt:Issuer", "issuer"),
                ("Jwt:Audience", "audience"),
                ("ConnectionStrings:DefaultConnection", "connection")));

        var result = await check.CheckHealthAsync(Context("vault"));

        Assert.Equal(HealthStatus.Healthy, result.Status);
        Assert.Contains("moneval/staging/appsettings", result.Description);
        Assert.Equal(7, result.Data["secret_count"]);
    }

    [Fact]
    public async Task Vault_ReportsUnhealthyWhenRequiredKeyStillMissing()
    {
        var options = ConfiguredVault();
        options.RequiredKeys = "Jwt:Key;Jwt:Issuer;Jwt:Audience;ConnectionStrings:DefaultConnection";
        OptionsTracker.Update(options, success: true, TimeSpan.FromMilliseconds(5), 2, null);

        var check = new VaultSecretAvailabilityHealthCheck(OptionsOf(options), TestConfiguration.Empty());
        var result = await check.CheckHealthAsync(Context("vault"));

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Contains("missing", result.Description, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(
            ["Jwt:Key", "Jwt:Issuer", "Jwt:Audience", "ConnectionStrings:DefaultConnection"],
            Assert.IsType<List<string>>(result.Data["missing_keys"]));
    }

    private static VaultOptions ConfiguredVault() => new()
    {
        Enabled = true,
        Uri = "https://vault.example:8200",
        MountPoint = "kv",
        SecretPath = "moneval/staging/appsettings",
        Token = "token",
        RequiredKeys = "Jwt:Key;Jwt:Issuer;Jwt:Audience;ConnectionStrings:DefaultConnection"
    };

    // ---- Startup ---------------------------------------------------------------------

    [Fact]
    public async Task Startup_UnhealthyWhileBooting_HealthyWhenReady()
    {
        StartupTracker.Reset();
        var check = new StartupReadinessHealthCheck();

        var whileBooting = await check.CheckHealthAsync(Context("startup"));
        Assert.Equal(HealthStatus.Unhealthy, whileBooting.Status);

        StartupTracker.MarkReady();
        var ready = await check.CheckHealthAsync(Context("startup"));

        Assert.Equal(HealthStatus.Healthy, ready.Status);
        Assert.NotNull(StartupTracker.ReadyAt);
    }

    [Fact]
    public async Task Startup_UnhealthyWhenBootFailed()
    {
        StartupTracker.Reset();
        StartupTracker.MarkFailed("vault unavailable", new InvalidOperationException("sealed"));

        var check = new StartupReadinessHealthCheck();
        var result = await check.CheckHealthAsync(Context("startup"));

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Contains("inspect application logs", result.Description);
        Assert.DoesNotContain("sealed", result.Description);
        Assert.DoesNotContain("sealed", StartupTracker.LastError);
    }

    // ---- Disk ------------------------------------------------------------------------

    private static DiskSpaceHealthCheck DiskCheck(DiskProbeOptions options)
        => new(OptionsOf(new ProbeOptions { Disk = options }),
            Mock.Of<IHostEnvironment>(environment => environment.ContentRootPath == AppContext.BaseDirectory),
            NullLogger<DiskSpaceHealthCheck>.Instance);

    [Fact]
    public async Task Disk_ReportsHealthyWhenSpaceIsAvailable()
    {
        var result = await DiskCheck(new DiskProbeOptions
        {
            Enabled = true,
            DegradedBelowMegabytes = 1,
            UnhealthyBelowMegabytes = 0
        }).CheckHealthAsync(Context("disk"));

        Assert.Equal(HealthStatus.Healthy, result.Status);
        Assert.True((bool)result.Data["writable"]);
    }

    [Fact]
    public async Task Disk_ReportsUnhealthyWhenBelowHardThreshold()
    {
        var result = await DiskCheck(new DiskProbeOptions
        {
            Enabled = true,
            DegradedBelowMegabytes = long.MaxValue,
            UnhealthyBelowMegabytes = long.MaxValue
        }).CheckHealthAsync(Context("disk"));

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Contains("free", result.Description);
    }

    [Fact]
    public async Task Disk_CanBeDisabled()
    {
        var result = await DiskCheck(new DiskProbeOptions { Enabled = false })
            .CheckHealthAsync(Context("disk"));

        Assert.Equal(HealthStatus.Healthy, result.Status);
        Assert.Contains("disabled", result.Description, StringComparison.OrdinalIgnoreCase);
    }

    // ---- Outbox ----------------------------------------------------------------------

    [Fact]
    public async Task Outbox_IsDisabledByConfiguration()
    {
        var check = new OutboxQueueHealthCheck(
            Mock.Of<IServiceScopeFactory>(),
            OptionsOf(new ProbeOptions { Outbox = new OutboxProbeOptions { Enabled = false } }),
            NullLogger<OutboxQueueHealthCheck>.Instance);

        var result = await check.CheckHealthAsync(Context("outbox"));

        Assert.Equal(HealthStatus.Healthy, result.Status);
        Assert.Contains("disabled", result.Description, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ProbeOptions_DefaultsAreProductionSane()
    {
        var options = new ProbeOptions();

        Assert.True(options.Disk.Enabled);
        Assert.True(options.Outbox.Enabled);
        Assert.Equal(5, options.DatabaseTimeoutSeconds);
        Assert.False(options.DatabaseFailureIsDegraded);
        Assert.True(options.Outbox.PendingThreshold > 0);
    }
}

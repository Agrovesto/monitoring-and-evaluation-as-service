using Agrovesto.Backend.API.Health;
using Agrovesto.Backend.MonitoringEvaluation.Test.Support;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Agrovesto.Backend.MonitoringEvaluation.Test.Health;

public sealed class SqlServerReadyHealthCheckTests
{
    private static IConfiguration ConfigWith(string? connectionString) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = connectionString
            })
            .Build();

    private static HealthCheckContext Context(TimeSpan timeout) => new()
    {
        Registration = new HealthCheckRegistration("sql-server", _ => throw new NotSupportedException(),
            HealthStatus.Unhealthy, null, timeout)
    };

    [Fact]
    public async Task Healthy_when_probe_succeeds()
    {
        var probe = new FakeSqlConnectionProbe { Succeeds = true };
        var check = new SqlServerReadyHealthCheck(probe, ConfigWith("Server=db;Database=x"));

        var result = await check.CheckHealthAsync(Context(TimeSpan.FromSeconds(5)));

        Assert.Equal(HealthStatus.Healthy, result.Status);
        Assert.Contains("SELECT 1", result.Description);
        Assert.Equal(1, probe.CallCount);
        Assert.Equal("Server=db;Database=x", probe.LastConnectionString);
        Assert.True((bool)(result.Data["required"]));
    }

    [Fact]
    public async Task Unhealthy_when_probe_fails_with_sanitized_error()
    {
        var probe = new FakeSqlConnectionProbe
        {
            Succeeds = false,
            Error = "Cannot open server; Password=S3NTINEL-fake-sql-password; connection refused"
        };
        var check = new SqlServerReadyHealthCheck(probe, ConfigWith("Server=db;Database=x"));

        var result = await check.CheckHealthAsync(Context(TimeSpan.FromSeconds(5)));

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.DoesNotContain("S3NTINEL-fake-sql-password", result.Description);
        Assert.Contains("***REDACTED***", result.Description);
    }

    [Fact]
    public async Task Missing_connection_string_is_unhealthy_never_degraded()
    {
        var check = new SqlServerReadyHealthCheck(new FakeSqlConnectionProbe(), ConfigWith(null));

        var result = await check.CheckHealthAsync(Context(TimeSpan.FromSeconds(5)));

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Contains("not configured", result.Description);
    }

    [Fact]
    public async Task Cancellation_is_honored()
    {
        var probe = new FakeSqlConnectionProbe { Succeeds = true };
        var check = new SqlServerReadyHealthCheck(probe, ConfigWith("Server=db"));
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => check.CheckHealthAsync(Context(TimeSpan.FromSeconds(5)), cts.Token));
    }
}

public sealed class VaultHealthCheckTests
{
    private static Uri Address => new("https://vault.test:8200");

    [Fact]
    public async Task Healthy_when_vault_alive()
    {
        var check = new VaultHealthCheck(new FakeVaultProbe { Alive = true }, Address, required: false);
        var result = await check.CheckHealthAsync(new HealthCheckContext
        {
            Registration = new HealthCheckRegistration("vault", _ => throw new NotSupportedException(),
                HealthStatus.Degraded, null, TimeSpan.FromSeconds(5))
        });

        Assert.Equal(HealthStatus.Healthy, result.Status);
    }

    [Fact]
    public async Task Optional_vault_failure_is_degraded_not_unhealthy()
    {
        var check = new VaultHealthCheck(new FakeVaultProbe { Alive = false }, Address, required: false);
        var result = await check.CheckHealthAsync(new HealthCheckContext
        {
            Registration = new HealthCheckRegistration("vault", _ => throw new NotSupportedException(),
                HealthStatus.Degraded, null, TimeSpan.FromSeconds(5))
        });

        Assert.Equal(HealthStatus.Degraded, result.Status);
        Assert.False((bool)result.Data["required"]);
    }

    [Fact]
    public async Task Required_vault_failure_is_unhealthy()
    {
        var check = new VaultHealthCheck(new FakeVaultProbe { Alive = false }, Address, required: true);
        var result = await check.CheckHealthAsync(new HealthCheckContext
        {
            Registration = new HealthCheckRegistration("vault", _ => throw new NotSupportedException(),
                HealthStatus.Unhealthy, null, TimeSpan.FromSeconds(5))
        });

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.True((bool)result.Data["required"]);
    }
}

public sealed class VaultProbeTests
{
    private sealed class StubHandler(HttpStatusCode status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(new HttpResponseMessage(status));
        }
    }

    [Theory]
    [InlineData(200, true)]  // active
    [InlineData(429, true)]  // standby
    [InlineData(472, true)]  // DR secondary
    [InlineData(473, true)]  // performance standby
    [InlineData(501, false)] // uninitialized
    [InlineData(502, false)] // sealed
    [InlineData(503, false)] // not initialized
    public async Task Ha_status_codes_map_to_aliveness(int statusCode, bool expectedAlive)
    {
        var probe = new VaultProbe(new HttpClient(new StubHandler((HttpStatusCode)statusCode)));
        var result = await probe.ProbeAsync(new Uri("https://vault.test:8200"), TimeSpan.FromSeconds(5), default);

        Assert.Equal(expectedAlive, result.Alive);
        Assert.Equal((HttpStatusCode)statusCode, result.StatusCode);
    }

    [Fact]
    public async Task Unreachable_vault_is_not_alive_and_message_is_sanitized()
    {
        var probe = new VaultProbe(new HttpClient(new StubHandler(HttpStatusCode.OK))
        {
            BaseAddress = new Uri("http://127.0.0.1:9") // nothing listens here
        });

        var result = await probe.ProbeAsync(new Uri("http://127.0.0.1:9"), TimeSpan.FromMilliseconds(500), default);

        Assert.False(result.Alive);
        Assert.Null(result.StatusCode);
        Assert.NotNull(result.Description);
    }
}

public sealed class RequiredConfigurationHealthCheckTests
{
    [Fact]
    public async Task Healthy_when_all_keys_present()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["A"] = "1",
                ["B"] = "2"
            })
            .Build();
        var check = new RequiredConfigurationHealthCheck(configuration, ["A", "B"]);

        var result = await check.CheckHealthAsync(AnyContext());

        Assert.Equal(HealthStatus.Healthy, result.Status);
    }

    [Fact]
    public async Task Unhealthy_lists_only_key_names()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["A"] = "1" })
            .Build();
        var check = new RequiredConfigurationHealthCheck(configuration, ["A", "Jwt:Key"]);

        var result = await check.CheckHealthAsync(AnyContext());

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Contains("Jwt:Key", result.Description);
        Assert.Contains("names only", result.Description);
    }

    private static HealthCheckContext AnyContext() => new()
    {
        Registration = new HealthCheckRegistration("test", _ => throw new NotSupportedException(),
            HealthStatus.Unhealthy, null, TimeSpan.FromSeconds(5))
    };
}

public sealed class SelfHealthCheckTests
{
    [Fact]
    public async Task Always_healthy_without_side_effects()
    {
        var result = await new SelfHealthCheck().CheckHealthAsync(AnyContext());
        Assert.Equal(HealthStatus.Healthy, result.Status);
        Assert.Equal("self", result.Data["dependency"]);
    }

    private static HealthCheckContext AnyContext() => new()
    {
        Registration = new HealthCheckRegistration("test", _ => throw new NotSupportedException(),
            HealthStatus.Unhealthy, null, TimeSpan.FromSeconds(5))
    };
}

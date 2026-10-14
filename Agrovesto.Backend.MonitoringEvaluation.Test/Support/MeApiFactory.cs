using Agrovesto.Backend.API.Health;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Agrovesto.Backend.MonitoringEvaluation.Test.Support;

/// <summary>
/// Hosts the REAL service startup pipeline (NomaosMicroserviceHost via the
/// service's Program) with only dependency probes and environment-sensitive
/// knobs replaced. This is what proves startup wiring: the health surface
/// observed here is the one the container actually serves.
/// </summary>
public class MeApiFactory : WebApplicationFactory<Program>
{
    /// <summary>Deterministic JWT key for tests only (not a real secret).</summary>
    public const string TestJwtKey = "test-signing-key-test-signing-key-test-signing-key-0123456789";
    public const string TestInternalApiKey = "test-internal-api-key-not-a-secret";

    private readonly Dictionary<string, string?> _configOverrides;

    public FakeSqlConnectionProbe SqlProbe { get; } = new();
    public FakeVaultProbe VaultProbe { get; } = new();

    public MeApiFactory(string environment = "Development", IDictionary<string, string?>? configOverrides = null)
    {
        Environment = environment;
        _configOverrides = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Jwt:Key"] = TestJwtKey,
            ["Jwt:Issuer"] = "https://issuer.test",
            ["Jwt:Audience"] = "me-api-test",
            // Syntactically valid; the fake SQL probe intercepts the real check.
            ["ConnectionStrings:DefaultConnection"] = "Server=placeholder.invalid;Database=MeTest;User Id=app_user;Password=placeholder;",
            ["AWS:Region"] = "eu-west-1",
            ["Observability:ServiceVersion"] = "9.9.9-test",
            ["Observability:CommitSha"] = "testcommitsha",
            ["Observability:OtlpEndpoint"] = "", // exporters disabled in tests by default
            ["InternalAccess:ApiKey"] = TestInternalApiKey,
            ["InternalAccess:AllowLoopback"] = "false" // deterministic guard assertions under TestServer
        };

        if (configOverrides is not null)
        {
            foreach (var (key, value) in configOverrides)
                _configOverrides[key] = value;
        }
    }

    public string Environment { get; }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(Environment);
        builder.ConfigureAppConfiguration((_, configuration) =>
        {
            configuration.AddInMemoryCollection(_configOverrides);
        });

        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<ISqlConnectionProbe>();
            services.AddSingleton<ISqlConnectionProbe>(SqlProbe);
            services.RemoveAll<IVaultProbe>();
            services.AddSingleton<IVaultProbe>(VaultProbe);
        });
    }
}

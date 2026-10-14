using Agrovesto.Backend.API.Health;

namespace Agrovesto.Backend.MonitoringEvaluation.Test.Support;

/// <summary>Deterministic SQL probe double. Exercises the real check logic without a live database.</summary>
public sealed class FakeSqlConnectionProbe : ISqlConnectionProbe
{
    public bool Succeeds { get; set; } = true;
    public string? Error { get; set; } = "simulated database outage";

    public int CallCount { get; private set; }
    public string? LastConnectionString { get; private set; }

    public Task<SqlProbeResult> ProbeAsync(string connectionString, TimeSpan timeout, CancellationToken cancellationToken)
    {
        CallCount++;
        LastConnectionString = connectionString;
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(new SqlProbeResult(Succeeds, TimeSpan.FromMilliseconds(1),
            Succeeds ? null : SqlConnectionProbe.Sanitize(Error)));
    }
}

/// <summary>Deterministic Vault probe double.</summary>
public sealed class FakeVaultProbe : IVaultProbe
{
    public bool Alive { get; set; } = true;
    public System.Net.HttpStatusCode Status { get; set; } = System.Net.HttpStatusCode.OK;

    public int CallCount { get; private set; }

    public Task<VaultProbeResult> ProbeAsync(Uri vaultAddress, TimeSpan timeout, CancellationToken cancellationToken)
    {
        CallCount++;
        return Task.FromResult(new VaultProbeResult(
            Alive,
            Status,
            TimeSpan.FromMilliseconds(1),
            Alive ? "Vault node responding (simulated)." : "Vault sys/health failure (simulated)."));
    }
}

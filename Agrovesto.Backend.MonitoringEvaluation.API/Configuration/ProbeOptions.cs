namespace Agrovesto.Backend.MonitoringEvaluation.API.Configuration;

/// <summary>
/// Probe tuning, bound from the <c>HealthChecks</c> configuration section.
/// Every threshold has a sane default so a missing section never breaks startup.
/// </summary>
public sealed class ProbeOptions
{
    public const string SectionName = "HealthChecks";

    public const string DatabaseTag = "database";
    public const string SecretsTag = "secrets";
    public const string StartupTag = "startup";
    public const string HostTag = "host";
    public const string CriticalTag = "critical";

    public int DatabaseTimeoutSeconds { get; set; } = 5;

    /// <summary>Treat the SQL probe as degraded (not unhealthy) on failure. Default: unhealthy.</summary>
    public bool DatabaseFailureIsDegraded { get; set; }

    public DiskProbeOptions Disk { get; set; } = new();

    public OutboxProbeOptions Outbox { get; set; } = new();

    public long WarnLatencyThresholdMs { get; set; } = 1_000;
}

public sealed class DiskProbeOptions
{
    public bool Enabled { get; set; } = true;

    public long DegradedBelowMegabytes { get; set; } = 2_048;

    public long UnhealthyBelowMegabytes { get; set; } = 256;
}

public sealed class OutboxProbeOptions
{
    public bool Enabled { get; set; } = true;

    /// <summary>Pending (unprocessed) messages above this count degrade the probe.</summary>
    public int PendingThreshold { get; set; } = 500;

    /// <summary>Messages that failed at least once above this count degrade the probe.</summary>
    public int FailedThreshold { get; set; } = 25;

    public int TimeoutSeconds { get; set; } = 3;
}

using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Agrovesto.Backend.MonitoringEvaluation.API.Observability;

/// <summary>
/// Single home for the service's custom <see cref="ActivitySource"/> and <see cref="Meter"/>
/// instruments. Names match the OpenTelemetry semantic conventions
/// (<c>&lt;namespace&gt;.&lt;component&gt;</c>) so backends group them automatically.
/// </summary>
public static class MonevalTelemetry
{
    public const string ServiceName = "monitoring-evaluation";
    public const string ActivitySourceName = "Agrovesto.MonitoringEvaluation";
    public const string MeterName = "Agrovesto.MonitoringEvaluation";

    public static readonly ActivitySource ActivitySource = new(ActivitySourceName, "1.0.0");
    public static readonly Meter Meter = new(MeterName, "1.0.0");

    // ---- Datasets -------------------------------------------------------------------
    public static readonly Counter<long> DatasetsCreated =
        Meter.CreateCounter<long>("moneval.datasets.created", "datasets", "Datasets created");

    public static readonly Counter<long> FieldsCreated =
        Meter.CreateCounter<long>("moneval.fields.created", "fields", "Dataset fields created");

    public static readonly Counter<long> RecordsCreated =
        Meter.CreateCounter<long>("moneval.records.created", "records", "Dataset records created");

    public static readonly Counter<long> RecordsUpdated =
        Meter.CreateCounter<long>("moneval.records.updated", "records", "Dataset records updated");

    public static readonly Counter<long> RecordsRejected =
        Meter.CreateCounter<long>("moneval.records.rejected", "records",
            "Dataset records rejected by validation");

    public static readonly Counter<long> FormulaEvaluations =
        Meter.CreateCounter<long>("moneval.formula.evaluations", "evaluations",
            "Formula evaluations performed");

    public static readonly Counter<long> FormulaFailures =
        Meter.CreateCounter<long>("moneval.formula.failures", "failures", "Formula evaluation failures");

    public static readonly Histogram<double> FormulaEvaluationMilliseconds =
        Meter.CreateHistogram<double>("moneval.formula.evaluation.duration", "ms",
            "Time spent evaluating a formula");

    public static readonly Counter<long> ChartsCreated =
        Meter.CreateCounter<long>("moneval.charts.created", "charts", "Chart definitions created");

    public static readonly Histogram<double> OperationMilliseconds =
        Meter.CreateHistogram<double>("moneval.operation.duration", "ms",
            "Duration of manager-level operations");

    // ---- Host / secrets --------------------------------------------------------------
    public static readonly UpDownCounter<long> VaultEnabled =
        Meter.CreateUpDownCounter<long>("moneval.vault.enabled", "state",
            "1 when Vault loading is enabled");

    public static readonly Counter<long> SecretsLoaded =
        Meter.CreateCounter<long>("moneval.vault.secrets.loaded", "secrets",
            "Secrets merged into configuration from Vault");

    public static readonly ObservableGauge<int> StartupState = Meter.CreateObservableGauge(
        "moneval.startup.state",
        () => StartupTracker.Current switch
        {
            StartupTracker.State.Starting => 0,
            StartupTracker.State.Ready => 1,
            StartupTracker.State.Failed => 2,
            _ => 3
        },
        "state",
        "Startup state: 0 starting, 1 ready, 2 failed, 3 shutting down");

    public static readonly ObservableGauge<double> UptimeSeconds = Meter.CreateObservableGauge(
        "moneval.uptime",
        () => (DateTimeOffset.UtcNow - StartupTracker.StartedAt).TotalSeconds,
        "s",
        "Seconds since the process started");

    /// <summary>
    /// Records how many secrets the last Vault read produced. This lives on the
    /// counter it actually writes to — <see cref="SecretsLoaded"/> — rather than on
    /// the gauge, which is what the call site used to (incorrectly) ask for.
    /// </summary>
    public static void RecordSecretCount(int count)
    {
        if (count > 0)
        {
            SecretsLoaded.Add(count);
        }
    }
}

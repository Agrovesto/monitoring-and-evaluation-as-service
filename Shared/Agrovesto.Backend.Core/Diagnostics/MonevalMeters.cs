using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Agrovesto.Backend.Core.Diagnostics;

/// <summary>
/// The process-wide <see cref="Meter"/> and instruments for the monitoring &amp;
/// evaluation service.
/// </summary>
/// <remarks>
/// This lives in Core, not in the API project, because the managers that record
/// these measurements are in Infrastructure, which cannot reference the API.
/// Constructing a second Meter under the same name in the manager published
/// duplicate instruments with duplicate names, so every series appeared twice in
/// the exporter. Hosts that want the startup/uptime gauges should call
/// <see cref="RegisterLifecycleGauges"/> once, from wherever they own that state.
/// </remarks>
public static class MonevalMeters
{
    public const string MeterName = "Agrovesto.MonitoringEvaluation";
    public const string ActivitySourceName = "Agrovesto.MonitoringEvaluation";
    public const string Version = "1.0.0";

    public static readonly ActivitySource ActivitySource = new(ActivitySourceName, Version);

    public static readonly Meter Meter = new(MeterName, Version);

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

    // ---- Formulas -------------------------------------------------------------------
    public static readonly Counter<long> FormulaEvaluations =
        Meter.CreateCounter<long>("moneval.formula.evaluations", "evaluations",
            "Formula evaluations performed");

    public static readonly Counter<long> FormulaFailures =
        Meter.CreateCounter<long>("moneval.formula.failures", "failures", "Formula evaluation failures");

    public static readonly Histogram<double> FormulaEvaluationMilliseconds =
        Meter.CreateHistogram<double>("moneval.formula.evaluation.duration", "ms",
            "Time spent evaluating a formula");

    public static readonly Histogram<double> OperationMilliseconds =
        Meter.CreateHistogram<double>("moneval.operation.duration", "ms",
            "Duration of manager-level operations");

    // ---- Charts ---------------------------------------------------------------------
    public static readonly Counter<long> ChartsCreated =
        Meter.CreateCounter<long>("moneval.charts.created", "charts", "Chart definitions created");

    // ---- Secrets --------------------------------------------------------------------
    public static readonly UpDownCounter<long> VaultEnabled =
        Meter.CreateUpDownCounter<long>("moneval.vault.enabled", "state",
            "1 when Vault loading is enabled");

    public static readonly Counter<long> SecretsLoaded =
        Meter.CreateCounter<long>("moneval.vault.secrets.loaded", "secrets",
            "Secrets merged into configuration from Vault");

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

    /// <summary>
    /// Publishes the startup-state and uptime gauges. Called once by the host that
    /// owns that lifecycle state, so no second Meter is ever constructed.
    /// </summary>
    public static (ObservableGauge<int> StartupState, ObservableGauge<double> UptimeSeconds)
        RegisterLifecycleGauges(Func<int> startupState, Func<double> uptimeSeconds)
    {
        var uptime = Meter.CreateObservableGauge(
            "moneval.uptime",
            uptimeSeconds,
            "s",
            "Seconds since the process started");

        var state = Meter.CreateObservableGauge(
            "moneval.startup.state",
            startupState,
            "state",
            "Startup state: 0 starting, 1 ready, 2 failed, 3 shutting down");

        return (state, uptime);
    }
}

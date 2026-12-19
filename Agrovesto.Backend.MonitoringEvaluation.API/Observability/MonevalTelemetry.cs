using System.Diagnostics;
using System.Diagnostics.Metrics;
using Agrovesto.Backend.Core.Diagnostics;

namespace Agrovesto.Backend.MonitoringEvaluation.API.Observability;

/// <summary>
/// Single home for the service's custom <see cref="ActivitySource"/> and <see cref="Meter"/>
/// instruments. Names match the OpenTelemetry semantic conventions
/// (<c>&lt;namespace&gt;.&lt;component&gt;</c>) so backends group them automatically.
/// </summary>
/// <remarks>
/// The instruments themselves live in <see cref="MonevalMeters"/>, which the
/// managers can reach; this type re-exposes them under the API's names and adds
/// the lifecycle gauges owned by <see cref="StartupTracker"/>.
/// </remarks>
public static class MonevalTelemetry
{
    public static string ServiceName => Agrovesto.Backend.MonitoringEvaluation.API.Hosting.MonevalHost.ServiceName;
    public const string ActivitySourceName = MonevalMeters.ActivitySourceName;
    public const string MeterName = MonevalMeters.MeterName;

    public static readonly ActivitySource ActivitySource = MonevalMeters.ActivitySource;
    public static readonly Meter Meter = MonevalMeters.Meter;

    // ---- Datasets -------------------------------------------------------------------
    public static readonly Counter<long> DatasetsCreated = MonevalMeters.DatasetsCreated;
    public static readonly Counter<long> FieldsCreated = MonevalMeters.FieldsCreated;
    public static readonly Counter<long> RecordsCreated = MonevalMeters.RecordsCreated;
    public static readonly Counter<long> RecordsUpdated = MonevalMeters.RecordsUpdated;
    public static readonly Counter<long> RecordsRejected = MonevalMeters.RecordsRejected;

    // ---- Formulas -------------------------------------------------------------------
    public static readonly Counter<long> FormulaEvaluations = MonevalMeters.FormulaEvaluations;
    public static readonly Counter<long> FormulaFailures = MonevalMeters.FormulaFailures;

    public static readonly Histogram<double> FormulaEvaluationMilliseconds =
        MonevalMeters.FormulaEvaluationMilliseconds;

    public static readonly Histogram<double> OperationMilliseconds = MonevalMeters.OperationMilliseconds;

    // ---- Charts ---------------------------------------------------------------------
    public static readonly Counter<long> ChartsCreated = MonevalMeters.ChartsCreated;

    // ---- Host / secrets --------------------------------------------------------------
    public static readonly UpDownCounter<long> VaultEnabled = MonevalMeters.VaultEnabled;
    public static readonly Counter<long> SecretsLoaded = MonevalMeters.SecretsLoaded;

    /// <summary>
    /// The lifecycle gauges read <see cref="StartupTracker"/>, which lives here, so
    /// the host does not have to wire them up by hand.
    /// </summary>
    private static readonly (ObservableGauge<int> StartupState, ObservableGauge<double> UptimeSeconds)
        LifecycleGauges = MonevalMeters.RegisterLifecycleGauges(
            () => StartupTracker.Current switch
            {
                StartupTracker.State.Starting => 0,
                StartupTracker.State.Ready => 1,
                StartupTracker.State.Failed => 2,
                _ => 3
            },
            () => (DateTimeOffset.UtcNow - StartupTracker.StartedAt).TotalSeconds);

    public static readonly ObservableGauge<int> StartupState = LifecycleGauges.StartupState;

    public static readonly ObservableGauge<double> UptimeSeconds = LifecycleGauges.UptimeSeconds;

    /// <summary>Records how many secrets the last Vault read produced.</summary>
    public static void RecordSecretCount(int count) => MonevalMeters.RecordSecretCount(count);
}

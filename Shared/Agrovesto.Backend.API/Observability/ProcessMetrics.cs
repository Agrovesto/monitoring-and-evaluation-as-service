using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Agrovesto.Backend.API.Observability;

/// <summary>
/// Process-level supplemental metrics (working set / private memory, thread
/// count, cumulative CPU time) plus the <c>nomaos.build.info</c> identity
/// gauge used by dashboards and deployment-verification queries. Runtime GC /
/// JIT / thread-pool metrics are provided separately by
/// OpenTelemetry.Instrumentation.Runtime. Observable instruments only invoke
/// their callbacks when a listener collects — safe when the SDK is disabled.
/// </summary>
public sealed class ProcessMetrics : IDisposable
{
    private readonly PlatformServiceInfo _service;
    private bool _disposed;

    public ProcessMetrics(Meter meter, PlatformServiceInfo service)
    {
        ArgumentNullException.ThrowIfNull(meter);
        _service = service ?? throw new ArgumentNullException(nameof(service));

        meter.CreateObservableGauge(
            PlatformTelemetry.ProcessWorkingSetGaugeName,
            static () => System.Diagnostics.Process.GetCurrentProcess().WorkingSet64,
            unit: "By",
            description: "Process working set memory in bytes.");

        meter.CreateObservableGauge(
            PlatformTelemetry.ProcessPrivateMemoryGaugeName,
            static () => System.Diagnostics.Process.GetCurrentProcess().PrivateMemorySize64,
            unit: "By",
            description: "Process private memory in bytes.");

        meter.CreateObservableGauge(
            PlatformTelemetry.ProcessThreadsGaugeName,
            static () => System.Diagnostics.Process.GetCurrentProcess().Threads.Count,
            unit: "{thread}",
            description: "Number of threads in the process.");

        meter.CreateObservableCounter(
            PlatformTelemetry.ProcessCpuCounterName,
            static () => System.Diagnostics.Process.GetCurrentProcess().TotalProcessorTime.TotalSeconds,
            unit: "s",
            description: "Cumulative process CPU time in seconds.");

        meter.CreateObservableGauge(
            PlatformTelemetry.BuildInfoGaugeName,
            () => new Measurement<int>(1, BuildInfoTags(_service)),
            description: "Constant 1 gauge tagged with the build/deployment identity.");
    }

    internal static IEnumerable<KeyValuePair<string, object?>> BuildInfoTags(PlatformServiceInfo service) =>
    [
        new KeyValuePair<string, object?>("version", service.Version),
        new KeyValuePair<string, object?>("commit", service.CommitSha),
        new KeyValuePair<string, object?>("environment", service.Environment),
        new KeyValuePair<string, object?>("slot", service.Slot),
        new KeyValuePair<string, object?>("service", service.ServiceName)
    ];

    public void Dispose()
    {
        // Instruments on the shared meter are collector-lifetime; nothing to unsubscribe.
        _disposed = true;
        GC.SuppressFinalize(this);
    }
}

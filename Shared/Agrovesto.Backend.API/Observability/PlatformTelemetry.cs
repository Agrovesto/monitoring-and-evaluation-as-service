using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Agrovesto.Backend.API.Observability;

/// <summary>
/// Canonical names and well-known metric instruments of the platform
/// telemetry. A single reusable <see cref="ActivitySource"/> and
/// <see cref="Meter"/> are shared by the manual telemetry helper, the demo
/// endpoint and the outbox metrics collector so all manual signals keep a
/// consistent identity. Both tolerate "no listener" (when the OTel SDK is
/// disabled) by design — creating an Activity is then a cheap no-op.
/// </summary>
public static class PlatformTelemetry
{
    public const string ActivitySourceName = "Nomaos.MonitoringEvaluation";
    public const string MeterName = "Nomaos.MonitoringEvaluation";

    // Manual operation instruments (bounded label sets: operation/outcome).
    public const string OperationCounterName = "nomaos.operations";
    public const string OperationDurationHistogramName = "nomaos.operation.duration";

    // Process/runtime supplements (runtime.gc/jit/thread-pool metrics come
    // from OpenTelemetry.Instrumentation.Runtime).
    public const string ProcessWorkingSetGaugeName = "nomaos.process.memory.working_set_bytes";
    public const string ProcessPrivateMemoryGaugeName = "nomaos.process.memory.private_bytes";
    public const string ProcessThreadsGaugeName = "nomaos.process.threads";
    public const string ProcessCpuCounterName = "nomaos.process.cpu.seconds_total";
    public const string BuildInfoGaugeName = "nomaos.build.info";

    // Worker visibility.
    public const string OutboxPendingGaugeName = "nomaos.outbox.pending_messages";

    public const string OperationLabel = "operation";
    public const string OutcomeLabel = "outcome";
    public const string OutcomeSuccess = "success";
    public const string OutcomeFailure = "failure";
    public const string OutcomeCancelled = "cancelled";
    public const string ErrorTypeLabel = "error.type";
}

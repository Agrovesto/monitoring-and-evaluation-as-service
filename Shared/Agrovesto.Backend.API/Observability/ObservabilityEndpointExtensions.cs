using System.Diagnostics;
using Agrovesto.Backend.API.Health;

namespace Agrovesto.Backend.API.Observability;

public static class ObservabilityEndpointExtensions
{
    /// <summary>
    /// Maps /internal/telemetry/demo — the telemetry verification endpoint:
    /// a parent span with a child span, one correlated log line, an
    /// operation counter increment and a duration histogram record, and it
    /// returns the emitted trace identity for cross-signal verification in
    /// Grafana (Tempo/Loki links). Guarded by the internal-access policy —
    /// never part of the public production surface.
    /// </summary>
    public static WebApplication MapPlatformObservabilityEndpoints(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);

        app.MapGet("/internal/telemetry/demo", async (
                OperationTelemetry operations,
                ActivitySource activitySource,
                PlatformServiceInfo service,
                ILoggerFactory loggerFactory,
                CancellationToken cancellationToken) =>
            {
                var logger = loggerFactory.CreateLogger("Nomaos.MonitoringEvaluation.TelemetryDemo");

                var result = await operations.TrackAsync(
                    "telemetry.demo",
                    async (activity, token) =>
                    {
                        logger.LogInformation(
                            "Telemetry demo invoked; this log line shares the active trace context.");

                        double childDurationMs;
                        using (var child = activitySource.StartActivity("telemetry.demo.child", ActivityKind.Internal))
                        {
                            child?.SetTag("demo.step", "child-work");
                            var started = Stopwatch.GetTimestamp();
                            await Task.Delay(TimeSpan.FromMilliseconds(15), token).ConfigureAwait(false);
                            childDurationMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                            child?.SetTag("demo.child_duration_ms", Math.Round(childDurationMs, 2));
                        }

                        Activity? parent = activity ?? Activity.Current;
                        return new TelemetryDemoResult(
                            Operation: "telemetry.demo",
                            TraceId: parent?.TraceId.ToHexString(),
                            SpanId: parent?.SpanId.ToHexString(),
                            TraceState: string.IsNullOrEmpty(parent?.TraceStateString) ? null : parent!.TraceStateString,
                            SdkListenerPresent: parent is not null,
                            ChildDurationMs: Math.Round(childDurationMs, 2),
                            Service: service.ServiceName,
                            Version: service.Version,
                            Commit: service.CommitSha);
                    },
                    cancellationToken)
                    .ConfigureAwait(false);

                return Results.Ok(result);
            })
            .AllowAnonymous() // authorization is performed by the internal-access guard
            .AddEndpointFilter<InternalEndpointGuard>();

        return app;
    }

    public sealed record TelemetryDemoResult(
        string Operation,
        string? TraceId,
        string? SpanId,
        string? TraceState,
        bool SdkListenerPresent,
        double ChildDurationMs,
        string Service,
        string Version,
        string Commit);
}

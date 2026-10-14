using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Agrovesto.Backend.API.Observability;

/// <summary>
/// Manual telemetry helper. Records a bounded operation counter
/// (<c>nomaos.operations</c>, labels: operation, outcome, error.type) and a
/// duration histogram (<c>nomaos.operation.duration</c>, milliseconds) around
/// named operations, and wraps the work in a manual span on the shared
/// <see cref="PlatformTelemetry.ActivitySourceName"/> source.
///
/// Rules of engagement:
///  - operation names must come from a finite, non-PII vocabulary
///    (e.g. "telemetry.demo", "dataset.export");
///  - outcomes are one of success/failure/cancelled;
///  - application errors are rethrown UNCHANGED (the original exception
///    object, not wrapped) and are only recorded as failure + error.type =
///    exception CLR type name (a bounded label);
///  - cancellation requested by the caller is preserved as
///    OperationCanceledException, recorded with outcome=cancelled;
///  - when no OTel listener exists (SDK disabled) everything is a no-op.
/// </summary>
public sealed class OperationTelemetry
{
    private readonly ActivitySource _activitySource;
    private readonly Counter<long> _operations;
    private readonly Histogram<double> _operationDuration;

    public OperationTelemetry(ActivitySource activitySource, Meter meter)
    {
        _activitySource = activitySource ?? throw new ArgumentNullException(nameof(activitySource));
        ArgumentNullException.ThrowIfNull(meter);
        _operations = meter.CreateCounter<long>(
            PlatformTelemetry.OperationCounterName,
            unit: "{operation}",
            description: "Completed platform operations by operation and outcome.");
        _operationDuration = meter.CreateHistogram<double>(
            PlatformTelemetry.OperationDurationHistogramName,
            unit: "ms",
            description: "Duration of platform operations in milliseconds.");
    }

    public Task TrackAsync(
        string operation,
        Func<Activity?, CancellationToken, Task> body,
        CancellationToken cancellationToken = default,
        params KeyValuePair<string, object?>[] tags) =>
        TrackAsync<object?>(operation, async (activity, ct) =>
        {
            await body(activity, ct).ConfigureAwait(false);
            return null;
        }, cancellationToken, tags);

    public async Task<TResult> TrackAsync<TResult>(
        string operation,
        Func<Activity?, CancellationToken, Task<TResult>> body,
        CancellationToken cancellationToken = default,
        params KeyValuePair<string, object?>[] tags)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operation);
        ArgumentNullException.ThrowIfNull(body);

        using var activity = _activitySource.StartActivity(operation, ActivityKind.Internal);
        if (activity is not null)
        {
            activity.SetTag(PlatformTelemetry.OperationLabel, operation);
            foreach (var tag in tags)
                activity.SetTag(tag.Key, tag.Value);
        }

        var started = Stopwatch.GetTimestamp();
        try
        {
            var result = await body(activity, cancellationToken).ConfigureAwait(false);
            Record(operation, PlatformTelemetry.OutcomeSuccess, started, errorType: null);
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Record(operation, PlatformTelemetry.OutcomeCancelled, started, errorType: null);
            activity?.SetStatus(ActivityStatusCode.Error, "cancelled");
            throw; // cancellation semantics preserved unchanged
        }
        catch (Exception exception)
        {
            Record(operation, PlatformTelemetry.OutcomeFailure, started, exception.GetType().Name);
            activity?.SetStatus(ActivityStatusCode.Error, exception.Message);
            activity?.SetTag(PlatformTelemetry.ErrorTypeLabel, exception.GetType().Name);
            throw; // rethrown unchanged — never wrapped
        }
    }

    public void RecordOperation(string operation, string outcome, double durationMs, string? errorType = null)
    {
        var tags = CreateTags(operation, outcome, errorType);
        _operations.Add(1, tags);
        _operationDuration.Record(durationMs, CreateTags(operation, outcome, errorType));
    }

    private void Record(string operation, string outcome, long startedTimestamp, string? errorType)
    {
        var elapsedMs = Stopwatch.GetElapsedTime(startedTimestamp).TotalMilliseconds;
        RecordOperation(operation, outcome, elapsedMs, errorType);
    }

    private static TagList CreateTags(string operation, string outcome, string? errorType)
    {
        var tags = new TagList
        {
            { PlatformTelemetry.OperationLabel, operation },
            { PlatformTelemetry.OutcomeLabel, outcome }
        };
        if (!string.IsNullOrEmpty(errorType))
            tags.Add(PlatformTelemetry.ErrorTypeLabel, errorType);
        return tags;
    }
}

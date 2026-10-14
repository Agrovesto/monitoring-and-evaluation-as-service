using System.Diagnostics;
using Serilog.Core;
using Serilog.Events;

namespace Agrovesto.Backend.API.Observability;

/// <summary>
/// Attaches W3C trace context to log events as <c>trace_id</c> (32 lowercase
/// hex), <c>span_id</c> (16 lowercase hex) and an optional
/// <c>trace_state</c> when — and only when — the event is written inside an
/// active W3C span. Events outside a span are emitted without trace fields;
/// no identifiers are ever fabricated.
/// </summary>
public sealed class ActivityTraceEnricher : ILogEventEnricher
{
    public const string TraceIdPropertyName = "trace_id";
    public const string SpanIdPropertyName = "span_id";
    public const string TraceStatePropertyName = "trace_state";

    public void Enrich(LogEvent logEvent, ILogEventPropertyFactory propertyFactory)
    {
        ArgumentNullException.ThrowIfNull(logEvent);

        var activity = Activity.Current;
        if (activity is null)
            return;

        // Only emit IDs from a real W3C trace context. ActivityIdFormat.Hierarchical
        // activity IDs would not be understood by Tempo/Grafana.
        var isW3C = activity.IdFormat == ActivityIdFormat.W3C ||
                    activity.TraceId != default;
        if (!isW3C || activity.TraceId == default || activity.SpanId == default)
            return;

        logEvent.AddPropertyIfAbsent(new LogEventProperty(TraceIdPropertyName,
            new ScalarValue(activity.TraceId.ToHexString())));
        logEvent.AddPropertyIfAbsent(new LogEventProperty(SpanIdPropertyName,
            new ScalarValue(activity.SpanId.ToHexString())));
        if (!string.IsNullOrEmpty(activity.TraceStateString))
        {
            logEvent.AddPropertyIfAbsent(new LogEventProperty(TraceStatePropertyName,
                new ScalarValue(activity.TraceStateString)));
        }
    }
}

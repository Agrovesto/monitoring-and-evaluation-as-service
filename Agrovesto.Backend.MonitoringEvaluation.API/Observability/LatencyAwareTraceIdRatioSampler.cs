using System.Diagnostics;
using OpenTelemetry.Trace;

namespace Agrovesto.Backend.MonitoringEvaluation.API.Observability;

/// <summary>
/// A composite sampler that behaves like <see cref="TraceIdRatioBasedSampler"/> for most traffic
/// but always records traces that are already taking too long (latency triggered debugging).
/// </summary>
public sealed class LatencyAwareTraceIdRatioSampler : Sampler
{
    private readonly Sampler _ratio;
    private readonly TimeSpan _threshold;

    public LatencyAwareTraceIdRatioSampler(double ratio, TimeSpan threshold)
    {
        _ratio = new TraceIdRatioBasedSampler(ratio);
        _threshold = threshold;
    }

    public override SamplingResult ShouldSample(in SamplingParameters samplingParameters)
    {
        var decision = _ratio.ShouldSample(samplingParameters);
        if (decision.Decision == SamplingDecision.RecordAndSample)
        {
            return decision;
        }

        if (Activity.Current is { } activity)
        {
            // A parent span already running longer than the threshold will keep the trace.
            var elapsed = DateTime.UtcNow - activity.StartTimeUtc;
            if (elapsed >= _threshold)
            {
                return new SamplingResult(SamplingDecision.RecordAndSample);
            }
        }

        return decision;
    }

    // Sampler.Description is not virtual in OpenTelemetry 1.20, so this must not be
    // an override. It still shows up when a sampler is inspected while debugging.
    public string Description => "LatencyAwareTraceIdRatio";
}

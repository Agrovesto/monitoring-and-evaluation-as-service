using System.Diagnostics;
using System.Diagnostics.Metrics;
using Agrovesto.Backend.API.Observability;

namespace Agrovesto.Backend.MonitoringEvaluation.Test.Observability;

public sealed class OperationTelemetryTests : IDisposable
{
    private readonly ActivitySource _source = new(PlatformTelemetry.ActivitySourceName, "1.0.0");
    private readonly Meter _meter = new(PlatformTelemetry.MeterName, "1.0.0");
    private readonly List<Measurement> _measurements = [];
    private readonly MeterListener _listener;

    private sealed record Measurement(string Instrument, long LongValue, double DoubleValue, KeyValuePair<string, object?>[] Tags);

    public OperationTelemetryTests()
    {
        _listener = new MeterListener
        {
            InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == PlatformTelemetry.MeterName)
                    listener.EnableMeasurementEvents(instrument);
            }
        };
        _listener.SetMeasurementEventCallback<long>((instrument, measurement, tags, _) =>
            _measurements.Add(new Measurement(instrument.Name, measurement, 0, tags.ToArray())));
        _listener.SetMeasurementEventCallback<double>((instrument, measurement, tags, _) =>
            _measurements.Add(new Measurement(instrument.Name, 0, measurement, tags.ToArray())));
        _listener.Start();
    }

    public void Dispose()
    {
        _listener.Dispose();
        _source.Dispose();
        _meter.Dispose();
    }

    private OperationTelemetry Create() => new(_source, _meter);

    [Fact]
    public async Task Success_records_counter_and_histogram_with_success_outcome()
    {
        var telemetry = Create();

        var result = await telemetry.TrackAsync("demo.op", (_, _) => Task.FromResult(123));

        Assert.Equal(123, result);
        var counter = Assert.Single(_measurements, m => m.Instrument == PlatformTelemetry.OperationCounterName);
        Assert.Equal("demo.op", Tag(counter, "operation"));
        Assert.Equal("success", Tag(counter, "outcome"));

        var histogram = Assert.Single(_measurements, m => m.Instrument == PlatformTelemetry.OperationDurationHistogramName);
        Assert.True(histogram.DoubleValue >= 0);
        Assert.Equal("demo.op", Tag(histogram, "operation"));
    }

    [Fact]
    public async Task Failure_is_recorded_and_rethrown_unchanged()
    {
        var telemetry = Create();
        var expected = new InvalidOperationException("original failure");

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            telemetry.TrackAsync<int>("demo.fail", (_, _) => Task.FromException<int>(expected)));

        Assert.Same(expected, thrown); // never wrapped
        var counter = Assert.Single(_measurements, m => m.Instrument == PlatformTelemetry.OperationCounterName);
        Assert.Equal("failure", Tag(counter, "outcome"));
        Assert.Equal("InvalidOperationException", Tag(counter, "error.type"));
    }

    [Fact]
    public async Task Cancellation_is_preserved_and_recorded_as_cancelled()
    {
        var telemetry = Create();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            telemetry.TrackAsync("demo.cancel", async (_, ct) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(30), ct);
                return 1;
            }, cts.Token));

        var counter = Assert.Single(_measurements, m => m.Instrument == PlatformTelemetry.OperationCounterName);
        Assert.Equal("cancelled", Tag(counter, "outcome"));
        Assert.Null(Tag(counter, "error.type"));
    }

    [Fact]
    public async Task Activity_is_created_with_operation_tag_when_listener_exists()
    {
        using var activityListener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == PlatformTelemetry.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded
        };
        ActivitySource.AddActivityListener(activityListener);

        var telemetry = Create();
        Activity? observed = null;

        await telemetry.TrackAsync("demo.span", (activity, _) =>
        {
            observed = activity;
            return Task.FromResult(0);
        });

        Assert.NotNull(observed);
        Assert.Equal("demo.span", observed.OperationName);
        Assert.Equal("demo.span", observed.GetTagItem("operation"));
    }

    [Fact]
    public async Task Tolerates_no_listener_for_spans()
    {
        // No ActivityListener registered → StartActivity returns null.
        var telemetry = Create();
        var result = await telemetry.TrackAsync("demo.nolistener", (activity, _) =>
        {
            Assert.Null(activity);
            return Task.FromResult("still-works");
        });
        Assert.Equal("still-works", result);
    }

    [Fact]
    public void RecordOperation_supports_manual_recording_with_error_type()
    {
        var telemetry = Create();
        telemetry.RecordOperation("demo.manual", "failure", 12.5, "TimeoutException");

        var counter = Assert.Single(_measurements, m => m.Instrument == PlatformTelemetry.OperationCounterName);
        Assert.Equal("failure", Tag(counter, "outcome"));
        Assert.Equal("TimeoutException", Tag(counter, "error.type"));

        var histogram = Assert.Single(_measurements, m => m.Instrument == PlatformTelemetry.OperationDurationHistogramName);
        Assert.Equal(12.5, histogram.DoubleValue);
    }

    [Fact]
    public void Rejects_empty_operation_names()
    {
        var telemetry = Create();
        Assert.ThrowsAsync<ArgumentException>(() => telemetry.TrackAsync(" ", (_, _) => Task.CompletedTask));
    }

    private static object? Tag(Measurement measurement, string name) =>
        measurement.Tags.FirstOrDefault(t => t.Key == name).Value;
}

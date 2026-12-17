using Agrovesto.Backend.MonitoringEvaluation.API.Observability;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Moq;
using OpenTelemetry.Trace;

namespace Agrovesto.Backend.MonitoringEvaluation.API.Tests.Observability;

[Collection(ProcessStateCollection.Name)]
public sealed class TelemetryTests
{
    private static IServiceCollection Services() => new ServiceCollection();

    private static IHostEnvironment Development()
        => Mock.Of<IHostEnvironment>(environment => environment.EnvironmentName == "Development");

    [Fact]
    public void MonevalTelemetry_ExportsInstrumentNames_WithServiceNamespace()
    {
        Assert.Equal("Agrovesto.MonitoringEvaluation", MonevalTelemetry.ActivitySourceName);
        Assert.Equal("Agrovesto.MonitoringEvaluation", MonevalTelemetry.MeterName);
        Assert.Equal(Agrovesto.Backend.MonitoringEvaluation.API.Hosting.MonevalHost.ServiceName,
            MonevalTelemetry.ServiceName);
    }

    [Fact]
    public void AddMonevalObservability_BindsOptionsAndRegistersTelemetry()
    {
        var configuration = TestConfiguration.With(
            ("OpenTelemetry:Enabled", "true"),
            ("OpenTelemetry:Endpoint", "http://localhost:4317"),
            ("OpenTelemetry:Traces:Enabled", "true"),
            ("OpenTelemetry:Metrics:Enabled", "true"));

        var services = Services();
        services.AddMonevalObservability(configuration, Development(), "monitoring-evaluation", "1.0.0");

        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<TelemetryOptions>>().Value;

        Assert.True(options.Enabled);
        Assert.Equal("http://localhost:4317", options.Endpoint);
        Assert.True(options.Traces.Enabled);
        Assert.True(options.Metrics.Enabled);
    }

    [Fact]
    public void ResolveExporterSettings_StandardOtlpEnvironmentValuesOverrideAppsettings()
    {
        var configuration = TestConfiguration.With(
            ("OTEL_EXPORTER_OTLP_ENDPOINT", "http://alloy:4318"),
            ("OTEL_EXPORTER_OTLP_PROTOCOL", "http/protobuf"),
            ("OTEL_EXPORTER_OTLP_HEADERS", "x-api-key=runtime-token"));
        var options = new TelemetryOptions
        {
            Endpoint = "http://json-config:4317",
            Protocol = OtlpExportProtocol.Grpc,
            Headers = "x-api-key=json-token"
        };

        var resolved = TelemetryRegistration.ResolveExporterSettings(configuration, options);

        Assert.Equal("http://alloy:4318", resolved.Endpoint);
        Assert.Equal(OtlpExportProtocol.HttpProtobuf, resolved.Protocol);
        Assert.Equal("x-api-key=runtime-token", resolved.Headers);
    }

    [Fact]
    public void ResolveExporterSettings_PerSignalValuesOverrideGlobalValues()
    {
        var configuration = TestConfiguration.With(
            ("OTEL_EXPORTER_OTLP_ENDPOINT", "http://alloy:4317"),
            ("OTEL_EXPORTER_OTLP_PROTOCOL", "grpc"),
            ("OTEL_EXPORTER_OTLP_HEADERS", "x-api-key=global"),
            ("OTEL_EXPORTER_OTLP_METRICS_ENDPOINT", "http://alloy-metrics:4318"),
            ("OTEL_EXPORTER_OTLP_METRICS_PROTOCOL", "http/protobuf"),
            ("OTEL_EXPORTER_OTLP_METRICS_HEADERS", "x-api-key=metrics"));
        var options = new TelemetryOptions
        {
            Endpoint = "http://json-config:4317",
            Protocol = OtlpExportProtocol.Grpc,
            Headers = "x-api-key=json"
        };

        var resolved = TelemetryRegistration.ResolveExporterSettings(configuration, options, "METRICS");

        Assert.Equal("http://alloy-metrics:4318", resolved.Endpoint);
        Assert.Equal(OtlpExportProtocol.HttpProtobuf, resolved.Protocol);
        Assert.Equal("x-api-key=metrics", resolved.Headers);
    }

    [Fact]
    public void ResolveExporterSettings_UsesAppsettingsWhenStandardEnvironmentIsAbsent()
    {
        var configuration = TestConfiguration.Empty();
        var options = new TelemetryOptions
        {
            Endpoint = "http://collector:4317",
            Protocol = OtlpExportProtocol.Grpc,
            Headers = "x-api-key=config-token"
        };

        var resolved = TelemetryRegistration.ResolveExporterSettings(configuration, options);

        Assert.Equal(options.Endpoint, resolved.Endpoint);
        Assert.Equal(OtlpExportProtocol.Grpc, resolved.Protocol);
        Assert.Equal(options.Headers, resolved.Headers);
    }

    [Fact]
    public void AddMonevalObservability_RespectsDisabledSwitch()
    {
        var configuration = TestConfiguration.With(("OpenTelemetry:Enabled", "false"));
        var services = Services();

        services.AddMonevalObservability(configuration, Development(), "monitoring-evaluation", "1.0.0");

        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<TelemetryOptions>>().Value;

        Assert.False(options.Enabled);
    }

    [Fact]
    public void LatencySampler_DelegatesToRatioForFastSpans()
    {
        var sampler = new LatencyAwareTraceIdRatioSampler(0.0, TimeSpan.FromMinutes(5));

        var result = sampler.ShouldSample(new SamplingParameters(
            parentContext: default,
            traceId: System.Diagnostics.ActivityTraceId.CreateRandom(),
            name: "op",
            kind: System.Diagnostics.ActivityKind.Internal,
            tags: null,
            links: null));

        Assert.Equal(SamplingDecision.Drop, result.Decision);
    }

    [Fact]
    public void TelemetryOptions_HasSafeDefaults()
    {
        var options = new TelemetryOptions();

        Assert.True(options.Enabled);
        Assert.True(options.Traces.Enabled);
        Assert.True(options.Metrics.Enabled);
        Assert.Equal("ParentBasedTraceIdRatio", options.Sampler.Type);
        Assert.Contains("/api/v2/m-and-e/health/live", options.Sampler.ExcludedPaths);
    }

    [Fact]
    public void TelemetryOptions_SectionName_MatchesAppsettingsKey()
    {
        Assert.Equal("OpenTelemetry", TelemetryOptions.SectionName);
    }

    [Fact]
    public void Metrics_AreRecordedOnTheServiceMeter()
    {
        var measurements = new List<(string Name, double Value)>();
        using var listener = new System.Diagnostics.Metrics.MeterListener();
        listener.SetMeasurementEventCallback<long>((instrument, value, _, _) =>
            measurements.Add((instrument.Name, value)));
        listener.SetMeasurementEventCallback<double>((instrument, value, _, _) =>
            measurements.Add((instrument.Name, value)));
        listener.Start();

        // InstrumentPublished only fires for instruments created after the listener
        // starts. These instruments are static, so whichever test touches them first
        // in this process creates them; enabling them explicitly keeps this test
        // independent of that ordering.
        listener.EnableMeasurementEvents(MonevalTelemetry.DatasetsCreated);
        listener.EnableMeasurementEvents(MonevalTelemetry.RecordsCreated);
        listener.EnableMeasurementEvents(MonevalTelemetry.FormulaEvaluationMilliseconds);

        MonevalTelemetry.DatasetsCreated.Add(1);
        MonevalTelemetry.RecordsCreated.Add(3);
        MonevalTelemetry.FormulaEvaluationMilliseconds.Record(12.5);

        Assert.Contains(measurements, measurement => measurement.Name == "moneval.datasets.created");
        Assert.Contains(measurements, measurement => measurement.Name == "moneval.records.created");
        Assert.Contains(measurements, measurement => measurement.Name == "moneval.formula.evaluation.duration");
    }

    [Fact]
    public void StartupTracker_TransitionsThroughLifecycle()
    {
        StartupTracker.Reset();

        Assert.Equal(StartupTracker.State.Starting, StartupTracker.Current);
        Assert.Null(StartupTracker.ReadyAt);

        StartupTracker.MarkPhase("configuration", TimeSpan.FromMilliseconds(4));
        StartupTracker.MarkReady();

        Assert.Equal(StartupTracker.State.Ready, StartupTracker.Current);
        Assert.NotNull(StartupTracker.ReadyAt);
        Assert.Single(StartupTracker.RecordedPhases);
        Assert.True(StartupTracker.StartupDuration >= TimeSpan.Zero);

        StartupTracker.MarkShuttingDown();
        Assert.Equal(StartupTracker.State.ShuttingDown, StartupTracker.Current);
    }

    [Fact]
    public void StartupTracker_MarkReadyIsIdempotent()
    {
        StartupTracker.Reset();
        StartupTracker.MarkReady();
        var firstReadyAt = StartupTracker.ReadyAt;

        StartupTracker.MarkReady();

        Assert.Equal(firstReadyAt, StartupTracker.ReadyAt);
    }

    [Fact]
    public void StartupTracker_RecordsFailures()
    {
        StartupTracker.Reset();

        StartupTracker.MarkFailed("step 1", new InvalidOperationException("boom"));

        Assert.Equal(StartupTracker.State.Failed, StartupTracker.Current);
        Assert.Contains("boom", StartupTracker.LastError);
        Assert.Single(StartupTracker.RecordedFailures);
    }
}

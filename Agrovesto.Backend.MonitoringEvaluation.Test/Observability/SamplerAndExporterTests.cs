using System.Diagnostics;
using Agrovesto.Backend.API.Observability;
using OpenTelemetry;
using OpenTelemetry.Trace;

namespace Agrovesto.Backend.MonitoringEvaluation.Test.Observability;

public sealed class SamplerAndPropagatorTests : IDisposable
{
    private readonly OpenTelemetry.Context.Propagation.TextMapPropagator _original =
        OpenTelemetry.Context.Propagation.Propagators.DefaultTextMapPropagator;

    public void Dispose()
    {
        OpenTelemetry.Sdk.SetDefaultTextMapPropagator(_original);
    }

    [Theory]
    [InlineData("always_on", typeof(AlwaysOnSampler))]
    [InlineData("always_off", typeof(AlwaysOffSampler))]
    [InlineData("traceidratio", typeof(TraceIdRatioBasedSampler))]
    [InlineData("parentbased_traceidratio", typeof(ParentBasedSampler))]
    [InlineData("parentbased_always_on", typeof(ParentBasedSampler))]
    [InlineData("everything-else", typeof(ParentBasedSampler))] // default fallback
    public void Sampler_selection(string sampler, Type expectedType)
    {
        var options = new ObservabilityOptions { Sampler = sampler, SamplingRatio = 0.5 };
        Assert.IsType(expectedType, ObservabilityServiceCollectionExtensions.CreateSampler(options));
    }

    [Fact]
    public void Propagators_none_disables_propagation()
    {
        ObservabilityServiceCollectionExtensions.ConfigurePropagators("none");
        Assert.IsType<OpenTelemetry.Context.Propagation.NoopTextMapPropagator>(
            OpenTelemetry.Context.Propagation.Propagators.DefaultTextMapPropagator);
    }

    [Fact]
    public void Propagators_default_is_tracecontext_plus_baggage()
    {
        ObservabilityServiceCollectionExtensions.ConfigurePropagators("tracecontext,baggage");
        var fields = OpenTelemetry.Context.Propagation.Propagators.DefaultTextMapPropagator.Fields;
        Assert.Contains("traceparent", fields);
        Assert.Contains("baggage", fields);
    }

    [Fact]
    public void Propagators_tracecontext_only_excludes_baggage()
    {
        ObservabilityServiceCollectionExtensions.ConfigurePropagators("tracecontext");
        var propagator = OpenTelemetry.Context.Propagation.Propagators.DefaultTextMapPropagator;
        Assert.IsType<OpenTelemetry.Context.Propagation.TraceContextPropagator>(propagator);
        Assert.Contains("traceparent", propagator.Fields);
        Assert.DoesNotContain("baggage", propagator.Fields);
    }

    [Fact]
    public void Propagators_null_falls_back_to_default_contract()
    {
        ObservabilityServiceCollectionExtensions.ConfigurePropagators(null);
        var fields = OpenTelemetry.Context.Propagation.Propagators.DefaultTextMapPropagator.Fields;
        Assert.Contains("traceparent", fields);
        Assert.Contains("baggage", fields);
    }
}

public sealed class OtlpExporterConfigurationTests
{
    private static ObservabilityOptions OptionsWith(string? endpoint, string protocol = "grpc") =>
        new() { OtlpEndpoint = endpoint, OtlpProtocol = protocol, OtlpHeaders = "a=b" };

    [Fact]
    public void Exporter_requires_an_explicit_endpoint()
    {
        Assert.Throws<ArgumentException>(() =>
            ObservabilityServiceCollectionExtensions.ConfigureOtlpExporter(
                new OtlpExporterOptions(), " ", OptionsWith(null)));
    }

    [Fact]
    public void Configured_endpoint_protocol_headers_and_timeout_are_applied()
    {
        var target = new OtlpExporterOptions();
        var options = OptionsWith("http://collector:4317");
        options.OtlpTimeoutMilliseconds = 4321;

        ObservabilityServiceCollectionExtensions.ConfigureOtlpExporter(target, "http://collector:4317", options, boundedBatch: true);

        Assert.Equal(new Uri("http://collector:4317"), target.Endpoint);
        Assert.Equal(OtlpExportProtocol.Grpc, target.Protocol);
        Assert.Equal("a=b", target.Headers);
        Assert.Equal(4321, target.TimeoutMilliseconds);
        Assert.Equal(ExportProcessorType.Batch, target.ExportProcessorType);
        Assert.Equal(2_048, target.BatchExportProcessorOptions.MaxQueueSize);
        Assert.Equal(512, target.BatchExportProcessorOptions.MaxExportBatchSize);
        Assert.Equal(5_000, target.BatchExportProcessorOptions.ScheduledDelayMilliseconds);
    }

    [Fact]
    public void Http_protobuf_protocol_mapping()
    {
        var target = new OtlpExporterOptions();
        ObservabilityServiceCollectionExtensions.ConfigureOtlpExporter(
            target, "http://collector:4318", OptionsWith("http://collector:4318", "http/protobuf"), boundedBatch: false);
        Assert.Equal(OtlpExportProtocol.HttpProtobuf, target.Protocol);
    }
}

public sealed class PlatformLoggerTests
{
    [Theory]
    [InlineData("Information", Serilog.Events.LogEventLevel.Information)]
    [InlineData("warning", Serilog.Events.LogEventLevel.Warning)]
    [InlineData("DEBUG", Serilog.Events.LogEventLevel.Debug)]
    [InlineData("nonsense", Serilog.Events.LogEventLevel.Information)]
    [InlineData(null, Serilog.Events.LogEventLevel.Information)]
    public void Level_parsing(string? input, Serilog.Events.LogEventLevel expected)
    {
        Assert.Equal(expected, PlatformLogger.ParseLevel(input));
    }

    [Fact]
    public void File_logging_requires_flag_and_path()
    {
        Assert.False(PlatformLogger.ShouldEnableFileLogging(new ObservabilityOptions()));
        Assert.False(PlatformLogger.ShouldEnableFileLogging(new ObservabilityOptions { FileLoggingEnabled = true, LogFilePath = " " }));
        Assert.True(PlatformLogger.ShouldEnableFileLogging(new ObservabilityOptions { FileLoggingEnabled = true, LogFilePath = "logs/x-.log" }));
    }

    [Fact]
    public void Full_configuration_writes_known_levels_without_throwing()
    {
        var service = new PlatformServiceInfo("svc", "ns", "1.0.0", "sha", "test", "inst", "blue", DateTimeOffset.UtcNow);
        var configuration = PlatformLogger.Configure(new Serilog.LoggerConfiguration(), new ObservabilityOptions
        {
            MinimumLevel = "Debug",
            LevelOverrides = new Dictionary<string, string>
            {
                ["Microsoft.AspNetCore.Hosting.Diagnostics"] = "Warning",
                ["Bad"] = "NotALevel" // invalid override is skipped safely
            }
        }, service);

        using var logger = configuration.CreateLogger();
        logger.Information("pipeline smoke test");
    }

    [Fact]
    public void Bootstrap_logger_emits_json_contract()
    {
        var service = new PlatformServiceInfo("svc", "ns", "2.0.0", "sha2", "test", "inst", "green", DateTimeOffset.UtcNow);
        using var logger = PlatformLogger.CreateBootstrapLogger(service);
        using var output = new StringWriter();
        Console.SetOut(output);
        try
        {
            logger.Warning("bootstrap {Value}", 1);
        }
        finally
        {
            Console.SetOut(new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true });
        }

        var text = output.ToString();
        Assert.Contains("\"service\":\"svc\"", text);
        Assert.Contains("\"level\":\"Warning\"", text);
        Assert.Contains("\"slot\":\"green\"", text);
    }
}

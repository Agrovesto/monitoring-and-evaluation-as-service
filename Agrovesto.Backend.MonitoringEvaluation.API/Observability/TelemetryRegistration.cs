using Microsoft.Extensions.Options;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Agrovesto.Backend.MonitoringEvaluation.API.Observability;

/// <summary>
/// Bound from the <c>OpenTelemetry</c> configuration section.
/// All three signal switches default on; <see cref="Endpoint"/> may also be supplied through the
/// standard <c>OTEL_EXPORTER_OTLP_ENDPOINT</c> variable picked up by the OTLP exporter itself.
/// </summary>
public sealed class TelemetryOptions
{
    public const string SectionName = "OpenTelemetry";

    public bool Enabled { get; set; } = true;

    public string? Endpoint { get; set; }

    public OtlpExportProtocol Protocol { get; set; } = OtlpExportProtocol.Grpc;

    public string? Headers { get; set; }

    public bool ConsoleExporter { get; set; }

    public TelemetrySignalOptions Traces { get; set; } = new();
    public TelemetrySignalOptions Metrics { get; set; } = new();

    public SamplerOptions Sampler { get; set; } = new();

    /// <summary>Extra activity sources beyond the defaults (e.g. third-party libs).</summary>
    public string[] AdditionalActivitySources { get; set; } = [];

    /// <summary>Extra meters beyond the defaults.</summary>
    public string[] AdditionalMeters { get; set; } = [];

    /// <summary>Milliseconds between metric exports to the collector.</summary>
    public int MetricExportIntervalMilliseconds { get; set; } = 60_000;

    public int MetricExportTimeoutMilliseconds { get; set; } = 30_000;
}

public sealed class TelemetrySignalOptions
{
    public bool Enabled { get; set; } = true;
}

public sealed class SamplerOptions
{
    public string Type { get; set; } = "ParentBasedTraceIdRatio";

    /// <summary>Fraction of root traces sampled. 1.0 = everything.</summary>
    public double Ratio { get; set; } = 1.0;

    /// <summary>Only sample spans/latencies slower than this (used by the latency sampler).</summary>
    public int LatencyThresholdMilliseconds { get; set; } = 500;

    /// <summary>
    /// Force-sample these paths even when the ratio rejects the trace, so health probes and
    /// the metrics endpoint which run every few seconds never create noise in a sampled backend.
    /// </summary>
    public string[] ExcludedPaths { get; set; } =
    [
        "/health", "/health/live", "/health/ready", "/health/startup",
        "/api/v2/m-and-e/health", "/api/v2/m-and-e/health/live", "/api/v2/m-and-e/health/ready",
        "/api/v2/m-and-e/health/startup"
    ];
}

internal static class TelemetryRegistration
{
    public static IServiceCollection AddMonevalObservability(this IServiceCollection services,
        IConfiguration configuration, IHostEnvironment environment, string serviceName,
        string serviceVersion)
    {
        var section = configuration.GetSection(TelemetryOptions.SectionName);
        services.Configure<TelemetryOptions>(section);
        var options = section.Get<TelemetryOptions>() ?? new TelemetryOptions();

        if (!options.Enabled)
        {
            return services;
        }

        var sampler = BuildSampler(options, configuration, environment);
        var traceExporterSettings = ResolveExporterSettings(configuration, options, "TRACES");
        var metricExporterSettings = ResolveExporterSettings(configuration, options, "METRICS");
        var metricExportInterval = PositiveIntOrDefault(
            configuration["OTEL_METRIC_EXPORT_INTERVAL"], options.MetricExportIntervalMilliseconds);
        var metricExportTimeout = PositiveIntOrDefault(
            configuration["OTEL_METRIC_EXPORT_TIMEOUT"], options.MetricExportTimeoutMilliseconds);
        var console = options.ConsoleExporter;

        var otel = services.AddOpenTelemetry()
            .ConfigureResource(resource => resource
                .AddService(serviceName: serviceName, serviceVersion: serviceVersion)
                .AddAttributes(new[]
                {
                    new KeyValuePair<string, object>("deployment.environment", environment.EnvironmentName),
                    new KeyValuePair<string, object>("service.namespace", "agrovesto.nomaos"),
                    new KeyValuePair<string, object>("host.name", Environment.MachineName)
                })
                .AddTelemetrySdk());

        if (options.Traces.Enabled)
        {
            otel.WithTracing(tracing =>
            {
                tracing
                    .SetSampler(sampler)
                    .AddAspNetCoreInstrumentation(o =>
                    {
                        o.RecordException = true;
                        o.Filter = context =>
                            !options.Sampler.ExcludedPaths.Any(path =>
                                context.Request.Path.StartsWithSegments(path, StringComparison.OrdinalIgnoreCase));
                    })
                    .AddHttpClientInstrumentation(o =>
                    {
                        o.RecordException = true;
                        o.FilterHttpRequestMessage = _ => true;
                    })
                    .AddSource(MonevalTelemetry.ActivitySourceName)
                    .AddSource("Agrovesto.Backend.*");

                foreach (var source in options.AdditionalActivitySources)
                {
                    tracing.AddSource(source);
                }

                tracing.AddOtlpExporter(exporter =>
                {
                    ConfigureExporter(exporter, traceExporterSettings.Endpoint,
                        traceExporterSettings.Protocol, traceExporterSettings.Headers);
                });

                if (console)
                {
                    tracing.AddConsoleExporter();
                }
            });
        }

        if (options.Metrics.Enabled)
        {
            otel.WithMetrics(metrics =>
            {
                metrics.SetExemplarFilter(ExemplarFilterType.TraceBased);

                metrics
                    .AddAspNetCoreInstrumentation()
                    .AddHttpClientInstrumentation()
                    .AddRuntimeInstrumentation()
                    .AddMeter("Microsoft.AspNetCore.Hosting")
                    .AddMeter("Microsoft.AspNetCore.Server.Kestrel")
                    .AddMeter(MonevalTelemetry.MeterName);

                foreach (var meter in options.AdditionalMeters)
                {
                    metrics.AddMeter(meter);
                }

                metrics.AddOtlpExporter((exporter, readerOptions) =>
                {
                    ConfigureExporter(exporter, metricExporterSettings.Endpoint,
                        metricExporterSettings.Protocol, metricExporterSettings.Headers);
                    readerOptions.PeriodicExportingMetricReaderOptions.ExportIntervalMilliseconds =
                        metricExportInterval;
                    readerOptions.PeriodicExportingMetricReaderOptions.ExportTimeoutMilliseconds =
                        metricExportTimeout;
                });

                if (console)
                {
                    metrics.AddConsoleExporter();
                }
            });
        }

        return services;
    }

    internal static (string? Endpoint, OtlpExportProtocol Protocol, string? Headers)
        ResolveExporterSettings(IConfiguration configuration, TelemetryOptions options,
            string? signal = null)
    {
        // Per-signal OTLP variables override the global OTLP variables, which override
        // service-specific appsettings. This follows the OpenTelemetry environment contract.
        var signalPrefix = string.IsNullOrWhiteSpace(signal)
            ? "OTEL_EXPORTER_OTLP_"
            : $"OTEL_EXPORTER_OTLP_{signal.ToUpperInvariant()}_";

        var endpoint = FirstNonEmpty(
            configuration[signalPrefix + "ENDPOINT"],
            configuration["OTEL_EXPORTER_OTLP_ENDPOINT"],
            options.Endpoint);

        var protocolValue = FirstNonEmpty(
            configuration[signalPrefix + "PROTOCOL"],
            configuration["OTEL_EXPORTER_OTLP_PROTOCOL"],
            options.Protocol.ToString());

        var headers = FirstNonEmpty(
            configuration[signalPrefix + "HEADERS"],
            configuration["OTEL_EXPORTER_OTLP_HEADERS"],
            options.Headers);

        var protocol = protocolValue.Trim().ToLowerInvariant() switch
        {
            "grpc" => OtlpExportProtocol.Grpc,
            "http/protobuf" or "httpprotobuf" => OtlpExportProtocol.HttpProtobuf,
            _ => throw new InvalidOperationException(
                "OTEL_EXPORTER_OTLP_PROTOCOL must be 'grpc' or 'http/protobuf'.")
        };

        return (endpoint, protocol, headers);
    }

    private static string? FirstNonEmpty(params string?[] values)
        => values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));

    private static int PositiveIntOrDefault(string? value, int fallback)
        => int.TryParse(value, System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture, out var parsed) && parsed > 0
            ? parsed
            : Math.Max(1, fallback);

    private static void ConfigureExporter(OtlpExporterOptions exporter, string? endpoint,
        OtlpExportProtocol protocol, string? headers)
    {
        if (!string.IsNullOrWhiteSpace(endpoint))
        {
            exporter.Endpoint = new Uri(endpoint);
        }

        exporter.Protocol = protocol;

        if (!string.IsNullOrWhiteSpace(headers))
        {
            exporter.Headers = headers;
        }
    }

    private static Sampler BuildSampler(TelemetryOptions options, IConfiguration configuration,
        IHostEnvironment environment)
    {
        var sampler = options.Sampler;

        // Standard OTel env var wins when set (0..1).
        var envRatio = Environment.GetEnvironmentVariable("OTEL_TRACES_SAMPLER_ARG");
        if (double.TryParse(envRatio, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var parsedRatio)
            && parsedRatio is >= 0 and <= 1)
        {
            sampler.Ratio = parsedRatio;
        }

        return sampler.Type.ToLowerInvariant() switch
        {
            "alwayson" or "always_on" => new AlwaysOnSampler(),
            "alwaysoff" or "always_off" => new AlwaysOffSampler(),
            "traceidratio" => new TraceIdRatioBasedSampler(sampler.Ratio),
            "parentbasedtraceidratio" => new ParentBasedSampler(
                new TraceIdRatioBasedSampler(sampler.Ratio)),
            "latency" => new LatencyAwareTraceIdRatioSampler(sampler.Ratio,
                TimeSpan.FromMilliseconds(sampler.LatencyThresholdMilliseconds)),
            _ => new ParentBasedSampler(new TraceIdRatioBasedSampler(sampler.Ratio))
        };
    }
}

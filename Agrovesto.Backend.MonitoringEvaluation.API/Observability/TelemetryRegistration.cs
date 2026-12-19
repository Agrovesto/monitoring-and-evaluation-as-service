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

    /// <summary>Seconds between metric pushes to the collector.</summary>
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
        "/api/v2/m-and-e/health/startup", "/api/v2/m-and-e/metrics", "/metrics"
    ];
}

internal static class OtlpConfiguration
{
    public static string? ResolveEndpoint(IConfiguration configuration, string? fallback = null)
        => FirstNonEmpty(configuration["OTEL_EXPORTER_OTLP_ENDPOINT"],
            configuration["OpenTelemetry:Endpoint"], fallback);

    public static string? ResolveHeaders(IConfiguration configuration, string? fallback = null)
        => FirstNonEmpty(configuration["OTEL_EXPORTER_OTLP_HEADERS"],
            configuration["OpenTelemetry:Headers"], fallback);

    public static string ResolveProtocol(IConfiguration configuration, string? fallback = null)
        => FirstNonEmpty(configuration["OTEL_EXPORTER_OTLP_PROTOCOL"],
            configuration["OpenTelemetry:Protocol"], fallback) ?? "grpc";

    public static bool UsesHttpProtobuf(IConfiguration configuration, string? fallback = null)
        => ResolveProtocol(configuration, fallback).Equals("http/protobuf", StringComparison.OrdinalIgnoreCase)
           || ResolveProtocol(configuration, fallback).Equals("httpprotobuf", StringComparison.OrdinalIgnoreCase);

    private static string? FirstNonEmpty(params string?[] values)
        => values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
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

        if (!options.Enabled ||
            configuration.GetValue<bool>("OTEL_SDK_DISABLED"))
        {
            return services;
        }

        serviceName = configuration["OTEL_SERVICE_NAME"] ?? serviceName;

        var sampler = BuildSampler(options, configuration, environment);
        var protocol = OtlpConfiguration.UsesHttpProtobuf(configuration, options.Protocol.ToString())
            ? OtlpExportProtocol.HttpProtobuf
            : OtlpExportProtocol.Grpc;
        var endpoint = OtlpConfiguration.ResolveEndpoint(configuration, options.Endpoint);
        var headers = OtlpConfiguration.ResolveHeaders(configuration, options.Headers);
        var console = options.ConsoleExporter;

        var otel = services.AddOpenTelemetry()
            .ConfigureResource(resource => resource
                .AddService(serviceName: serviceName, serviceVersion: serviceVersion)
                .AddAttributes(new[]
                {
                    new KeyValuePair<string, object>("deployment.environment", environment.EnvironmentName),
                    new KeyValuePair<string, object>("deployment.environment.name", environment.EnvironmentName),
                    new KeyValuePair<string, object>("service.namespace", "agrovesto"),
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
                    .AddSqlClientInstrumentation(o =>
                    {
                        o.SetDbStatementForText = false;
                        o.RecordException = false;
                    })
                    .AddSource(MonevalTelemetry.ActivitySourceName)
                    .AddSource("Agrovesto.Backend.*");

                foreach (var source in options.AdditionalActivitySources)
                {
                    tracing.AddSource(source);
                }

                if (!string.IsNullOrWhiteSpace(endpoint) &&
                    !string.Equals(configuration["OTEL_TRACES_EXPORTER"], "none", StringComparison.OrdinalIgnoreCase))
                {
                    tracing.AddOtlpExporter(exporter =>
                    {
                        ConfigureExporter(exporter, endpoint, protocol, headers);
                    });
                }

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

                if (!string.IsNullOrWhiteSpace(endpoint) &&
                    !string.Equals(configuration["OTEL_METRICS_EXPORTER"], "none", StringComparison.OrdinalIgnoreCase))
                {
                    metrics.AddOtlpExporter(exporter =>
                    {
                        ConfigureExporter(exporter, endpoint, protocol, headers);
                        exporter.ExportProcessorType = ExportProcessorType.Batch;
                    });
                }

                if (console)
                {
                    metrics.AddConsoleExporter();
                }
            });
        }

        return services;
    }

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

        // Standard OpenTelemetry environment variables override section defaults.
        var envRatio = configuration["OTEL_TRACES_SAMPLER_ARG"];
        if (double.TryParse(envRatio, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var parsedRatio)
            && parsedRatio is >= 0 and <= 1)
        {
            sampler.Ratio = parsedRatio;
        }

        var configuredSampler = configuration["OTEL_TRACES_SAMPLER"];
        var samplerType = string.IsNullOrWhiteSpace(configuredSampler)
            ? sampler.Type
            : configuredSampler.Replace("_", string.Empty, StringComparison.Ordinal).ToLowerInvariant();

        return samplerType.ToLowerInvariant() switch
        {
            "alwayson" => new AlwaysOnSampler(),
            "alwaysoff" => new AlwaysOffSampler(),
            "traceidratio" => new TraceIdRatioBasedSampler(sampler.Ratio),
            "parentbasedalwayson" => new ParentBasedSampler(new AlwaysOnSampler()),
            "parentbasedalwaysoff" => new ParentBasedSampler(new AlwaysOffSampler()),
            "parentbasedtraceidratio" => new ParentBasedSampler(
                new TraceIdRatioBasedSampler(sampler.Ratio)),
            "latency" => new LatencyAwareTraceIdRatioSampler(sampler.Ratio,
                TimeSpan.FromMilliseconds(sampler.LatencyThresholdMilliseconds)),
            _ => new ParentBasedSampler(new TraceIdRatioBasedSampler(sampler.Ratio))
        };
    }
}

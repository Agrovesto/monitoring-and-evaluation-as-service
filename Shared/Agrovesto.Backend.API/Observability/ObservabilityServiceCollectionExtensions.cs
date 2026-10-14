using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Agrovesto.Backend.API.Observability;

public static class ObservabilityServiceCollectionExtensions
{
    /// <summary>
    /// Registers the platform OpenTelemetry pipeline:
    ///  - one consistent resource identity across all signals
    ///    (service.name/namespace/version/instance.id, deployment
    ///    environment + slot, host identity, source revision), with
    ///    OTEL_RESOURCE_ATTRIBUTES honoured through the environment detector;
    ///  - inbound HTTP, outbound HTTP and database (SqlClient) automatic
    ///    instrumentation, plus runtime/process metrics;
    ///  - path-boundary-aware filtering of /health, /status and configured
    ///    administrative prefixes BEFORE spans are created, for both the
    ///    inbound server and outbound self-probe directions;
    ///  - OTLP exporters that are only registered when an endpoint is
    ///    explicitly configured (never the SDK default localhost:4317) and
    ///    are bounded (batch processor with finite queue/delay/timeout);
    ///  - W3C tracecontext,baggage propagation per OTEL_PROPAGATORS;
    ///  - full OTEL_SDK_DISABLED support: no SDK, no exporters, no
    ///    instrumentation, while manual helpers keep working as no-ops.
    ///
    /// The optional <paramref name="configureTracing"/> / <paramref
    /// name="configureMetrics"/> hooks exist so tests can attach in-memory
    /// processors/readers to the REAL provider builders.
    /// </summary>
    public static IServiceCollection AddPlatformObservability(
        this IServiceCollection services,
        ObservabilityOptions options,
        PlatformServiceInfo service,
        Action<TracerProviderBuilder>? configureTracing = null,
        Action<MeterProviderBuilder>? configureMetrics = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(service);

        services.TryAddSingleton(service);

        // Shared manual-instrumentation primitives. Always available; they
        // tolerate "no listener" (activities become cheap no-ops).
        services.AddSingleton(_ => new ActivitySource(PlatformTelemetry.ActivitySourceName, service.Version));
        services.AddSingleton(_ => new Meter(PlatformTelemetry.MeterName, service.Version));
        services.AddSingleton<OperationTelemetry>();

        ConfigurePropagators(options.Propagators);

        if (ObservabilityOptions.IsSdkDisabled())
        {
            // Explicit, documented no-op mode. The app behaves identically,
            // nothing targets a collector, and manual helpers are safe.
            return services;
        }

        services.AddSingleton<ProcessMetrics>();
        services.AddHostedService<ProcessMetricsInitializer>();

        services
            .AddOpenTelemetry()
            .ConfigureResource(resource => ConfigureResource(resource, options, service))
            .WithTracing(tracing =>
            {
                var matcher = new PathExclusionMatcher(options.TracesExcludedPaths);

                tracing.AddSource(PlatformTelemetry.ActivitySourceName);
                tracing.AddAspNetCoreInstrumentation(aspNetCore =>
                {
                    aspNetCore.Filter = context => !matcher.IsExcluded(context.Request.Path.Value);
                    aspNetCore.RecordException = true;
                    // No URL/query/PII enrichment: route templates and bounded
                    // attributes are provided by the instrumentation defaults.
                });
                tracing.AddHttpClientInstrumentation(httpClient =>
                {
                    // Covers outbound self-probes (health dashboard callers,
                    // deploy verification) before a child span is created.
                    httpClient.FilterHttpRequestMessage = request => !matcher.IsExcluded(request.RequestUri);
                    httpClient.RecordException = true;
                });
                if (options.DatabaseInstrumentationEnabled)
                {
                    tracing.AddSqlClientInstrumentation(sql =>
                    {
                        // SQL command text is never captured by the current
                        // instrumentation; keep it that way explicitly.
                        sql.RecordException = true;
                    });
                }

                tracing.SetSampler(CreateSampler(options));

                if (options.OtlpTracesConfigured)
                {
                    tracing.AddOtlpExporter(otlp =>
                        ConfigureOtlpExporter(otlp, options.ResolveTracesEndpoint()!, options, boundedBatch: true));
                }

                configureTracing?.Invoke(tracing);
            })
            .WithMetrics(metrics =>
            {
                metrics.AddMeter(PlatformTelemetry.MeterName);
                metrics.AddAspNetCoreInstrumentation();
                metrics.AddHttpClientInstrumentation();
                if (options.RuntimeMetricsEnabled)
                    metrics.AddRuntimeInstrumentation();

                if (options.OtlpMetricsConfigured)
                {
                    metrics.AddOtlpExporter((otlp, reader) =>
                    {
                        ConfigureOtlpExporter(otlp, options.ResolveMetricsEndpoint()!, options, boundedBatch: false);
                        reader.PeriodicExportingMetricReaderOptions.ExportIntervalMilliseconds =
                            options.MetricExportIntervalMilliseconds;
                        reader.PeriodicExportingMetricReaderOptions.ExportTimeoutMilliseconds =
                            Math.Max(1_000, options.OtlpTimeoutMilliseconds);
                    });
                }

                configureMetrics?.Invoke(metrics);
            });
        // Logs are bridged to OTLP through the Serilog sink when enabled (see
        // PlatformLogger) — never through a second ILogger provider — so an
        // event is emitted exactly once on the chosen canonical route.

        return services;
    }

    internal static void ConfigureResource(ResourceBuilder resource, ObservabilityOptions options, PlatformServiceInfo service)
    {
        // Environment detector first: OTEL_RESOURCE_ATTRIBUTES and
        // OTEL_SERVICE_NAME are honoured, while the explicit attributes below
        // stay the final (consistent) word for duplicate keys.
        resource.AddEnvironmentVariableDetector();
        resource.AddService(
            serviceName: service.ServiceName,
            serviceNamespace: service.ServiceNamespace,
            serviceVersion: service.Version,
            serviceInstanceId: service.InstanceId);
        resource.AddAttributes(
        [
            new KeyValuePair<string, object>("deployment.environment", service.Environment),
            new KeyValuePair<string, object>("deployment.slot", service.Slot),
            new KeyValuePair<string, object>("host.name", System.Environment.MachineName),
            new KeyValuePair<string, object>("source.revision", service.CommitSha)
        ]);
    }

    internal static Sampler CreateSampler(ObservabilityOptions options)
    {
        return options.Sampler?.Trim().ToLowerInvariant() switch
        {
            "always_off" => new AlwaysOffSampler(),
            "always_on" => new AlwaysOnSampler(),
            "traceidratio" => new TraceIdRatioBasedSampler(options.SamplingRatio),
            "parentbased_always_off" => new ParentBasedSampler(new AlwaysOffSampler()),
            "parentbased_traceidratio" => new ParentBasedSampler(new TraceIdRatioBasedSampler(options.SamplingRatio)),
            _ => new ParentBasedSampler(new AlwaysOnSampler()) // parentbased_always_on (default)
        };
    }

    /// <summary>
    /// Applies the OTEL_PROPAGATORS contract (default tracecontext,baggage)
    /// using OpenTelemetry's own text-map propagators — the ones the SDK
    /// instrumentations actually consult. The service itself never writes
    /// baggage values, so secrets cannot travel in baggage from here.
    /// </summary>
    internal static void ConfigurePropagators(string? propagators)
    {
        var requested = new HashSet<string>(
            (propagators ?? "tracecontext,baggage")
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            StringComparer.OrdinalIgnoreCase);

        if (requested.Contains("none"))
        {
            OpenTelemetry.Sdk.SetDefaultTextMapPropagator(new OpenTelemetry.Context.Propagation.NoopTextMapPropagator());
            return;
        }

        var selected = new List<OpenTelemetry.Context.Propagation.TextMapPropagator>();
        if (requested.Contains("tracecontext"))
            selected.Add(new OpenTelemetry.Context.Propagation.TraceContextPropagator());
        if (requested.Contains("baggage"))
            selected.Add(new OpenTelemetry.Context.Propagation.BaggagePropagator());
        if (requested.Contains("b3"))
            selected.Add(new OpenTelemetry.Context.Propagation.B3Propagator(singleHeader: true));
        if (requested.Contains("b3multi"))
            selected.Add(new OpenTelemetry.Context.Propagation.B3Propagator(singleHeader: false));

        OpenTelemetry.Sdk.SetDefaultTextMapPropagator(selected.Count switch
        {
            0 => new OpenTelemetry.Context.Propagation.CompositeTextMapPropagator(
            [
                new OpenTelemetry.Context.Propagation.TraceContextPropagator(),
                new OpenTelemetry.Context.Propagation.BaggagePropagator()
            ]),
            1 => selected[0],
            _ => new OpenTelemetry.Context.Propagation.CompositeTextMapPropagator(selected)
        });
    }

    /// <summary>
    /// Configures a single OTLP exporter instance. Only called when an
    /// endpoint was explicitly configured — the SDK default
    /// (<c>http://localhost:4317</c>/<c>http://localhost:4318</c>) is never
    /// allowed to engage silently.
    /// </summary>
    internal static void ConfigureOtlpExporter(
        OtlpExporterOptions target,
        string endpoint,
        ObservabilityOptions options,
        bool boundedBatch)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentException.ThrowIfNullOrWhiteSpace(endpoint);

        target.Endpoint = new Uri(endpoint, UriKind.Absolute);
        target.Protocol = PlatformLogger.IsHttpProtocol(options.OtlpProtocol)
            ? OtlpExportProtocol.HttpProtobuf
            : OtlpExportProtocol.Grpc;
        if (!string.IsNullOrWhiteSpace(options.OtlpHeaders))
            target.Headers = options.OtlpHeaders; // standard "k=v,k2=v2" form; never logged
        target.TimeoutMilliseconds = options.OtlpTimeoutMilliseconds;

        if (boundedBatch)
        {
            target.ExportProcessorType = ExportProcessorType.Batch;
            target.BatchExportProcessorOptions = new BatchExportProcessorOptions<Activity>
            {
                MaxQueueSize = options.BatchMaxQueueSize,
                ScheduledDelayMilliseconds = options.BatchScheduledDelayMilliseconds,
                ExporterTimeoutMilliseconds = options.BatchExporterTimeoutMilliseconds,
                MaxExportBatchSize = options.BatchMaxExportBatchSize
            };
        }
    }

    /// <summary>
    /// Forces eager creation of <see cref="ProcessMetrics"/> (observable
    /// instruments register their callbacks on construction) and keeps the
    /// service reference for the container lifetime.
    /// </summary>
    private sealed class ProcessMetricsInitializer(ProcessMetrics processMetrics) : BackgroundService
    {
        protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
            Task.Delay(Timeout.InfiniteTimeSpan, stoppingToken);
    }
}

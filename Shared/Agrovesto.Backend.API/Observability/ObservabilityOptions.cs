using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace Agrovesto.Backend.API.Observability;

/// <summary>
/// Configuration for the platform observability pipeline (structured logging +
/// OpenTelemetry traces/metrics and the optional OTLP log bridge).
///
/// Configuration precedence (later sources win), mirroring the service host
/// construction order:
///   appsettings.json → appsettings.{Environment}.json → environment variables
///   → NOMAOS_*-prefixed environment variables → Vault KV (when enabled).
/// In addition, the conventional OTEL_* / DEPLOYMENT_ENVIRONMENT / GIT_SHA /
/// LOG_LEVEL / LOG_FILE_PATH environment variables are honoured explicitly so
/// operators can reuse the standard OpenTelemetry collector contract. Explicit
/// "Observability:*" configuration values beat the raw OTEL_* variables.
/// </summary>
public sealed class ObservabilityOptions
{
    public const string SectionName = "Observability";

    // ---- Identity -------------------------------------------------------
    public string ServiceName { get; set; } = "monitoring-evaluation-api";
    public string ServiceNamespace { get; set; } = "nomaos";
    public string? ServiceVersion { get; set; }
    public string? InstanceId { get; set; }
    public string? Environment { get; set; }
    public string? CommitSha { get; set; }
    public string? Slot { get; set; }

    // ---- OTLP exporters --------------------------------------------------
    // IMPORTANT: when no endpoint is configured the exporters are DISABLED.
    // The OTel SDK would otherwise silently default to localhost:4317 and
    // flood logs with connection errors (see OtlpExporterOptions defaults).
    public string? OtlpEndpoint { get; set; }
    public string? OtlpTracesEndpoint { get; set; }
    public string? OtlpMetricsEndpoint { get; set; }
    public string? OtlpLogsEndpoint { get; set; }
    public string OtlpProtocol { get; set; } = "grpc"; // grpc | http/protobuf
    public string? OtlpHeaders { get; set; }           // "k=v,k2=v2" (never logged)
    public int OtlpTimeoutMilliseconds { get; set; } = 10_000;

    // ---- Traces -----------------------------------------------------------
    public string Sampler { get; set; } = "parentbased_always_on";
    public double SamplingRatio { get; set; } = 1.0; // used only by *traceidratio samplers
    public string Propagators { get; set; } = "tracecontext,baggage";
    public string[] TracesExcludedPaths { get; set; } = ["/health", "/status"];
    public bool DatabaseInstrumentationEnabled { get; set; } = true;

    // ---- Metrics -----------------------------------------------------------
    public int MetricExportIntervalMilliseconds { get; set; } = 60_000;
    public bool RuntimeMetricsEnabled { get; set; } = true;
    public bool OutboxMetricsEnabled { get; set; }

    // ---- Batch processor bounds (OTEL_BSP_* equivalents) -------------------
    public int BatchScheduledDelayMilliseconds { get; set; } = 5_000;
    public int BatchExporterTimeoutMilliseconds { get; set; } = 30_000;
    public int BatchMaxQueueSize { get; set; } = 2_048;
    public int BatchMaxExportBatchSize { get; set; } = 512;

    // ---- Logs ---------------------------------------------------------------
    public string MinimumLevel { get; set; } = "Information";
    public Dictionary<string, string> LevelOverrides { get; set; } = new(StringComparer.Ordinal);
    public bool RequestLoggingEnabled { get; set; } = true;
    public bool FileLoggingEnabled { get; set; }
    public string? LogFilePath { get; set; } = "logs/monitoring-evaluation-.log";
    public int RetainedFileCountLimit { get; set; } = 7;
    public bool OtlpLogsEnabled { get; set; }

    /// <summary>True when any OTLP trace endpoint is configured.</summary>
    public bool OtlpTracesConfigured =>
        !string.IsNullOrWhiteSpace(OtlpTracesEndpoint) || !string.IsNullOrWhiteSpace(OtlpEndpoint);

    /// <summary>True when any OTLP metrics endpoint is configured.</summary>
    public bool OtlpMetricsConfigured =>
        !string.IsNullOrWhiteSpace(OtlpMetricsEndpoint) || !string.IsNullOrWhiteSpace(OtlpEndpoint);

    /// <summary>True when OTLP log bridging is enabled and has somewhere to send.</summary>
    public bool OtlpLogsConfigured =>
        OtlpLogsEnabled && (!string.IsNullOrWhiteSpace(OtlpLogsEndpoint) || !string.IsNullOrWhiteSpace(OtlpEndpoint));

    public string? ResolveTracesEndpoint() =>
        string.IsNullOrWhiteSpace(OtlpTracesEndpoint) ? OtlpEndpoint : OtlpTracesEndpoint;

    public string? ResolveMetricsEndpoint() =>
        string.IsNullOrWhiteSpace(OtlpMetricsEndpoint) ? OtlpEndpoint : OtlpMetricsEndpoint;

    public string? ResolveLogsEndpoint() =>
        string.IsNullOrWhiteSpace(OtlpLogsEndpoint) ? OtlpEndpoint : OtlpLogsEndpoint;

    /// <summary>
    /// True when the standard <c>OTEL_SDK_DISABLED</c> variable requests the
    /// SDK to be switched off ("true"/"TRUE"/"1"). In that mode no automatic
    /// instrumentation or exporters are registered, but the application and
    /// the manual telemetry helpers keep working (they tolerate no listener).
    /// </summary>
    public static bool IsSdkDisabled()
    {
        var value = System.Environment.GetEnvironmentVariable("OTEL_SDK_DISABLED");
        return value is not null &&
               (value.Equals("true", StringComparison.OrdinalIgnoreCase) || value == "1");
    }

    /// <summary>
    /// Binds the "Observability" configuration section and then applies the
    /// well-known environment variables (standard OTEL_* contract plus the
    /// platform's DEPLOYMENT_ENVIRONMENT / GIT_SHA / LOG_LEVEL / LOG_FILE_PATH).
    /// Explicit configuration values take precedence over the corresponding
    /// OTEL_* variables; variables are only a fallback.
    /// </summary>
    public static ObservabilityOptions FromConfiguration(IConfiguration configuration, IHostEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(environment);

        var options = new ObservabilityOptions();
        configuration.GetSection(SectionName).Bind(options);

        string? Env(string name) => System.Environment.GetEnvironmentVariable(name);

        if (string.IsNullOrWhiteSpace(configuration[$"{SectionName}:ServiceName"]))
            options.ServiceName = EmptyToNull(Env("OTEL_SERVICE_NAME")) ?? options.ServiceName;
        if (string.IsNullOrWhiteSpace(configuration[$"{SectionName}:ServiceNamespace"]))
            options.ServiceNamespace = EmptyToNull(Env("OTEL_SERVICE_NAMESPACE")) ?? options.ServiceNamespace;
        if (string.IsNullOrWhiteSpace(configuration[$"{SectionName}:InstanceId"]))
            options.InstanceId = EmptyToNull(Env("OTEL_SERVICE_INSTANCE_ID")) ?? options.InstanceId;
        if (string.IsNullOrWhiteSpace(configuration[$"{SectionName}:Environment"]))
            options.Environment = EmptyToNull(Env("DEPLOYMENT_ENVIRONMENT")) ??
                                  EmptyToNull(Env("OTEL_ENVIRONMENT")) ??
                                  environment.EnvironmentName;
        if (string.IsNullOrWhiteSpace(configuration[$"{SectionName}:CommitSha"]))
            options.CommitSha = EmptyToNull(Env("GIT_SHA")) ?? EmptyToNull(Env("COMMIT_SHA")) ?? options.CommitSha;
        if (string.IsNullOrWhiteSpace(configuration[$"{SectionName}:Slot"]))
            options.Slot = EmptyToNull(Env("DEPLOYMENT_SLOT")) ?? options.Slot;

        if (string.IsNullOrWhiteSpace(configuration[$"{SectionName}:OtlpEndpoint"]))
            options.OtlpEndpoint = FirstNonEmpty(Env("OTEL_EXPORTER_OTLP_ENDPOINT"), options.OtlpEndpoint);
        if (string.IsNullOrWhiteSpace(configuration[$"{SectionName}:OtlpTracesEndpoint"]))
            options.OtlpTracesEndpoint = FirstNonEmpty(Env("OTEL_EXPORTER_OTLP_TRACES_ENDPOINT"), options.OtlpTracesEndpoint);
        if (string.IsNullOrWhiteSpace(configuration[$"{SectionName}:OtlpMetricsEndpoint"]))
            options.OtlpMetricsEndpoint = FirstNonEmpty(Env("OTEL_EXPORTER_OTLP_METRICS_ENDPOINT"), options.OtlpMetricsEndpoint);
        if (string.IsNullOrWhiteSpace(configuration[$"{SectionName}:OtlpLogsEndpoint"]))
            options.OtlpLogsEndpoint = FirstNonEmpty(Env("OTEL_EXPORTER_OTLP_LOGS_ENDPOINT"), options.OtlpLogsEndpoint);
        if (string.IsNullOrWhiteSpace(configuration[$"{SectionName}:OtlpProtocol"]))
            options.OtlpProtocol = FirstNonEmpty(Env("OTEL_EXPORTER_OTLP_PROTOCOL"), options.OtlpProtocol)!;
        if (string.IsNullOrWhiteSpace(configuration[$"{SectionName}:OtlpHeaders"]))
            options.OtlpHeaders = FirstNonEmpty(Env("OTEL_EXPORTER_OTLP_HEADERS"), options.OtlpHeaders);
        if (configuration[$"{SectionName}:OtlpTimeoutMilliseconds"] is null &&
            int.TryParse(Env("OTEL_EXPORTER_OTLP_TIMEOUT"), out var otlpTimeout))
            options.OtlpTimeoutMilliseconds = otlpTimeout;

        if (configuration[$"{SectionName}:Sampler"] is null)
            options.Sampler = FirstNonEmpty(Env("OTEL_TRACES_SAMPLER"), options.Sampler)!;
        if (configuration[$"{SectionName}:SamplingRatio"] is null &&
            double.TryParse(Env("OTEL_TRACES_SAMPLER_ARG"), out var ratio))
            options.SamplingRatio = ratio;
        if (configuration[$"{SectionName}:Propagators"] is null)
            options.Propagators = FirstNonEmpty(Env("OTEL_PROPAGATORS"), options.Propagators)!;

        if (configuration[$"{SectionName}:MetricExportIntervalMilliseconds"] is null &&
            int.TryParse(Env("OTEL_METRIC_EXPORT_INTERVAL"), out var interval))
            options.MetricExportIntervalMilliseconds = interval;

        if (configuration[$"{SectionName}:MinimumLevel"] is null)
            options.MinimumLevel = FirstNonEmpty(Env("LOG_LEVEL"), options.MinimumLevel)!;
        else if (!string.IsNullOrWhiteSpace(Env("LOG_LEVEL")))
            options.MinimumLevel = Env("LOG_LEVEL")!; // LOG_LEVEL always wins for day-2 operations.

        var envLogFilePath = EmptyToNull(Env("LOG_FILE_PATH"));
        if (envLogFilePath is not null)
        {
            options.LogFilePath = envLogFilePath;
            options.FileLoggingEnabled = true;
        }

        if (int.TryParse(Env("OTEL_BSP_SCHEDULE_DELAY"), out var bspDelay))
            options.BatchScheduledDelayMilliseconds = bspDelay;
        if (int.TryParse(Env("OTEL_BSP_EXPORT_TIMEOUT"), out var bspTimeout))
            options.BatchExporterTimeoutMilliseconds = bspTimeout;
        if (int.TryParse(Env("OTEL_BSP_MAX_QUEUE_SIZE"), out var bspMaxQueue))
            options.BatchMaxQueueSize = bspMaxQueue;
        if (int.TryParse(Env("OTEL_BSP_MAX_EXPORT_BATCH_SIZE"), out var bspMaxBatch))
            options.BatchMaxExportBatchSize = bspMaxBatch;

        options.SamplingRatio = Math.Clamp(options.SamplingRatio, 0.0, 1.0);
        return options;

        static string? EmptyToNull(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
        static string? FirstNonEmpty(string? first, string? fallback) =>
            string.IsNullOrWhiteSpace(first) ? fallback : first;
    }

    /// <summary>Parses the "k=v,k2=v2" headers contract into a dictionary.</summary>
    public IReadOnlyDictionary<string, string> ParseHeaders()
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(OtlpHeaders))
            return result;

        foreach (var pair in OtlpHeaders.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var index = pair.IndexOf('=');
            if (index <= 0)
                continue;
            result[pair[..index].Trim()] = pair[(index + 1)..].Trim();
        }

        return result;
    }
}

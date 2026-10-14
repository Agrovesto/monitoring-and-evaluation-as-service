using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace Agrovesto.Backend.API.Observability;

/// <summary>
/// Builds the single Serilog pipeline used for framework and application
/// logs. Guarantees:
///  - one valid JSON object per line on stdout (including early startup
///    failures, via the bootstrap logger) — no duplicate plain-text
///    providers are registered (the host clears the default providers);
///  - named structured properties preserved, framework noise suppressible
///    through named level overrides;
///  - UTC timestamps, severity, message + template, full service identity,
///    environment, version/commit, instance id and slot on every event;
///  - W3C trace context when the event is written inside a span;
///  - defence-in-depth redaction of sensitive values;
///  - <c>LOG_LEVEL</c> and opt-in <c>LOG_FILE_PATH</c> honoured (daily file
///    rolling with seven retained files; container rotation is configured
///    separately in the Compose files — 20m × 5);
///  - optional OTLP log bridging (disabled by default — stdout scraping by
///    the collector is the canonical Loki route, which prevents the same
///    event being ingested twice).
/// </summary>
public static class PlatformLogger
{
    /// <summary>
    /// Creates the static bootstrap logger used before the host pipeline is
    /// configured. It writes the same JSON contract to stdout so early
    /// startup/configuration failures are also machine-parseable.
    /// </summary>
    public static Serilog.Core.Logger CreateBootstrapLogger(PlatformServiceInfo service, string? minimumLevel = null)
    {
        return new LoggerConfiguration()
            .MinimumLevel.Is(ParseLevel(minimumLevel ?? "Information"))
            .Enrich.With(new ActivityTraceEnricher())
            .Enrich.With(new RedactionEnricher())
            .WriteTo.Console(new JsonLogFormatter(service))
            .CreateLogger();
    }

    /// <summary>
    /// Applies the full logging pipeline. Called from
    /// <c>builder.Host.UseSerilog(PlatformLogger.Configure)</c>.
    /// </summary>
    public static LoggerConfiguration Configure(
        LoggerConfiguration configuration,
        ObservabilityOptions options,
        PlatformServiceInfo service)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(service);

        configuration
            .MinimumLevel.Is(ParseLevel(options.MinimumLevel))
            .Enrich.FromLogContext()
            .Enrich.With(new ActivityTraceEnricher())
            .Enrich.With(new RedactionEnricher());

        foreach (var (prefix, level) in options.LevelOverrides)
        {
            if (Enum.TryParse<LogEventLevel>(level, ignoreCase: true, out var parsed))
                configuration.MinimumLevel.Override(prefix, parsed);
        }

        configuration.WriteTo.Console(new JsonLogFormatter(service));

        if (ShouldEnableFileLogging(options))
        {
            configuration.WriteTo.File(
                new JsonLogFormatter(service),
                options.LogFilePath!,
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: options.RetainedFileCountLimit,
                shared: true,
                buffered: false);
        }

        if (options.OtlpLogsConfigured)
            ConfigureOtlpLogs(configuration, options, service);

        return configuration;
    }

    internal static bool ShouldEnableFileLogging(ObservabilityOptions options) =>
        options.FileLoggingEnabled && !string.IsNullOrWhiteSpace(options.LogFilePath);

    /// <summary>
    /// Optional OTLP log bridge. WARNING: enable only when the collector is
    /// not also scraping stdout for the same service, otherwise events are
    /// ingested twice. The canonical route (documented in
    /// docs/operations.md) is stdout scraping into Loki.
    /// </summary>
    private static void ConfigureOtlpLogs(
        LoggerConfiguration configuration,
        ObservabilityOptions options,
        PlatformServiceInfo service)
    {
        var logsEndpoint = options.ResolveLogsEndpoint()!;

        configuration.WriteTo.OpenTelemetry(sinkOptions =>
        {
            sinkOptions.Endpoint = logsEndpoint;
            sinkOptions.Protocol = IsHttpProtocol(options.OtlpProtocol)
                ? Serilog.Sinks.OpenTelemetry.OtlpProtocol.HttpProtobuf
                : Serilog.Sinks.OpenTelemetry.OtlpProtocol.Grpc;
            foreach (var header in options.ParseHeaders())
                sinkOptions.Headers[header.Key] = header.Value;

            sinkOptions.ResourceAttributes["service.name"] = service.ServiceName;
            sinkOptions.ResourceAttributes["service.namespace"] = service.ServiceNamespace;
            sinkOptions.ResourceAttributes["service.version"] = service.Version;
            sinkOptions.ResourceAttributes["service.instance.id"] = service.InstanceId;
            sinkOptions.ResourceAttributes["deployment.environment"] = service.Environment;
            sinkOptions.ResourceAttributes["deployment.slot"] = service.Slot;
            sinkOptions.ResourceAttributes["source.revision"] = service.CommitSha;

            // Bounded batching so a slow/absent collector cannot exhaust memory.
            sinkOptions.BatchingOptions.BatchSizeLimit = 1_000;
            sinkOptions.BatchingOptions.BufferingTimeLimit = TimeSpan.FromSeconds(2);
            sinkOptions.BatchingOptions.QueueLimit = 100_000;
        });
    }

    internal static bool IsHttpProtocol(string? protocol) =>
        string.Equals(protocol, "http/protobuf", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(protocol, "http", StringComparison.OrdinalIgnoreCase);

    public static LogEventLevel ParseLevel(string? level) =>
        Enum.TryParse<LogEventLevel>(level, ignoreCase: true, out var parsed)
            ? parsed
            : LogEventLevel.Information;
}

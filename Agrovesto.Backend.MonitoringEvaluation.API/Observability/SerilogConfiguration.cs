using Microsoft.Extensions.Options;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Sinks.OpenTelemetry;
using Serilog.Sinks.SystemConsole.Themes;

namespace Agrovesto.Backend.MonitoringEvaluation.API.Observability;

/// <summary>
/// Our own log tuning options. Bound from <c>Moneval:Serilog</c> — deliberately not the
/// <c>Serilog</c> section, which Serilog.Settings.Configuration parses strictly and would
/// reject custom keys.
/// </summary>
public sealed class LoggingOptions
{
    public const string SectionName = "Moneval:Serilog";

    public LogEventLevel MinimumLevel { get; set; } = LogEventLevel.Information;

    /// <summary>Per-namespace overrides, e.g. <c>{ "Microsoft": "Warning" }</c>.</summary>
    public Dictionary<string, LogEventLevel> Overrides { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public bool ConsoleEnabled { get; set; } = true;

    public SerilogConsoleMode ConsoleMode { get; set; } = SerilogConsoleMode.Detailed;

    public bool FileEnabled { get; set; }

    public string FilePath { get; set; } = "logs/moneval-.log";

    public int FileRetainedDays { get; set; } = 14;

    /// <summary>Emit logs as OTLP log records over the same collector as traces/metrics.</summary>
    public bool OpenTelemetryEnabled { get; set; } = true;

    /// <summary>Turn structured request logging on.</summary>
    public bool RequestLogging { get; set; } = true;

    /// <summary>Redact sensitive properties (headers, tokens, connection strings) in output.</summary>
    public bool RedactSensitiveValues { get; set; } = true;
}

public enum SerilogConsoleMode
{
    Detailed,
    Compact
}

/// <summary>
/// Adds machine/process/thread identity without pulling in the community enricher packages.
/// </summary>
internal sealed class HostContextEnricher : ILogEventEnricher
{
    private readonly string _machineName = Environment.MachineName;
    private readonly int _processId = Environment.ProcessId;

    public void Enrich(LogEvent logEvent, ILogEventPropertyFactory propertyFactory)
    {
        logEvent.AddPropertyIfAbsent(propertyFactory.CreateProperty(
            "MachineName", _machineName, destructureObjects: false));
        logEvent.AddPropertyIfAbsent(propertyFactory.CreateProperty("ProcessId", _processId));
        logEvent.AddPropertyIfAbsent(propertyFactory.CreateProperty(
            "ThreadId", Environment.CurrentManagedThreadId));
    }
}

/// <summary>
/// Redacts sensitive top-level structured properties after message-template binding.
/// Destructuring policies alone do not cover scalar properties such as `{Password}`.
/// </summary>
internal sealed class SensitivePropertyRedactionEnricher : ILogEventEnricher
{
    public void Enrich(LogEvent logEvent, ILogEventPropertyFactory propertyFactory)
    {
        foreach (var property in logEvent.Properties.ToArray())
        {
            if (RedactingDestructuringPolicy.IsSensitiveKey(property.Key))
            {
                logEvent.AddOrUpdateProperty(
                    propertyFactory.CreateProperty(property.Key, RedactingDestructuringPolicy.Redacted));
            }
        }
    }
}

/// <summary>
/// Replaces values of sensitive dictionary keys with <c>***</c> before they are serialised.
/// Only dictionary-like payloads are handled (request headers, config bags); arbitrary
/// objects are left untouched so logging behaviour is never surprising.
/// </summary>
public sealed class RedactingDestructuringPolicy : IDestructuringPolicy
{
    /// <summary>Substrings that, when found in a key name, mark the value as sensitive.</summary>
    public static readonly string[] SensitiveKeyMarkers =
    [
        "authorization", "api-key", "apikey", "x-api-key", "cookie", "set-cookie",
        "password", "passwd", "secret", "token", "bvn", "nin", "pin",
        "accountnumber", "connectionstring", "jwt"
    ];

    public const string Redacted = "***";

    public static bool IsSensitiveKey(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return false;
        }

        if (SensitiveKeyMarkers
            .Where(marker => !string.Equals(marker, "pin", StringComparison.OrdinalIgnoreCase))
            .Any(marker => key.Contains(marker, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        // Avoid treating ordinary words such as "ShippingAddress" as a PIN field.
        return key.Equals("pin", StringComparison.OrdinalIgnoreCase)
            || key.StartsWith("pin", StringComparison.OrdinalIgnoreCase)
            || key.EndsWith("pin", StringComparison.OrdinalIgnoreCase);
    }

    public static object? Redact(string key, object? value)
        => IsSensitiveKey(key) && value is not null ? Redacted : value;

    public bool TryDestructure(object value, ILogEventPropertyValueFactory propertyValueFactory,
        out LogEventPropertyValue? result)
    {
        switch (value)
        {
            case Microsoft.AspNetCore.Http.IHeaderDictionary headers:
                result = propertyValueFactory.CreatePropertyValue(
                    headers.ToDictionary(header => header.Key, header => Redact(header.Key, header.Value.ToString())),
                    destructureObjects: true);
                return true;

            case IDictionary<string, string> dictionary:
                result = propertyValueFactory.CreatePropertyValue(
                    dictionary.ToDictionary(pair => pair.Key, pair => Redact(pair.Key, pair.Value)),
                    destructureObjects: true);
                return true;

            case IDictionary<string, object?> dictionary:
                result = propertyValueFactory.CreatePropertyValue(
                    dictionary.ToDictionary(pair => pair.Key, pair => Redact(pair.Key, pair.Value)),
                    destructureObjects: true);
                return true;

            default:
                result = null;
                return false;
        }
    }
}

internal static class ObservabilityExtensions
{
    private static readonly (string Category, LogEventLevel Level)[] DefaultOverrides =
    [
        ("Microsoft", LogEventLevel.Warning),
        ("Microsoft.Hosting.Lifetime", LogEventLevel.Information),
        ("Microsoft.EntityFrameworkCore", LogEventLevel.Warning),
        ("System.Net.Http.HttpClient", LogEventLevel.Warning)
    ];

    public static void ConfigureSerilog(WebApplicationBuilder builder, string serviceName,
        string serviceVersion)
    {
        builder.Host.UseSerilog((context, services, configuration) =>
        {
            var options = services.GetService<IOptions<LoggingOptions>>()?.Value
                          ?? context.Configuration.GetSection(LoggingOptions.SectionName)
                              .Get<LoggingOptions>()
                          ?? new LoggingOptions();

            configuration
                .Enrich.FromLogContext()
                .Enrich.WithProperty("Service", serviceName)
                .Enrich.WithProperty("ServiceVersion", serviceVersion)
                .Enrich.WithProperty("Environment", context.HostingEnvironment.EnvironmentName)
                .Enrich.With(new HostContextEnricher())
                .MinimumLevel.Is(options.MinimumLevel);

            foreach (var (category, level) in DefaultOverrides)
            {
                configuration.MinimumLevel.Override(category, level);
            }

            foreach (var pair in options.Overrides)
            {
                configuration.MinimumLevel.Override(pair.Key, pair.Value);
            }

            if (options.RedactSensitiveValues)
            {
                configuration
                    .Destructure.With(new RedactingDestructuringPolicy())
                    .Enrich.With(new SensitivePropertyRedactionEnricher());
            }

            if (options.ConsoleEnabled)
            {
                configuration.WriteTo.Console(
                    outputTemplate: options.ConsoleMode == SerilogConsoleMode.Compact
                        ? "{Timestamp:HH:mm:ss} {Level:u3} {Message:lj}{NewLine}{Exception}"
                        : "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {Message:lj} " +
                          "{Properties:j}{NewLine}{Exception}",
                    theme: AnsiConsoleTheme.Code);
            }

            if (options.FileEnabled)
            {
                configuration.WriteTo.File(
                    path: options.FilePath,
                    rollingInterval: RollingInterval.Day,
                    retainedFileCountLimit: options.FileRetainedDays,
                    shared: true,
                    outputTemplate:
                    "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {Message:lj} " +
                    "{Properties:j}{NewLine}{Exception}");
            }

            if (options.OpenTelemetryEnabled)
            {
                var endpoint = FirstNonEmpty(
                    context.Configuration["OTEL_EXPORTER_OTLP_LOGS_ENDPOINT"],
                    context.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"],
                    context.Configuration["OpenTelemetry:Endpoint"])
                    ?? "http://localhost:4317";

                var protocolValue = FirstNonEmpty(
                    context.Configuration["OTEL_EXPORTER_OTLP_LOGS_PROTOCOL"],
                    context.Configuration["OTEL_EXPORTER_OTLP_PROTOCOL"],
                    context.Configuration["OpenTelemetry:Protocol"],
                    "grpc");

                var protocol = protocolValue.Trim().ToLowerInvariant() switch
                {
                    "http/protobuf" or "httpprotobuf" => OtlpProtocol.HttpProtobuf,
                    "grpc" => OtlpProtocol.Grpc,
                    _ => throw new InvalidOperationException(
                        "OTEL_EXPORTER_OTLP_PROTOCOL must be 'grpc' or 'http/protobuf'.")
                };

                configuration.WriteTo.OpenTelemetry(openTelemetry =>
                {
                    openTelemetry.Endpoint = endpoint;
                    openTelemetry.Protocol = protocol;
                    openTelemetry.ResourceAttributes = new Dictionary<string, object>
                    {
                        ["service.name"] = serviceName,
                        ["service.version"] = serviceVersion,
                        ["deployment.environment"] = context.HostingEnvironment.EnvironmentName
                    };

                    var headers = FirstNonEmpty(
                        context.Configuration["OTEL_EXPORTER_OTLP_LOGS_HEADERS"],
                        context.Configuration["OTEL_EXPORTER_OTLP_HEADERS"],
                        context.Configuration["OpenTelemetry:Headers"]);
                    if (!string.IsNullOrWhiteSpace(headers))
                    {
                        openTelemetry.Headers = headers
                            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                            .Select(header => header.Split('=', 2))
                            .Where(parts => parts.Length == 2)
                            .ToDictionary(parts => parts[0], parts => parts[1]);
                    }
                });
            }
        });
    }

    /// <summary>
    /// Registers the process lifecycle with <see cref="StartupTracker"/> and surfaces Serilog's
    /// self-diagnostics on stderr. Call after <c>builder.Build()</c>.
    /// </summary>
    private static string? FirstNonEmpty(params string?[] values)
        => values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));

    public static void AttachTelemetryLogging(WebApplication app)
    {
        var options = app.Services.GetService<IOptions<LoggingOptions>>()?.Value ?? new LoggingOptions();

        if (options.RedactSensitiveValues)
        {
            Serilog.Debugging.SelfLog.Enable(message => Console.Error.WriteLine($"[serilog] {message}"));
        }

        app.Lifetime.ApplicationStarted.Register(StartupTracker.MarkReady);
        app.Lifetime.ApplicationStopping.Register(StartupTracker.MarkShuttingDown);

        app.Lifetime.ApplicationStarted.Register(() =>
        {
            app.Logger.LogInformation(
                "monitoring-evaluation ready. Started {Uptime:0.0}s ago; telemetry exporting to {Collector}",
                (DateTimeOffset.UtcNow - StartupTracker.StartedAt).TotalSeconds,
                FirstNonEmpty(
                    app.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"],
                    app.Configuration["OpenTelemetry:Endpoint"])
                ?? "unset (OTLP default localhost:4317)");
        });
    }
}

using Microsoft.Extensions.Configuration;

namespace Agrovesto.Backend.MonitoringEvaluation.API.Observability;

/// <summary>
/// Resolves OTLP exporter settings using the OpenTelemetry environment-variable
/// contract first, then the service's OpenTelemetry configuration section.
/// </summary>
public static class OtlpConfiguration
{
    public static string? ResolveEndpoint(IConfiguration configuration)
        => FirstNonEmpty(
            configuration["OTEL_EXPORTER_OTLP_ENDPOINT"],
            configuration["OpenTelemetry:Endpoint"]);

    public static string? ResolveProtocol(IConfiguration configuration)
        => FirstNonEmpty(
            configuration["OTEL_EXPORTER_OTLP_PROTOCOL"],
            configuration["OpenTelemetry:Protocol"]);

    public static string? ResolveHeaders(IConfiguration configuration)
        => FirstNonEmpty(
            configuration["OTEL_EXPORTER_OTLP_HEADERS"],
            configuration["OpenTelemetry:Headers"]);

    public static bool UsesHttpProtobuf(IConfiguration configuration)
    {
        var protocol = ResolveProtocol(configuration);
        return string.Equals(protocol, "http/protobuf", StringComparison.OrdinalIgnoreCase)
            || string.Equals(protocol, "HttpProtobuf", StringComparison.OrdinalIgnoreCase);
    }

    private static string? FirstNonEmpty(params string?[] values)
        => values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
}

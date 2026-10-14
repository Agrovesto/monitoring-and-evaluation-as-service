using System.Text;
using System.Text.Json;
using Serilog.Events;
using Serilog.Formatting;

namespace Agrovesto.Backend.API.Observability;

/// <summary>
/// Writes exactly one JSON object per application log line (UTF-8, LF
/// terminated) with the platform contract:
///
/// <code>
/// {"timestamp":"…Z","level":"Information","message":"…","messageTemplate":"…",
///  "service":"…","serviceNamespace":"…","environment":"…","version":"…",
///  "commit":"…","instanceId":"…","slot":"…",
///  "trace_id":"…","span_id":"…","trace_state":"…",
///  "properties":{ … },"exception":"…"}
/// </code>
///
/// The layout is explicit and stable: trace fields are top-level keys (only
/// present inside an active span), remaining structured properties are nested
/// under "properties" so collectors never guess between a top-level and a
/// nested layout. Exceptions (when present) include the full internal
/// diagnostic detail — logs are internal; the HTTP layer is responsible for
/// never exposing them publicly.
/// </summary>
public sealed class JsonLogFormatter : ITextFormatter
{
    private static readonly HashSet<string> Reserved = new(StringComparer.Ordinal)
    {
        ActivityTraceEnricher.TraceIdPropertyName,
        ActivityTraceEnricher.SpanIdPropertyName,
        ActivityTraceEnricher.TraceStatePropertyName
    };

    private readonly PlatformServiceInfo _service;

    public JsonLogFormatter(PlatformServiceInfo service)
    {
        _service = service ?? throw new ArgumentNullException(nameof(service));
    }

    public void Format(LogEvent logEvent, TextWriter output)
    {
        ArgumentNullException.ThrowIfNull(logEvent);
        ArgumentNullException.ThrowIfNull(output);

        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { SkipValidation = true }))
        {
            writer.WriteStartObject();

            writer.WriteString("timestamp", logEvent.Timestamp.UtcDateTime.ToString("O"));
            writer.WriteString("level", FormatLevel(logEvent.Level));
            writer.WriteString("message", logEvent.RenderMessage());
            writer.WriteString("messageTemplate", logEvent.MessageTemplate.Text);

            writer.WriteString("service", _service.ServiceName);
            writer.WriteString("serviceNamespace", _service.ServiceNamespace);
            writer.WriteString("environment", _service.Environment);
            writer.WriteString("version", _service.Version);
            writer.WriteString("commit", _service.CommitSha);
            writer.WriteString("instanceId", _service.InstanceId);
            writer.WriteString("slot", _service.Slot);

            WriteScalarIfPresent(writer, logEvent, ActivityTraceEnricher.TraceIdPropertyName);
            WriteScalarIfPresent(writer, logEvent, ActivityTraceEnricher.SpanIdPropertyName);
            WriteScalarIfPresent(writer, logEvent, ActivityTraceEnricher.TraceStatePropertyName);

            writer.WritePropertyName("properties");
            writer.WriteStartObject();
            foreach (var property in logEvent.Properties)
            {
                if (Reserved.Contains(property.Key))
                    continue;
                WriteProperty(writer, property.Key, property.Value);
            }
            writer.WriteEndObject();

            if (logEvent.Exception is not null)
                writer.WriteString("exception", logEvent.Exception.ToString());

            writer.WriteEndObject();
            writer.Flush();
        }

        output.Write(Encoding.UTF8.GetString(buffer.WrittenSpan));
        output.Write('\n');
    }

    internal static string FormatLevel(LogEventLevel level) => level switch
    {
        LogEventLevel.Verbose => "Verbose",
        LogEventLevel.Debug => "Debug",
        LogEventLevel.Information => "Information",
        LogEventLevel.Warning => "Warning",
        LogEventLevel.Error => "Error",
        LogEventLevel.Fatal => "Fatal",
        _ => level.ToString()
    };

    private static void WriteScalarIfPresent(Utf8JsonWriter writer, LogEvent logEvent, string name)
    {
        if (logEvent.Properties.TryGetValue(name, out var value) && value is ScalarValue { Value: not null } scalar)
            writer.WriteString(name, scalar.Value.ToString());
    }

    private static void WriteProperty(Utf8JsonWriter writer, string name, LogEventPropertyValue value)
    {
        writer.WritePropertyName(name);
        WriteValue(writer, value);
    }

    internal static void WriteValue(Utf8JsonWriter writer, LogEventPropertyValue value)
    {
        switch (value)
        {
            case ScalarValue scalar:
                WriteScalar(writer, scalar.Value);
                break;

            case SequenceValue sequence:
                writer.WriteStartArray();
                foreach (var element in sequence.Elements)
                    WriteValue(writer, element);
                writer.WriteEndArray();
                break;

            case StructureValue structure:
                writer.WriteStartObject();
                writer.WriteString("_typeTag", structure.TypeTag ?? "");
                foreach (var property in structure.Properties)
                    WriteProperty(writer, property.Name, property.Value);
                writer.WriteEndObject();
                break;

            case DictionaryValue dictionary:
                writer.WriteStartObject();
                foreach (var element in dictionary.Elements)
                {
                    writer.WritePropertyName(element.Key.Value?.ToString() ?? string.Empty);
                    WriteValue(writer, element.Value);
                }
                writer.WriteEndObject();
                break;

            default:
                writer.WriteStringValue(value.ToString());
                break;
        }
    }

    private static void WriteScalar(Utf8JsonWriter writer, object? value)
    {
        switch (value)
        {
            case null:
                writer.WriteNullValue();
                break;
            case string s:
                writer.WriteStringValue(s);
                break;
            case bool b:
                writer.WriteBooleanValue(b);
                break;
            case char c:
                writer.WriteStringValue(c.ToString());
                break;
            case byte or sbyte or short or ushort or int:
                writer.WriteNumberValue(Convert.ToInt32(value));
                break;
            case uint:
                writer.WriteNumberValue((uint)value);
                break;
            case long l:
                writer.WriteNumberValue(l);
                break;
            case ulong ul:
                writer.WriteNumberValue(ul);
                break;
            case float f:
                writer.WriteNumberValue(f);
                break;
            case double d:
                writer.WriteNumberValue(d);
                break;
            case decimal m:
                writer.WriteNumberValue(m);
                break;
            case DateTime dt:
                writer.WriteStringValue(dt.ToString("O"));
                break;
            case DateTimeOffset dto:
                writer.WriteStringValue(dto.ToString("O"));
                break;
            case TimeSpan ts:
                writer.WriteStringValue(ts.ToString());
                break;
            case Guid g:
                writer.WriteStringValue(g.ToString());
                break;
            case Uri uri:
                writer.WriteStringValue(uri.ToString());
                break;
            default:
                writer.WriteStringValue(value.ToString());
                break;
        }
    }
}

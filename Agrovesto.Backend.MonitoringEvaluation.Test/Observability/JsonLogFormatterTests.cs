using System.Diagnostics;
using System.Text.Json;
using Agrovesto.Backend.API.Observability;
using Serilog.Core;
using Serilog.Events;
using Serilog.Parsing;

namespace Agrovesto.Backend.MonitoringEvaluation.Test.Observability;

public sealed class JsonLogFormatterTests
{
    private static PlatformServiceInfo Service { get; } = new(
        ServiceName: "monitoring-evaluation-api",
        ServiceNamespace: "nomaos",
        Version: "1.2.3",
        CommitSha: "abc123def456",
        Environment: "test",
        InstanceId: "instance-1",
        Slot: "blue",
        StartedAtUtc: DateTimeOffset.UtcNow);

    private static JsonDocument FormatToJson(LogEvent logEvent)
    {
        var formatter = new JsonLogFormatter(Service);
        using var output = new StringWriter();
        formatter.Format(logEvent, output);
        var text = output.ToString();
        Assert.EndsWith("\n", text); // one JSON object per line, LF terminated
        Assert.DoesNotContain("\n", text.TrimEnd('\n')); // exactly one line
        return JsonDocument.Parse(text);
    }

    private static LogEvent CreateEvent(
        LogEventLevel level = LogEventLevel.Information,
        Exception? exception = null,
        params (string Name, object? Value)[] properties)
    {
        var template = new MessageTemplateParser().Parse("Test message {Number} {Text}");
        var props = new List<LogEventProperty>
        {
            new("Number", new ScalarValue(42)),
            new("Text", new ScalarValue("hello"))
        };
        foreach (var (name, value) in properties)
            props.Add(new LogEventProperty(name, new ScalarValue(value)));

        return new LogEvent(
            DateTimeOffset.UtcNow,
            level,
            exception,
            template,
            props);
    }

    [Fact]
    public void Every_line_is_one_valid_json_object_with_identity_contract()
    {
        using var json = FormatToJson(CreateEvent());
        var root = json.RootElement;

        Assert.Equal("Information", root.GetProperty("level").GetString());
        Assert.Equal("Test message 42 \"hello\"", root.GetProperty("message").GetString());
        Assert.Equal("Test message {Number} {Text}", root.GetProperty("messageTemplate").GetString());
        Assert.Equal("monitoring-evaluation-api", root.GetProperty("service").GetString());
        Assert.Equal("nomaos", root.GetProperty("serviceNamespace").GetString());
        Assert.Equal("1.2.3", root.GetProperty("version").GetString());
        Assert.Equal("abc123def456", root.GetProperty("commit").GetString());
        Assert.Equal("test", root.GetProperty("environment").GetString());
        Assert.Equal("instance-1", root.GetProperty("instanceId").GetString());
        Assert.Equal("blue", root.GetProperty("slot").GetString());
        Assert.True(DateTimeOffset.TryParse(root.GetProperty("timestamp").GetString(), out var ts));
        Assert.Equal(TimeSpan.Zero, ts.Offset); // UTC
        Assert.Equal(42, root.GetProperty("properties").GetProperty("Number").GetInt32());
    }

    [Fact]
    public void Trace_context_is_top_level_and_hex_shaped_inside_span()
    {
        using var listener = new ActivityListener
        {
            ShouldListenTo = _ => true,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData
        };
        ActivitySource.AddActivityListener(listener);

        using var source = new ActivitySource("json-formatter-test");
        using var activity = source.StartActivity("unit-test-span");
        Assert.NotNull(activity);

        var logEvent = CreateEvent();
        new ActivityTraceEnricher().Enrich(logEvent, new LogEventPropertyFactory());
        using var json = FormatToJson(logEvent);
        var root = json.RootElement;

        var traceId = root.GetProperty("trace_id").GetString();
        var spanId = root.GetProperty("span_id").GetString();
        Assert.Equal(32, traceId!.Length);
        Assert.Equal(16, spanId!.Length);
        Assert.Matches("^[0-9a-f]{32}$", traceId);
        Assert.Matches("^[0-9a-f]{16}$", spanId);
        Assert.Equal(activity.TraceId.ToHexString(), traceId);
        Assert.False(root.TryGetProperty("properties", out var props) && props.TryGetProperty("trace_id", out _));
    }

    [Fact]
    public void Outside_a_span_no_trace_ids_are_fabricated()
    {
        Assert.Null(Activity.Current);
        var logEvent = CreateEvent();
        new ActivityTraceEnricher().Enrich(logEvent, new LogEventPropertyFactory());
        using var json = FormatToJson(logEvent);

        Assert.False(json.RootElement.TryGetProperty("trace_id", out _));
        Assert.False(json.RootElement.TryGetProperty("span_id", out _));
        Assert.False(json.RootElement.TryGetProperty("trace_state", out _));
    }

    [Fact]
    public void Trace_state_is_emitted_only_when_present()
    {
        using var listener = new ActivityListener
        {
            ShouldListenTo = _ => true,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData
        };
        ActivitySource.AddActivityListener(listener);
        using var source = new ActivitySource("trstate-test");
        using var activity = source.StartActivity("span-with-state");
        activity!.TraceStateString = "vendor=data";

        var logEvent = CreateEvent();
        new ActivityTraceEnricher().Enrich(logEvent, new LogEventPropertyFactory());
        using var json = FormatToJson(logEvent);
        Assert.Equal("vendor=data", json.RootElement.GetProperty("trace_state").GetString());
    }

    [Fact]
    public void Exceptions_are_rendered_for_internal_diagnostics()
    {
        Exception thrown;
        try
        {
            throw new InvalidOperationException("boom");
        }
        catch (Exception exception)
        {
            thrown = exception;
        }

        using var json = FormatToJson(CreateEvent(LogEventLevel.Error, thrown));
        var exceptionText = json.RootElement.GetProperty("exception").GetString();
        Assert.Contains("InvalidOperationException", exceptionText);
        Assert.Contains("boom", exceptionText);
    }

    [Fact]
    public void Structured_property_types_serialize()
    {
        var properties = new List<LogEventProperty>
        {
            new("Items", new SequenceValue([new ScalarValue(1), new ScalarValue("two")])),
            new("Nested", new StructureValue([new LogEventProperty("Inner", new ScalarValue(true))], "Tag")),
            new("Map", new DictionaryValue(new[]
            {
                new KeyValuePair<ScalarValue, LogEventPropertyValue>(new ScalarValue("k"), new ScalarValue("v"))
            })),
            new("Id", new ScalarValue(new Guid("3F2504E0-4F89-11D3-9A0C-0305E82C3301"))),
            new("Nothing", new ScalarValue(null))
        };
        var logEvent = new LogEvent(
            DateTimeOffset.UtcNow, LogEventLevel.Warning, null,
            new MessageTemplateParser().Parse("structured"), properties);

        using var json = FormatToJson(logEvent);
        var props = json.RootElement.GetProperty("properties");
        Assert.Equal(1, props.GetProperty("Items")[0].GetInt32());
        Assert.Equal("two", props.GetProperty("Items")[1].GetString());
        Assert.True(props.GetProperty("Nested").GetProperty("Inner").GetBoolean());
        Assert.Equal("Tag", props.GetProperty("Nested").GetProperty("_typeTag").GetString());
        Assert.Equal("v", props.GetProperty("Map").GetProperty("k").GetString());
        Assert.Equal("3f2504e0-4f89-11d3-9a0c-0305e82c3301", props.GetProperty("Id").GetString());
        Assert.Equal(JsonValueKind.Null, props.GetProperty("Nothing").ValueKind);
    }

    private sealed class LogEventPropertyFactory : ILogEventPropertyFactory
    {
        public LogEventProperty CreateProperty(string name, object? value, bool destructureObjects = false) =>
            new(name, new ScalarValue(value));
    }
}

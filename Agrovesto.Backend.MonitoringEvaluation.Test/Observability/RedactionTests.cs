using Agrovesto.Backend.API.Observability;
using Serilog.Core;
using Serilog.Events;
using Serilog.Parsing;

namespace Agrovesto.Backend.MonitoringEvaluation.Test.Observability;

public sealed class RedactionTests
{
    // Fake sentinel values stand in for secrets — real credentials are never used in tests.
    private const string SentinelPassword = "S3NTINEL-fake-password";
    private const string SentinelToken = "S3NTINEL-fake-token-9876543210";

    [Theory]
    [InlineData($"Server=db;User Id=app;Password={SentinelPassword};Database=x", "password")]
    [InlineData($"connectionString = {SentinelPassword}", "connectionstring")]
    [InlineData($"api_key:\"{SentinelPassword}\"", "api_key")]
    [InlineData($"ClientSecret={SentinelPassword}", "clientsecret")]
    [InlineData($"Bearer {SentinelToken}", "bearer")]
    public void Secret_patterns_are_masked(string input, string expectedRemainingMarker)
    {
        var redacted = SensitiveDataRedactor.Redact(input);
        Assert.DoesNotContain(SentinelPassword, redacted);
        Assert.Contains(SensitiveDataRedactor.Mask, redacted);
        _ = expectedRemainingMarker;
    }

    [Fact]
    public void Sentinel_secrets_never_survive_redaction()
    {
        var input = $"Connecting with DefaultConnection=\"Server=x;Password={SentinelPassword}\" and Authorization: Bearer {SentinelToken}";
        var redacted = SensitiveDataRedactor.Redact(input);
        Assert.DoesNotContain(SentinelPassword, redacted);
        Assert.DoesNotContain(SentinelToken, redacted);
    }

    [Theory]
    [InlineData("a normal log line without secrets")]
    [InlineData("")]
    public void Innocent_text_is_unchanged(string input)
    {
        Assert.Equal(input, SensitiveDataRedactor.Redact(input));
    }

    [Theory]
    [InlineData("password", true)]
    [InlineData("ConnectionString", true)]
    [InlineData("Authorization", true)]
    [InlineData("X-Api-Key", true)]
    [InlineData("UserName", false)]
    [InlineData("trace_id", false)]
    [InlineData(null, false)]
    public void Sensitive_property_name_detection(string? name, bool expected)
    {
        Assert.Equal(expected, SensitiveDataRedactor.IsSensitiveName(name));
    }

    [Fact]
    public void Enricher_masks_sensitive_named_properties_wholesale()
    {
        var logEvent = CreateEvent(
            new LogEventProperty("Password", new ScalarValue(SentinelPassword)),
            new LogEventProperty("TraceNote", new ScalarValue("fine value")));

        new RedactionEnricher().Enrich(logEvent, new PropertyFactory());

        Assert.Equal(SensitiveDataRedactor.Mask,
            ((ScalarValue)logEvent.Properties["Password"]).Value);
        Assert.Equal("fine value",
            ((ScalarValue)logEvent.Properties["TraceNote"]).Value);
    }

    [Fact]
    public void Enricher_pattern_redacts_other_string_values()
    {
        var logEvent = CreateEvent(
            new LogEventProperty("Detail", new ScalarValue($"failed: Password={SentinelPassword}")));

        new RedactionEnricher().Enrich(logEvent, new PropertyFactory());

        var value = ((ScalarValue)logEvent.Properties["Detail"]).Value as string;
        Assert.DoesNotContain(SentinelPassword, value);
        Assert.Contains(SensitiveDataRedactor.Mask, value);
    }

    [Fact]
    public void Enricher_leaves_non_string_and_innocent_values_untouched()
    {
        var logEvent = CreateEvent(
            new LogEventProperty("Count", new ScalarValue(7)),
            new LogEventProperty("Note", new ScalarValue("totally fine")));

        new RedactionEnricher().Enrich(logEvent, new PropertyFactory());

        Assert.Equal(7, ((ScalarValue)logEvent.Properties["Count"]).Value);
        Assert.Equal("totally fine", ((ScalarValue)logEvent.Properties["Note"]).Value);
    }

    private static LogEvent CreateEvent(params LogEventProperty[] properties) =>
        new(DateTimeOffset.UtcNow, LogEventLevel.Information, null,
            new MessageTemplateParser().Parse("redaction test"), properties);

    private sealed class PropertyFactory : ILogEventPropertyFactory
    {
        public LogEventProperty CreateProperty(string name, object? value, bool destructureObjects = false) =>
            new(name, new ScalarValue(value));
    }
}

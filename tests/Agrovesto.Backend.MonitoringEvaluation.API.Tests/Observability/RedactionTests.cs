using Agrovesto.Backend.MonitoringEvaluation.API.Observability;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace Agrovesto.Backend.MonitoringEvaluation.API.Tests.Observability;

/// <summary>
/// Logs must never carry credentials. These tests pin the keys we redact so a future
/// "helpful" change cannot start dumping tokens into the log pipeline.
/// </summary>
public sealed class RedactionTests
{
    [Theory]
    [InlineData("Authorization")]
    [InlineData("authorization")]
    [InlineData("X-API-KEY")]
    [InlineData("ApiKey")]
    [InlineData("X-Amz-Security-Token")]
    [InlineData("password")]
    [InlineData("ConnectionString")]
    [InlineData("Jwt")]
    [InlineData("bvn")]
    [InlineData("NIN")]
    [InlineData("PinCode")]
    [InlineData("TransactionPin")]
    [InlineData("AccountPin")]
    public void SensitiveKeys_AreRecognised(string key)
    {
        Assert.True(RedactingDestructuringPolicy.IsSensitiveKey(key));
    }

    [Theory]
    [InlineData("RequestPath")]
    [InlineData("StatusCode")]
    [InlineData("Elapsed")]
    [InlineData("ServiceVersion")]
    [InlineData("MachineName")]
    [InlineData("ShippingAddress")]
    [InlineData("ShoppingCart")]
    public void OrdinaryKeys_AreNotRedacted(string key)
    {
        Assert.False(RedactingDestructuringPolicy.IsSensitiveKey(key));
    }

    [Fact]
    public void Enricher_RedactsScalarStructuredProperties()
    {
        var sink = new CollectingSink();
        using var logger = new LoggerConfiguration()
            .Enrich.With(new SensitivePropertyRedactionEnricher())
            .WriteTo.Sink(sink)
            .CreateLogger();

        logger.Information(
            "Request with credentials {Authorization} and password {Password}; method {Method}",
            "Bearer abc.def.ghi",
            "do-not-log",
            "GET");

        var logEvent = Assert.Single(sink.Events);
        Assert.Equal(
            RedactingDestructuringPolicy.Redacted,
            Assert.IsType<ScalarValue>(logEvent.Properties["Authorization"]).Value);
        Assert.Equal(
            RedactingDestructuringPolicy.Redacted,
            Assert.IsType<ScalarValue>(logEvent.Properties["Password"]).Value);
        Assert.Equal("GET",
            Assert.IsType<ScalarValue>(logEvent.Properties["Method"]).Value);
    }

    private sealed class CollectingSink : ILogEventSink
    {
        public List<LogEvent> Events { get; } = [];

        public void Emit(LogEvent logEvent) => Events.Add(logEvent);
    }

    [Fact]
    public void Redact_ReplacesValueForSensitiveKey()
    {
        Assert.Equal(RedactingDestructuringPolicy.Redacted,
            RedactingDestructuringPolicy.Redact("Authorization", "Bearer abc.def.ghi"));
    }

    [Fact]
    public void Redact_KeepsValueForOrdinaryKey()
    {
        Assert.Equal("GET", RedactingDestructuringPolicy.Redact("RequestMethod", "GET"));
    }

    [Fact]
    public void Redact_LeavesNullUntouched()
    {
        Assert.Null(RedactingDestructuringPolicy.Redact("password", null));
    }
}

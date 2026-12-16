using Agrovesto.Backend.MonitoringEvaluation.API.Observability;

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
    public void OrdinaryKeys_AreNotRedacted(string key)
    {
        Assert.False(RedactingDestructuringPolicy.IsSensitiveKey(key));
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

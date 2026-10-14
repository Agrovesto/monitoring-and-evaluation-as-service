using System.Net;
using Agrovesto.Backend.API.Health;
using Agrovesto.Backend.MonitoringEvaluation.Test.Observability;
using Microsoft.AspNetCore.Http;

namespace Agrovesto.Backend.MonitoringEvaluation.Test.Health;

public sealed class CidrRangeTests
{
    [Theory]
    [InlineData("10.0.0.0/8", "10.44.0.12", true)]
    [InlineData("10.0.0.0/8", "11.0.0.1", false)]
    [InlineData("172.30.0.0/24", "172.30.0.44", true)]
    [InlineData("172.30.0.0/24", "172.30.1.44", false)]
    [InlineData("192.168.1.32/27", "192.168.1.32", true)]
    [InlineData("192.168.1.32/27", "192.168.1.63", true)]
    [InlineData("192.168.1.32/27", "192.168.1.64", false)]
    [InlineData("127.0.0.1", "127.0.0.1", true)] // bare IP == /32
    [InlineData("::1/128", "::1", true)]
    public void Contains_cases(string cidr, string candidate, bool expected)
    {
        Assert.True(CidrRange.TryParse(cidr, out var range));
        Assert.Equal(expected, range!.Contains(IPAddress.Parse(candidate)));
    }

    [Fact]
    public void Mixed_address_families_never_match()
    {
        Assert.True(CidrRange.TryParse("10.0.0.0/8", out var range));
        Assert.False(range!.Contains(IPAddress.Parse("::ffff:10.1.2.3").MapToIPv6()));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-an-ip/8")]
    [InlineData("10.0.0.0/33")]
    [InlineData("10.0.0.0/-1")]
    [InlineData("10.0.0.0/8/9")]
    public void Invalid_values_do_not_parse(string? value)
    {
        Assert.False(CidrRange.TryParse(value, out _));
    }
}

public sealed class InternalEndpointGuardTests
{
    private static DefaultHttpContext HttpContextWith(IPAddress? remoteIp = null, string? apiKey = null, string headerName = "X-Internal-Api-Key")
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = remoteIp;
        if (apiKey is not null)
            context.Request.Headers[headerName] = apiKey;
        return context;
    }

    private static InternalAccessOptions Options(
        bool enabled = true,
        string? apiKey = "expected-key",
        string[]? cidrs = null,
        bool allowLoopback = true) => new()
        {
            Enabled = enabled,
            ApiKey = apiKey,
            AllowedCidrs = cidrs ?? [],
            AllowLoopback = allowLoopback
        };

    [Fact]
    public void Disabled_policy_allows_anything()
    {
        var allowed = InternalEndpointGuard.IsRequestAllowed(
            HttpContextWith(), Options(enabled: false), new TestHostEnvironment("Production"));
        Assert.True(allowed);
    }

    [Fact]
    public void Correct_api_key_allows()
    {
        var allowed = InternalEndpointGuard.IsRequestAllowed(
            HttpContextWith(apiKey: "expected-key"), Options(), new TestHostEnvironment("Production"));
        Assert.True(allowed);
    }

    [Fact]
    public void Wrong_or_missing_key_denies_in_production()
    {
        Assert.False(InternalEndpointGuard.IsRequestAllowed(
            HttpContextWith(apiKey: "wrong-key"),
            Options(allowLoopback: false),
            new TestHostEnvironment("Production")));

        Assert.False(InternalEndpointGuard.IsRequestAllowed(
            HttpContextWith(apiKey: null),
            Options(allowLoopback: false),
            new TestHostEnvironment("Production")));
    }

    [Fact]
    public void Api_key_comparison_rejects_equal_prefix_but_different_length()
    {
        Assert.False(InternalEndpointGuard.HasValidApiKey(
            HttpContextWith(apiKey: "expected-key-longer"), Options()));
    }

    [Fact]
    public void Allowed_cidr_grants_access()
    {
        var allowed = InternalEndpointGuard.IsRequestAllowed(
            HttpContextWith(IPAddress.Parse("172.30.0.44"), apiKey: null),
            Options(apiKey: null, cidrs: ["172.30.0.0/24"]),
            new TestHostEnvironment("Production"));
        Assert.True(allowed);
    }

    [Fact]
    public void Loopback_is_allowed_by_default_but_can_be_disabled()
    {
        Assert.True(InternalEndpointGuard.IsRequestAllowed(
            HttpContextWith(IPAddress.Loopback),
            Options(apiKey: null),
            new TestHostEnvironment("Production")));

        Assert.False(InternalEndpointGuard.IsRequestAllowed(
            HttpContextWith(IPAddress.Loopback),
            Options(apiKey: null, allowLoopback: false),
            new TestHostEnvironment("Production")));
    }

    [Fact]
    public void Production_without_key_or_ranges_fails_closed()
    {
        Assert.False(InternalEndpointGuard.IsRequestAllowed(
            HttpContextWith(IPAddress.Parse("203.0.113.10")),
            Options(apiKey: null),
            new TestHostEnvironment("Production")));
    }

    [Fact]
    public void Development_is_the_convenience_exception()
    {
        Assert.True(InternalEndpointGuard.IsRequestAllowed(
            HttpContextWith(IPAddress.Parse("203.0.113.10")),
            Options(apiKey: null),
            new TestHostEnvironment("Development")));
    }
}

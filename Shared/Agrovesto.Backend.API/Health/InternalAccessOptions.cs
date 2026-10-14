using System.Collections;
using System.Net;

namespace Agrovesto.Backend.API.Health;

/// <summary>
/// Access policy for detailed operational endpoints (/status,
/// /internal/telemetry/demo, future admin/debug surfaces). Basic probes
/// (/health, /health/live, /health/ready) are NEVER guarded — load
/// balancers, Kubernetes and the deploy pipeline must reach them.
///
/// Resolution rules:
///  1. <c>Enabled=false</c> → allow everything (development convenience).
///  2. Request carries the configured API key header → allow.
///  3. Remote IP matches one of <c>AllowedCidrs</c> → allow (private
///     ingress: the edge container network, VPN ranges, ...).
///  4. Loopback → allow (container-local diagnostics).
///  5. Development environment → allow.
///  6. Everything else → deny (fail closed; a production deployment with no
///     key and no CIDRs exposes nothing).
/// </summary>
public sealed class InternalAccessOptions
{
    public const string SectionName = "InternalAccess";

    public bool Enabled { get; set; } = true;
    public string HeaderName { get; set; } = "X-Internal-Api-Key";
    public string? ApiKey { get; set; }
    public string[] AllowedCidrs { get; set; } = [];
    /// <summary>Allow requests whose remote IP is loopback (container-local diagnostics).</summary>
    public bool AllowLoopback { get; set; } = true;
}

/// <summary>Inclusive IPv4/IPv6 CIDR range check used by <see cref="InternalAccessOptions"/>.</summary>
public sealed class CidrRange
{
    private readonly IPAddress _network;
    private readonly int _prefixLength;

    private CidrRange(IPAddress network, int prefixLength)
    {
        _network = network;
        _prefixLength = prefixLength;
    }

    public static bool TryParse(string? value, out CidrRange? range)
    {
        range = null;
        if (string.IsNullOrWhiteSpace(value))
            return false;

        var parts = value.Trim().Split('/', StringSplitOptions.TrimEntries);
        if (!IPAddress.TryParse(parts[0], out var address))
            return false;

        var maxBits = address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? 128 : 32;
        var prefix = maxBits;
        if (parts.Length == 2 && (!int.TryParse(parts[1], out prefix) || prefix < 0 || prefix > maxBits))
            return false;
        if (parts.Length > 2)
            return false;

        range = new CidrRange(address, prefix);
        return true;
    }

    public bool Contains(IPAddress candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);

        if (candidate.AddressFamily != _network.AddressFamily)
            return false;

        var networkBytes = _network.GetAddressBytes();
        var candidateBytes = candidate.GetAddressBytes();
        if (networkBytes.Length != candidateBytes.Length)
            return false;

        var fullBytes = _prefixLength / 8;
        var remainingBits = _prefixLength % 8;

        for (var i = 0; i < fullBytes; i++)
        {
            if (networkBytes[i] != candidateBytes[i])
                return false;
        }

        if (remainingBits == 0)
            return true;

        var mask = (byte)(0xFF << (8 - remainingBits));
        return (networkBytes[fullBytes] & mask) == (candidateBytes[fullBytes] & mask);
    }
}

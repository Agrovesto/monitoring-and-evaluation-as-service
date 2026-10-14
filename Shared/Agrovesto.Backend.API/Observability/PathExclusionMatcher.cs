namespace Agrovesto.Backend.API.Observability;

/// <summary>
/// Matches request paths against configured exclusion prefixes on exact
/// segment boundaries. "/health" excludes "/health" and "/health/ready" but
/// must never exclude a business route such as "/healthcare" or
/// "/status-report". Used for trace filtering (before span creation), the
/// outbound self-probe filter and rate-limit bypass decisions.
/// </summary>
public sealed class PathExclusionMatcher
{
    private readonly string[] _prefixes;

    public PathExclusionMatcher(IEnumerable<string>? prefixes)
    {
        _prefixes = (prefixes ?? [])
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(Normalize)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public IReadOnlyList<string> Prefixes => _prefixes;

    public bool IsExcluded(string? path)
    {
        if (string.IsNullOrEmpty(path))
            return false;

        foreach (var prefix in _prefixes)
        {
            if (path.Equals(prefix, StringComparison.OrdinalIgnoreCase))
                return true;
            // Boundary-aware prefix match: only a "/" follower counts.
            if (path.Length > prefix.Length &&
                path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                path[prefix.Length] == '/')
                return true;
        }

        return false;
    }

    public bool IsExcluded(Uri? uri) => uri is not null && IsExcluded(uri.AbsolutePath);

    private static string Normalize(string prefix)
    {
        var trimmed = prefix.Trim();
        if (!trimmed.StartsWith('/'))
            trimmed = "/" + trimmed;
        return trimmed.TrimEnd('/') is { Length: > 0 } result ? result : "/";
    }
}

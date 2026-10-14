using Agrovesto.Backend.API.Observability;

namespace Agrovesto.Backend.MonitoringEvaluation.Test.Observability;

public sealed class PathExclusionMatcherTests
{
    private readonly PathExclusionMatcher _matcher = new(["/health", "/status"]);

    [Theory]
    [InlineData("/health")]
    [InlineData("/health/")]
    [InlineData("/health/live")]
    [InlineData("/health/ready")]
    [InlineData("/status")]
    [InlineData("/HEALTH/LIVE")] // case-insensitive
    public void Excluded_operational_paths_match(string path)
    {
        Assert.True(_matcher.IsExcluded(path));
    }

    [Theory]
    [InlineData("/healthcare")]        // business route sharing a prefix — must NOT be excluded
    [InlineData("/status-report")]     // boundary check
    [InlineData("/healthy")]           // boundary check
    [InlineData("/api/v2/m-and-e/datasets")]
    [InlineData("/")]
    [InlineData("/api/health")]        // prefix must start at segment 0
    [InlineData(null)]
    [InlineData("")]
    public void Business_and_boundary_neighbours_are_not_excluded(string? path)
    {
        Assert.False(_matcher.IsExcluded(path));
    }

    [Fact]
    public void Prefixes_are_normalized()
    {
        var matcher = new PathExclusionMatcher(["health/", " status", "/status/"]);
        Assert.True(matcher.IsExcluded("/health"));
        Assert.True(matcher.IsExcluded("/status/x"));
        Assert.False(matcher.IsExcluded("/statusx"));
    }

    [Fact]
    public void Uri_matching_uses_absolute_path_only()
    {
        Assert.True(_matcher.IsExcluded(new Uri("http://localhost:8080/health/ready?verbose=true")));
        Assert.False(_matcher.IsExcluded(new Uri("https://example.com/healthcare?path=/health")));
    }

    [Fact]
    public void Empty_prefix_list_excludes_nothing()
    {
        var matcher = new PathExclusionMatcher([]);
        Assert.False(matcher.IsExcluded("/health"));
        Assert.Empty(matcher.Prefixes);
    }
}

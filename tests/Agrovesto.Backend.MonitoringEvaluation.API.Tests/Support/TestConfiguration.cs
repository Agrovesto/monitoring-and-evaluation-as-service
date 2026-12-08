using Microsoft.Extensions.Configuration;

namespace Agrovesto.Backend.MonitoringEvaluation.API.Tests.Support;

/// <summary>Builds throwaway <see cref="IConfiguration"/> instances for unit tests.</summary>
internal static class TestConfiguration
{
    public static IConfiguration Empty() => new ConfigurationBuilder().Build();

    public static IConfiguration With(params (string Key, string? Value)[] values)
        => new ConfigurationBuilder()
            .AddInMemoryCollection(values.Select(pair =>
                new KeyValuePair<string, string?>(pair.Key, pair.Value)))
            .Build();

    public static IConfiguration WithConnectionString(string? connectionString)
        => With(("ConnectionStrings:DefaultConnection", connectionString));
}

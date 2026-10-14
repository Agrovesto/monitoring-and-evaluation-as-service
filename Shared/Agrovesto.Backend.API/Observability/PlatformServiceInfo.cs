using System.Reflection;

namespace Agrovesto.Backend.API.Observability;

/// <summary>
/// Immutable identity of the running service instance. Registered as a
/// singleton at startup and consumed by the log pipeline, the OpenTelemetry
/// resource attributes, the health/status endpoints and the Docker/CI
/// build metadata (version + commit are injected at build time via
/// <c>-p:Version</c> / <c>GIT_SHA</c>).
/// </summary>
public sealed record PlatformServiceInfo(
    string ServiceName,
    string ServiceNamespace,
    string Version,
    string CommitSha,
    string Environment,
    string InstanceId,
    string Slot,
    DateTimeOffset StartedAtUtc)
{
    public TimeSpan Uptime => DateTimeOffset.UtcNow - StartedAtUtc;
}

public static class PlatformServiceInfoFactory
{
    public const string DefaultSlot = "none";
    public const string UnknownCommit = "unknown";

    /// <summary>
    /// Creates the service identity. Version and commit resolution order:
    /// explicit options → assembly informational version → assembly
    /// <c>SourceRevisionId</c> metadata. The entry assembly (the runnable
    /// service) is preferred; the hosting library assembly is the fallback
    /// so the value is meaningful in test hosts as well.
    /// </summary>
    public static PlatformServiceInfo Create(ObservabilityOptions options, IHostEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(environment);

        var assembly = ResolveServiceAssembly();
        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion;
        // Strip any "+<sha>" build metadata suffix for the version itself.
        var assemblyVersion = informational is null
            ? assembly.GetName().Version?.ToString() ?? "0.0.0"
            : informational.Split('+')[0];

        var assemblyCommit = assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => string.Equals(a.Key, "SourceRevisionId", StringComparison.Ordinal))
            ?.Value;

        return new PlatformServiceInfo(
            ServiceName: string.IsNullOrWhiteSpace(options.ServiceName) ? "monitoring-evaluation-api" : options.ServiceName,
            ServiceNamespace: string.IsNullOrWhiteSpace(options.ServiceNamespace) ? "nomaos" : options.ServiceNamespace,
            Version: string.IsNullOrWhiteSpace(options.ServiceVersion) ? assemblyVersion : options.ServiceVersion!,
            CommitSha: NormalizeCommit(options.CommitSha) ?? NormalizeCommit(assemblyCommit) ?? UnknownCommit,
            Environment: string.IsNullOrWhiteSpace(options.Environment) ? environment.EnvironmentName : options.Environment!,
            InstanceId: string.IsNullOrWhiteSpace(options.InstanceId)
                ? $"{System.Environment.MachineName}-{System.Environment.ProcessId}"
                : options.InstanceId!,
            Slot: string.IsNullOrWhiteSpace(options.Slot) ? DefaultSlot : options.Slot!,
            StartedAtUtc: DateTimeOffset.UtcNow);
    }

    internal static Assembly ResolveServiceAssembly()
    {
        var entry = Assembly.GetEntryAssembly();
        // In test hosts the entry assembly is the test runner; the hosting
        // library assembly carries the service identity then.
        if (entry is null || entry.GetName().Name?.Contains("testhost", StringComparison.OrdinalIgnoreCase) == true)
            return typeof(PlatformServiceInfoFactory).Assembly;
        return entry;
    }

    private static string? NormalizeCommit(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

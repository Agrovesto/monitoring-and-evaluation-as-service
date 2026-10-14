using System.Diagnostics;
using Agrovesto.Backend.API.Observability;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Agrovesto.Backend.API.Health;

/// <summary>
/// Builds the /status operational report. /status is NOT a traffic gate: it
/// answers 200 (once access is authorized) even when dependencies are
/// failing, and reports explicit live/ready status flags. Readiness is
/// computed from the checks tagged <c>ready</c> only — never from the
/// aggregate of every diagnostic check.
/// </summary>
public static class StatusReportBuilder
{
    public const string LiveTag = "live";
    public const string ReadyTag = "ready";
    public const string DiagnosticsTag = "diagnostics";

    public static StatusReport Build(HealthReport report, PlatformServiceInfo service)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentNullException.ThrowIfNull(service);

        var liveEntries = EntriesWithTag(report, LiveTag);
        var readyEntries = EntriesWithTag(report, ReadyTag);

        var liveOk = liveEntries.Count > 0 && liveEntries.All(e => e.Value.Status == HealthStatus.Healthy);
        var readyOk = readyEntries.Count > 0 && readyEntries.All(e => e.Value.Status == HealthStatus.Healthy);
        var readyDegraded = readyEntries.Count > 0 && readyOk is false &&
                            readyEntries.All(e => e.Value.Status != HealthStatus.Unhealthy);

        var process = Process.GetCurrentProcess();

        return new StatusReport(
            Status: report.Status.ToString(),
            Live: new StatusFlag(liveOk, liveEntries.Count),
            Ready: new StatusFlag(readyOk, readyEntries.Count)
            {
                Degraded = readyDegraded
            },
            Service: service.ServiceName,
            ServiceNamespace: service.ServiceNamespace,
            Version: service.Version,
            Commit: service.CommitSha,
            Environment: service.Environment,
            InstanceId: service.InstanceId,
            Slot: service.Slot,
            StartedAtUtc: service.StartedAtUtc,
            UptimeSeconds: Math.Round(service.Uptime.TotalSeconds, 1),
            TimestampUtc: DateTimeOffset.UtcNow,
            Process: new ProcessInfo(
                ProcessId: System.Environment.ProcessId,
                WorkingSetBytes: process.WorkingSet64,
                PrivateMemoryBytes: process.PrivateMemorySize64,
                ThreadCount: process.Threads.Count,
                ProcessorTimeSeconds: Math.Round(process.TotalProcessorTime.TotalSeconds, 3)),
            Runtime: new RuntimeInfo(
                ClrVersion: System.Environment.Version.ToString(),
                Gen0Collections: GC.CollectionCount(0),
                Gen1Collections: GC.CollectionCount(1),
                Gen2Collections: GC.CollectionCount(2)),
            Checks: report.Entries.Select(entry => new StatusCheckEntry(
                Name: entry.Key,
                Status: entry.Value.Status.ToString(),
                Description: HealthResponseWriter.Sanitize(entry.Value.Description),
                DurationMs: Math.Round(entry.Value.Duration.TotalMilliseconds, 2),
                Tags: entry.Value.Tags.OrderBy(t => t, StringComparer.Ordinal).ToArray())).ToArray());
    }

    private static IReadOnlyList<KeyValuePair<string, HealthReportEntry>> EntriesWithTag(HealthReport report, string tag) =>
        report.Entries.Where(e => e.Value.Tags.Contains(tag)).ToArray();

    public sealed class StatusFlag
    {
        public StatusFlag(bool ok, int checkCount)
        {
            Ok = ok;
            CheckCount = checkCount;
        }

        public bool Ok { get; }
        public int CheckCount { get; }
        public bool Degraded { get; set; }
    }

    public sealed record StatusReport(
        string Status,
        StatusFlag Live,
        StatusFlag Ready,
        string Service,
        string ServiceNamespace,
        string Version,
        string Commit,
        string Environment,
        string InstanceId,
        string Slot,
        DateTimeOffset StartedAtUtc,
        double UptimeSeconds,
        DateTimeOffset TimestampUtc,
        ProcessInfo Process,
        RuntimeInfo Runtime,
        IReadOnlyList<StatusCheckEntry> Checks);

    public sealed record ProcessInfo(
        int ProcessId,
        long WorkingSetBytes,
        long PrivateMemoryBytes,
        int ThreadCount,
        double ProcessorTimeSeconds);

    public sealed record RuntimeInfo(
        string ClrVersion,
        int Gen0Collections,
        int Gen1Collections,
        int Gen2Collections);

    public sealed record StatusCheckEntry(
        string Name,
        string Status,
        string? Description,
        double DurationMs,
        IReadOnlyList<string> Tags);
}

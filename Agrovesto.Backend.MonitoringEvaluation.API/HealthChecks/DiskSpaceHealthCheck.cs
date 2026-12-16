using Agrovesto.Backend.MonitoringEvaluation.API.Configuration;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace Agrovesto.Backend.MonitoringEvaluation.API.HealthChecks;

/// <summary>Fails readiness when the process cannot write logs/temp files or disk is nearly full.</summary>
public sealed class DiskSpaceHealthCheck(
    IOptions<ProbeOptions> probeOptions,
    IHostEnvironment environment,
    ILogger<DiskSpaceHealthCheck> logger) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var options = probeOptions.Value.Disk;
        if (!options.Enabled)
        {
            return Task.FromResult(HealthCheckResult.Healthy("Disk probe disabled."));
        }

        var data = new Dictionary<string, object>();

        try
        {
            var path = environment.ContentRootPath;
            var drive = new DriveInfo(Path.GetPathRoot(path) ?? "/");
            var freeMb = drive.AvailableFreeSpace / (1024d * 1024d);
            var totalMb = drive.TotalSize / (1024d * 1024d);
            var writeProbe = Path.Combine(Path.GetTempPath(),
                $"moneval-write-{Environment.ProcessId}-{Guid.NewGuid():N}.tmp");
            File.WriteAllText(writeProbe, "ok");
            File.Delete(writeProbe);

            data["path"] = path;
            data["drive"] = drive.Name;
            data["free_mb"] = Math.Round(freeMb, 1);
            data["total_mb"] = Math.Round(totalMb, 1);
            data["writable"] = true;

            if (freeMb < options.UnhealthyBelowMegabytes)
            {
                return Task.FromResult(HealthCheckResult.Unhealthy(
                    $"Only {freeMb:0} MB free on {drive.Name}.", data: data));
            }

            if (freeMb < options.DegradedBelowMegabytes)
            {
                return Task.FromResult(HealthCheckResult.Degraded(
                    $"Low disk space: {freeMb:0} MB free on {drive.Name}.", data: data));
            }

            return Task.FromResult(HealthCheckResult.Healthy(
                $"{freeMb:0} MB free on {drive.Name}.", data));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "Disk probe failed");
            return Task.FromResult(HealthCheckResult.Degraded(
                $"Disk probe failed: {ex.Message}", data: data));
        }
    }
}

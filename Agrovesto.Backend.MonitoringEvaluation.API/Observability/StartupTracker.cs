namespace Agrovesto.Backend.MonitoringEvaluation.API.Observability;

/// <summary>
/// Tracks the lifecycle of the process so probes can answer "am I ready?" without
/// inferring it from unrelated health checks.
/// </summary>
public static class StartupTracker
{
    public enum State
    {
        Starting = 0,
        Ready = 1,
        Failed = 2,
        ShuttingDown = 3
    }

    private static readonly object Gate = new();
    private static readonly List<string> Failures = [];
    private static readonly List<TimeSpan> BootPhases = [];

    /// <summary>When the current process started.</summary>
    public static DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;

    public static State Current { get; private set; } = State.Starting;

    public static DateTimeOffset? ReadyAt { get; private set; }

    public static string? LastError { get; private set; }

    public static TimeSpan StartupDuration => ReadyAt is null ? TimeSpan.Zero : ReadyAt.Value - StartedAt;

    public static IReadOnlyList<string> RecordedFailures
    {
        get
        {
            lock (Gate)
            {
                return Failures.ToArray();
            }
        }
    }

    public static IReadOnlyList<TimeSpan> RecordedPhases
    {
        get
        {
            lock (Gate)
            {
                return BootPhases.ToArray();
            }
        }
    }

    public static void MarkPhase(string name, TimeSpan duration)
    {
        lock (Gate)
        {
            BootPhases.Add(duration);
        }

        MonevalTelemetry.OperationMilliseconds.Record(duration.TotalMilliseconds,
            new KeyValuePair<string, object?>("phase", name));
    }

    public static void MarkReady()
    {
        lock (Gate)
        {
            if (Current == State.Ready)
            {
                return;
            }

            Current = State.Ready;
            ReadyAt = DateTimeOffset.UtcNow;
        }
    }

    public static void MarkFailed(string reason, Exception? exception = null)
    {
        lock (Gate)
        {
            Current = State.Failed;
            // LastError is exposed by anonymous readiness endpoints. Keep it safe;
            // the original exception is logged by the caller and must not be returned.
            LastError = "Startup failed; inspect application logs.";
            Failures.Add(LastError);
        }
    }

    public static void MarkShuttingDown()
    {
        lock (Gate)
        {
            Current = State.ShuttingDown;
        }
    }

    /// <summary>Test hook: resets state between host builds in one process.</summary>
    public static void Reset()
    {
        lock (Gate)
        {
            Current = State.Starting;
            ReadyAt = null;
            LastError = null;
            Failures.Clear();
            BootPhases.Clear();
        }
    }
}

namespace Agrovesto.Backend.MonitoringEvaluation.API.Tests.Support;

/// <summary>
/// Serialises the tests that read or mutate process-wide state.
/// </summary>
/// <remarks>
/// <c>StartupTracker</c>, the telemetry instruments and the configuration globals
/// are static, so xUnit's per-class parallelism let one class reset state while
/// another was mid-assertion (an occasional "collection was empty" on
/// RecordedPhases, or a missing measurement). Test classes that touch them join
/// this collection and therefore run one at a time.
/// </remarks>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ProcessStateCollection
{
    public const string Name = "process-state";
}

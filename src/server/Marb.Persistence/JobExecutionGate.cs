namespace Marb.Persistence;

/// Runtime host supplies the actual verified database readiness gate. Direct
/// persistence tests/operators may explicitly instantiate the queue without it;
/// the gateway's DI composition ALWAYS supplies it. An unavailable store is
/// not an authoritative absent job, and must not authorize orphan cleanup.
public interface IJobExecutionGate
{
    Task<bool> IsReadyAsync(CancellationToken cancellationToken);
}

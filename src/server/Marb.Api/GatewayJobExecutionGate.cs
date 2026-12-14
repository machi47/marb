using Marb.Persistence;

// Resolve CoreRuntime only at operation time: CoreRuntime owns recovery and
// depends on the queue, so eager injection would create a dependency cycle.
internal sealed class GatewayJobExecutionGate(IServiceProvider services):IJobExecutionGate
{
    public Task<bool> IsReadyAsync(CancellationToken ct)=>
        services.GetRequiredService<CoreRuntime>().ProbeAsync(ct);
}

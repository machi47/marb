using Marb.Contracts;

/// Executes only explicitly registered handlers. No handlers or no host workload permit:
/// no job is leased and no successful work is fabricated. A handler must honor cancellation
/// and independently fence/idempotently commit external provider effects.
public sealed class JobDispatcher(IServiceScopeFactory scopeFactory, IJobQueue queue, CoreRuntime runtime,
    ILogger<JobDispatcher> logger) : BackgroundService
{
    private readonly Guid workerId=Guid.NewGuid();
    private static readonly TimeSpan LeaseDuration=TimeSpan.FromSeconds(30);
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while(!stoppingToken.IsCancellationRequested)
        {
            if(!runtime.Ready) { await Task.Delay(TimeSpan.FromSeconds(2),stoppingToken); continue; }
            var worked=false;
            try
            {
                await using var scope=scopeFactory.CreateAsyncScope();
                var handlers=scope.ServiceProvider.GetServices<IJobHandler>().ToArray();
                if(handlers.Length>64 || handlers.Select(h=>h.JobType).Distinct(StringComparer.Ordinal).Count()!=handlers.Length)
                    throw new InvalidOperationException("Duplicate or excessive job handler registration.");
                var policy=scope.ServiceProvider.GetService<IWorkloadPolicy>();
                if(handlers.Length>0 && policy is not null && await runtime.ProbeAsync(stoppingToken))
                {
                    await using var permit=await policy.TryAcquireAsync("marb.jobs",0,stoppingToken);
                    if(permit is not null)
                    {
                        var lease=await queue.TryLeaseAsync(workerId,handlers.Select(h=>h.JobType).ToArray(),LeaseDuration,stoppingToken);
                        if(lease is not null)
                        {
                            worked=true;
                            await RunLeaseAsync(handlers.Single(h=>h.JobType==lease.Job.Type),lease,stoppingToken);
                        }
                    }
                }
            }
            catch(OperationCanceledException) when(stoppingToken.IsCancellationRequested) { break; }
            catch(Exception ex) { logger.LogWarning("Job dispatcher failed ({ErrorType}).",ex.GetType().Name); }
            if(!worked) await Task.Delay(TimeSpan.FromSeconds(2),stoppingToken);
        }
    }
    private async Task RunLeaseAsync(IJobHandler handler,JobLease lease,CancellationToken stoppingToken)
    {
        using var execution=CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        using var heartbeatStop=CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var lost=0;
        var heartbeat=Heartbeat();
        JobCompletion? outcome=null;
        try
        {
            outcome=await handler.ExecuteAsync(lease,execution.Token);
        }
        catch(OperationCanceledException) when(execution.IsCancellationRequested) {}
        catch(Exception ex)
        {
            logger.LogWarning("Job handler failed ({ErrorType}).",ex.GetType().Name);
            outcome=new(LeaseOutcome.Retry,"handler_failed");
        }
        finally
        {
            await heartbeatStop.CancelAsync();
            await heartbeat;
        }
        if(stoppingToken.IsCancellationRequested) return; // expiry recovers after shutdown
        if(Volatile.Read(ref lost)!=0)
        {
            // Cancellation may have caused renew=false. The active fence still protects completion.
            var current=await queue.GetAsync(lease.Job.OwnerScope,lease.Job.Id,stoppingToken);
            if(current is { CancellationRequested:true,State:JobState.Running })
                await queue.CompleteAsync(lease,new(LeaseOutcome.Cancelled),stoppingToken);
            return;
        }
        if(outcome is not null)
        {
            if(!await queue.CompleteAsync(lease,outcome,stoppingToken))
            {
                var current=await queue.GetAsync(lease.Job.OwnerScope,lease.Job.Id,stoppingToken);
                if(current is {CancellationRequested:true,State:JobState.Running})
                    await queue.CompleteAsync(lease,new(LeaseOutcome.Cancelled),stoppingToken);
                logger.LogWarning("Job completion rejected by lease fence.");
            }
        }

        async Task Heartbeat()
        {
            try
            {
                using var timer=new PeriodicTimer(TimeSpan.FromSeconds(5));
                while(await timer.WaitForNextTickAsync(heartbeatStop.Token))
                {
                    using var timeout=CancellationTokenSource.CreateLinkedTokenSource(heartbeatStop.Token);
                    timeout.CancelAfter(TimeSpan.FromSeconds(5));
                    if(!await queue.RenewAsync(lease,LeaseDuration,null,timeout.Token))
                    {
                        Interlocked.Exchange(ref lost,1);
                        await execution.CancelAsync();
                        return;
                    }
                }
            }
            catch(OperationCanceledException) when(heartbeatStop.IsCancellationRequested) {}
            catch(Exception ex)
            {
                Interlocked.Exchange(ref lost,1);
                logger.LogWarning("Job heartbeat lost ({ErrorType}).",ex.GetType().Name);
                await execution.CancelAsync();
            }
        }
    }
}

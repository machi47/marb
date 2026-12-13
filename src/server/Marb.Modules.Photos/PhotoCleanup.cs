using Marb.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
namespace Marb.Modules.Photos;

// This service only removes Marb-owned temporary bytes. Never invokes a provider deletion
// API, never releases an original reservation once an external commit may have happened.
internal sealed class PhotoCleanup(PhotoJournal journal,IQuotaReservations quotas)
{
    private IPhotoMetadata Metadata=>journal.Metadata;
    private static ReservationRequest Request(OwnerScope s,Transfer t,StorageClass kind)=>
        new(s,t.Input.Size,kind,$"photos:{t.Id:N}:{(kind==StorageClass.Original?"original":"stage")}",TimeSpan.FromHours(24));
    private async Task<Guid> RecoverHoldAsync(OwnerScope scope,Transfer t,StorageClass kind,CancellationToken ct)
    {
        // Intent was recorded before reserve. Replay same request to recover the ID after an
        // uncertain DB response; it can create an unused hold if the original never happened.
        // The stage is already removed and no provider call occurred, so release is safe.
        // If replay is blocked by current quota coverage/floor, retain intent and retry later.
        var r=await quotas.ReserveAsync(Request(scope,t,kind),ct);
        if(r.Scope!=scope||r.Class!=kind||r.Bytes!=t.Input.Size||r.Id==Guid.Empty||
            r.State==ReservationState.Committed)throw PhotoErrors.Conflict("Photo reservation requires trusted reconciliation.");
        return r.Id;
    }
    private async Task ReleaseAsync(OwnerScope scope,Guid id,CancellationToken ct)
    {
        var r=await quotas.ReleaseAsync(scope,id,ct);
        if(r.Scope!=scope||r.Id!=id||r.State!=ReservationState.Released)
            throw PhotoErrors.Unavailable("Photo reservation release not confirmed.");
    }
    public async Task<Transfer> VerifiedAsync(OwnerScope scope,Transfer t,CancellationToken ct)
    {
        if(!t.Verified||!t.Charged||!t.ProviderId.HasValue||!t.CatalogId.HasValue)
            throw PhotoErrors.Conflict("Cannot clean up an unverified original.");
        if(t.TemporaryReleased)return t;
        if(!t.TemporaryReservation.HasValue)throw PhotoErrors.Conflict("Temporary reservation is missing.");
        File.Delete(PhotoJournal.DataPath(journal.Scope(scope),t.Id));
        await ReleaseAsync(scope,t.TemporaryReservation.Value,ct);
        t=t with{TemporaryReleased=true};
        await Metadata.SaveAsync(scope,t,ct);return t;
    }
    public async Task<Transfer> AbortAsync(OwnerScope scope,Transfer t,CancellationToken ct)
    {
        if(!t.MayAbort)throw PhotoErrors.Conflict("Provider commit may exist; cancellation requires reconciliation.");
        if(!t.Cancelled)
        {
            t=t with{Cancelled=true};
            await Metadata.SaveAsync(scope,t,ct);
        }
        File.Delete(PhotoJournal.DataPath(journal.Scope(scope),t.Id));
        if((t.OriginalReservationAttempted||t.OriginalReservation.HasValue)&&!t.OriginalReleased)
        {
            if(!t.OriginalReservation.HasValue)
            {
                t=t with{OriginalReservation=await RecoverHoldAsync(scope,t,StorageClass.Original,ct)};
                await Metadata.SaveAsync(scope,t,ct);
            }
            await ReleaseAsync(scope,t.OriginalReservation!.Value,ct);
            t=t with{OriginalReleased=true};
            await Metadata.SaveAsync(scope,t,ct);
        }
        if((t.TemporaryReservationAttempted||t.TemporaryReservation.HasValue)&&!t.TemporaryReleased)
        {
            if(!t.TemporaryReservation.HasValue)
            {
                t=t with{TemporaryReservation=await RecoverHoldAsync(scope,t,StorageClass.Temporary,ct)};
                await Metadata.SaveAsync(scope,t,ct);
            }
            await ReleaseAsync(scope,t.TemporaryReservation!.Value,ct);
            t=t with{TemporaryReleased=true};
            await Metadata.SaveAsync(scope,t,ct);
        }
        return t;
    }
}
internal sealed class PhotoCleanupWorker(IServiceScopeFactory services,TimeProvider clock,ILogger<PhotoCleanupWorker> logger):BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer=new PeriodicTimer(TimeSpan.FromMinutes(2),clock);
        try
        {
            do
            {
                try
                {
                    using var budget=CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                    budget.CancelAfter(TimeSpan.FromSeconds(30));
                    await using var scope=services.CreateAsyncScope();
                    var sp=scope.ServiceProvider;
                    var journal=sp.GetRequiredService<PhotoJournal>();
                    var quotas=sp.GetService<IQuotaReservations>();
                    if(quotas is null)continue;
                    await journal.EnsureBoundAsync(budget.Token);
                    var candidates=await journal.Metadata.CleanupCandidatesAsync(clock.GetUtcNow(),32,budget.Token);
                    var cleanup=new PhotoCleanup(journal,quotas);
                    foreach(var candidate in candidates)
                    {
                        using var guard=await journal.EnterAsync(candidate.Scope,budget.Token);
                        var current=await journal.Metadata.GetAsync(candidate.Scope,candidate.Id,budget.Token);
                        if(current is null||!current.CleanupPending)continue;
                        try
                        {
                            if(current.Verified)await cleanup.VerifiedAsync(candidate.Scope,current,budget.Token);
                            else if(current.MayAbort&&(current.Cancelled||current.Expiry<=clock.GetUtcNow()))
                                await cleanup.AbortAsync(candidate.Scope,current,budget.Token);
                        }
                        catch(Exception ex) when(!budget.IsCancellationRequested)
                        {
                            logger.LogWarning("Photo cleanup retained an unresolved intent ({ErrorType}).",ex.GetType().Name);
                            await journal.Metadata.DeferCleanupAsync(candidate.Scope,candidate.Id,clock.GetUtcNow().AddMinutes(10),budget.Token);
                        }
                    }
                }
                catch(Exception ex) when(!stoppingToken.IsCancellationRequested)
                {
                    logger.LogWarning("Photo cleanup batch unavailable ({ErrorType}).",ex.GetType().Name);
                }
            }while(await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch(OperationCanceledException)when(stoppingToken.IsCancellationRequested){}
    }
}

using Marb.Contracts;
using Marb.Modules.Quotas;
namespace Marb.Modules.Photos;

internal interface IPhotoExpiredQuotaRecovery
{
    Task<Reservation> RecoverAsync(OwnerScope scope,Guid reservationId,long bytes,CancellationToken ct);
}
// Called only after exact original bytes have been re-read from the scoped provider,
// under the single-gateway exclusive scope gate. No arbitrary client reservation IDs.
internal sealed class ExpiredQuotaRecovery(QuotaLedger ledger):IPhotoExpiredQuotaRecovery
{
    public Task<Reservation> RecoverAsync(OwnerScope scope,Guid reservationId,long bytes,CancellationToken ct)=>
        ledger.RecoverCommittedAsync(scope,reservationId,bytes,ct);
}

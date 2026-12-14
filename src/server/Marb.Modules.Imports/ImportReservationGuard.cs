using Marb.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Marb.Modules.Quotas;

namespace Marb.Modules.Imports;

/// The production adapter checks the actual lane 08 quota ledger before writing.
/// Missing host configuration never grants permission.
internal interface IImportReservationGuard
{
    bool IsConfigured { get; }
    Task<Reservation> EnsurePendingAsync(OwnerScope owner, Guid reservation, CancellationToken ct);
    Task RecordDeletionAsync(OwnerScope owner, long bytes, string key, DateTimeOffset observedAt, CancellationToken ct);
}
internal sealed class ImportReservationGuard(IServiceProvider services) : IImportReservationGuard
{
    public bool IsConfigured => services.GetService<QuotaLedger>() is not null;
    public Task<Reservation> EnsurePendingAsync(OwnerScope owner, Guid reservation, CancellationToken ct) =>
        (services.GetService<QuotaLedger>() ?? throw Missing()).EnsurePendingAsync(owner, reservation, ct);
    public Task RecordDeletionAsync(OwnerScope owner, long bytes, string key, DateTimeOffset observedAt, CancellationToken ct) =>
        (services.GetService<QuotaLedger>() ?? throw Missing()).RecordDeletionAsync(owner, StorageClass.Original, bytes, key, observedAt, ct);
    private static MarbException Missing() =>
        new(503, "import_quota_unavailable", "The current quota reservation cannot be checked.");
}

using Marb.Contracts;
using Microsoft.Extensions.DependencyInjection;
#if MARB_IMPORT_QUOTAS
using Marb.Modules.Quotas;
#endif

namespace Marb.Modules.Imports;

/// The production adapter checks the actual lane 08 quota ledger before writing.
/// Missing peer projects or missing registered services never grant permission.
internal interface IImportReservationGuard
{
    bool IsConfigured { get; }
    Task<Reservation> EnsurePendingAsync(OwnerScope owner, Guid reservation, CancellationToken ct);
    Task RecordDeletionAsync(OwnerScope owner, long bytes, string key, DateTimeOffset observedAt, CancellationToken ct);
}
internal sealed class ImportReservationGuard(IServiceProvider services) : IImportReservationGuard
{
#if MARB_IMPORT_QUOTAS
    public bool IsConfigured => services.GetService<QuotaLedger>() is not null;
    public Task<Reservation> EnsurePendingAsync(OwnerScope owner, Guid reservation, CancellationToken ct) =>
        (services.GetService<QuotaLedger>() ?? throw Missing()).EnsurePendingAsync(owner, reservation, ct);
    public Task RecordDeletionAsync(OwnerScope owner, long bytes, string key, DateTimeOffset observedAt, CancellationToken ct) =>
        (services.GetService<QuotaLedger>() ?? throw Missing()).RecordDeletionAsync(owner, StorageClass.Original, bytes, key, observedAt, ct);
#else
    public bool IsConfigured => false;
    public Task<Reservation> EnsurePendingAsync(OwnerScope owner, Guid reservation, CancellationToken ct) =>
        Task.FromException<Reservation>(Missing());
    public Task RecordDeletionAsync(OwnerScope owner, long bytes, string key, DateTimeOffset observedAt, CancellationToken ct) =>
        Task.FromException(Missing());
#endif
    private static MarbException Missing() =>
        new(503, "import_quota_unavailable", "The current quota reservation cannot be checked.");
}

using System.Text.Json;
using Marb.Contracts;
using Marb.Modules.Imports;
using Microsoft.AspNetCore.DataProtection;
using Xunit;

namespace Marb.Media.Tests;

public sealed class AdmissionTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("marb-admission-").FullName;
    private readonly OwnerScope scope;
    private readonly Principal principal;
    private readonly TestProtector protector = new();
    private readonly Quota quota = new();
    private readonly Queue queue = new();
    private static readonly Uri Source = new("https://example.com/fixture.mp4?authorization=synthetic-fixture");
    private static readonly string Digest = ImportAdmission.Digest("fixture-request-key");
    private CancellationToken Ct => TestContext.Current.CancellationToken;

    public AdmissionTests()
    {
        scope = new(Guid.NewGuid(), ScopeKind.PrivateUser, Guid.NewGuid());
        principal = new(scope.ScopeId, scope.HouseholdId, Guid.NewGuid(), [], Guid.NewGuid());
    }
    private Task<Job> Submit(Principal? actor = null, Uri? url = null, long bytes = 1024) =>
        ImportAdmission.SubmitAsync(root, scope, actor ?? principal, Digest, url ?? Source, bytes,
            null, protector, quota, quota, queue, queue, Ct);

    [Fact]
    public async Task LostEnqueueResponseReplaysIdenticalEncryptedPayloadAndOriginalActor()
    {
        queue.LoseResponse = true;
        await Assert.ThrowsAsync<IOException>(() => Submit());
        var file = Assert.Single(ImportAdmission.Enumerate(root));
        var before = await ImportAdmission.ReadAsync(file, Ct);
        Assert.True(before.EnqueueStarted);
        Assert.Null(before.Job);
        Assert.NotNull(before.Reservation);
        Assert.DoesNotContain(Source.AbsoluteUri, await File.ReadAllTextAsync(file, Ct));
        Assert.DoesNotContain("synthetic-fixture", queue.Payload);
        var replacement = principal with { DeviceId = Guid.NewGuid(), SessionId = Guid.NewGuid() };
        var recovered = await Submit(replacement);
        Assert.Equal(queue.Stored!.Id, recovered.Id);
        Assert.Equal(1, quota.ReservationsCreated);
        Assert.Equal(1, queue.EnqueueCalls);
        Assert.Equal(1, queue.JobsCreated);
        var payload = JsonSerializer.Deserialize<ImportPayload>(queue.Payload)!;
        Assert.Equal(principal.SessionId, payload.SessionId);
        Assert.Equal(before.ProtectedUrl, payload.ProtectedUrl);
        Assert.Equal(Source.AbsoluteUri, protector.Unprotect(scope, Digest, payload.ProtectedUrl));
        Assert.Equal(recovered.Id, (await ImportAdmission.ReadAsync(file, Ct)).Job);
        Assert.Single(ImportState.EnumerateIntents(root));
        Assert.Equal(recovered.Id, (await Submit()).Id);
        Assert.Equal(1, queue.EnqueueCalls);
    }

    [Fact]
    public async Task BackgroundLookupRelinksLostEnqueueWithoutCreatingOrDecrypting()
    {
        queue.LoseResponse = true;
        await Assert.ThrowsAsync<IOException>(() => Submit());
        var path = Assert.Single(ImportAdmission.Enumerate(root));
        var record = await ImportAdmission.ReadAsync(path, Ct);
        Assert.Null(record.Job);
        var found = await ImportAdmission.RecoverJobAsync(root, record, queue, Ct);
        Assert.NotNull(found);
        Assert.Equal(found.Id, (await ImportAdmission.ReadAsync(path, Ct)).Job);
        Assert.Single(ImportState.EnumerateIntents(root));
        Assert.Equal(1, queue.EnqueueCalls);
        Assert.Equal(1, quota.ReserveCalls);
    }

    [Fact]
    public async Task LostReservationResponseReusesSameHoldAndDoesNotDuplicateJob()
    {
        quota.LoseResponse = true;
        await Assert.ThrowsAsync<IOException>(() => Submit());
        var record = await ImportAdmission.ReadAsync(Assert.Single(ImportAdmission.Enumerate(root)), Ct);
        Assert.Null(record.Reservation);
        Assert.False(record.EnqueueStarted);
        Assert.Equal(0, queue.EnqueueCalls);
        var job = await Submit();
        Assert.Equal(1, quota.ReservationsCreated);
        Assert.Equal(2, quota.ReserveCalls);
        Assert.Equal(1, queue.JobsCreated);
        Assert.Equal(job.Id, (await ImportAdmission.ReadAsync(Assert.Single(ImportAdmission.Enumerate(root)), Ct)).Job);
    }

    [Fact]
    public async Task ConflictingReplayCannotChangeSourceOrByteLimit()
    {
        await Submit();
        await Assert.ThrowsAsync<MarbException>(() => Submit(url: new Uri("https://example.com/other.mp4")));
        await Assert.ThrowsAsync<MarbException>(() => Submit(bytes: 2048));
        Assert.Equal(1, queue.EnqueueCalls);
        Assert.Equal(1, quota.ReserveCalls);
    }

    [Fact]
    public async Task SecretCipherBindsScopeAndAdmissionKey()
    {
        var job = await Submit();
        var record = await ImportAdmission.ReadAsync(Assert.Single(ImportAdmission.Enumerate(root)), Ct);
        Assert.Equal(job.Id, record.Job);
        Assert.Throws<System.Security.Cryptography.CryptographicException>(() =>
            protector.Unprotect(scope with { ScopeId = Guid.NewGuid() }, Digest, record.ProtectedUrl));
        Assert.Throws<System.Security.Cryptography.CryptographicException>(() =>
            protector.Unprotect(scope, ImportAdmission.Digest("different-key"), record.ProtectedUrl));
    }

    [Fact]
    public async Task ExpiredHoldCannotInitiateNewEnqueue()
    {
        quota.DenyPending = true;
        await Assert.ThrowsAsync<MarbException>(() => Submit());
        Assert.Equal(0, queue.EnqueueCalls);
        var record = await ImportAdmission.ReadAsync(Assert.Single(ImportAdmission.Enumerate(root)), Ct);
        Assert.NotNull(record.Reservation);
        Assert.False(record.EnqueueStarted);
    }

    [Fact]
    public async Task KnownJobCanRelinkWithoutDecryptingOrEnqueueing()
    {
        var job = await Submit();
        var record = await ImportAdmission.ReadAsync(Assert.Single(ImportAdmission.Enumerate(root)), Ct);
        var path = Assert.Single(ImportState.EnumerateIntents(root));
        // Only a synthetic fixture journal is removed to model an interrupted
        // admission/link transition. No real payload or quota data is deleted.
        Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
        await ImportAdmission.LinkJobAsync(root, record, Ct);
        Assert.Equal(job.Id, (await ImportState.ReadAsync(Assert.Single(ImportState.EnumerateIntents(root)), Ct)).Job);
        Assert.Equal(1, queue.EnqueueCalls);
    }

    private sealed class TestProtector : IImportSourceProtector
    {
        private readonly IDataProtectionProvider provider = new EphemeralDataProtectionProvider();
        private IDataProtector For(OwnerScope s, string digest) => provider.CreateProtector(
            "test-only-import:" + s.HouseholdId.ToString("N") + ":" + s.ScopeId.ToString("N") + ":" + digest);
        public bool IsConfigured => true;
        public string Protect(OwnerScope s, string d, string u) => For(s,d).Protect(u);
        public string Unprotect(OwnerScope s, string d, string c) => For(s,d).Unprotect(c);
    }
    private sealed class Quota : IQuotaReservations, IImportReservationGuard
    {
        public Reservation? Stored;
        public bool LoseResponse, DenyPending;
        public int ReservationsCreated, ReserveCalls;
        public bool IsConfigured => true;
        public Task<Reservation> ReserveAsync(ReservationRequest request, CancellationToken ct)
        {
            ReserveCalls++;
            if (Stored is null)
            {
                ReservationsCreated++;
                Stored = new(Guid.NewGuid(), request.Scope, request.Bytes, request.Class,
                    DateTimeOffset.UtcNow.AddHours(24), ReservationState.Pending, request.IdempotencyKey);
            }
            if (LoseResponse) { LoseResponse = false; throw new IOException("synthetic lost reply"); }
            return Task.FromResult(Stored);
        }
        public Task<Reservation> EnsurePendingAsync(OwnerScope owner, Guid reservation, CancellationToken ct)
        {
            if (DenyPending || Stored?.Id != reservation || Stored.Scope != owner)
                throw new MarbException(409, "test_reservation_unavailable", "Fixture hold unavailable.");
            return Task.FromResult(Stored);
        }
        public Task RecordDeletionAsync(OwnerScope owner, long bytes, string key, DateTimeOffset observedAt, CancellationToken ct) => throw new NotSupportedException();
        public Task<Reservation> CommitAsync(OwnerScope scope, Guid id, long actualBytes, CancellationToken ct) => throw new NotSupportedException();
        public Task<Reservation> ReleaseAsync(OwnerScope scope, Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<StorageUsage> GetUsageAsync(OwnerScope scope, CancellationToken ct) => throw new NotSupportedException();
    }
    private sealed class Queue : IJobQueue, IJobRequestLookup
    {
        public bool LoseResponse;
        public int EnqueueCalls, JobsCreated;
        public string Payload = "";
        public Job? Stored;
        public Task<Job> EnqueueAsync(JobRequest request, CancellationToken ct)
        {
            EnqueueCalls++;
            if (Stored is null)
            {
                JobsCreated++;
                Payload = request.Payload.GetRawText();
                Stored = new(Guid.NewGuid(), request.Type, request.OwnerScope, JobState.Queued,
                    0, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null, false);
            }
            else Assert.Equal(Payload, request.Payload.GetRawText());
            if (LoseResponse) { LoseResponse = false; throw new IOException("synthetic lost reply"); }
            return Task.FromResult(Stored);
        }
        public Task<Job?> FindAsync(JobRequest request, CancellationToken ct)
        {
            if (Stored is not null) Assert.Equal(Payload, request.Payload.GetRawText());
            return Task.FromResult(Stored);
        }
        public Task<Job?> GetAsync(OwnerScope scope, Guid id, CancellationToken ct) =>
            Task.FromResult(Stored?.Id == id && Stored.OwnerScope == scope ? Stored : null);
        public Task<Page<Job>> ListAsync(OwnerScope scope, string? cursor, int limit, CancellationToken ct) => throw new NotSupportedException();
        public Task<Job?> CancelAsync(OwnerScope scope, Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<JobLease?> TryLeaseAsync(Guid worker, IReadOnlyCollection<string> types, TimeSpan duration, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> RenewAsync(JobLease lease, TimeSpan duration, double? progress, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> CompleteAsync(JobLease lease, JobCompletion completion, CancellationToken ct) => throw new NotSupportedException();
    }
    public void Dispose() => Directory.Delete(root, recursive: true);
}

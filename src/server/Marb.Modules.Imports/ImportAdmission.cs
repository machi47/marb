using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Marb.Contracts;

namespace Marb.Modules.Imports;

internal sealed record AdmissionRecord(int Version, Guid Household, Guid User, string Digest,
    string ProtectedUrl, long MaxBytes, string? ExpectedSha256, Guid Device, Guid Session,
    Guid? Reservation = null, bool EnqueueStarted = false, Guid? Job = null)
{
    [JsonIgnore] public OwnerScope Scope => new(Household, ScopeKind.PrivateUser, User);
    [JsonIgnore] public bool IsValid => Version == 1 && Scope.IsValid && ImportAdmission.ValidDigest(Digest) &&
        ProtectedUrl is { Length: > 0 and <= 16384 } && MaxBytes >= 16 &&
        (ExpectedSha256 is null || ImportAdmission.ValidDigest(ExpectedSha256)) &&
        Device != Guid.Empty && Session != Guid.Empty && Reservation != Guid.Empty && Job != Guid.Empty &&
        (!EnqueueStarted || Reservation.HasValue) && (!Job.HasValue || EnqueueStarted);
    public override string ToString() => "[REDACTED import admission]";
}

/// Local operator-owned filesystem. Preserve the exact encrypted payload and
/// initiating session across idempotent replays, including randomized encryption.
/// Never create/replay a remote download from a background scan of an admission.
internal sealed class ImportAdmission : IAsyncDisposable
{
    private const string StateRoot = ".marb-import-admission";
    private readonly string directory;
    private readonly FileStream guard;
    public AdmissionRecord Record { get; private set; }
    private ImportAdmission(string directory, FileStream guard, AdmissionRecord record)
    { this.directory = directory; this.guard = guard; Record = record; }

    public static string Digest(string key) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
    internal static bool ValidDigest(string? value) =>
        value is { Length: 64 } && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    internal static async Task<ImportAdmission> OpenAsync(string root, OwnerScope scope, Principal principal,
        string digest, Uri uri, long maxBytes, string? expected, IImportSourceProtector protector,
        CancellationToken ct)
    {
        if (!scope.IsValid || scope.Kind != ScopeKind.PrivateUser || scope.ScopeId != principal.UserId ||
            scope.HouseholdId != principal.HouseholdId || !principal.IsValid ||
            !ValidDigest(digest) || maxBytes < 16 || expected is not null && !ValidDigest(expected))
            throw Conflict();
        var path = ImportState.DirectoryPath(root, StateRoot, scope.HouseholdId.ToString("N"),
            scope.ScopeId.ToString("N"), digest);
        var lockFile = Path.Combine(path, "guard.lock");
        CheckIfExists(lockFile);
        var handle = new FileStream(lockFile, FileMode.OpenOrCreate, FileAccess.ReadWrite,
            FileShare.None, 1, FileOptions.Asynchronous);
        try
        {
            var recordPath = Path.Combine(path, "admission.json");
            CheckIfExists(recordPath);
            AdmissionRecord record;
            if (File.Exists(recordPath))
            {
                record = await ReadAsync(recordPath, ct);
                if (record.Scope != scope || record.Digest != digest ||
                    record.MaxBytes != maxBytes || record.ExpectedSha256 != expected ||
                    !string.Equals(protector.Unprotect(scope, digest, record.ProtectedUrl),
                        uri.AbsoluteUri, StringComparison.Ordinal))
                    throw Conflict();
            }
            else
            {
                record = new(1, scope.HouseholdId, scope.ScopeId, digest,
                    protector.Protect(scope, digest, uri.AbsoluteUri), maxBytes, expected,
                    principal.DeviceId, principal.SessionId);
                if (!record.IsValid) throw Conflict();
                await WriteAsync(path, record, overwrite: false, ct);
            }
            return new(path, handle, record);
        }
        catch { await handle.DisposeAsync(); throw; }
    }

    internal static async Task<Job> SubmitAsync(string root, OwnerScope scope, Principal principal,
        string digest, Uri uri, long maxBytes, string? expected, IImportSourceProtector protector,
        IQuotaReservations quota, IImportReservationGuard reservationGuard, IJobQueue jobs,
        IJobRequestLookup lookup, CancellationToken ct)
    {
        await using var state = await OpenAsync(root, scope, principal, digest, uri, maxBytes,
            expected, protector, ct);
        var record = state.Record;
        Job job;
        if (record.Job is Guid existingJob)
        {
            job = await jobs.GetAsync(scope, existingJob, ct) ?? throw Conflict();
        }
        else
        {
            if (record.Reservation is null)
            {
                // The admission exists before any DB side effect. A lost response
                // is recovered by the exact same quota idempotency key.
                var reservation = await quota.ReserveAsync(new ReservationRequest(scope, maxBytes,
                    StorageClass.Original, "import-" + digest, TimeSpan.FromHours(24)), ct);
                if (reservation.Scope != scope || reservation.Bytes != maxBytes ||
                    reservation.Class != StorageClass.Original || reservation.Id == Guid.Empty)
                    throw Conflict();
                await state.UpdateAsync(record with { Reservation = reservation.Id }, ct);
                record = state.Record;
            }
            if (!record.EnqueueStarted)
            {
                await reservationGuard.EnsurePendingAsync(scope, record.Reservation!.Value, ct);
                // Record the ambiguity before enqueue. Replaying the original
                // ciphertext/session/payload produces the same core request hash.
                await state.UpdateAsync(record with { EnqueueStarted = true }, ct);
                record = state.Record;
            }
            var request = BuildJobRequest(record);
            var existing = await lookup.FindAsync(request, ct);
            if (existing is null)
            {
                // An ambiguous prior enqueue may have failed before reaching the
                // database. Do not create a new job on an expired/invalid hold.
                await reservationGuard.EnsurePendingAsync(scope, record.Reservation!.Value, ct);
                job = await jobs.EnqueueAsync(request, ct);
            }
            else job = existing;
            if (job.Id == Guid.Empty || job.OwnerScope != scope || job.Type != ImportModule.JobType)
                throw Conflict();
            await state.UpdateAsync(record with { Job = job.Id }, ct);
            record = state.Record;
        }
        if (job.OwnerScope != scope || job.Type != ImportModule.JobType || job.Id != record.Job)
            throw Conflict();
        await LinkJobAsync(root, record, ct);
        return job;
    }

    internal static JobRequest BuildJobRequest(AdmissionRecord record)
    {
        if (!record.IsValid || !record.EnqueueStarted || record.Reservation is not Guid reservation)
            throw Conflict();
        return new(ImportModule.JobType, record.Scope, JsonSerializer.SerializeToElement(
            new ImportPayload(record.ProtectedUrl, record.Digest, record.MaxBytes,
                record.ExpectedSha256, reservation, record.User, record.Device, record.Session)), record.Digest, 3);
    }

    /// Recover an ambiguous enqueue with the core's exact request-hash lookup.
    /// The same admission lock fences explicit retry. No decryption, allocation,
    /// remote I/O or enqueue is performed by this recovery path.
    internal static async Task<Job?> RecoverJobAsync(string root, AdmissionRecord observed,
        IJobRequestLookup lookup, CancellationToken ct)
    {
        if (!observed.IsValid || !observed.EnqueueStarted) return null;
        var path = ImportState.DirectoryPath(root, StateRoot, observed.Household.ToString("N"),
            observed.User.ToString("N"), observed.Digest);
        var lockFile = Path.Combine(path, "guard.lock");
        CheckIfExists(lockFile);
        var handle = new FileStream(lockFile, FileMode.OpenOrCreate, FileAccess.ReadWrite,
            FileShare.None, 1, FileOptions.Asynchronous);
        ImportAdmission? admission = null;
        try
        {
            var record = await ReadAsync(Path.Combine(path, "admission.json"), ct);
            if (record.Scope != observed.Scope || record.Digest != observed.Digest ||
                (record with { Job = observed.Job }) != observed) throw Conflict();
            admission = new(path, handle, record);
            var found = await lookup.FindAsync(BuildJobRequest(record), ct);
            if (found is null)
            {
                if (record.Job.HasValue) throw Conflict();
                return null;
            }
            if (found.Id == Guid.Empty || found.OwnerScope != record.Scope || found.Type != ImportModule.JobType ||
                record.Job is Guid prior && prior != found.Id) throw Conflict();
            if (!record.Job.HasValue)
                await admission.UpdateAsync(record with { Job = found.Id }, ct);
            await LinkJobAsync(root, admission.Record, ct);
            return found;
        }
        finally
        {
            if (admission is null) await handle.DisposeAsync();
            else await admission.DisposeAsync();
        }
    }

    /// The caller has an exact scoped job identity; no new job is created.
    internal static async Task LinkJobAsync(string root, AdmissionRecord record, CancellationToken ct)
    {
        if (!record.IsValid || record.Job is not Guid job || record.Reservation is not Guid reservation)
            throw Conflict();
        var intent = new ImportIntent(record.Household, record.User, job, reservation,
            record.MaxBytes, record.ExpectedSha256);
        try { await using var state = await ImportState.OpenAsync(root, intent, ct); }
        catch (IOException)
        {
            // A worker may hold the job lock. Accept only the identical durable
            // intent; on ambiguous I/O leave admission for later reconciliation.
            var path = Path.Combine(root, ".marb-import-state", record.Household.ToString("N"),
                record.User.ToString("N"), job.ToString("N"), "intent.json");
            if (await ImportState.ReadAsync(path, ct) != intent) throw;
        }
    }
    private async Task UpdateAsync(AdmissionRecord next, CancellationToken ct)
    {
        if (!next.IsValid || (Record with { Reservation = next.Reservation,
            EnqueueStarted = next.EnqueueStarted, Job = next.Job }) != next ||
            (Record.Reservation.HasValue && Record.Reservation != next.Reservation) ||
            (Record.EnqueueStarted && !next.EnqueueStarted) ||
            (Record.Job.HasValue && Record.Job != next.Job))
            throw Conflict();
        await WriteAsync(directory, next, overwrite: true, ct);
        Record = next;
    }

    internal static async Task<AdmissionRecord> ReadAsync(string path, CancellationToken ct)
    {
        ImportState.RejectLink(path);
        if (new FileInfo(path).Length is < 1 or > 32768) throw Conflict();
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            4096, FileOptions.Asynchronous);
        var record = await JsonSerializer.DeserializeAsync<AdmissionRecord>(file, cancellationToken: ct);
        if (record is null || !record.IsValid) throw Conflict();
        var directory = new DirectoryInfo(Path.GetDirectoryName(path)!);
        if (directory.Name != record.Digest || directory.Parent?.Name != record.User.ToString("N") ||
            directory.Parent.Parent?.Name != record.Household.ToString("N"))
            throw Conflict();
        return record;
    }
    private static async Task WriteAsync(string directory, AdmissionRecord record, bool overwrite, CancellationToken ct)
    {
        var target = Path.Combine(directory, "admission.json");
        CheckIfExists(target);
        var temp = Path.Combine(directory, "admission-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            await using (var f = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                4096, FileOptions.Asynchronous))
            {
                await JsonSerializer.SerializeAsync(f, record, cancellationToken: ct);
                await f.FlushAsync(ct); f.Flush(true);
            }
            File.Move(temp, target, overwrite);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
    public static IEnumerable<string> Enumerate(string root)
    {
        var basePath = Path.Combine(Path.GetFullPath(root), StateRoot);
        if (!Directory.Exists(basePath)) yield break;
        ImportState.RejectLink(basePath);
        foreach (var h in Children(basePath, false))
        foreach (var u in Children(h, false))
        foreach (var k in Children(u, true))
        {
            var path = Path.Combine(k, "admission.json");
            if (File.Exists(path)) yield return path;
        }

        static IEnumerable<string> Children(string parent, bool digest)
        {
            foreach (var path in Directory.EnumerateDirectories(parent))
                if ((digest ? ValidDigest(Path.GetFileName(path)) :
                    Guid.TryParseExact(Path.GetFileName(path), "N", out _)) &&
                    (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0)
                    yield return path;
        }
    }
    private static void CheckIfExists(string path)
    {
        try { ImportState.RejectLink(path); }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }
    private static MarbException Conflict() =>
        new(409, "import_admission_conflict", "Import admission requires the original request or reconciliation.");
    public ValueTask DisposeAsync() => guard.DisposeAsync();
}

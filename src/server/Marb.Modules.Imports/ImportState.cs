using System.Security.Cryptography;
using System.Text.Json;
using Marb.Contracts;

namespace Marb.Modules.Imports;

internal sealed record ImportIntent(Guid Household, Guid User, Guid Job, Guid Reservation, long MaxBytes,
    string? ExpectedSha256)
{
    public OwnerScope Scope => new(Household, ScopeKind.PrivateUser, User);
    public bool IsValid => Scope.IsValid && Job != Guid.Empty && Reservation != Guid.Empty && MaxBytes >= 16 &&
        (ExpectedSha256 is null || ExpectedSha256.Length == 64 && ExpectedSha256.All(Uri.IsHexDigit));
}

/// Operator-owned local filesystem only. All workers and reconciliation operations
/// take the same per-job OS file-share lock. No network filesystem guarantee.
/// Payload staging is OUTSIDE the eventual library tree. The immutable charge marker
/// deliberately survives ambiguous commits; it prevents unsafe quota release.
internal sealed class ImportState : IAsyncDisposable
{
    private readonly FileStream _lock;
    private readonly string _state;
    public ImportIntent Intent { get; }
    public string Stage => Path.Combine(_state, "stage");
    public string Sealed => Path.Combine(_state, "sealed");
    // Charged payload remains hidden from the read-only provider mount until
    // the queue's fenced success transition has been observed.
    public string Committed => Path.Combine(_state, "committed");
    public string Final { get; }
    public bool ChargeStarted => MarkerExists("charge.started");
    public bool Reconciled => MarkerExists("reconciled");
    private ImportState(FileStream handle, string state, string final, ImportIntent intent)
    { _lock = handle; _state = state; Final = final; Intent = intent; }

    public static async Task<ImportState> OpenAsync(string root, ImportIntent intent, CancellationToken ct)
    {
        if (!intent.IsValid) throw Invalid();
        var state = DirectoryPath(root, ".marb-import-state", intent.Household.ToString("N"),
            intent.User.ToString("N"), intent.Job.ToString("N"));
        var finalParent = DirectoryPath(root, intent.Household.ToString("N"), intent.User.ToString("N"));
        var final = Path.Combine(finalParent, intent.Job.ToString("N"));
        var lockPath = Path.Combine(state, "guard.lock");
        CheckIfExists(lockPath);
        var handle = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1,
            FileOptions.Asynchronous);
        try
        {
            var path = Path.Combine(state, "intent.json");
            CheckIfExists(path);
            if (File.Exists(path))
            {
                var existing = await ReadAsync(path, ct);
                if (existing != intent) throw Invalid();
            }
            else
            {
                // Crash-safe on process termination: write unique scratch, flush, rename.
                // Filesystem directory fsync / power-loss semantics require host qualification.
                var temp = Path.Combine(state, "intent-" + Guid.NewGuid().ToString("N") + ".tmp");
                try
                {
                    await using (var f = new FileStream(temp, FileMode.CreateNew, FileAccess.Write,
                        FileShare.None, 4096, FileOptions.Asynchronous))
                    {
                        await JsonSerializer.SerializeAsync(f, intent, cancellationToken: ct);
                        await f.FlushAsync(ct); f.Flush(true);
                    }
                    File.Move(temp, path);
                }
                finally { if (File.Exists(temp)) File.Delete(temp); }
            }
            CheckIfExists(final);
            CheckIfExists(Path.Combine(state, "stage"));
            CheckIfExists(Path.Combine(state, "sealed"));
            CheckIfExists(Path.Combine(state, "committed"));
            return new(handle, state, final, intent);
        }
        catch { await handle.DisposeAsync(); throw; }
    }

    public static async Task<ImportIntent> ReadAsync(string path, CancellationToken ct)
    {
        RejectLink(path);
        if (new FileInfo(path).Length is < 1 or > 8192) throw Invalid();
        await using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            4096, FileOptions.Asynchronous);
        var intent = await JsonSerializer.DeserializeAsync<ImportIntent>(f, cancellationToken: ct);
        if (intent is null || !intent.IsValid) throw Invalid();
        return intent;
    }

    public static IEnumerable<string> EnumerateIntents(string root)
    {
        var state = Path.Combine(Path.GetFullPath(root), ".marb-import-state");
        if (!Directory.Exists(state)) yield break;
        RejectLink(state);
        foreach (var h in Children(state))
        foreach (var u in Children(h))
        foreach (var j in Children(u))
        {
            var path = Path.Combine(j, "intent.json");
            if (File.Exists(path)) yield return path;
        }
        static IEnumerable<string> Children(string parent)
        {
            foreach (var path in Directory.EnumerateDirectories(parent))
                if (Guid.TryParseExact(Path.GetFileName(path), "N", out _) &&
                    (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0)
                    yield return path;
        }
    }

    public bool HasFinal { get { CheckIfExists(Final); return Directory.Exists(Final); } }
    public bool HasSealed { get { CheckIfExists(Sealed); return Directory.Exists(Sealed); } }
    public bool HasCommitted { get { CheckIfExists(Committed); return Directory.Exists(Committed); } }

    public string PrepareStage()
    {
        if (ChargeStarted || HasFinal || HasSealed || HasCommitted) throw Invalid();
        DeleteStage();
        Directory.CreateDirectory(Stage);
        RejectLink(Stage);
        return Stage;
    }
    public void Seal()
    {
        if (ChargeStarted || HasFinal || HasSealed || HasCommitted) throw Invalid();
        RejectLink(Stage);
        Directory.Move(Stage, Sealed);
    }
    public void CommitOutput()
    {
        if (!ChargeStarted || !HasSealed || HasCommitted || HasFinal) throw Invalid();
        Directory.Move(Sealed, Committed);
    }
    // Caller must have a durable JobState.Succeeded observation. Never called
    // on a running/cancelled job; this is the only move into the library tree.
    public void ExposeSucceededOutput()
    {
        if (!ChargeStarted || HasSealed || !HasCommitted || HasFinal) throw Invalid();
        Directory.Move(Committed, Final);
    }

    public void DeleteStage() => DeleteGeneratedDirectory(Stage);
    public void DeleteUnchargedOutput()
    {
        if (ChargeStarted || HasFinal || HasCommitted) throw Invalid();
        DeleteStage();
        DeleteGeneratedDirectory(Sealed);
    }

    // Only the exact files generated by this worker may be deleted. An unexpected
    // directory, symlink or foreign file blocks cleanup and quota release.
    private static void DeleteGeneratedDirectory(string path)
    {
        CheckIfExists(path);
        if (!Directory.Exists(path))
        {
            if (File.Exists(path)) throw Invalid();
            return;
        }
        RejectLink(path);
        var entries = Directory.EnumerateFileSystemEntries(path).ToArray();
        foreach (var entry in entries)
        {
            RejectLink(entry);
            if (!File.Exists(entry) || Path.GetFileName(entry) is not
                ("payload.tmp" or "receipt.json" or "media.mp4" or "media.mkv" or "media.flac" or
                 "media.mp3" or "media.wav" or "media.ogg"))
                throw Invalid();
        }
        foreach (var entry in entries) File.Delete(entry);
        Directory.Delete(path);
    }

    public void MarkChargeStarted() => Mark("charge.started");
    public void MarkReconciled() => Mark("reconciled");
    private void Mark(string name)
    {
        if (MarkerExists(name)) return;
        using var f = new FileStream(Path.Combine(_state, name), FileMode.CreateNew, FileAccess.Write,
            FileShare.None);
        f.WriteByte(1); f.Flush(true);
    }
    private bool MarkerExists(string name)
    {
        var path = Path.Combine(_state, name);
        CheckIfExists(path);
        if (Directory.Exists(path)) throw Invalid();
        // A torn zero-length marker is still treated as an ambiguous charge.
        return File.Exists(path);
    }

    internal async Task<ImportCompensationRecord?> ReadCompensationAsync(CancellationToken ct)
    {
        var path = Path.Combine(_state, "compensation.json");
        CheckIfExists(path);
        if (!File.Exists(path)) return null;
        if (new FileInfo(path).Length is < 1 or > 8192) throw Invalid();
        var record = JsonSerializer.Deserialize<ImportCompensationRecord>(await File.ReadAllTextAsync(path, ct));
        return record is not null && record.ValidFor(Intent) ? record : throw Invalid();
    }
    internal async Task WriteCompensationAsync(ImportCompensationRecord record, CancellationToken ct)
    {
        if (!ChargeStarted || HasFinal || HasSealed || !record.ValidFor(Intent)) throw Invalid();
        var previous = await ReadCompensationAsync(ct);
        if (previous is null && (!HasCommitted || record.DeletionObservedAt is not null) ||
            previous is not null && ((previous with { DeletionObservedAt = record.DeletionObservedAt }) != record ||
                previous.DeletionObservedAt is not null && previous.DeletionObservedAt != record.DeletionObservedAt))
            throw Invalid();
        if (previous == record) return;
        var target = Path.Combine(_state, "compensation.json");
        CheckIfExists(target);
        var temp = Path.Combine(_state, "compensation-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            await using (var f = new FileStream(temp, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 4096, FileOptions.Asynchronous))
            {
                await JsonSerializer.SerializeAsync(f, record, cancellationToken: ct);
                await f.FlushAsync(ct); f.Flush(true);
            }
            File.Move(temp, target, overwrite: previous is not null);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
    internal async Task DeleteCommittedForCompensationAsync(ImportCompensationRecord record, CancellationToken ct)
    {
        if (!ChargeStarted || HasFinal || HasSealed || !record.ValidFor(Intent) ||
            await ReadCompensationAsync(ct) != record) throw Invalid();
        if (!HasCommitted) return;
        if (record.DeletionObservedAt is not null) throw Invalid(); // data reappeared after recorded deletion
        var name = "media" + record.Receipt.Extension;
        var entries = Directory.EnumerateFileSystemEntries(Committed).Take(3).ToArray();
        foreach (var path in entries)
        {
            RejectLink(path);
            if (!File.Exists(path) || Path.GetFileName(path) != name && Path.GetFileName(path) != "receipt.json")
                throw Invalid();
        }
        var receiptPath = Path.Combine(Committed, "receipt.json");
        if (File.Exists(receiptPath))
        {
            if (new FileInfo(receiptPath).Length is < 1 or > 4096 ||
                JsonSerializer.Deserialize<ImportWorker.Receipt>(await File.ReadAllTextAsync(receiptPath, ct)) != record.Receipt)
                throw Invalid();
        }
        var payload = Path.Combine(Committed, name);
        if (File.Exists(payload))
        {
            await using var stream = new FileStream(payload, FileMode.Open, FileAccess.Read, FileShare.Read,
                128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (stream.Length != record.Receipt.Bytes ||
                Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct)) != record.Receipt.Sha256)
                throw Invalid();
        }
        ct.ThrowIfCancellationRequested();
        // The durable compensation intent records the previously verified bytes.
        // A partial deletion after a crash is resumed only for these exact files.
        foreach (var path in entries) File.Delete(path);
        Directory.Delete(Committed);
        if (HasCommitted || HasFinal || HasSealed) throw Invalid();
    }

    public async Task<Guid?> ReadAssetIdAsync(CancellationToken ct)
    {
        var path = Path.Combine(_state, "asset.id");
        CheckIfExists(path);
        if (!File.Exists(path)) return null;
        if (new FileInfo(path).Length != 32) throw Invalid();
        var text = await File.ReadAllTextAsync(path, ct);
        return Guid.TryParseExact(text, "N", out var id) && id != Guid.Empty ? id : throw Invalid();
    }
    public async Task WriteAssetIdAsync(Guid id, CancellationToken ct)
    {
        if (id == Guid.Empty) throw Invalid();
        if (await ReadAssetIdAsync(ct) is Guid existing)
        {
            if (existing != id) throw Invalid();
            return;
        }
        var temp = Path.Combine(_state, "asset-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            await using (var f = new FileStream(temp, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 4096, FileOptions.Asynchronous))
            {
                await f.WriteAsync(System.Text.Encoding.ASCII.GetBytes(id.ToString("N")), ct);
                await f.FlushAsync(ct); f.Flush(true);
            }
            File.Move(temp, Path.Combine(_state, "asset.id"));
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    public static string DirectoryPath(string root, params string[] components)
    {
        var full = Path.GetFullPath(root);
        for (var parent = new DirectoryInfo(full); parent is not null; parent = parent.Parent)
            RejectLink(parent.FullName);
        foreach (var component in components)
        {
            full = Path.Combine(full, component);
            CheckIfExists(full);
            Directory.CreateDirectory(full);
            RejectLink(full);
        }
        return full;
    }
    internal static void RejectLink(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new MarbException(403, "import_path_blocked", "Import storage cannot use a symbolic link.");
    }
    private static void CheckIfExists(string path)
    {
        try { RejectLink(path); }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }
    private static MarbException Invalid() =>
        new(409, "import_state_conflict", "Import storage state requires reconciliation.");
    public ValueTask DisposeAsync() => _lock.DisposeAsync();
}

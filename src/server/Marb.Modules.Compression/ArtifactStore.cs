using System.Text.Json;
using Marb.Contracts;
using Marb.Workers.Media;

namespace Marb.Modules.Compression;

public sealed record CompressionStorageOptions(string? RootPath = null, bool ManagedArchiveOnly = false);
public sealed record AttemptIntent(Guid AttemptId, Guid JobId, OwnerScope Scope, long Fence,
    Guid TemporaryReservationId, Guid DerivativeReservationId, Guid ObjectId, bool Sealed);
public sealed record StoredManifest(Guid ObjectId, Guid JobId, Guid OriginalAssetId, OwnerScope Scope,
    ArtifactReceipt Receipt);
public sealed record CompressionAttempt(string DirectoryPath, string Workspace, AttemptIntent Intent);

/// Private store. A sealed directory is NOT published to clients until the coordinator
/// commits the scoped catalog reference and quota under the active fence.
/// The root and its parents must be installer-owned, private, same filesystem and not writable
/// by untrusted accounts. The gateway never serves this directory directly.
public sealed class CompressionArtifactStore
{
    private readonly string root;
    private readonly string staging;
    private readonly string objects;
    public const long MetadataBudget = 128 * 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public CompressionArtifactStore(CompressionStorageOptions options)
    {
        string? configured = options.RootPath;
        if (string.IsNullOrWhiteSpace(configured) || !Path.IsPathFullyQualified(configured))
            throw new CompressionFailure("compression_storage_unavailable");
        root = Path.GetFullPath(configured);
        if (Path.TrimEndingDirectorySeparator(root) == Path.TrimEndingDirectorySeparator(Path.GetPathRoot(root)!) ||
            !Directory.Exists(root))
            throw new CompressionFailure("compression_storage_unavailable");
        // Never traverse a symlink/reparse point supplied by configuration.
        for (DirectoryInfo? current = new(root); current is not null; current = current.Parent)
            if ((current.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new CompressionFailure("compression_storage_unavailable");
        staging = Path.Combine(root, "staging"); objects = Path.Combine(root, "objects");
        EnsureDirectory(staging); EnsureDirectory(objects);
    }

    private static void EnsureDirectory(string path)
    {
        Directory.CreateDirectory(path);
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new CompressionFailure("compression_storage_unavailable");
    }

    public async Task<CompressionAttempt> BeginAsync(JobLease lease, AttemptBudget budget, CancellationToken ct)
    {
        var intent = new AttemptIntent(budget.AttemptId, lease.Job.Id, lease.Job.OwnerScope, lease.Fence,
            budget.Temporary.Id, budget.Derivative.Id, budget.AttemptId, false);
        string path = AttemptPath(intent.AttemptId);
        if (Directory.Exists(path)) throw new CompressionFailure("attempt_already_exists");
        Directory.CreateDirectory(path);
        try
        {
            await WriteJsonAsync(Path.Combine(path, "intent.json"), intent, ct);
            string work = Path.Combine(path, "work");
            Directory.CreateDirectory(work);
            return new(path, work, intent);
        }
        catch
        {
            Directory.Delete(path, recursive: true);
            throw;
        }
    }

    public async Task<(AttemptIntent Intent, string Reference, long AccountedBytes)> SealAsync(CompressionAttempt attempt,
        PreparedArtifact artifact, Guid originalId, CancellationToken ct)
    {
        var intent = attempt.Intent;
        string expected = Path.Combine(attempt.Workspace, FileName(artifact.Receipt.Mode));
        if (!string.Equals(expected, artifact.Path, OperatingSystem.IsWindows() ?
            StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) ||
            new FileInfo(expected).Length != artifact.Receipt.OutputBytes ||
            !BoundedIo.SameHash(await BoundedIo.HashFileAsync(expected, ct), artifact.Receipt.OutputSha256))
            throw new CompressionFailure("artifact_validation_failed");
        // Do not retain unaccounted native spill files. Host runner must use hard temporary
        // quotas and prevent external writes; a nonempty unexpected workspace is rejected.
        if (Directory.EnumerateFileSystemEntries(attempt.Workspace).Any(p => p != expected))
            throw new CompressionFailure("unexpected_workspace_data");
        string manifestPath = Path.Combine(attempt.Workspace, "manifest.json");
        await WriteJsonAsync(manifestPath,
            new StoredManifest(intent.ObjectId, intent.JobId, originalId, intent.Scope, artifact.Receipt), ct);
        long accountedBytes = checked(artifact.Receipt.OutputBytes + new FileInfo(manifestPath).Length);
        ct.ThrowIfCancellationRequested();
        // Write intent first so recovery knows the object ID even if crash occurs during move.
        intent = intent with { Sealed = true };
        await WriteJsonAsync(Path.Combine(attempt.DirectoryPath, "intent.json"), intent, ct);
        ct.ThrowIfCancellationRequested();
        // Same-root directory rename: the manifest and complete payload appear together.
        // Power-loss directory fsync/OS-specific filesystem guarantees require host qualification.
        Directory.Move(attempt.Workspace, ObjectPath(intent.ObjectId));
        return (intent, "compression:v1:" + intent.ObjectId.ToString("N"), accountedBytes);
    }

    /// Recovery is bounded. Invalid journals are not silently deleted; operator must investigate.
    public IReadOnlyList<AttemptIntent> PendingIntents(int offset, int limit, out int nextOffset)
    {
        if (offset < 0 || limit is < 1 or > 1024) throw new ArgumentOutOfRangeException(nameof(limit));
        var found = new List<AttemptIntent>();
        string[] dirs = Directory.EnumerateDirectories(staging).Skip(offset).Take(limit + 1).ToArray();
        nextOffset = dirs.Length > limit ? checked(offset + limit) : 0;
        foreach (string dir in dirs.Take(limit))
        {
            if (!Guid.TryParseExact(Path.GetFileName(dir), "N", out Guid id) ||
                (File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) continue;
            string path = Path.Combine(dir, "intent.json");
            if (!File.Exists(path)) continue;
            var info = new FileInfo(path);
            if (info.Length > MetadataBudget || (info.Attributes & FileAttributes.ReparsePoint) != 0) continue;
            AttemptIntent? intent;
            try { intent = JsonSerializer.Deserialize<AttemptIntent>(File.ReadAllBytes(path), Json); }
            catch (JsonException) { continue; }
            if (intent is not null && intent.AttemptId == id && intent.Scope is { IsValid: true } &&
                intent.JobId != Guid.Empty && intent.ObjectId != Guid.Empty && intent.Fence > 0 &&
                intent.TemporaryReservationId != Guid.Empty && intent.DerivativeReservationId != Guid.Empty)
                found.Add(intent);
        }
        return found;
    }

    // Keep intent until quota cleanup is acknowledged. Deleting payload and journal are separate
    // so an interrupted release can be retried idempotently.
    public void DeleteTemporary(AttemptIntent intent, bool committed)
    {
        string work = Path.Combine(AttemptPath(intent.AttemptId), "work");
        if (Directory.Exists(work)) Directory.Delete(work, recursive: true);
        if (!committed)
        {
            string obj = ObjectPath(intent.ObjectId);
            if (Directory.Exists(obj)) Directory.Delete(obj, recursive: true);
        }
    }

    public void RemoveIntent(AttemptIntent intent)
    {
        string path = AttemptPath(intent.AttemptId);
        if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
    }

    /// Internal provider read; caller MUST already have authorized the exact asset/scope and
    /// verified that the catalog committed this reference. It is not an HTTP path.
    public async Task<Stream> OpenCommittedAsync(string reference, OwnerScope scope, Guid jobId,
        string expectedHash, long expectedBytes, CancellationToken ct, Guid? expectedOriginalId = null)
    {
        const string prefix = "compression:v1:";
        if (!reference.StartsWith(prefix, StringComparison.Ordinal) ||
            !Guid.TryParseExact(reference[prefix.Length..], "N", out Guid objectId))
            throw new CompressionFailure("invalid_provider_reference");
        string dir = ObjectPath(objectId);
        if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0)
            throw new CompressionFailure("artifact_validation_failed");
        string meta = Path.Combine(dir, "manifest.json");
        if ((File.GetAttributes(meta) & FileAttributes.ReparsePoint) != 0)
            throw new CompressionFailure("artifact_validation_failed");
        await using var input = BoundedIo.OpenRead(meta);
        using var memory = new MemoryStream();
        await BoundedIo.CopyAsync(input, memory, MetadataBudget, ct);
        var manifest = JsonSerializer.Deserialize<StoredManifest>(memory.ToArray(), Json);
        if (manifest is null || manifest.ObjectId != objectId || manifest.Scope != scope || manifest.JobId != jobId ||
            (expectedOriginalId.HasValue && manifest.OriginalAssetId != expectedOriginalId.Value) ||
            manifest.Receipt is null || manifest.Receipt.OutputBytes != expectedBytes ||
            !BoundedIo.SameHash(manifest.Receipt.OutputSha256, expectedHash))
            throw new CompressionFailure("artifact_validation_failed");
        string payloadPath = Path.Combine(dir, FileName(manifest.Receipt.Mode));
        if ((File.GetAttributes(payloadPath) & FileAttributes.ReparsePoint) != 0)
            throw new CompressionFailure("artifact_validation_failed");
        var payload = BoundedIo.OpenRead(payloadPath);
        try
        {
            if (payload.Length != expectedBytes ||
                !BoundedIo.SameHash(await BoundedIo.HashAsync(payload, ct), expectedHash))
                throw new CompressionFailure("artifact_validation_failed");
            payload.Position = 0;
            return payload;
        }
        catch { await payload.DisposeAsync(); throw; }
    }

    public static string FileName(CompressionMode mode) => mode switch
    {
        CompressionMode.ReversibleArchive => "derivative.br",
        CompressionMode.PixelLossless => "derivative.png",
        CompressionMode.VideoQuality or CompressionMode.VideoBitrate or CompressionMode.VideoDownscale => "derivative.mp4",
        _ => throw new CompressionFailure("invalid_policy")
    };

    private string AttemptPath(Guid id) => Path.Combine(staging, id.ToString("N"));
    private string ObjectPath(Guid id) => Path.Combine(objects, id.ToString("N"));

    private static async Task WriteJsonAsync<T>(string destination, T value, CancellationToken ct)
    {
        byte[] content = JsonSerializer.SerializeToUtf8Bytes(value, Json);
        if (content.Length > MetadataBudget / 4) throw new CompressionFailure("metadata_limit_exceeded");
        string temp = destination + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            await using (var file = BoundedIo.Create(temp))
            {
                await file.WriteAsync(content, ct);
                await file.FlushAsync(ct);
                file.Flush(flushToDisk: true);
            }
            File.Move(temp, destination, overwrite: true);
        }
        finally { File.Delete(temp); }
    }
}

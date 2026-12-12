using System.Security.Cryptography;
using System.Text.Json;
using Marb.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Marb.Modules.Imports;

public sealed class ImportWorker(IServiceScopeFactory scopes, IOptions<ImportOptions> options,
    BoundedDownload download, ImportProbe probe, ILogger<ImportWorker> log) : BackgroundService
{
    private readonly Guid workerId = Guid.NewGuid();
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromSeconds(90);
    internal sealed record Receipt(long Bytes, string Sha256, string Extension, string Kind);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (options.Value.Ready)
                {
                    await using var scope = scopes.CreateAsyncScope();
                    var sp = scope.ServiceProvider;
                    var policy = sp.GetRequiredService<IWorkloadPolicy>();
                    await using var permit = await policy.TryAcquireAsync("media.url_import", 10, stoppingToken);
                    if (permit is not null)
                    {
                        var queue = sp.GetRequiredService<IJobQueue>();
                        var lease = await queue.TryLeaseAsync(workerId, [ImportModule.JobType], LeaseDuration, stoppingToken);
                        if (lease is not null) { await ProcessAsync(sp, queue, lease, stoppingToken); continue; }
                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception e) { log.LogWarning("Import polling failed ({Type}).", e.GetType().Name); }
            await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
        }
    }

    private async Task ProcessAsync(IServiceProvider sp, IJobQueue queue, JobLease lease, CancellationToken stop)
    {
        var config = options.Value;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        deadline.CancelAfter(TimeSpan.FromMinutes(config.TimeoutMinutes));
        var ct = deadline.Token;
        var owner = lease.Job.OwnerScope;
        var quota = sp.GetRequiredService<IQuotaReservations>();
        var catalog = sp.GetRequiredService<IAssetCatalog>();
        var auth = sp.GetRequiredService<IResourceAuthorizer>();
        ImportPayload? input = null;
        string? stage = null;
        bool published = false;
        long bytes = 0;
        var leaseMonitor = MonitorAsync();
        try
        {
            input = lease.Payload.Deserialize<ImportPayload>() ??
                throw new MarbException(400, "import_invalid_payload", "Invalid import request.");
            if (owner.Kind != ScopeKind.PrivateUser || owner.ScopeId != input.UserId ||
                input.MaxBytes < 16 || input.MaxBytes > config.MaxBytes)
                throw new MarbException(403, "import_scope", "Import scope is invalid.");
            // Worker authorization must be backed by current lane-08 grants/session.
            // Empty permission collection is deliberate: never synthesize a privilege.
            var principal = new Principal(input.UserId, owner.HouseholdId, input.DeviceId, [], input.SessionId);
            if (!await auth.AuthorizeAsync(principal, owner, "imports.write", null, ct))
                throw new MarbException(403, "import_revoked", "Import permission was revoked.");
            var uri = PublicNetwork.Parse(input.Url, config.AllowHttp);
            var userRoot = CheckedDirectory(config.Root, owner.HouseholdId.ToString("N"), owner.ScopeId.ToString("N"));
            var final = Path.Combine(userRoot, lease.Job.Id.ToString("N"));
            // A previously published immutable directory is recoverable after a crash.
            // Never replace it or let a stale worker overwrite an existing result.
            Receipt receipt;
            if (!Directory.Exists(final))
            {
                stage = Path.Combine(userRoot, ".stage-" + lease.Job.Id.ToString("N") + "-" + lease.Fence);
                Directory.CreateDirectory(stage);
                RejectLink(stage);
                var temporary = Path.Combine(stage, "payload.tmp");
                var result = await download.DownloadAsync(uri, temporary, input.MaxBytes, input.ExpectedSha256,
                    config.AllowHttp, (n, _) => { Interlocked.Exchange(ref bytes, n); return Task.CompletedTask; }, ct);
                var kind = await probe.ValidateAsync(config, temporary, result.Bytes, result.Extension, ct);
                receipt = new(result.Bytes, result.Sha256, result.Extension, kind);
                File.Move(temporary, Path.Combine(stage, "media" + receipt.Extension));
                await File.WriteAllTextAsync(Path.Combine(stage, "receipt.json"), JsonSerializer.Serialize(receipt), ct);
                // Recheck permission and lease immediately before immutable publication.
                await CheckLeaseAsync();
                if (!await auth.AuthorizeAsync(principal, owner, "imports.write", null, ct))
                    throw new MarbException(403, "import_revoked", "Import permission was revoked.");
                try { Directory.Move(stage, final); stage = null; }
                catch (IOException) when (Directory.Exists(final)) { /* verify winner below */ }
            }
            published = Directory.Exists(final);
            RejectLink(final);
            receipt = await VerifyAsync(final, input.MaxBytes, input.ExpectedSha256, ct);
            await CheckLeaseAsync();
            if (!await auth.AuthorizeAsync(principal, owner, "imports.write", null, ct))
                throw new MarbException(403, "import_revoked", "Import permission was revoked.");
            // Stable provider reference is private and idempotent in lane 01's catalog.
            await quota.CommitAsync(owner, input.ReservationId, receipt.Bytes, ct);
            await catalog.RegisterAsync(new AssetRegistration(owner, receipt.Kind, "marb-import",
                lease.Job.Id.ToString("N"), receipt.Bytes, "ready", receipt.Sha256), ct);
            if (!await queue.CompleteAsync(lease, new JobCompletion(LeaseOutcome.Succeeded), ct))
                log.LogWarning("Import {Job} published but completion lease was lost; reconciliation required.", lease.Job.Id);
        }
        catch (Exception e)
        {
            // Only safe type/code, never origin URL, upstream body, token or path.
            var code = e is MarbException m ? m.Code : e is OperationCanceledException ?
                "import_interrupted" : "import_io_failure";
            log.LogWarning("Import {Job}: {Code}; published={Published}.", lease.Job.Id, code, published);
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try
            {
                var current = await queue.GetAsync(owner, lease.Job.Id, cleanup.Token);
                var cancelled = current?.CancellationRequested == true;
                // Committed/published results are never automatically deleted: a crash
                // between catalog/quota/job commits requires reconciliation.
                var retry = !cancelled && (published || e is not MarbException || (e is MarbException me && me.Status >= 500));
                var outcome = cancelled ? LeaseOutcome.Cancelled : retry ? LeaseOutcome.Retry : LeaseOutcome.Failed;
                var completed = await queue.CompleteAsync(lease, new JobCompletion(outcome, code), cleanup.Token);
                if (completed && !published && input is not null)
                {
                    var after = await queue.GetAsync(owner, lease.Job.Id, cleanup.Token);
                    if (after?.State is JobState.Failed or JobState.Cancelled)
                        await quota.ReleaseAsync(owner, input.ReservationId, cleanup.Token);
                }
            }
            catch (Exception failure) { log.LogWarning("Import cleanup deferred ({Type}).", failure.GetType().Name); }
        }
        finally
        {
            await deadline.CancelAsync();
            try { await leaseMonitor; } catch (OperationCanceledException) { }
            if (stage is not null)
            {
                try { RejectLink(stage); Directory.Delete(stage, recursive: true); }
                catch (Exception e) { log.LogWarning("Import staging cleanup deferred ({Type}).", e.GetType().Name); }
            }
        }

        async Task CheckLeaseAsync()
        {
            ct.ThrowIfCancellationRequested();
            if (!await queue.RenewAsync(lease, LeaseDuration, input is null ? null :
                Math.Min(0.99, (double)Interlocked.Read(ref bytes) / input.MaxBytes), ct))
                throw new OperationCanceledException("Import lease lost.", ct);
        }
        async Task MonitorAsync()
        {
            try
            {
                using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
                while (await timer.WaitForNextTickAsync(ct))
                    await CheckLeaseAsync();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch { await deadline.CancelAsync(); }
        }
    }

    private static string CheckedDirectory(string root, params string[] components)
    {
        var full = Path.GetFullPath(root);
        // Root and parents must be operator-controlled; reject symlinks/reparse points.
        for (var parent = new DirectoryInfo(full); parent is not null; parent = parent.Parent)
            RejectLink(parent.FullName);
        foreach (var component in components)
        {
            full = Path.Combine(full, component);
            Directory.CreateDirectory(full);
            RejectLink(full);
        }
        return full;
    }
    private static void RejectLink(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new MarbException(403, "import_path_blocked", "Import storage cannot use a symbolic link.");
    }
    internal static async Task<(Receipt Receipt, string Path)> OpenOutputAsync(ImportOptions options,
        OwnerScope owner, Guid job, CancellationToken ct)
    {
        if (!options.Ready || owner.Kind != ScopeKind.PrivateUser || job == Guid.Empty)
            throw new MarbException(503, "imports_unavailable", "Import storage is unavailable.");
        var root = Path.GetFullPath(options.Root);
        for (var parent = new DirectoryInfo(root); parent is not null; parent = parent.Parent)
            RejectLink(parent.FullName);
        foreach (var component in new[] { owner.HouseholdId.ToString("N"), owner.ScopeId.ToString("N"), job.ToString("N") })
        {
            root = Path.Combine(root, component);
            if (!Directory.Exists(root)) throw new MarbException(404, "import_output_missing", "Import output is missing.");
            RejectLink(root);
        }
        // Re-hash before opening an immutable file. Operator-only directory must not
        // permit local untrusted writers or concurrent deletion; range requests reverify.
        var receipt = await VerifyAsync(root, options.MaxBytes, null, ct);
        return (receipt, Path.Combine(root, "media" + receipt.Extension));
    }
    private static async Task<Receipt> VerifyAsync(string directory, long limit, string? expected, CancellationToken ct)
    {
        var receiptPath = Path.Combine(directory, "receipt.json");
        RejectLink(receiptPath);
        if (new FileInfo(receiptPath).Length > 4096) throw new IOException("Invalid receipt size.");
        var receipt = JsonSerializer.Deserialize<Receipt>(await File.ReadAllTextAsync(receiptPath, ct))
            ?? throw new IOException("Missing receipt.");
        if (receipt.Extension is not (".mp4" or ".mkv" or ".flac" or ".mp3" or ".wav" or ".ogg") ||
            receipt.Kind is not ("video" or "audio") || receipt.Bytes < 1 || receipt.Bytes > limit ||
            receipt.Sha256.Length != 64 || !receipt.Sha256.All(Uri.IsHexDigit))
            throw new IOException("Invalid receipt.");
        var file = Path.Combine(directory, "media" + receipt.Extension);
        RejectLink(file);
        await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read,
            128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (stream.Length != receipt.Bytes) throw new IOException("Import size mismatch.");
        var hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct));
        if (hash != receipt.Sha256 || (expected is not null && hash != expected))
            throw new IOException("Import hash mismatch.");
        return receipt;
    }
}

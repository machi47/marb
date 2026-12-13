using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Marb.Contracts;
using Marb.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Marb.Modules.Imports;

public sealed class ImportOptions
{
    public bool Enabled { get; set; }
    public string Root { get; set; } = "";
    public bool AllowHttp { get; set; }
    // Operator supplies the pinned host-managed ffprobe binary; no PATH lookup.
    public string FfprobePath { get; set; } = "";
    public string FfprobeSha256 { get; set; } = "";
    public string BubblewrapPath { get; set; } = "";
    public string BubblewrapSha256 { get; set; } = "";
    public string PrlimitPath { get; set; } = "";
    public string PrlimitSha256 { get; set; } = "";
    public long MaxBytes { get; set; } = 8L * 1024 * 1024 * 1024;
    public int TimeoutMinutes { get; set; } = 30;
    public bool Ready => Enabled && Path.IsPathFullyQualified(Root) &&
        Directory.Exists(Root) && MaxBytes >= 16 && TimeoutMinutes is >= 1 and <= 60 &&
        ImportProbeSandbox.IsConfigured(this);
}
public sealed record ImportRequest(string Url, long MaxBytes, string Format, string Destination,
    string? ExpectedSha256, bool AuthorizedSource);
public sealed record ImportPayload(string Url, long MaxBytes, string? ExpectedSha256,
    Guid ReservationId, Guid UserId, Guid DeviceId, Guid SessionId);
public sealed class ImportModule : IMarbModule
{
    public const string JobType = "media.url_import";
    public string Id => "imports";
    public void RegisterServices(IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<ImportOptions>(configuration.GetSection("Marb:Imports"));
        services.AddSingleton<BoundedDownload>();
        services.AddSingleton<ImportProbe>();
        services.AddScoped<IImportReservationGuard, ImportReservationGuard>();
        services.AddHostedService<ImportReconciler>();
        services.AddScoped<IProviderHealth, ImportHealth>();
        services.AddHostedService<ImportWorker>();
    }

    public void MapEndpoints(RouteGroupBuilder routes)
    {
        var group = routes.MapGroup("/imports");
        group.MapGet("", ListAsync);
        group.MapPost("", SubmitAsync);
        group.MapGet("/{id:guid}", GetAsync);
        group.MapPost("/{id:guid}/cancel", CancelAsync);
        group.MapGet("/{id:guid}/result", ResultAsync);
        group.MapMethods("/{id:guid}/content", ["GET", "HEAD"], ContentAsync);
    }

    private static async Task<OwnerScope> ScopeAsync(HttpContext http, string operation)
    {
        var p = await http.RequestServices.GetRequiredService<ICurrentPrincipal>().GetAsync(http.RequestAborted);
        if (p is null || !p.IsValid) throw new MarbException(401, "unauthenticated", "A Marb session is required.");
        var scope = new OwnerScope(p.HouseholdId, ScopeKind.PrivateUser, p.UserId);
        await ModuleComposition.RequireScopeAsync(http, scope, operation);
        return scope;
    }
    private static async Task<IResult> SubmitAsync(HttpContext http, ImportRequest input,
        IOptions<ImportOptions> options, IQuotaReservations quota, IJobQueue jobs)
    {
        var ct = http.RequestAborted;
        var scope = await ScopeAsync(http, "imports.write");
        var p = (await http.RequestServices.GetRequiredService<ICurrentPrincipal>().GetAsync(ct))!;
        var config = options.Value;
        if (!config.Ready || !http.RequestServices.GetRequiredService<IImportReservationGuard>().IsConfigured ||
            http.RequestServices.GetService<IWorkloadPolicy>() is null)
            throw new MarbException(503, "imports_unavailable", "Import storage, quota or workload policy is not configured.");
        if (!input.AuthorizedSource || input.Format != "original" || input.Destination != "personal-media")
            throw new MarbException(400, "import_unsupported_request",
                "An authorized source, original format and personal-media destination are required.");
        if (input.MaxBytes < 16 || input.MaxBytes > config.MaxBytes ||
            (input.ExpectedSha256 is not null && (input.ExpectedSha256.Length != 64 || !input.ExpectedSha256.All(Uri.IsHexDigit))))
            throw new MarbException(400, "invalid_import", "Invalid byte limit or expected SHA-256.");
        var uri = PublicNetwork.Parse(input.Url, config.AllowHttp);
        var key = http.Request.Headers["Idempotency-Key"].ToString();
        if (key.Length is < 8 or > 128 || !key.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))
            throw new MarbException(400, "invalid_idempotency_key", "A valid Idempotency-Key is required.");
        var digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        var reservation = await quota.ReserveAsync(new ReservationRequest(scope, input.MaxBytes,
            StorageClass.Original, "import-" + digest, TimeSpan.FromHours(24)), ct);
        // Do not release here on an ambiguous enqueue error: a concurrent identical
        // request may already own the reservation. The quota lease expires/reconciles.
        var payload = new ImportPayload(uri.AbsoluteUri, input.MaxBytes, input.ExpectedSha256?.ToLowerInvariant(),
            reservation.Id, p.UserId, p.DeviceId, p.SessionId);
        var job = await jobs.EnqueueAsync(new JobRequest(JobType, scope, JsonSerializer.SerializeToElement(payload),
            digest, 3), ct);
        // Record the reservation-to-job association before acknowledging admission.
        // A worker can also establish this journal from its durable job payload.
        var intent = new ImportIntent(scope.HouseholdId, scope.ScopeId, job.Id, reservation.Id,
            input.MaxBytes, payload.ExpectedSha256);
        if (job.State == JobState.Queued)
        {
            // If a worker won the race and holds the lock, its durable journal is
            // already established. An ambiguous I/O failure is not acknowledged.
            try { await using var journal = await ImportState.OpenAsync(config.Root, intent, ct); }
            catch (IOException)
            {
                var path = Path.Combine(config.Root, ".marb-import-state", intent.Household.ToString("N"),
                    intent.User.ToString("N"), intent.Job.ToString("N"), "intent.json");
                if (await ImportState.ReadAsync(path, ct) != intent) throw;
            }
        }
        return Results.Accepted("/api/v1/imports/" + job.Id, job);
    }
    private static async Task<IResult> ListAsync(HttpContext http, IJobQueue jobs, string? cursor, int? limit)
    {
        var scope = await ScopeAsync(http, "imports.read");
        var size = limit ?? 50;
        if (size is < 1 or > 100)
            throw new MarbException(400, "invalid_limit", "Limit must be 1–100.");
        var page = await jobs.ListAsync(scope, cursor, size, http.RequestAborted);
        // The cursor advances over the caller's own durable queue; filtering does
        // not expose other job payloads. A sparse page can have a next cursor.
        return Results.Ok(new Page<Job>(page.Items.Where(j => j.Type == JobType).ToArray(), page.NextCursor));
    }
    private static async Task<IResult> GetAsync(HttpContext http, Guid id, IJobQueue jobs)
    {
        var scope = await ScopeAsync(http, "imports.read");
        var job = await jobs.GetAsync(scope, id, http.RequestAborted);
        return job?.Type == JobType ? Results.Ok(job) : Results.NotFound();
    }
    private static async Task<IResult> ResultAsync(HttpContext http, Guid id,
        IJobQueue jobs, IOptions<ImportOptions> options)
    {
        var scope = await ScopeAsync(http, "imports.read");
        var job = await jobs.GetAsync(scope, id, http.RequestAborted);
        if (job?.Type != JobType || job.State != JobState.Succeeded) return Results.NotFound();
        var output = await ImportWorker.OpenOutputAsync(options.Value, scope, id, http.RequestAborted);
        return Results.Ok(new { bytes = output.Receipt.Bytes, sha256 = output.Receipt.Sha256,
            kind = output.Receipt.Kind, etag = "\"" + output.Receipt.Sha256 + "\"", fileName = "media" + output.Receipt.Extension,
            downloadUrl = "/api/v1/imports/" + id.ToString("D") + "/content" });
    }
    private static async Task<IResult> ContentAsync(HttpContext http, Guid id,
        IJobQueue jobs, IOptions<ImportOptions> options)
    {
        var scope = await ScopeAsync(http, "imports.read");
        var job = await jobs.GetAsync(scope, id, http.RequestAborted);
        if (job?.Type != JobType || job.State != JobState.Succeeded) return Results.NotFound();
        var output = await ImportWorker.OpenOutputAsync(options.Value, scope, id, http.RequestAborted);
        http.Response.Headers.CacheControl = "private, no-store";
        http.Response.Headers["X-Content-Type-Options"] = "nosniff";
        return Results.File(output.Path, "application/octet-stream",
            "media" + output.Receipt.Extension, enableRangeProcessing: true,
            entityTag: new Microsoft.Net.Http.Headers.EntityTagHeaderValue("\"" + output.Receipt.Sha256 + "\""));
    }
    private static async Task<IResult> CancelAsync(HttpContext http, Guid id, IJobQueue jobs)
    {
        var scope = await ScopeAsync(http, "imports.write");
        var job = await jobs.GetAsync(scope, id, http.RequestAborted);
        if (job?.Type != JobType) return Results.NotFound();
        return Results.Ok(await jobs.CancelAsync(scope, id, http.RequestAborted));
    }
}
internal sealed class ImportHealth(IOptions<ImportOptions> options, IImportReservationGuard guard,
    IServiceProvider services) : IProviderHealth
{
    public string CapabilityId => "imports";
    public ValueTask<Capability> CheckAsync(CancellationToken ct) =>
        ValueTask.FromResult(new Capability(CapabilityId,
            options.Value.Ready && guard.IsConfigured && services.GetService<IWorkloadPolicy>() is not null
                ? CapabilityState.Degraded : CapabilityState.Unavailable,
            options.Value.Ready && guard.IsConfigured && services.GetService<IWorkloadPolicy>() is not null
                ? "original_media_only_pending_integrated_qualification" : "import_storage_quota_or_policy_unavailable", "0.1"));
}

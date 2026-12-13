using Marb.Contracts;
using Marb.Core;
using Marb.Workers.Media;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Marb.Modules.Compression;

public sealed record CompressionModeCapability(CompressionMode Mode, CapabilityState State, string? Reason);
public sealed record CompressionCapabilities(IReadOnlyList<CompressionModeCapability> Modes,
    IReadOnlyList<EncoderCapability> Encoders, long MaxInputBytes, long MaxOutputBytes,
    int MaxVideoSeconds, bool OriginalReplacementSupported, bool OriginalsRetained,
    IReadOnlyList<SourceFormat> PixelLosslessFormats, IReadOnlyList<SourceFormat> VideoFormats,
    bool SeekableMp4Available);

public sealed class CompressionModule : IMarbModule
{
    public string Id => "compression";

    public void RegisterServices(IServiceCollection services, IConfiguration configuration)
    {
        var limits = configuration.GetSection("Compression:Limits").Get<ProcessingLimits>() ?? new();
        limits.Validate();
        services.TryAddSingleton(limits);
        services.TryAddSingleton(configuration.GetSection("Compression:Storage").Get<CompressionStorageOptions>() ?? new());
        services.TryAddSingleton(configuration.GetSection("Compression:Native").Get<NativeToolchain>() ?? new());
        services.TryAddSingleton<CompressionCapabilitySnapshot>();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(CompressionPublicationJournal.Migration());
        services.AddSingleton(CompressionPublicationJournal.ManagedWriterMigration());
        if(configuration.GetSection("Compression:Storage").Get<CompressionStorageOptions>()?.ManagedArchiveOnly==true)
            services.TryAddScoped<ICompressionWorkspaceFence,ManagedArchiveWorkspaceFence>();
#if MARB_RUNTIME_PRIVILEGE_PARTICIPANT
        services.AddSingleton(new Marb.Persistence.RuntimePrivilegeParticipant("compression",
            CompressionDatabasePrivileges.GrantAsync,CompressionDatabasePrivileges.VerifyRuntimeAsync));
#endif
        services.TryAddSingleton<CompressionPublicationJournal>(sp =>
            new CompressionPublicationJournal(sp.GetRequiredService<Npgsql.NpgsqlDataSource>()));
        // Factory avoids ValidateOnBuild eagerly resolving optional peer adapters.
        services.TryAddScoped<DurableCompressionCoordinator>(sp =>
            ActivatorUtilities.CreateInstance<DurableCompressionCoordinator>(sp));
        services.TryAddScoped<PostgresCompressionPublisher>(sp =>
            ActivatorUtilities.CreateInstance<PostgresCompressionPublisher>(sp));
        // No default native runner. Host supplies isolated INativeProcessRunner and
        // optionally ISeekableNativeProcessRunner on the same service instance.
        services.AddHostedService<CompressionWorker>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IProviderHealth, CompressionHealth>());
    }

    public void MapEndpoints(RouteGroupBuilder routes)
    {
        var group = routes.MapGroup("/compression");
        group.MapGet("/capabilities", (HttpContext http) => Results.Ok(ReadCapabilities(http.RequestServices)));
        group.MapPost("/jobs", AdmitAsync);
        group.MapGet("/jobs/{jobId:guid}/result", ResultAsync);
        group.MapGet("/jobs/{jobId:guid}/artifact", DownloadAsync);
        // Shared /api/v1/jobs handles scoped status and cancellation, not a rival job API.
    }

    internal static NativeCodec? CreateCodec(IServiceProvider sp)
    {
        if(sp.GetRequiredService<CompressionStorageOptions>().ManagedArchiveOnly)return null;
        var runner = sp.GetService<INativeProcessRunner>();
        var pins = sp.GetRequiredService<NativeToolchain>();
        var limits = sp.GetRequiredService<ProcessingLimits>();
        return runner is null || pins.Ffmpeg is null || pins.Ffprobe is null
            ? null : new NativeCodec(new(runner, pins, limits), limits);
    }

    // The built-in coordinator is activated only when both approved cross-owner
    // publication and host quiescence adapters are present. No unsafe fallback.
    internal static ICompressionCoordinator? ResolveCoordinator(IServiceProvider sp)
    {
        var external = sp.GetService<ICompressionCoordinator>();
        if (external is not null) return external;
        if (ResolvePublisher(sp) is null ||
            sp.GetService<ICompressionWorkspaceFence>() is null ||
            sp.GetService<Npgsql.NpgsqlDataSource>() is null ||
            sp.GetService<IJobQueue>() is null || sp.GetService<IQuotaReservations>() is null ||
            sp.GetService<IAssetCatalog>() is null || sp.GetService<IResourceAuthorizer>() is null)
            return null;
        // Pass the actual selected publisher, avoiding a null fallback or requiring
        // an unregistered ICompressionPublicationTransaction interface.
        return ActivatorUtilities.CreateInstance<DurableCompressionCoordinator>(sp, ResolvePublisher(sp)!);
    }

    internal static ICompressionPublicationTransaction? ResolvePublisher(IServiceProvider sp)
    {
        var external = sp.GetService<ICompressionPublicationTransaction>();
        if (external is not null) return external;
        return sp.GetService<ICompressionPublicationSecurity>() is null ||
               sp.GetService<Npgsql.NpgsqlDataSource>() is null ||
               sp.GetService<IAssetCatalog>() is null || sp.GetService<IJobQueue>() is null
            ? null : sp.GetRequiredService<PostgresCompressionPublisher>();
    }

    // Source providers are optional; no default path-based reader is registered.
    // Composition may register a full ICompressionSource or individual owned readers.
    internal static ICompressionSource? ResolveSource(IServiceProvider sp)
    {
        var source = sp.GetService<ICompressionSource>();
        if (source is not null) return source;
        var readers = sp.GetServices<ICompressionProviderSource>().ToArray();
        var catalog = sp.GetService<IAssetCatalog>();
        var resolver = sp.GetService<IProviderAssetResolver>();
        var authorizer = sp.GetService<IResourceAuthorizer>();
        return readers.Length == 0 || catalog is null || resolver is null || authorizer is null
            ? null : new CatalogCompressionSource(catalog, resolver, authorizer, readers);
    }

    public static CompressionCapabilities ReadCapabilities(IServiceProvider sp)
    {
        var limits = sp.GetRequiredService<ProcessingLimits>();
        var storage = sp.GetRequiredService<CompressionStorageOptions>();
        bool catalog = sp.GetService<IAssetCatalog>() is not null;
        bool integration = catalog && ResolveCoordinator(sp) is not null &&
            ResolveSource(sp) is not null && sp.GetService<IJobQueue>() is not null &&
            sp.GetService<IQuotaReservations>() is not null && sp.GetService<IWorkloadPolicy>() is not null &&
            sp.GetService<ICompressionWorkloadSignal>() is not null && !string.IsNullOrWhiteSpace(storage.RootPath) &&
            Directory.Exists(storage.RootPath);
        var native = storage.ManagedArchiveOnly ? null : sp.GetRequiredService<CompressionCapabilitySnapshot>().Current;
        bool video = native?.Encoders.Any(e => e.Available && e.Backend == "software") == true;
        var modes = Enum.GetValues<CompressionMode>().Select(mode =>
        {
            bool supported = mode switch
            {
                CompressionMode.PreserveOriginal => catalog,
                CompressionMode.ReversibleArchive => integration,
                CompressionMode.PixelLossless => integration && native?.PixelLosslessAvailable == true,
                _ => integration && video
            };
            return new CompressionModeCapability(mode,
                supported ? CapabilityState.Available : CapabilityState.Unavailable,
                supported ? null : mode == CompressionMode.PreserveOriginal ? "catalog_unavailable" :
                    !integration ? "provider_or_quota_coordination_unavailable" : "native_smoke_unavailable");
        }).ToArray();
        return new(modes, native?.Encoders ?? [], limits.MaxInputBytes, limits.MaxOutputBytes,
            limits.MaxVideoSeconds, false, true, [SourceFormat.Ppm, SourceFormat.Png], [SourceFormat.Mp4],
            native?.SeekableOutputAvailable == true);
    }

    private static async Task<IResult> AdmitAsync(HttpContext http, CompressionRequest request)
    {
        if (request.Scope is null || request.Policy is null || request.AssetId == Guid.Empty)
            throw new MarbException(400, "invalid_compression_request", "A scoped asset and policy are required.");
        var principal = await ModuleComposition.RequireScopeAsync(http, request.Scope,
            CompressionOperations.Create, request.AssetId);
        var sp = http.RequestServices;
        var limits = sp.GetRequiredService<ProcessingLimits>();
        try { request.Policy.Validate(limits); }
        catch (CompressionFailure e) { throw new MarbException(400, e.Code, "Invalid or unsupported compression policy."); }
        var catalog = sp.GetService<IAssetCatalog>() ??
            throw new MarbException(503, "catalog_unavailable", "Asset catalog is not available.");
        var asset = await catalog.GetAsync(request.Scope, request.AssetId, http.RequestAborted);
        if (asset is null || asset.OwnerScope != request.Scope)
            throw new MarbException(404, "asset_not_found", "Asset not found.");
        if (request.Policy.Mode == CompressionMode.PreserveOriginal)
            return Results.Ok(new CompressionAdmission(asset.Id, true, null));
        var capability = ReadCapabilities(sp).Modes.Single(c => c.Mode == request.Policy.Mode);
        if (capability.State != CapabilityState.Available)
            throw new MarbException(503, "compression_unavailable", "Compression is not qualified for this server.");
        if (asset.LogicalSizeBytes <= 0 || asset.LogicalSizeBytes > limits.MaxInputBytes ||
            !BoundedIo.IsSha256(asset.ContentHash) || asset.Version < 1)
            throw new MarbException(409, "source_not_verified", "The original must have a verified size, version and checksum.");
        if (!http.Request.Headers.TryGetValue("Idempotency-Key", out var values) || values.Count != 1 ||
            values[0] is not string key || key.Length is < 8 or > 128 ||
            key.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.')))
            throw new MarbException(400, "invalid_idempotency_key", "A valid Idempotency-Key is required.");
        var payload = new CompressionJobPayload(asset.Id, asset.Version, asset.LogicalSizeBytes,
            asset.ContentHash!, principal.UserId, principal.DeviceId, principal.SessionId, request.Policy);
        long temporary = checked(asset.LogicalSizeBytes + request.Policy.MaxOutputBytes + CompressionArtifactStore.MetadataBudget);
        var coordinator = ResolveCoordinator(sp) ?? throw new MarbException(503, "compression_unavailable", "Compression is unavailable.");
        var job = await coordinator.AdmitAsync(principal, request.Scope, payload, key, temporary,
            request.Policy.MaxOutputBytes + CompressionArtifactStore.MetadataBudget, http.RequestAborted);
        if (job.Id == Guid.Empty || job.OwnerScope != request.Scope || job.Type != CompressionOperations.JobType)
            throw new MarbException(503, "compression_admission_invalid", "Compression admission could not be verified.");
        return Results.Json(new CompressionAdmission(asset.Id, true, job), statusCode: 202);
    }

    private static async Task<IResult> ResultAsync(HttpContext http, Guid jobId,
        Guid householdId, ScopeKind kind, Guid scopeId)
    {
        var scope = new OwnerScope(householdId, kind, scopeId);
        await ModuleComposition.RequireScopeAsync(http, scope, "jobs.read", jobId);
        var sp = http.RequestServices;
        var coordinator = ResolveCoordinator(sp) ??
            throw new MarbException(503, "compression_unavailable", "Compression is unavailable.");
        var queue = sp.GetService<IJobQueue>() ??
            throw new MarbException(503, "jobs_unavailable", "Jobs are unavailable.");
        var job = await queue.GetAsync(scope, jobId, http.RequestAborted);
        if (job is null || job.Type != CompressionOperations.JobType || job.OwnerScope != scope)
            throw new MarbException(404, "job_not_found", "Compression job not found.");
        var result = await coordinator.GetCommittedAsync(scope, jobId, http.RequestAborted);
        // Never expose a committed derivative while the core queue reports a nonterminal
        // or cancelled job. Such disagreement is a reconciliation fault, not success.
        if (result is null || job.State != JobState.Succeeded)
        {
            if (result is not null || job.State == JobState.Succeeded)
                throw new MarbException(503, "compression_reconciliation_required", "Compression result is being reconciled.");
            return Results.Ok(new { job, result = (CompressionResult?)null });
        }
        ValidateResult(result, jobId);
        // A job reference alone does not grant access to a source/derivative.
        await ModuleComposition.RequireScopeAsync(http, scope, CompressionOperations.Read, result.OriginalAssetId);
        await ModuleComposition.RequireScopeAsync(http, scope, CompressionOperations.Read, result.DerivativeAssetId);
        http.Response.Headers["Cache-Control"] = "private, no-store";
        return Results.Ok(new { job, result });
    }

    private static async Task<IResult> DownloadAsync(HttpContext http, Guid jobId,
        Guid householdId, ScopeKind kind, Guid scopeId)
    {
        var scope = new OwnerScope(householdId, kind, scopeId);
        await ModuleComposition.RequireScopeAsync(http, scope, "jobs.read", jobId);
        var sp = http.RequestServices;
        var queue = sp.GetService<IJobQueue>() ??
            throw new MarbException(503, "jobs_unavailable", "Jobs are unavailable.");
        var coordinator = ResolveCoordinator(sp) ??
            throw new MarbException(503, "compression_unavailable", "Compression is unavailable.");
        var job = await queue.GetAsync(scope, jobId, http.RequestAborted);
        if (job is null || job.OwnerScope != scope || job.Type != CompressionOperations.JobType)
            throw new MarbException(404, "job_not_found", "Compression job not found.");
        if (job.State != JobState.Succeeded)
            throw new MarbException(409, "compression_not_ready", "Compression result is not ready.");
        var result = await coordinator.GetCommittedAsync(scope, jobId, http.RequestAborted) ??
            throw new MarbException(503, "compression_reconciliation_required", "Compression result is being reconciled.");
        ValidateResult(result, jobId);
        await ModuleComposition.RequireScopeAsync(http, scope, CompressionOperations.Read, result.OriginalAssetId);
        await ModuleComposition.RequireScopeAsync(http, scope, CompressionOperations.Read, result.DerivativeAssetId);
        var catalog = sp.GetService<IAssetCatalog>() ??
            throw new MarbException(503, "catalog_unavailable", "Asset catalog is unavailable.");
        var resolver = sp.GetService<IProviderAssetResolver>() ??
            throw new MarbException(503, "compression_unavailable", "Compression storage is unavailable.");
        var asset = await catalog.GetAsync(scope, result.DerivativeAssetId, http.RequestAborted);
        if (asset is null || asset.OwnerScope != scope || asset.Provider != CompressionOperations.Provider ||
            asset.State != "ready" || asset.LogicalSizeBytes != result.Receipt.OutputBytes ||
            asset.ContentHash is null || !BoundedIo.SameHash(asset.ContentHash, result.Receipt.OutputSha256))
            throw new MarbException(503, "compression_reconciliation_required", "Compression result is being reconciled.");
        var reference = await resolver.ResolveAsync(scope, asset.Id, CompressionOperations.Provider, http.RequestAborted);
        if (reference is null)
            throw new MarbException(503, "compression_reconciliation_required", "Compression result is being reconciled.");
        Stream? stream = null;
        try
        {
            var store = new CompressionArtifactStore(sp.GetRequiredService<CompressionStorageOptions>());
            stream = await store.OpenCommittedAsync(reference, scope, jobId, result.Receipt.OutputSha256,
                result.Receipt.OutputBytes, http.RequestAborted, result.OriginalAssetId);
            http.Response.Headers["Cache-Control"] = "private, no-store";
            http.Response.Headers["X-Content-Type-Options"] = "nosniff";
            // ASP.NET owns and disposes the returned stream. Range reads use the verified
            // immutable file; no provider paths, executable arguments or original mutation.
            return Results.File(stream, "application/octet-stream",
                fileDownloadName: CompressionArtifactStore.FileName(result.Receipt.Mode),
                lastModified: result.Receipt.OriginalModifiedUtc,
                entityTag: new Microsoft.Net.Http.Headers.EntityTagHeaderValue(
                    "\"" + result.Receipt.OutputSha256.ToLowerInvariant() + "\""),
                enableRangeProcessing: true);
        }
        catch (Exception e) when (e is CompressionFailure or IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            if (stream is not null) await stream.DisposeAsync();
            throw new MarbException(503, "artifact_unavailable", "The verified derivative could not be opened.");
        }
        catch
        {
            if (stream is not null) await stream.DisposeAsync();
            throw;
        }
    }

    private static void ValidateResult(CompressionResult result, Guid jobId)
    {
        if (result.JobId != jobId || result.OriginalAssetId == Guid.Empty || result.DerivativeAssetId == Guid.Empty ||
            result.OriginalAssetId == result.DerivativeAssetId || !result.OriginalRetained ||
            result.Receipt is null || result.Receipt.Mode == CompressionMode.PreserveOriginal ||
            !Enum.IsDefined(result.Receipt.Mode) || result.Receipt.InputBytes <= 0 || result.Receipt.OutputBytes <= 0 ||
            !BoundedIo.IsSha256(result.Receipt.InputSha256) || !BoundedIo.IsSha256(result.Receipt.OutputSha256) ||
            (result.Receipt.Mode == CompressionMode.ReversibleArchive &&
             (!result.Receipt.ExactByteRestorationVerified || result.Receipt.OutputBytes >= result.Receipt.InputBytes)) ||
            (result.Receipt.Mode == CompressionMode.PixelLossless && !result.Receipt.ExactPixelsVerified))
            throw new MarbException(503, "compression_reconciliation_required", "Compression result is being reconciled.");
    }
}

public sealed class CompressionHealth(IServiceProvider services) : IProviderHealth
{
    public string CapabilityId => "compression";
    public ValueTask<Capability> CheckAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var caps = CompressionModule.ReadCapabilities(services);
        bool archive = caps.Modes.Any(m => m.Mode == CompressionMode.ReversibleArchive && m.State == CapabilityState.Available);
        bool native = caps.Modes.Any(m => m.Mode == CompressionMode.VideoQuality && m.State == CapabilityState.Available);
        return ValueTask.FromResult(new Capability(CapabilityId,
            archive && native ? CapabilityState.Available : archive ? CapabilityState.Degraded : CapabilityState.Unavailable,
            archive && native ? null : archive ? "native_smoke_unavailable" : "provider_or_quota_coordination_unavailable", "0.1"));
    }
}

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
        // Shared /api/v1/jobs handles scoped status and cancellation, not a rival job API.
    }

    internal static NativeCodec? CreateCodec(IServiceProvider sp)
    {
        var runner = sp.GetService<INativeProcessRunner>();
        var pins = sp.GetRequiredService<NativeToolchain>();
        var limits = sp.GetRequiredService<ProcessingLimits>();
        return runner is null || pins.Ffmpeg is null || pins.Ffprobe is null
            ? null : new NativeCodec(new(runner, pins, limits), limits);
    }

    public static CompressionCapabilities ReadCapabilities(IServiceProvider sp)
    {
        var limits = sp.GetRequiredService<ProcessingLimits>();
        var storage = sp.GetRequiredService<CompressionStorageOptions>();
        bool catalog = sp.GetService<IAssetCatalog>() is not null;
        bool integration = catalog && sp.GetService<ICompressionCoordinator>() is not null &&
            sp.GetService<ICompressionSource>() is not null && sp.GetService<IJobQueue>() is not null &&
            sp.GetService<IQuotaReservations>() is not null && sp.GetService<IWorkloadPolicy>() is not null &&
            sp.GetService<ICompressionWorkloadSignal>() is not null && !string.IsNullOrWhiteSpace(storage.RootPath) &&
            Directory.Exists(storage.RootPath);
        var native = sp.GetRequiredService<CompressionCapabilitySnapshot>().Current;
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
            limits.MaxVideoSeconds, false, true, [SourceFormat.Ppm], [SourceFormat.Mp4],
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
        var coordinator = sp.GetRequiredService<ICompressionCoordinator>();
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
        await ModuleComposition.RequireScopeAsync(http, scope, CompressionOperations.Read, jobId);
        var sp = http.RequestServices;
        var coordinator = sp.GetService<ICompressionCoordinator>() ??
            throw new MarbException(503, "compression_unavailable", "Compression is unavailable.");
        var queue = sp.GetService<IJobQueue>() ??
            throw new MarbException(503, "jobs_unavailable", "Jobs are unavailable.");
        var job = await queue.GetAsync(scope, jobId, http.RequestAborted);
        if (job is null || job.Type != CompressionOperations.JobType || job.OwnerScope != scope)
            throw new MarbException(404, "job_not_found", "Compression job not found.");
        var result = await coordinator.GetCommittedAsync(scope, jobId, http.RequestAborted);
        if (result is null) return Results.Json(new { job, result = (CompressionResult?)null },
            statusCode: job.State == JobState.Succeeded ? 503 : 200);
        // A job reference alone does not grant access to a source/derivative.
        await ModuleComposition.RequireScopeAsync(http, scope, CompressionOperations.Read, result.OriginalAssetId);
        await ModuleComposition.RequireScopeAsync(http, scope, CompressionOperations.Read, result.DerivativeAssetId);
        return Results.Ok(new { job, result });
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

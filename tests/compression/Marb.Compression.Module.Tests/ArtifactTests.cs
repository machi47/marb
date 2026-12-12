using System.Security.Cryptography;
using System.Text.Json;
using Marb.Contracts;
using Marb.Modules.Compression;
using Marb.Workers.Media;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Marb.Compression.Module.Tests;

public sealed class ArtifactTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("marb-artifact-test-").FullName;
    private readonly OwnerScope owner = new(Guid.NewGuid(), ScopeKind.PrivateUser, Guid.NewGuid());
    private CancellationToken Ct => TestContext.Current.CancellationToken;

    private (JobLease, AttemptBudget) Lease()
    {
        var now = DateTimeOffset.UtcNow;
        var job = new Job(Guid.NewGuid(), CompressionOperations.JobType, owner, JobState.Running, 1,
            null, now, now, null, false);
        var lease = new JobLease(job, Guid.NewGuid(), 1, now.AddMinutes(2), JsonSerializer.SerializeToElement(new { }));
        var budget = new AttemptBudget(Guid.NewGuid(),
            new(Guid.NewGuid(), owner, 1_000_000, StorageClass.Temporary, now.AddHours(1), ReservationState.Pending, "temp"),
            new(Guid.NewGuid(), owner, 500_000, StorageClass.Derivative, now.AddHours(1), ReservationState.Pending, "derived"));
        return (lease, budget);
    }

    [Fact]
    public async Task SealIsAtomicAndRecoveryKeepsCommittedPayloadOnly()
    {
        var store = new CompressionArtifactStore(new(root));
        var (lease, budget) = Lease();
        var attempt = await store.BeginAsync(lease, budget, Ct);
        byte[] bytes = new byte[64_000];
        var original = new OriginalInfo(bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
            SourceFormat.Other, DateTimeOffset.UtcNow);
        await using var source = new MemoryStream(bytes);
        var artifact = await new CompressionEngine(new()).PrepareAsync(source, original,
            new(CompressionMode.ReversibleArchive, bytes.Length), attempt.Workspace, Ct);
        var originalId = Guid.NewGuid();
        Assert.Empty(Directory.EnumerateDirectories(Path.Combine(root, "objects")));
        var sealedArtifact = await store.SealAsync(attempt, artifact, originalId, Ct);
        Assert.False(Directory.Exists(attempt.Workspace));
        Assert.Single(Directory.EnumerateDirectories(Path.Combine(root, "objects")));
        var intents = store.PendingIntents(0, 32, out _);
        Assert.Single(intents);
        Assert.True(intents[0].Sealed);
        await using (var payload = await store.OpenCommittedAsync(sealedArtifact.Reference, owner, lease.Job.Id,
            artifact.Receipt.OutputSha256, artifact.Receipt.OutputBytes, Ct))
        {
            Assert.Equal(artifact.Receipt.OutputBytes, payload.Length);
        }
        var otherScope = owner with { ScopeId = Guid.NewGuid() };
        await Assert.ThrowsAsync<CompressionFailure>(() => store.OpenCommittedAsync(sealedArtifact.Reference, otherScope,
            lease.Job.Id, artifact.Receipt.OutputSha256, artifact.Receipt.OutputBytes, Ct));
        store.DeleteTemporary(sealedArtifact.Intent, committed: true);
        store.RemoveIntent(sealedArtifact.Intent);
        Assert.Empty(store.PendingIntents(0, 32, out _));
        Assert.Single(Directory.EnumerateDirectories(Path.Combine(root, "objects")));
    }

    [Fact]
    public async Task InterruptedAttemptNeverPublishesPartialAndCanBeCleaned()
    {
        var store = new CompressionArtifactStore(new(root));
        var (lease, budget) = Lease();
        var attempt = await store.BeginAsync(lease, budget, Ct);
        await File.WriteAllBytesAsync(Path.Combine(attempt.Workspace, "derivative.br"), [1, 2, 3], Ct);
        Assert.Empty(Directory.EnumerateDirectories(Path.Combine(root, "objects")));
        var recovered = Assert.Single(store.PendingIntents(0, 32, out _));
        Assert.False(recovered.Sealed);
        // Test simulates the authoritative coordinator's Abandoned decision.
        store.DeleteTemporary(recovered, committed: false);
        Assert.False(Directory.Exists(attempt.Workspace));
        Assert.Single(store.PendingIntents(0, 32, out _)); // retain until quota release acknowledged
        store.RemoveIntent(recovered);
        Assert.Empty(store.PendingIntents(0, 32, out _));
        Assert.Empty(Directory.EnumerateDirectories(Path.Combine(root, "objects")));
    }

    [Fact]
    public void MissingRealAdaptersFailClosed()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        new CompressionModule().RegisterServices(services, new ConfigurationBuilder().Build());
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var caps = CompressionModule.ReadCapabilities(scope.ServiceProvider);
        Assert.False(caps.OriginalReplacementSupported);
        Assert.True(caps.OriginalsRetained);
        Assert.All(caps.Modes, c => Assert.Equal(CapabilityState.Unavailable, c.State));
        Assert.Empty(caps.Encoders);
    }

    public void Dispose() => Directory.Delete(root, recursive: true);
}

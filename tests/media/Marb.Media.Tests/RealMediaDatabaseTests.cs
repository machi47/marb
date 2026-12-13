using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Marb.Contracts;
using Marb.Modules.Authorization;
using Marb.Modules.Imports;
using Marb.Modules.Media;
using Marb.Modules.Quotas;
using Marb.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace Marb.Media.Tests;

public sealed class RealMediaDatabaseTests
{
    public static bool DisposableDatabaseRequested => MediaDatabaseFixture.Requested;
    [Fact(Skip="Requires opted-in disposable Linux PostgreSQL", SkipUnless=nameof(DisposableDatabaseRequested))]
    public async Task RealIdentityQuotaImportRecoveryAndTlsContent()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(9));
        var ct = deadline.Token;
        await using var fixture = await MediaDatabaseFixture.StartAsync(ct);
        await using var scope = fixture.App.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        using var a = fixture.ClientA();
        using var b = fixture.ClientB();
        using var anonymous = fixture.Anonymous();
        using (var denied = await anonymous.GetAsync("/api/v1/imports",ct))
            Assert.Equal(HttpStatusCode.Unauthorized,denied.StatusCode);
        using (var unavailable = await a.GetAsync("/api/v1/media/libraries",ct))
            Assert.Equal(HttpStatusCode.ServiceUnavailable,unavailable.StatusCode);
        var bindings = services.GetRequiredService<ProviderCredentialStore>();
        var credentials = services.GetRequiredService<IMediaCredentialResolver>();
        var provider = Guid.NewGuid();
        var secret = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        await bindings.StoreAsync(fixture.A,fixture.AScope,"jellyfin",provider.ToString("N"),secret,ct);
        Assert.True(credentials.IsConfigured);
        var resolved = await credentials.ResolveAsync(fixture.A,ct);
        Assert.True(resolved.Secret == secret && Guid.Parse(resolved.AccountReference) == provider);
        await Assert.ThrowsAsync<MarbException>(() => credentials.ResolveAsync(fixture.B,ct));
        await bindings.RevokeAsync(fixture.A,fixture.AScope,"jellyfin",ct);
        await Assert.ThrowsAsync<MarbException>(() => credentials.ResolveAsync(fixture.A,ct));

        var ledger = services.GetRequiredService<QuotaLedger>();
        var quota = services.GetRequiredService<IQuotaReservations>();
        var guard = services.GetRequiredService<IImportReservationGuard>();
        var protector = services.GetRequiredService<IImportSourceProtector>();
        var queue = services.GetRequiredService<IJobQueue>();
        var lookup = services.GetRequiredService<IJobRequestLookup>();
        var catalog = services.GetRequiredService<IAssetCatalog>();
        Assert.IsType<PostgresJobQueue>(queue);
        Assert.Same(queue,lookup);
        Assert.Same(ledger,quota);
        Assert.True(guard.IsConfigured && protector.IsConfigured);
        await ledger.SetLimitAsync(fixture.A,fixture.AScope,1024*1024,ct);
        // Fixture owns all bytes in this fresh scope and there are no other providers.
        await ledger.ReconcileAsync(fixture.AScope,new(0,0,0,DateTimeOffset.UtcNow,true),ct);
        Assert.True((await quota.GetUsageAsync(fixture.AScope,ct)).EnforcementAvailable);

        var url = new Uri("https://example.com/synthetic.wav?authorization=fixture-secret");
        var digest = ImportAdmission.Digest("actual-db-admission-" + Guid.NewGuid().ToString("N"));
        var lost = new LostReplyQueue(queue);
        await Assert.ThrowsAsync<IOException>(() => ImportAdmission.SubmitAsync(fixture.ImportRoot, fixture.AScope,
            fixture.A,digest,url,4096,null,protector,quota,guard,lost,lookup,ct));
        var recordFile = Assert.Single(ImportAdmission.Enumerate(fixture.ImportRoot));
        var record = await ImportAdmission.ReadAsync(recordFile,ct);
        Assert.Null(record.Job);
        Assert.DoesNotContain("fixture-secret",await File.ReadAllTextAsync(recordFile,ct));
        var recovered = await ImportAdmission.RecoverJobAsync(fixture.ImportRoot,record,lookup,ct);
        Assert.NotNull(recovered);
        Assert.Equal(4096L,(await quota.GetUsageAsync(fixture.AScope,ct)).ReservedBytes);
        var page = await a.GetFromJsonAsync<Page<Job>>("/api/v1/imports",ct);
        Assert.NotNull(page);
        Assert.Equal(recovered.Id,Assert.Single(page.Items).Id);
        var other = await b.GetFromJsonAsync<Page<Job>>("/api/v1/imports",ct);
        Assert.Empty(other!.Items);
        using(var denied = await b.GetAsync("/api/v1/imports/"+recovered.Id,ct))
            Assert.Equal(HttpStatusCode.NotFound,denied.StatusCode);
        var lease = await queue.TryLeaseAsync(Guid.NewGuid(),[ImportModule.JobType],TimeSpan.FromSeconds(90),ct);
        Assert.NotNull(lease);
        Assert.Equal(recovered.Id,lease.Job.Id);
        Assert.DoesNotContain("fixture-secret",lease.Payload.GetRawText());
        var payload = lease.Payload.Deserialize<ImportPayload>()!;
        Assert.True(protector.Unprotect(fixture.AScope,digest,payload.ProtectedUrl)==url.AbsoluteUri);
        await Assert.ThrowsAsync<MarbException>(() => Task.Run(() =>
            protector.Unprotect(fixture.BScope,digest,payload.ProtectedUrl),ct));
        var intent = await ImportState.ReadAsync(Assert.Single(ImportState.EnumerateIntents(fixture.ImportRoot)),ct);
        // Exercise the production restart/publication path from a known sealed
        // synthetic fixture. This is not a network download or FFprobe execution.
        var bytes = SyntheticWave();
        var receipt = new ImportWorker.Receipt(bytes.Length,Convert.ToHexStringLower(SHA256.HashData(bytes)),".wav","audio");
        await using(var state = await ImportState.OpenAsync(fixture.ImportRoot,intent,ct))
        {
            var stage = state.PrepareStage();
            await File.WriteAllBytesAsync(Path.Combine(stage,"media.wav"),bytes,ct);
            await File.WriteAllTextAsync(Path.Combine(stage,"receipt.json"),JsonSerializer.Serialize(receipt),ct);
            state.Seal();
        }
        var worker = new ImportWorker(fixture.App.Services.GetRequiredService<IServiceScopeFactory>(),
            services.GetRequiredService<IOptions<ImportOptions>>(),services.GetRequiredService<BoundedDownload>(),
            services.GetRequiredService<ImportProbe>(),services.GetRequiredService<ILogger<ImportWorker>>());
        await worker.ProcessAsync(services,queue,lease,ct);
        var done = await queue.GetAsync(fixture.AScope,recovered.Id,ct);
        Assert.Equal(JobState.Succeeded,done!.State);
        Assert.Equal(bytes.LongLength,(await quota.GetUsageAsync(fixture.AScope,ct)).OriginalBytes);
        Assert.Equal(0L,(await quota.GetUsageAsync(fixture.AScope,ct)).ReservedBytes);
        services.GetRequiredService<IOptions<ImportOptions>>().Value.Enabled = true;
        var route = "/api/v1/imports/"+done.Id;
        using(var result = await a.GetAsync(route+"/result",ct))
        {
            Assert.Equal(HttpStatusCode.OK,result.StatusCode);
            using var json = JsonDocument.Parse(await result.Content.ReadAsStringAsync(ct));
            Assert.Equal(receipt.Sha256,json.RootElement.GetProperty("sha256").GetString());
            Assert.Equal("\""+receipt.Sha256+"\"",json.RootElement.GetProperty("etag").GetString());
        }
        using(var request = new HttpRequestMessage(HttpMethod.Get,route+"/content"))
        {
            request.Headers.Range = new RangeHeaderValue(0,15);
            request.Headers.IfMatch.Add(new EntityTagHeaderValue("\""+receipt.Sha256+"\""));
            using var response = await a.SendAsync(request,ct);
            Assert.Equal(HttpStatusCode.PartialContent,response.StatusCode);
            Assert.Equal(bytes[..16],await response.Content.ReadAsByteArrayAsync(ct));
        }
        using(var request = new HttpRequestMessage(HttpMethod.Get,route+"/content"))
        {
            request.Headers.IfMatch.Add(new EntityTagHeaderValue("\"other-version\""));
            using var response = await a.SendAsync(request,ct);
            Assert.Equal(HttpStatusCode.PreconditionFailed,response.StatusCode);
        }

        // Actual database compensation with a second never-visible charged output.
        var second = await ImportAdmission.SubmitAsync(fixture.ImportRoot,fixture.AScope,fixture.A,
            ImportAdmission.Digest("second-"+Guid.NewGuid().ToString("N")),url,4096,null,protector,quota,guard,queue,lookup,ct);
        var secondLease = await queue.TryLeaseAsync(Guid.NewGuid(),[ImportModule.JobType],TimeSpan.FromSeconds(90),ct);
        Assert.NotNull(secondLease);
        Assert.Equal(second.Id,secondLease.Job.Id);
        var secondPayload = secondLease.Payload.Deserialize<ImportPayload>()!;
        var secondIntent = new ImportIntent(fixture.A.HouseholdId,fixture.A.UserId,second.Id,secondPayload.ReservationId,4096,null);
        await using(var state = await ImportState.OpenAsync(fixture.ImportRoot,secondIntent,ct))
        {
            var stage = state.PrepareStage();
            await File.WriteAllBytesAsync(Path.Combine(stage,"media.wav"),bytes,ct);
            await File.WriteAllTextAsync(Path.Combine(stage,"receipt.json"),JsonSerializer.Serialize(receipt),ct);
            state.Seal(); state.MarkChargeStarted();
            await quota.CommitAsync(fixture.AScope,secondIntent.Reservation,bytes.Length,ct);
            state.CommitOutput();
            var asset = await catalog.RegisterAsync(new AssetRegistration(fixture.AScope,"audio","marb-import",
                second.Id.ToString("N"),bytes.Length,"pending",receipt.Sha256),ct);
            await state.WriteAssetIdAsync(asset.Id,ct);
            await queue.CancelAsync(fixture.AScope,second.Id,ct);
            Assert.True(await queue.CompleteAsync(secondLease,new JobCompletion(LeaseOutcome.Cancelled),ct));
            var terminal = (await queue.GetAsync(fixture.AScope,second.Id,ct))!;
            await ImportCompensation.ReconcileAsync(state,terminal,quota,guard,catalog,ct);
            Assert.True(state.Reconciled);
            Assert.False(state.HasCommitted || state.HasFinal);
            Assert.Equal("cancelled",(await catalog.GetAsync(fixture.AScope,asset.Id,ct))!.State);
            await ImportCompensation.ReconcileAsync(state,terminal,quota,guard,catalog,ct);
        }
        Assert.Equal(bytes.LongLength,(await quota.GetUsageAsync(fixture.AScope,ct)).OriginalBytes);
        using(var denied = await a.GetAsync("/api/v1/imports/"+second.Id+"/content",ct))
            Assert.Equal(HttpStatusCode.NotFound,denied.StatusCode);
        using(var logout = await a.PostAsync("/api/v1/auth/logout",null,ct))
            Assert.Equal(HttpStatusCode.NoContent,logout.StatusCode);
        using(var denied = await a.GetAsync(route+"/content",ct))
            Assert.Equal(HttpStatusCode.Unauthorized,denied.StatusCode);
    }
    private static byte[] SyntheticWave()
    {
        using var memory = new MemoryStream();
        using var w = new BinaryWriter(memory);
        w.Write("RIFF"u8); w.Write(36+320); w.Write("WAVEfmt "u8); w.Write(16);
        w.Write((short)1); w.Write((short)1); w.Write(8000); w.Write(16000); w.Write((short)2); w.Write((short)16);
        w.Write("data"u8); w.Write(320);
        for (int i=0;i<160;i++) w.Write((short)(i%20<10?1000:-1000));
        return memory.ToArray();
    }
    private sealed class LostReplyQueue(IJobQueue inner) : IJobQueue
    {
        public async Task<Job> EnqueueAsync(JobRequest r,CancellationToken ct)
        { await inner.EnqueueAsync(r,ct); throw new IOException("synthetic lost acknowledgement"); }
        public Task<Job?> GetAsync(OwnerScope s,Guid id,CancellationToken ct)=>inner.GetAsync(s,id,ct);
        public Task<Page<Job>> ListAsync(OwnerScope s,string? c,int n,CancellationToken ct)=>inner.ListAsync(s,c,n,ct);
        public Task<Job?> CancelAsync(OwnerScope s,Guid id,CancellationToken ct)=>inner.CancelAsync(s,id,ct);
        public Task<JobLease?> TryLeaseAsync(Guid w,IReadOnlyCollection<string> types,TimeSpan d,CancellationToken ct)=>inner.TryLeaseAsync(w,types,d,ct);
        public Task<bool> RenewAsync(JobLease l,TimeSpan d,double? p,CancellationToken ct)=>inner.RenewAsync(l,d,p,ct);
        public Task<bool> CompleteAsync(JobLease l,JobCompletion c,CancellationToken ct)=>inner.CompleteAsync(l,c,ct);
    }
}

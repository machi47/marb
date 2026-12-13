using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Marb.Contracts;
using Marb.Modules.Compression;
using Marb.Persistence;
using Marb.Workers.Media;
using Npgsql;
using Xunit;

namespace Marb.Compression.Module.Tests;

/// Real PostgreSQL journal and real lane-01 queue/catalog. Quota, identity, final
/// publication and host-fence doubles are explicitly test-only; this is not proof
/// of the still-unimplemented cross-owner atomic publication adapter.
public sealed class CoordinatorDatabaseTests
{
    public static bool DisposableDatabaseRequested =>
        Environment.GetEnvironmentVariable("MARB_COMPRESSION_TEST_DISPOSABLE")=="1" ||
        (OperatingSystem.IsLinux() && Environment.GetEnvironmentVariable("MARB_CI_EPHEMERAL_DB")=="1");
    private static readonly JsonSerializerOptions Json=new(JsonSerializerDefaults.Web);

    [Fact(Skip="Requires opt-in disposable PostgreSQL; skip is not durable coordination qualification.",
        SkipUnless=nameof(DisposableDatabaseRequested))]
    public async Task RealPostgresAdmissionReplayFencingRollbackAndTerminalCleanup()
    {
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(8));var ct=deadline.Token;
        await using var fixture=await DisposableFixture.OpenAsync(ct);
        await using var db=NpgsqlDataSource.Create(fixture.Connection);
        await using(var check=db.CreateCommand("SELECT to_regnamespace('marb_core') IS NULL AND to_regnamespace('marb_compression') IS NULL"))
            Assert.True((bool)(await check.ExecuteScalarAsync(ct))!,"Compression fixture database must be fresh.");
        var migration=new MigrationRunner(db);
        var migrations=new[]{MigrationRunner.CoreMigration(),MigrationRunner.IdempotencyMigration(),CompressionPublicationJournal.Migration()};
        await Task.WhenAll(migration.ApplyAsync(migrations,ct),new MigrationRunner(db).ApplyAsync(migrations,ct));
        var journal=new CompressionPublicationJournal(db);
        var catalog=new PostgresAssetCatalog(db);
        var queue=new PostgresJobQueue(db);
        var faultQueue=new FaultAfterEnqueue(queue);
        var quota=new TestQuota();
        var auth=new TestAuthorizer();
        var fence=new TestWorkspaceFence();
        var limits=new ProcessingLimits(MaxInputBytes:1024*1024,MaxOutputBytes:1024*1024,TimeoutSeconds:30);
        var coordinator=new DurableCompressionCoordinator(journal,faultQueue,quota,catalog,auth,
            new RefusingPublisher(),fence,limits,TimeProvider.System);

        string root=Directory.CreateTempSubdirectory("marb-coordinator-db-").FullName;
        try
        {
            var store=new CompressionArtifactStore(new(root));
            var owner=new OwnerScope(Guid.NewGuid(),ScopeKind.PrivateUser,Guid.NewGuid());
            var actor=new Principal(owner.ScopeId,owner.HouseholdId,Guid.NewGuid(),[],Guid.NewGuid());
            byte[] sourceBytes=new byte[100_000];
            string sourceHash=Convert.ToHexStringLower(SHA256.HashData(sourceBytes));
            var asset=await catalog.RegisterAsync(new(owner,"file","nextcloud","synthetic-source",
                sourceBytes.Length,"ready",sourceHash),ct);
            var policy=new CompressionSpec(CompressionMode.ReversibleArchive,sourceBytes.Length);
            var payload=new CompressionJobPayload(asset.Id,asset.Version,asset.LogicalSizeBytes,sourceHash,
                actor.UserId,actor.DeviceId,actor.SessionId,policy);
            long temporary=asset.LogicalSizeBytes+policy.MaxOutputBytes+CompressionArtifactStore.MetadataBudget;
            long derivative=policy.MaxOutputBytes+CompressionArtifactStore.MetadataBudget;
            const string key="synthetic-intent-01";
            quota.FailAfterDerivativeOnce=true;
            // Simulate quota RPC committed but connection lost before journal checkpoint.
            await Assert.ThrowsAsync<IOException>(()=>coordinator.AdmitAsync(actor,owner,payload,key,temporary,derivative,ct));
            Assert.Equal(2,quota.Count);
            Assert.Empty((await queue.ListAsync(owner,null,100,ct)).Items);

            // Simulate durable enqueue committed, but response was lost before job binding.
            faultQueue.FailOnce=true;
            await Assert.ThrowsAsync<IOException>(()=>coordinator.AdmitAsync(actor,owner,payload,key,temporary,derivative,ct));
            Assert.Equal(2,quota.Count);
            var queued=Assert.Single((await queue.ListAsync(owner,null,100,ct)).Items);
            var lease=await queue.TryLeaseAsync(Guid.NewGuid(),[CompressionOperations.JobType],TimeSpan.FromSeconds(45),ct);
            Assert.NotNull(lease);
            Assert.Equal(queued.Id,lease!.Job.Id);
            var durable=lease.Payload.Deserialize<CompressionJobPayload>(Json)!;
            Assert.NotEqual(Guid.Empty,durable.AdmissionId);
            var budget=await coordinator.BeginAttemptAsync(lease,durable,temporary,derivative,TimeSpan.FromMinutes(6),ct);
            var replay=await coordinator.AdmitAsync(actor,owner,payload,key,temporary,derivative,ct);
            Assert.Equal(queued.Id,replay.Id);
            Assert.Equal(2,quota.Count);
            var different=payload with{Policy=new CompressionSpec(CompressionMode.ReversibleArchive,sourceBytes.Length-1)};
            var conflict=await Assert.ThrowsAsync<MarbException>(()=>coordinator.AdmitAsync(actor,owner,different,key,temporary-1,derivative-1,ct));
            Assert.Equal(409,conflict.Status);
            var overlapping=await Assert.ThrowsAsync<MarbException>(()=>coordinator.BeginAttemptAsync(lease,durable,temporary,derivative,TimeSpan.FromMinutes(6),ct));
            Assert.Equal("compression_recovery_pending",overlapping.Code);

            var attempt=await store.BeginAsync(lease,budget,ct);
            await using var source=new MemoryStream(sourceBytes,false);
            var prepared=await new CompressionEngine(limits).PrepareAsync(source,
                new(sourceBytes.Length,sourceHash,SourceFormat.Other,DateTimeOffset.UtcNow),policy,attempt.Workspace,ct);
            var sealedArtifact=await store.SealAsync(attempt,prepared,asset.Id,ct);
            Assert.Equal(budget.AttemptId,sealedArtifact.Intent.ObjectId);
            Assert.True(sealedArtifact.AccountedBytes>prepared.Receipt.OutputBytes);
            Assert.True(sealedArtifact.AccountedBytes<=budget.Derivative.Bytes);
            Assert.Equal(RecoveryDecision.ActiveOrUnknown,await coordinator.ResolveAttemptAsync(sealedArtifact.Intent,ct));

            // The lane-owned publication record participates in the caller's real
            // PostgreSQL transaction. A forced rollback must expose no result.
            var publication=new CompressionPublicationContext(lease,durable,budget,sealedArtifact.Reference,
                prepared.Receipt,sealedArtifact.AccountedBytes);
            await using(var c=await db.OpenConnectionAsync(ct))
            await using(var tx=await c.BeginTransactionAsync(ct))
            {
                await CompressionPublicationJournal.LockForPublicationAsync(c,tx,publication,ct);
                await CompressionPublicationJournal.RecordAsync(c,tx,publication,Guid.NewGuid(),ct);
                await tx.RollbackAsync(ct);
            }
            Assert.Null(await coordinator.GetCommittedAsync(owner,queued.Id,ct));
            await Assert.ThrowsAsync<MarbException>(()=>coordinator.CommitAsync(lease,durable,budget,sealedArtifact.Reference,
                prepared.Receipt,sealedArtifact.AccountedBytes,ct));

            // Cancellation and stale writers: an expired/terminal job is not sufficient
            // to delete anything. Require explicit host fence proof before abandonment.
            Assert.NotNull(await queue.CancelAsync(owner,queued.Id,ct));
            Assert.True(await queue.CompleteAsync(lease,new(LeaseOutcome.Cancelled),ct));
            Assert.Equal(RecoveryDecision.ActiveOrUnknown,await coordinator.ResolveAttemptAsync(sealedArtifact.Intent,ct));
            Assert.Single(Directory.EnumerateDirectories(Path.Combine(root,"objects")));
            fence.Quiescent=true;
            Assert.Equal(RecoveryDecision.Abandoned,await coordinator.ResolveAttemptAsync(sealedArtifact.Intent,ct));
            await using(var c=await db.OpenConnectionAsync(ct))
            await using(var tx=await c.BeginTransactionAsync(ct))
            {
                await Assert.ThrowsAsync<MarbException>(()=>CompressionPublicationJournal.LockForPublicationAsync(c,tx,publication,ct));
                await tx.RollbackAsync(ct);
            }
            store.DeleteTemporary(sealedArtifact.Intent,false);
            await coordinator.FinishAttemptAsync(sealedArtifact.Intent,false,ct);
            store.RemoveIntent(sealedArtifact.Intent);
            Assert.Empty(Directory.EnumerateDirectories(Path.Combine(root,"objects")));
            Assert.Equal(2,quota.Pending);
            await AgeAsync(db,ct);
            await coordinator.ReconcileAdmissionsAsync(store,16,ct);
            Assert.Equal(0,quota.Pending);

            // Crash after durable BeginAttempt but BEFORE creating the filesystem intent.
            // DB-derived UUID enables exact recovery; no guessing object ownership.
            var next=await coordinator.AdmitAsync(actor,owner,payload,"synthetic-intent-02",temporary,derivative,ct);
            var lease2=await queue.TryLeaseAsync(Guid.NewGuid(),[CompressionOperations.JobType],TimeSpan.FromSeconds(45),ct);
            Assert.NotNull(lease2);
            Assert.Equal(next.Id,lease2!.Job.Id);
            var payload2=lease2.Payload.Deserialize<CompressionJobPayload>(Json)!;
            var budget2=await coordinator.BeginAttemptAsync(lease2,payload2,temporary,derivative,TimeSpan.FromMinutes(6),ct);
            Assert.NotEqual(Guid.Empty,budget2.AttemptId);
            Assert.True(await queue.CompleteAsync(lease2,new(LeaseOutcome.Failed,"fixture_interruption"),ct));
            fence.Quiescent=false;
            await AgeAsync(db,ct);
            await coordinator.ReconcileAdmissionsAsync(store,16,ct);
            Assert.Equal(2,quota.Pending);
            fence.Quiescent=true;
            await AgeAsync(db,ct);
            await coordinator.ReconcileAdmissionsAsync(store,16,ct);
            await AgeAsync(db,ct);
            await coordinator.ReconcileAdmissionsAsync(store,16,ct);
            Assert.Equal(0,quota.Pending);
            Assert.Null(await coordinator.GetCommittedAsync(owner,next.Id,ct));
            Assert.Empty(Directory.EnumerateDirectories(Path.Combine(root,"staging")));
            Assert.Empty(Directory.EnumerateDirectories(Path.Combine(root,"objects")));
        }
        finally {Directory.Delete(root,true);}
    }

    private static async Task AgeAsync(NpgsqlDataSource db,CancellationToken ct)
    {
        // Test-only scheduling advance. The fixture is isolated and this touches
        // only the compression-owned journal, never core/identity/quota tables.
        await using var cmd=db.CreateCommand("UPDATE marb_compression.admissions SET updated_at=clock_timestamp()-interval '1 minute' WHERE phase<>'Closed'");
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private sealed class RefusingPublisher:ICompressionPublicationTransaction
    {
        public Task<CompressionResult> PublishAsync(CompressionPublicationContext context,CancellationToken ct)=>
            throw new MarbException(503,"fixture_publication_unavailable","Synthetic test does not provide atomic peer publication.");
    }
    private sealed class TestWorkspaceFence:ICompressionWorkspaceFence
    {
        public bool Quiescent;
        public Task<bool> FenceAndConfirmQuiescentAsync(AttemptIntent intent,CancellationToken ct)=>Task.FromResult(Quiescent);
    }
    private sealed class TestAuthorizer:IResourceAuthorizer
    {
        public ValueTask<bool> AuthorizeAsync(Principal principal,OwnerScope scope,string operation,Guid? resourceId,CancellationToken ct)=>
            ValueTask.FromResult(principal.IsValid&&principal.HouseholdId==scope.HouseholdId&&
                principal.UserId==scope.ScopeId&&operation==CompressionOperations.Create&&resourceId is not null);
    }
    private sealed class TestQuota:IQuotaReservations
    {
        private readonly object gate=new();
        private readonly Dictionary<(OwnerScope,string),Reservation> records=new();
        public bool FailAfterDerivativeOnce;
        public int Count{get{lock(gate)return records.Count;}}
        public int Pending{get{lock(gate)return records.Values.Count(r=>r.State==ReservationState.Pending);}}
        public Task<Reservation> ReserveAsync(ReservationRequest request,CancellationToken ct)
        {
            lock(gate)
            {
                var key=(request.Scope,request.IdempotencyKey);
                if(!records.TryGetValue(key,out var r))
                {
                    r=new(Guid.NewGuid(),request.Scope,request.Bytes,request.Class,
                        DateTimeOffset.UtcNow+request.Lifetime,ReservationState.Pending,request.IdempotencyKey);
                    records.Add(key,r);
                }
                Assert.Equal(request.Bytes,r.Bytes);
                Assert.Equal(request.Class,r.Class);
                if(request.Class==StorageClass.Derivative&&FailAfterDerivativeOnce)
                {FailAfterDerivativeOnce=false;throw new IOException("Synthetic response loss after reservation.");}
                return Task.FromResult(r);
            }
        }
        public Task<Reservation> ReleaseAsync(OwnerScope scope,Guid id,CancellationToken ct)
        {
            lock(gate)
            {
                var pair=records.Single(x=>x.Value.Id==id&&x.Value.Scope==scope);
                Assert.NotEqual(ReservationState.Committed,pair.Value.State);
                var released=pair.Value with{State=ReservationState.Released};
                records[pair.Key]=released;return Task.FromResult(released);
            }
        }
        public Task<Reservation> CommitAsync(OwnerScope scope,Guid id,long actual,CancellationToken ct)=>throw new NotSupportedException("No fake publication.");
        public Task<StorageUsage> GetUsageAsync(OwnerScope scope,CancellationToken ct)=>throw new NotSupportedException();
    }
    private sealed class FaultAfterEnqueue(IJobQueue inner):IJobQueue
    {
        public bool FailOnce;
        public async Task<Job> EnqueueAsync(JobRequest request,CancellationToken ct)
        {
            var result=await inner.EnqueueAsync(request,ct);
            if(FailOnce){FailOnce=false;throw new IOException("Synthetic response loss after enqueue.");}
            return result;
        }
        public Task<Job?> GetAsync(OwnerScope scope,Guid id,CancellationToken ct)=>inner.GetAsync(scope,id,ct);
        public Task<Page<Job>> ListAsync(OwnerScope scope,string? cursor,int limit,CancellationToken ct)=>inner.ListAsync(scope,cursor,limit,ct);
        public Task<Job?> CancelAsync(OwnerScope scope,Guid id,CancellationToken ct)=>inner.CancelAsync(scope,id,ct);
        public Task<JobLease?> TryLeaseAsync(Guid worker,IReadOnlyCollection<string> types,TimeSpan duration,CancellationToken ct)=>inner.TryLeaseAsync(worker,types,duration,ct);
        public Task<bool> RenewAsync(JobLease lease,TimeSpan duration,double? progress,CancellationToken ct)=>inner.RenewAsync(lease,duration,progress,ct);
        public Task<bool> CompleteAsync(JobLease lease,JobCompletion completion,CancellationToken ct)=>inner.CompleteAsync(lease,completion,ct);
    }

    private sealed class DisposableFixture(string connection,Process? broker,Task<string>? stderr):IAsyncDisposable
    {
        public string Connection{get;}=connection;
        public static async Task<DisposableFixture> OpenAsync(CancellationToken ct)
        {
            if(Environment.GetEnvironmentVariable("MARB_COMPRESSION_TEST_DISPOSABLE")=="1")
            {
                string value=Environment.GetEnvironmentVariable("MARB_COMPRESSION_TEST_CONNECTION")??
                    throw new InvalidOperationException("Missing disposable compression database connection.");
                Validate(value);return new(value,null,null);
            }
            if(!OperatingSystem.IsLinux()||Environment.GetEnvironmentVariable("MARB_CI_EPHEMERAL_DB")!="1")
                throw new InvalidOperationException("Disposable CI database opt-in required.");
            string? script=null;
            for(var p=new DirectoryInfo(AppContext.BaseDirectory);p is not null;p=p.Parent)
            {
                string candidate=Path.Combine(p.FullName,"tests","compression","postgres_broker.py");
                if(File.Exists(candidate)){script=candidate;break;}
            }
            if(script is null)throw new InvalidOperationException("Compression test broker missing.");
            var start=new ProcessStartInfo("python3"){UseShellExecute=false,RedirectStandardInput=true,
                RedirectStandardOutput=true,RedirectStandardError=true,CreateNoWindow=true};
            start.ArgumentList.Add(script);
            var process=Process.Start(start)??throw new InvalidOperationException("Could not launch disposable PostgreSQL broker.");
            var errors=process.StandardError.ReadToEndAsync();
            try
            {
                using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromMinutes(4));
                string value=await process.StandardOutput.ReadLineAsync(timeout.Token)??
                    throw new InvalidOperationException("Disposable PostgreSQL broker did not produce a connection.");
                Validate(value);return new(value,process,errors);
            }
            catch
            {
                await StopAsync(process,errors);
                throw;
            }
        }
        private static void Validate(string value)
        {
            var builder=new NpgsqlConnectionStringBuilder(value);
            if(builder.Host is not ("127.0.0.1" or "localhost")||
                !(builder.Database??"").StartsWith("marb_core_test_compression",StringComparison.Ordinal))
                throw new InvalidOperationException("Refusing non-disposable compression database.");
        }
        private static async Task StopAsync(Process process,Task<string> errors)
        {
            try
            {
                process.StandardInput.Close();
                try {await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(45));}
                catch(TimeoutException)
                {
                    process.Kill(true);
                    await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                    throw new InvalidOperationException("Disposable database broker cleanup timed out.");
                }
                await errors.WaitAsync(TimeSpan.FromSeconds(5));
                if(process.ExitCode!=0)throw new InvalidOperationException("Disposable database broker failed.");
            }
            finally{process.Dispose();}
        }
        public async ValueTask DisposeAsync()
        {
            if(broker is not null&&stderr is not null)await StopAsync(broker,stderr);
        }
    }
}

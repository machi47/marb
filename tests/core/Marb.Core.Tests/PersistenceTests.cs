using System.Text.Json;
using System.Net;
using Marb.Core;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Marb.Contracts;
using Marb.Persistence;
using Xunit;

namespace Marb.Core.Tests;

public sealed class PersistenceTests(DatabaseFixture fixture) : IClassFixture<DatabaseFixture>
{
    private static OwnerScope Scope() => new(Guid.NewGuid(),ScopeKind.PrivateUser,Guid.NewGuid());
    private static JobRequest Request(OwnerScope scope,string type,string key="request1",int max=3)=>
        new(type,scope,JsonSerializer.SerializeToElement(new { input="synthetic" }),key,max);
    private async Task ExpireAsync(Guid id,CancellationToken ct)
    {
        await using var cmd=fixture.Db.CreateCommand(
            "UPDATE marb_core.jobs SET lease_expires_at=clock_timestamp()-interval '1 second' WHERE id=@id AND state='Running'");
        cmd.Parameters.AddWithValue("id",id);
        Assert.Equal(1,await cmd.ExecuteNonQueryAsync(ct));
    }

#if MARB_TEST_SECURITY
    [Fact]
    public async Task Real_security_runtime_privileges_gate_gateway_and_worker_admission()
    {
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(90));
        await RealRuntimeCompositionTests.RunAsync(fixture,timeout.Token);
    }
#endif

    [Fact]
    public async Task Publication_transaction_serializes_cancellation_and_rolls_back_catalog_on_lease_loss()
    {
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var ct=timeout.Token;var queue=new PostgresJobQueue(fixture.Db);
        var catalog=new PostgresAssetCatalog(fixture.Db);var scope=Scope();
        var type="fixture.publication."+Guid.NewGuid().ToString("N");
        var request=Request(scope,type);
        IJobRequestLookup lookup=queue;
        Assert.Null(await lookup.FindAsync(request,ct));
        var job=await queue.EnqueueAsync(request,ct);
        Assert.Equal(job.Id,(await lookup.FindAsync(request,ct))!.Id);
        Assert.Null(await lookup.FindAsync(request with {OwnerScope=Scope()},ct));
        Assert.Equal(409,(await Assert.ThrowsAsync<MarbException>(()=>lookup.FindAsync(
            request with {Payload=JsonSerializer.SerializeToElement(new{different=true})},ct))).Status);

        var original=await catalog.RegisterAsync(new(scope,"photo","fixture","source-"+Guid.NewGuid().ToString("N"),
            100,"ready",new string('a',64)),ct);
        var lease=await queue.TryLeaseAsync(Guid.NewGuid(),[type],TimeSpan.FromMinutes(2),ct);
        Assert.NotNull(lease);
        var firstReference="publication-"+Guid.NewGuid().ToString("N");
        Guid derivativeId;
        await using(var conn=await fixture.Db.OpenConnectionAsync(ct))
        await using(var tx=await conn.BeginTransactionAsync(ct))
        {
            var authoritative=await PostgresJobQueue.LockActiveForPublicationAsync(conn,tx,lease,ct);
            Assert.Equal(job.Id,authoritative.Job.Id);
            var locked=await PostgresAssetCatalog.GetForUpdateAsync(conn,tx,scope,original.Id,ct);
            Assert.Equal(original,locked);
            var derivative=await PostgresAssetCatalog.RegisterWithinAsync(conn,tx,
                new(scope,"photo","fixture",firstReference,50,"ready",new string('b',64)),ct);
            derivativeId=derivative.Id;
            Assert.Null(await catalog.GetAsync(scope,derivativeId,ct));
            // Cancellation must wait for the job row, or observe terminal success.
            var cancel=queue.CancelAsync(scope,job.Id,ct);
            Assert.Equal(JobState.Succeeded,(await PostgresJobQueue.CompletePublicationAsync(conn,tx,lease,ct)).State);
            await tx.CommitAsync(ct);
            Assert.Equal(JobState.Succeeded,(await cancel)!.State);
        }
        Assert.Equal(derivativeId,(await catalog.GetAsync(scope,derivativeId,ct))!.Id);
        Assert.Equal(JobState.Succeeded,(await queue.GetAsync(scope,job.Id,ct))!.State);
        Assert.False(await queue.CompleteAsync(lease,new(LeaseOutcome.Cancelled),ct));

        var second=await queue.EnqueueAsync(request with {IdempotencyKey="publication-second"},ct);
        var stale=await queue.TryLeaseAsync(Guid.NewGuid(),[type],TimeSpan.FromMinutes(2),ct);
        Assert.NotNull(stale);
        Guid rolledBack;
        await using(var conn=await fixture.Db.OpenConnectionAsync(ct))
        await using(var tx=await conn.BeginTransactionAsync(ct))
        {
            await Assert.ThrowsAsync<MarbException>(()=>PostgresJobQueue.LockActiveForPublicationAsync(conn,tx,
                stale with {Job=stale.Job with {OwnerScope=Scope()}},ct));
            await PostgresJobQueue.LockActiveForPublicationAsync(conn,tx,stale,ct);
            var output=await PostgresAssetCatalog.RegisterWithinAsync(conn,tx,
                new(scope,"photo","fixture","rollback-"+Guid.NewGuid().ToString("N"),30,"ready"),ct);
            rolledBack=output.Id;
            // Force the synthetic lease to expire INSIDE the uncommitted transaction.
            // Completion must reject it and the transaction owner must roll back.
            await using var expire=new Npgsql.NpgsqlCommand(
                "UPDATE marb_core.jobs SET lease_expires_at=clock_timestamp()-interval '1 second' WHERE id=@id",conn,tx);
            expire.Parameters.AddWithValue("id",second.Id);
            Assert.Equal(1,await expire.ExecuteNonQueryAsync(ct));
            var error=await Assert.ThrowsAsync<MarbException>(()=>
                PostgresJobQueue.CompletePublicationAsync(conn,tx,stale,ct));
            Assert.Equal("job_publication_lease_lost",error.Code);
            await tx.RollbackAsync(ct);
        }
        Assert.Null(await catalog.GetAsync(scope,rolledBack,ct));
        await using(var events=fixture.Db.CreateCommand("SELECT count(*) FROM marb_core.outbox WHERE aggregate_id=@id"))
        {
            events.Parameters.AddWithValue("id",rolledBack);
            Assert.Equal(0L,(long)(await events.ExecuteScalarAsync(ct))!);
        }
        Assert.Equal(JobState.Running,(await queue.GetAsync(scope,second.Id,ct))!.State);
        await queue.CancelAsync(scope,second.Id,ct);
        await using(var conn=await fixture.Db.OpenConnectionAsync(ct))
        await using(var tx=await conn.BeginTransactionAsync(ct))
        {
            await Assert.ThrowsAsync<MarbException>(()=>PostgresJobQueue.LockActiveForPublicationAsync(conn,tx,stale,ct));
        }
        Assert.True(await queue.CompleteAsync(stale,new(LeaseOutcome.Cancelled),ct));
    }

    [Fact]
    public async Task Runtime_role_has_exact_dml_and_read_only_migration_verification()
    {
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct=timeout.Token;
        var manifest=new[]{MigrationRunner.CoreMigration(),MigrationRunner.IdempotencyMigration(),
            new DatabaseMigration("fixture.z-parent","CREATE TABLE marb_core.fixture_parent(id integer PRIMARY KEY)",["core.001"]),
            new DatabaseMigration("fixture.a-child","CREATE TABLE marb_core.fixture_child(parent_id integer REFERENCES marb_core.fixture_parent(id))",["fixture.z-parent"])};
        var runner=new MigrationRunner(fixture.Db);
        await runner.ApplyAsync(manifest,ct);
        Guid id;
        await using(var cmd=fixture.Db.CreateCommand("SELECT id FROM marb_core.server_identity WHERE singleton=true"))
            id=(Guid)(await cmd.ExecuteScalarAsync(ct))!;
        Assert.Equal(id,await runner.ApplyVerifiedAsync(manifest,false,id,ct));
        await Assert.ThrowsAsync<InvalidOperationException>(()=>runner.ApplyVerifiedAsync(manifest,true,null,ct));
        await Assert.ThrowsAsync<InvalidOperationException>(()=>runner.ApplyVerifiedAsync(manifest,false,Guid.NewGuid(),ct));
        await Assert.ThrowsAsync<InvalidOperationException>(()=>runner.VerifyRuntimeAsync(manifest.Take(2),id,ct));
        var role="marb_core_test_"+Guid.NewGuid().ToString("N");
        var password=Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(24));
        // Only on the explicitly disposable fixture; identifiers/secret are synthetic hex.
        await using(var create=fixture.Db.CreateCommand($"CREATE ROLE {role} LOGIN PASSWORD '{password}'"))
            await create.ExecuteNonQueryAsync(ct);
        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(()=>CoreDatabasePrivileges.GrantAsync(fixture.Db,Guid.NewGuid(),role,ct));
            await CoreDatabasePrivileges.GrantAsync(fixture.Db,id,role,ct);
            await CoreDatabasePrivileges.GrantAsync(fixture.Db,id,role,ct);
            var config=new Npgsql.NpgsqlConnectionStringBuilder(fixture.Connection){Username=role,Password=password,Pooling=false};
            await using(var runtime=Npgsql.NpgsqlDataSource.Create(config.ConnectionString))
            {
                await CoreDatabasePrivileges.VerifyRuntimeAsync(runtime,id,ct);
                // Table-level inspection alone misses column-specific immutable writes.
                await using(var excess=fixture.Db.CreateCommand("GRANT UPDATE(id) ON marb_core.server_identity TO "+role))
                    await excess.ExecuteNonQueryAsync(ct);
                try
                {
                    await Assert.ThrowsAsync<InvalidOperationException>(()=>CoreDatabasePrivileges.VerifyRuntimeAsync(runtime,id,ct));
                }
                finally
                {
                    await using var revoke=fixture.Db.CreateCommand("REVOKE UPDATE(id) ON marb_core.server_identity FROM "+role);
                    await revoke.ExecuteNonQueryAsync(ct);
                }
                await CoreDatabasePrivileges.VerifyRuntimeAsync(runtime,id,ct);
                Assert.Equal(id,await new MigrationRunner(runtime).VerifyRuntimeAsync(manifest,id,ct));
                var scope=Scope();
                var queue=new PostgresJobQueue(runtime);
                var type="fixture.runtime."+Guid.NewGuid().ToString("N");
                var job=await queue.EnqueueAsync(Request(scope,type),ct);
                var lease=await queue.TryLeaseAsync(Guid.NewGuid(),[type],TimeSpan.FromMinutes(1),ct);
                Assert.NotNull(lease);Assert.Equal(job.Id,lease.Job.Id);
                Assert.True(await queue.CompleteAsync(lease,new(LeaseOutcome.Succeeded),ct));
                var catalog=new PostgresAssetCatalog(runtime);
                await catalog.RegisterAsync(new(scope,"photo","fixture","runtime-reference",10,"ready"),ct);
                var ledger=new PostgresIdempotencyStore(runtime);
                var claim=await ledger.BeginAsync(new(scope,Guid.NewGuid(),"fixture.runtime","request",new string('A',64)),TimeSpan.FromMinutes(1),ct);
                Assert.Equal(IdempotencyState.Acquired,claim.State);
                Assert.True(await ledger.CompleteAsync(claim.Lease!,new(200,"{}"),ct));
                foreach(var sql in new[]{"CREATE TABLE marb_core.must_not_exist(id integer)",
                    "UPDATE marb_core.server_identity SET id=id","DELETE FROM marb_core.jobs WHERE false",
                    "UPDATE marb_core.schema_migrations SET sha256=sha256"})
                {
                    await using var denied=runtime.CreateCommand(sql);
                    var error=await Assert.ThrowsAsync<Npgsql.PostgresException>(()=>denied.ExecuteNonQueryAsync(ct));
                    Assert.Equal("42501",error.SqlState);
                }
            }
            // Actual Kestrel runtime-only process using the restricted account.
            // Register synthetic test migrations explicitly to match this disposable DB.
            await using(var gateway=Program.Build(["--environment","Development","--urls","http://127.0.0.1:0"],
                [new FixtureMigrations(manifest.Skip(2).ToArray())],b=>
                {
                    b.Configuration["ConnectionStrings:Marb"]=config.ConnectionString;
                    b.Configuration["ConnectionStrings:MarbMigrations"]=null;
                    b.Configuration["Marb:Database:MigrationConnectionFile"]=null;
                    b.Configuration["Marb:Database:RuntimeOnly"]="true";
                    b.Configuration["Marb:Database:ExpectedServerId"]=id.ToString("D");
                }))
            {
                await gateway.StartAsync(ct);
                var address=gateway.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
                using var http=new HttpClient{BaseAddress=new Uri(address),Timeout=TimeSpan.FromSeconds(5)};
                while(true)
                {
                    using var ready=await http.GetAsync("/health/ready",ct);
                    if(ready.IsSuccessStatusCode) break;
                    Assert.Equal(HttpStatusCode.ServiceUnavailable,ready.StatusCode);
                    await Task.Delay(100,ct);
                }
                using(var denied=await http.GetAsync("/api/v1/server",ct))
                    Assert.Equal(HttpStatusCode.Unauthorized,denied.StatusCode);
                await SetServerIdAsync(Guid.NewGuid(),ct);
                try
                {
                    using var notReady=await http.GetAsync("/health/ready",ct);
                    Assert.Equal(HttpStatusCode.ServiceUnavailable,notReady.StatusCode);
                }
                finally { await SetServerIdAsync(id,CancellationToken.None); }
                using(var stillNotReady=await http.GetAsync("/health/ready",ct))
                    Assert.Equal(HttpStatusCode.ServiceUnavailable,stillNotReady.StatusCode);
                await gateway.StopAsync(ct);
            }
        }
        finally
        {
            using var cleanup=new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await using var drop=fixture.Db.CreateCommand($"DROP OWNED BY {role}; DROP ROLE {role}");
            await drop.ExecuteNonQueryAsync(cleanup.Token);
        }
    }

    private async Task SetServerIdAsync(Guid id,CancellationToken ct)
    {
        await using var cmd=fixture.Db.CreateCommand("UPDATE marb_core.server_identity SET id=@id WHERE singleton=true");
        cmd.Parameters.AddWithValue("id",id);cmd.CommandTimeout=5;
        Assert.Equal(1,await cmd.ExecuteNonQueryAsync(ct));
    }
    private sealed class FixtureMigrations(IReadOnlyList<DatabaseMigration> migrations):IMarbModule
    {
        public string Id=>"fixture.migrations";
        public void RegisterServices(IServiceCollection services,IConfiguration configuration)
        { foreach(var migration in migrations) services.AddSingleton(migration); }
        public void MapEndpoints(RouteGroupBuilder routes) {}
    }

    [Fact]
    public async Task Migration_dependencies_and_checksum_rejection()
    {
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct=timeout.Token;var runner=new MigrationRunner(fixture.Db);
        var core=MigrationRunner.CoreMigration();
        var parent=new DatabaseMigration("fixture.z-parent",
            "CREATE TABLE marb_core.fixture_parent(id integer PRIMARY KEY)",["core.001"]);
        var child=new DatabaseMigration("fixture.a-child",
            "CREATE TABLE marb_core.fixture_child(parent_id integer REFERENCES marb_core.fixture_parent(id))",["fixture.z-parent"]);
        await runner.ApplyAsync(new[]{child,parent,core,core,MigrationRunner.IdempotencyMigration()},ct);
        await Assert.ThrowsAsync<InvalidOperationException>(()=>runner.ApplyAsync(
            new[]{core with {Sql=core.Sql+" "}},ct));
        await Assert.ThrowsAsync<InvalidOperationException>(()=>runner.ApplyAsync(
            new[]{new DatabaseMigration("fixture.invalid","SELECT 1",["missing.001"])},ct));
    }

#if MARB_TEST_HOST
    [Fact]
    public async Task Host_admin_scope_and_atomic_replay_boundary()
    {
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await HostGatewayTests.RunAsync(fixture,timeout.Token);
    }
#endif
    [Fact]
    public async Task Gateway_startup_routing_and_contract()
    {
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(90));
        await GatewayTests.RunAsync(fixture,timeout.Token);
    }

    [Fact]
    public async Task Enqueue_replay_parallel_lease_restart_and_stale_fence()
    {
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct=timeout.Token; var scope=Scope(); var queue=new PostgresJobQueue(fixture.Db);
        var type="fixture.lease."+Guid.NewGuid().ToString("N");
        var request=Request(scope,type);
        var enqueues=await Task.WhenAll(Enumerable.Range(0,16).Select(_=>queue.EnqueueAsync(request,ct)));
        var id=enqueues[0].Id;
        Assert.All(enqueues,j=>Assert.Equal(id,j.Id));
        var changed=request with { Payload=JsonSerializer.SerializeToElement(new {input="different"}) };
        var conflict=await Assert.ThrowsAsync<MarbException>(()=>queue.EnqueueAsync(changed,ct));
        Assert.Equal(409,conflict.Status);
        Assert.Null(await queue.GetAsync(Scope(),id,ct));

        var attempts=await Task.WhenAll(Enumerable.Range(0,16).Select(_=>
            queue.TryLeaseAsync(Guid.NewGuid(),new[]{type},TimeSpan.FromMinutes(2),ct)));
        var first=Assert.Single(attempts.OfType<JobLease>());
        Assert.Equal(id,first.Job.Id);
        Assert.Equal(1,first.Job.Attempt);
        Assert.True(await queue.RenewAsync(first,TimeSpan.FromMinutes(2),.25,ct));
        await ExpireAsync(id,ct);
        Assert.False(await queue.RenewAsync(first,TimeSpan.FromMinutes(2),.5,ct));
        Assert.False(await queue.CompleteAsync(first,new(LeaseOutcome.Succeeded),ct));

        // New pool and queue instance represent restart; no in-process ownership survives.
        await using var restartedDb=Npgsql.NpgsqlDataSource.Create(fixture.Connection);
        var restarted=new PostgresJobQueue(restartedDb);
        var second=await restarted.TryLeaseAsync(Guid.NewGuid(),new[]{type},TimeSpan.FromMinutes(2),ct);
        Assert.NotNull(second);
        Assert.Equal(id,second.Job.Id); Assert.Equal(2,second.Job.Attempt);
        Assert.True(second.Fence>first.Fence);
        Assert.False(await restarted.CompleteAsync(first,new(LeaseOutcome.Succeeded),ct));
        Assert.True(await restarted.CompleteAsync(second,new(LeaseOutcome.Retry,"retry_test",TimeSpan.Zero),ct));
        var third=await restarted.TryLeaseAsync(Guid.NewGuid(),new[]{type},TimeSpan.FromMinutes(2),ct);
        Assert.NotNull(third);
        Assert.Equal(3,third.Job.Attempt);
        Assert.True(await restarted.CompleteAsync(third,new(LeaseOutcome.Retry,"retry_limit",TimeSpan.Zero),ct));
        Assert.Equal(JobState.Failed,(await restarted.GetAsync(scope,id,ct))!.State);
        Assert.Null(await restarted.TryLeaseAsync(Guid.NewGuid(),new[]{type},TimeSpan.FromMinutes(1),ct));
    }

    [Fact]
    public async Task Cancellation_queued_running_and_expired()
    {
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct=timeout.Token; var scope=Scope(); var queue=new PostgresJobQueue(fixture.Db);
        var type="fixture.cancel."+Guid.NewGuid().ToString("N");
        var queued=await queue.EnqueueAsync(Request(scope,type,"queued"),ct);
        Assert.Equal(JobState.Cancelled,(await queue.CancelAsync(scope,queued.Id,ct))!.State);
        Assert.Equal(JobState.Cancelled,(await queue.CancelAsync(scope,queued.Id,ct))!.State);
        var running=await queue.EnqueueAsync(Request(scope,type,"running"),ct);
        var lease=await queue.TryLeaseAsync(Guid.NewGuid(),new[]{type},TimeSpan.FromMinutes(1),ct);
        Assert.NotNull(lease); Assert.Equal(running.Id,lease.Job.Id);
        Assert.True((await queue.CancelAsync(scope,running.Id,ct))!.CancellationRequested);
        Assert.False(await queue.RenewAsync(lease,TimeSpan.FromMinutes(1),null,ct));
        Assert.False(await queue.CompleteAsync(lease,new(LeaseOutcome.Succeeded),ct));
        Assert.True(await queue.CompleteAsync(lease,new(LeaseOutcome.Cancelled),ct));
        Assert.Equal(JobState.Cancelled,(await queue.GetAsync(scope,running.Id,ct))!.State);

        var crashed=await queue.EnqueueAsync(Request(scope,type,"crashed"),ct);
        Assert.NotNull(await queue.TryLeaseAsync(Guid.NewGuid(),new[]{type},TimeSpan.FromMinutes(1),ct));
        await queue.CancelAsync(scope,crashed.Id,ct);
        await ExpireAsync(crashed.Id,ct);
        await queue.RecoverExpiredAsync(ct);
        Assert.Equal(JobState.Cancelled,(await queue.GetAsync(scope,crashed.Id,ct))!.State);
        var last=await queue.EnqueueAsync(Request(scope,type,"last",1),ct);
        Assert.NotNull(await queue.TryLeaseAsync(Guid.NewGuid(),new[]{type},TimeSpan.FromMinutes(1),ct));
        await ExpireAsync(last.Id,ct);
        await queue.RecoverExpiredAsync(ct);
        Assert.Equal(JobState.Failed,(await queue.GetAsync(scope,last.Id,ct))!.State);
    }

    [Fact]
    public async Task Durable_idempotency_replay_and_reconciliation_fence()
    {
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct=timeout.Token;var store=new PostgresIdempotencyStore(fixture.Db);
        var request=new IdempotencyRequest(Scope(),Guid.NewGuid(),"fixture.upload","key1",new string('A',64));
        var claims=await Task.WhenAll(Enumerable.Range(0,12).Select(_=>store.BeginAsync(request,TimeSpan.FromMinutes(1),ct)));
        var lease=Assert.Single(claims,c=>c.State==IdempotencyState.Acquired).Lease!;
        Assert.Equal(11,claims.Count(c=>c.State==IdempotencyState.InProgress));
        Assert.Equal(409,(await Assert.ThrowsAsync<MarbException>(()=>store.BeginAsync(
            request with {Fingerprint=new string('B',64)},TimeSpan.FromMinutes(1),ct))).Status);
        await using(var cmd=fixture.Db.CreateCommand("UPDATE marb_core.idempotency SET lease_expires_at=clock_timestamp()-interval '1 second' WHERE id=@id"))
        {
            cmd.Parameters.AddWithValue("id",lease.Id);Assert.Equal(1,await cmd.ExecuteNonQueryAsync(ct));
        }
        var ambiguous=await store.BeginAsync(request,TimeSpan.FromMinutes(1),ct);
        Assert.Equal(IdempotencyState.RecoveryRequired,ambiguous.State);
        Assert.False(await store.CompleteAsync(lease,new(200,"{}"),ct));
        // Synthetic fixture has no external effects; explicit reconciliation is safe here.
        var recovered=await store.RecoverAsync(ambiguous.Lease!,TimeSpan.FromMinutes(1),ct);
        Assert.NotNull(recovered);Assert.True(recovered.Fence>lease.Fence);
        Assert.Null(await store.RecoverAsync(ambiguous.Lease!,TimeSpan.FromMinutes(1),ct));
        Assert.False(await store.CompleteAsync(lease,new(200,"{}"),ct));
        var response=new ReplayResponse(201,"{\"synthetic\":true}");
        Assert.True(await store.CompleteAsync(recovered,response,ct));
        var replay=await new PostgresIdempotencyStore(fixture.Db).BeginAsync(request,TimeSpan.FromMinutes(1),ct);
        Assert.Equal(IdempotencyState.Replay,replay.State);Assert.Equal(response,replay.Response);
        var independent=await store.BeginAsync(request with {ActorId=Guid.NewGuid()},TimeSpan.FromMinutes(1),ct);
        Assert.Equal(IdempotencyState.Acquired,independent.State);
    }

    [Fact]
    public async Task Catalog_scope_version_paging_and_transactional_outbox()
    {
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct=timeout.Token; var scope=Scope(); var catalog=new PostgresAssetCatalog(fixture.Db);
        var reference="synthetic-"+Guid.NewGuid().ToString("N");
        var request=new AssetRegistration(scope,"photo","fixture",reference,42,"ready");
        var assets=await Task.WhenAll(Enumerable.Range(0,10).Select(_=>catalog.RegisterAsync(request,ct)));
        var first=assets[0];Assert.All(assets,a=>Assert.Equal(first.Id,a.Id));
        Assert.Null(await catalog.GetAsync(Scope(),first.Id,ct));
        Assert.Equal(reference,await catalog.ResolveAsync(scope,first.Id,"fixture",ct));
        Assert.Null(await catalog.ResolveAsync(Scope(),first.Id,"fixture",ct));
        Assert.Equal(409,(await Assert.ThrowsAsync<MarbException>(()=>
            catalog.RegisterAsync(request with {LogicalSizeBytes=43},ct))).Status);
        var updated=await catalog.UpdateAsync(scope,first.Id,1,50,"ready",null,ct);
        Assert.Equal(2L,updated.Version);
        Assert.Equal(409,(await Assert.ThrowsAsync<MarbException>(()=>
            catalog.UpdateAsync(scope,first.Id,1,77,"ready",null,ct))).Status);
        await catalog.RegisterAsync(request with {ProviderReference=reference+"-2"},ct);
        var page=await catalog.ListAsync(scope,null,1,ct);
        Assert.Single(page.Items);Assert.NotNull(page.NextCursor);
        var next=await catalog.ListAsync(scope,page.NextCursor,1,ct);
        Assert.Single(next.Items);Assert.NotEqual(page.Items[0].Id,next.Items[0].Id);
        Assert.Null(next.NextCursor);
        Assert.Equal(new CatalogUsage(2,92),await catalog.GetUsageAsync(scope,ct));
        var json=JsonSerializer.Serialize(first);
        Assert.DoesNotContain(reference,json);

        // Verify the two versions generated exactly two events in the same committed DB.
        await using(var count=fixture.Db.CreateCommand("SELECT count(*) FROM marb_core.outbox WHERE aggregate_id=@id"))
        {
            count.Parameters.AddWithValue("id",first.Id);
            Assert.Equal(2L,(long)(await count.ExecuteScalarAsync(ct))!);
        }
        var outbox=new PostgresOutbox(fixture.Db);
        var claims=await Task.WhenAll(Enumerable.Range(0,4).Select(_=>
            outbox.TryLeaseAsync("asset.changed",TimeSpan.FromMinutes(1),ct)));
        var actual=claims.OfType<OutboxMessage>().ToArray();
        Assert.NotEmpty(actual);Assert.Equal(actual.Length,actual.Select(m=>m.Id).Distinct().Count());
        foreach(var message in actual)
        {
            Assert.True(await outbox.AcknowledgeAsync(message,ct));
            Assert.False(await outbox.AcknowledgeAsync(message,ct));
        }
    }
}

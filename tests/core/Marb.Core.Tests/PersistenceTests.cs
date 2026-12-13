using System.Text.Json;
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

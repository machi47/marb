using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Marb.Contracts;
using Marb.Core;
using Marb.Modules.Identity;
using Marb.Modules.Authorization;
using Marb.Modules.Quotas;
using Marb.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;

namespace Marb.Security.Tests;

public sealed class DatabaseSecurityTests
{
    public static bool DisposableDatabaseRequested =>
        Environment.GetEnvironmentVariable("MARB_SECURITY_TEST_DISPOSABLE")=="1";
    private const string Password="synthetic fixture password 1";
    private const string NewPassword="synthetic fixture password 2";
    private static readonly IPAddress Ip=IPAddress.Parse("192.0.2.1");

    [Fact(Skip="Requires fresh disposable PostgreSQL; skipped is NOT security qualification.",SkipUnless=nameof(DisposableDatabaseRequested))]
    public async Task RealDatabaseAndTlsGatewaySecurity()
    {
        var connection=Environment.GetEnvironmentVariable("MARB_SECURITY_TEST_CONNECTION")
            ??throw new InvalidOperationException("Missing disposable DB connection.");
        var cfg=new NpgsqlConnectionStringBuilder(connection);
        if(!(cfg.Database??"").StartsWith("marb_security_test",StringComparison.Ordinal))
            throw new InvalidOperationException("Refusing non-disposable database.");
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(4));var ct=timeout.Token;
        await using var source=NpgsqlDataSource.Create(connection);
        await using(var check=source.CreateCommand("SELECT to_regnamespace('marb_core') IS NULL AND to_regnamespace('marb_identity') IS NULL AND to_regnamespace('marb_quotas') IS NULL"))
            Assert.True((bool)(await check.ExecuteScalarAsync(ct))!,"Database must be fresh.");
        var migrations=new[]{MigrationRunner.CoreMigration(),IdentityDb.Migration(),ResourceAuthorization.Migration(),ProviderCredentialStore.OwnershipMigration(),ProviderCredentialStore.CanonicalAccountMigration(),QuotaLedger.Migration(),QuotaLedger.ProviderCoverageMigration()};
        await Task.WhenAll(Enumerable.Range(0,3).Select(_=>new MigrationRunner(source).ApplyAsync(migrations,ct)));
        var clock=new ManualClock();
        var db=new IdentityDb(source);
        var identity=new IdentityService(db,clock);
        var catalog=new PostgresAssetCatalog(source);
        var auth=new ResourceAuthorization(db,identity,catalog,clock);
        var disk=new TestDisk{Free=1000};
        var quota=new QuotaLedger(db,identity,disk,Options.Create(new QuotaOptions{Enabled=true,MinimumFreeBytes=100,MaxOutstandingPerScope=64}),clock);

        Guid serverId;
        await using(var command=source.CreateCommand("SELECT id FROM marb_core.server_identity WHERE singleton=true"))
            serverId=(Guid)(await command.ExecuteScalarAsync(ct))!;
        await Fails(409,()=>identity.BootstrapOnServerAsync(Guid.NewGuid(),"Wrong server","owner","Owner",Password,ct));
        var owner=await identity.BootstrapOnServerAsync(serverId,"Synthetic household","owner","Owner",Password,ct);
        await Fails(409,()=>identity.BootstrapAsync("Another","another","Another",Password,ct));
        await Fails(401,()=>identity.LoginAsync("owner","incorrect","fixture",Ip,ct));
        var ownerSession=await identity.LoginAsync("owner",Password,"owner device",Ip,ct);
        var ownerP=await Require(identity,ownerSession,ct);
        Assert.Equal("admin",await identity.CurrentRoleAsync(ownerP,ct));
        Assert.Null(await identity.AuthenticateAsync(ownerSession.RefreshToken,ct));
        await Fails(409,()=>identity.SetUserStateAsync(ownerP,ownerP.UserId,"member",false,ct));

        var invite=await identity.CreateInviteAsync(ownerP,"member",Guid.NewGuid(),ct);
        await Fails(409,()=>identity.CreateInviteAsync(ownerP,"member",invite.InviteId,ct));
        // Competing redemption uses two transactions; only one account can be created.
        var outcomes=await Task.WhenAll(new[]{"member-one","member-two"}.Select(async name=>
        {
            try{return await identity.RedeemInviteAsync(invite.Code,name,"Member",Password,Ip,ct);}
            catch(MarbException e) when(e.Status==401){return null;}
        }));
        var member=Assert.Single(outcomes.Where(v=>v is not null))!;
        var memberSession=await identity.LoginAsync(member.User.Username,Password,"member device",Ip,ct);
        var memberP=await Require(identity,memberSession,ct);
        var forged=memberP with{Permissions=new[]{"role:admin"}};
        await Fails(403,()=>identity.CreateInviteAsync(forged,"admin",Guid.NewGuid(),ct));
        await Fails(403,()=>identity.SetUserStateAsync(forged,memberP.UserId,"admin",false,ct));
        var revokedInvite=await identity.CreateInviteAsync(ownerP,"member",Guid.NewGuid(),ct);
        await identity.RevokeInviteAsync(ownerP,revokedInvite.InviteId,ct);
        await Fails(401,()=>identity.RedeemInviteAsync(revokedInvite.Code,"not-enrolled","Member",Password,Ip,ct));

        var a=new OwnerScope(ownerP.HouseholdId,ScopeKind.PrivateUser,ownerP.UserId);
        var b=new OwnerScope(memberP.HouseholdId,ScopeKind.PrivateUser,memberP.UserId);
        var shared=new OwnerScope(ownerP.HouseholdId,ScopeKind.HouseholdLibrary,ownerP.HouseholdId);
        var asset=await catalog.RegisterAsync(new(a,"file","nextcloud","synthetic-file-reference",15,"ready"),ct);
        var other=await catalog.RegisterAsync(new(a,"file","nextcloud","another-synthetic-file",15,"ready"),ct);
        Assert.True(await auth.AuthorizeAsync(ownerP,a,"files.read",asset.Id,ct));
        Assert.False(await auth.AuthorizeAsync(ownerP,b,"files.read",null,ct));
        Assert.False(await auth.AuthorizeAsync(memberP,a,"files.read",asset.Id,ct));
        Assert.False(await auth.AuthorizeAsync(memberP,shared,"files.delete",null,ct));
        foreach(var operation in new[]{"host.read","host.manage","backups.admin.read","replication.admin.read"})
        {
            Assert.True(await auth.AuthorizeAsync(ownerP,shared,operation,null,ct));
            Assert.False(await auth.AuthorizeAsync(memberP,shared,operation,null,ct));
            Assert.False(await auth.AuthorizeAsync(ownerP,a,operation,null,ct));
            Assert.False(await auth.AuthorizeAsync(ownerP,shared,operation,asset.Id,ct));
            Assert.False(Operations.IsGrantable(operation));
        }
        Assert.True(await auth.AuthorizeAsync(memberP,shared,"files.read",null,ct));
        Assert.False(await auth.AuthorizeAsync(memberP,b,"files.superuser",null,ct));
        Assert.False(await auth.AuthorizeAsync(memberP,b with{HouseholdId=Guid.NewGuid()},"files.read",null,ct));
        Assert.False(await auth.AuthorizeAsync(memberP with{DeviceId=Guid.NewGuid()},b,"files.read",null,ct));
        Assert.Null(await catalog.GetAsync(b,asset.Id,ct));
        Assert.False(await auth.AuthorizeAsync(memberP,b,"files.read",asset.Id,ct));
        Assert.False(await auth.AuthorizeAsync(ownerP,shared,"files.delete",asset.Id,ct));
        var grant=await auth.CreateGrantAsync(ownerP,asset.Id,memberP.UserId,"files.read",TimeSpan.FromMinutes(10),Guid.NewGuid(),ct);
        Assert.True(await auth.AuthorizeAsync(memberP,a,"files.read",asset.Id,ct));
        Assert.False(await auth.AuthorizeAsync(memberP,a,"files.read",null,ct));
        Assert.False(await auth.AuthorizeAsync(memberP,a,"files.read",other.Id,ct));
        Assert.False(await auth.AuthorizeAsync(memberP,a,"files.delete",asset.Id,ct));
        await Fails(403,()=>auth.RevokeGrantAsync(memberP,grant.Id,ct));

        // Real encrypted binding row and scope uniqueness; only test key provider is ephemeral.
        using var serviceProvider=new ServiceCollection().AddSingleton<IProviderCredentialCipher>(
            new DataProtectionCredentialCipher(new EphemeralDataProtectionProvider())).BuildServiceProvider();
        var bindings=new ProviderCredentialStore(db,identity,auth,serviceProvider,clock);
        var secret=IdentityRules.NewToken();
        await bindings.StoreAsync(ownerP,a,"nextcloud","synthetic-provider-owner",secret,ct);
        var resolved=await bindings.ResolveAsync(memberP,a,"nextcloud","files.read",asset.Id,ct);
        Assert.Equal(secret,resolved.Secret);
        await Fails(403,()=>bindings.ResolveAsync(memberP,a,"immich","files.read",asset.Id,ct));
        await Fails(409,()=>bindings.StoreAsync(ownerP,b,"nextcloud","synthetic-provider-owner",secret,ct));
        await Fails(409,()=>bindings.StoreAsync(ownerP,b,"nextcloud","SYNTHETIC-PROVIDER-OWNER",secret,ct));
        var engineAccount=Guid.NewGuid();
        await bindings.StoreAsync(ownerP,a,"immich",engineAccount.ToString("D"),secret,ct);
        await Fails(409,()=>bindings.StoreAsync(ownerP,b,"immich",engineAccount.ToString("N").ToUpperInvariant(),secret,ct));
        await Fails(400,()=>bindings.StoreAsync(ownerP,b,"jellyfin","not-a-guid",secret,ct));
        await bindings.RevokeAsync(ownerP,a,"immich",ct);
        await using(var cmd=source.CreateCommand("SELECT protected_credential FROM marb_authorization.provider_bindings WHERE provider='nextcloud'"))
            Assert.DoesNotContain(secret,(string)(await cmd.ExecuteScalarAsync(ct))!);
        await auth.RevokeGrantAsync(ownerP,grant.Id,ct);
        Assert.False(await auth.AuthorizeAsync(memberP,a,"files.read",asset.Id,ct));
        await Fails(403,()=>bindings.ResolveAsync(memberP,a,"nextcloud","files.read",asset.Id,ct));
        await bindings.RevokeAsync(ownerP,a,"nextcloud",ct);
        await Fails(503,()=>bindings.ResolveAsync(ownerP,a,"nextcloud","files.read",asset.Id,ct));
        await Fails(409,()=>bindings.StoreAsync(ownerP,b,"nextcloud","synthetic-provider-owner",secret,ct));
        await Fails(409,()=>bindings.StoreAsync(ownerP,a,"nextcloud","another-provider-account",secret,ct));
        var newSecret=IdentityRules.NewToken();
        await bindings.StoreAsync(ownerP,a,"nextcloud","synthetic-provider-owner",newSecret,ct);
        Assert.Equal(newSecret,(await bindings.ResolveAsync(ownerP,a,"nextcloud","files.read",asset.Id,ct)).Secret);
        await Fails(403,()=>bindings.ResolveAsync(ownerP,a,"nextcloud","photos.read",asset.Id,ct));
        await bindings.RevokeAsync(ownerP,a,"nextcloud",ct);
        // Disabling then re-enabling a grantee must not restore previous access.
        await auth.CreateGrantAsync(ownerP,asset.Id,memberP.UserId,"files.read",TimeSpan.FromMinutes(10),Guid.NewGuid(),ct);
        await identity.SetUserStateAsync(ownerP,memberP.UserId,"member",true,ct);
        Assert.Null(await identity.AuthenticateAsync(memberSession.AccessToken,ct));
        await identity.SetUserStateAsync(ownerP,memberP.UserId,"member",false,ct);
        memberSession=await identity.LoginAsync(member.User.Username,Password,"re-enabled member",Ip,ct);
        memberP=await Require(identity,memberSession,ct);
        Assert.False(await auth.AuthorizeAsync(memberP,a,"files.read",asset.Id,ct));

        // Quotas require explicit admin allocation and verified provider coverage.
        var request=new ReservationRequest(a,60,StorageClass.Original,"first",TimeSpan.FromMinutes(2));
        await Fails(503,()=>quota.ReserveAsync(request,ct));
        await Fails(403,()=>quota.SetLimitAsync(memberP,a,100,ct));
        await quota.SetLimitAsync(ownerP,a,100,ct);
        await quota.SetLimitAsync(ownerP,b,100,ct);
        await quota.SetLimitAsync(ownerP,shared,500,ct);
        await Fails(503,()=>quota.ReserveAsync(request,ct));
        foreach(var scope in new[]{a,b,shared})
            await quota.ReconcileAsync(scope,new(0,0,0,clock.GetUtcNow(),true),ct);
        // Provider credential changes invalidate the verified usage baseline in the
        // same transaction, without releasing any capacity or deleting payloads.
        var previousObservation=clock.GetUtcNow();
        clock.Advance(TimeSpan.FromSeconds(1));
        await bindings.StoreAsync(ownerP,a,"nextcloud","synthetic-provider-owner",newSecret,ct);
        Assert.False((await quota.GetUsageAsync(a,ct)).EnforcementAvailable);
        Assert.True((await quota.GetUsageAsync(b,ct)).EnforcementAvailable);
        await Fails(503,()=>quota.ReserveAsync(request,ct));
        await Fails(409,()=>quota.ReconcileAsync(a,new(0,0,0,previousObservation,true),ct));
        clock.Advance(TimeSpan.FromSeconds(1));
        await quota.ReconcileAsync(a,new(0,0,0,clock.GetUtcNow(),true),ct);
        var guarded=await quota.ReserveAsync(new(a,1,StorageClass.Temporary,"provider-guard",TimeSpan.FromMinutes(1)),ct);
        clock.Advance(TimeSpan.FromSeconds(1));
        await bindings.RevokeAsync(ownerP,a,"nextcloud",ct);
        Assert.False((await quota.GetUsageAsync(a,ct)).EnforcementAvailable);
        Assert.Equal(1L,(await quota.GetUsageAsync(a,ct)).ReservedBytes);
        await Fails(503,()=>quota.EnsurePendingAsync(a,guarded.Id,ct));
        // Only verified cleanup allows the existing hold to be released.
        await quota.ReleaseAsync(a,guarded.Id,ct);
        clock.Advance(TimeSpan.FromSeconds(1));
        await quota.ReconcileAsync(a,new(0,0,0,clock.GetUtcNow(),true),ct);
        var competing=await Task.WhenAll(Enumerable.Range(0,10).Select(async i=>
        {
            try{return await quota.ReserveAsync(request with{IdempotencyKey="race-"+i},ct);}
            catch(MarbException e) when(e.Status==429){return null;}
        }));
        var reserved=Assert.Single(competing.Where(x=>x is not null))!;
        Assert.Equal(60L,(await quota.GetUsageAsync(a,ct)).ReservedBytes);
        var again=await quota.ReserveAsync(request with{IdempotencyKey=reserved.IdempotencyKey},ct);
        Assert.Equal(reserved.Id,again.Id);
        await Fails(409,()=>quota.ReserveAsync(request with{IdempotencyKey=reserved.IdempotencyKey,Bytes=59},ct));
        await Fails(404,()=>quota.CommitAsync(b,reserved.Id,40,ct));
        await Fails(409,()=>quota.CommitAsync(a,reserved.Id,61,ct));
        var committed=await quota.CommitAsync(a,reserved.Id,40,ct);
        Assert.Equal(ReservationState.Committed,committed.State);
        Assert.Equal(committed,await quota.CommitAsync(a,reserved.Id,40,ct));
        await Fails(409,()=>quota.CommitAsync(a,reserved.Id,39,ct));
        await Fails(409,()=>quota.ReleaseAsync(a,reserved.Id,ct));
        Assert.Equal(40L,(await quota.GetUsageAsync(a,ct)).OriginalBytes);
        var temp=await quota.ReserveAsync(new(a,20,StorageClass.Temporary,"temp",TimeSpan.FromSeconds(1)),ct);
        var derived=await quota.ReserveAsync(new(a,30,StorageClass.Derivative,"derivative",TimeSpan.FromMinutes(2)),ct);
        await quota.CommitAsync(a,derived.Id,25,ct);
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(1,await quota.ExpireAsync(ct));
        var restarted=new QuotaLedger(new IdentityDb(source),identity,disk,Options.Create(new QuotaOptions{Enabled=true,MinimumFreeBytes=100}),clock);
        Assert.Equal(20L,(await restarted.GetUsageAsync(a,ct)).ReservedBytes);
        Assert.Equal(temp.Id,Assert.Single(await restarted.ListExpiredAsync(a,10,ct)).Id);
        await Fails(409,()=>restarted.CommitAsync(a,temp.Id,20,ct));
        await Fails(409,()=>restarted.ReconcileAsync(a,new(40,25,0,clock.GetUtcNow(),true),ct));
        Assert.Equal(ReservationState.Released,(await restarted.ReleaseAsync(a,temp.Id,ct)).State);
        clock.Advance(TimeSpan.FromSeconds(1));
        await restarted.RecordDeletionAsync(a,StorageClass.Derivative,5,"verified-delete",clock.GetUtcNow(),ct);
        await restarted.RecordDeletionAsync(a,StorageClass.Derivative,5,"verified-delete",clock.GetUtcNow(),ct);
        Assert.Equal(20L,(await restarted.GetUsageAsync(a,ct)).DerivativeBytes);
        var interrupted=await restarted.ReserveAsync(new(a,10,StorageClass.Temporary,"crash-recovery",TimeSpan.FromSeconds(1)),ct);
        clock.Advance(TimeSpan.FromSeconds(2));
        await Fails(409,()=>restarted.EnsurePendingAsync(a,interrupted.Id,ct));
        Assert.Equal(ReservationState.Committed,(await restarted.RecoverCommittedAsync(a,interrupted.Id,7,ct)).State);
        Assert.Equal(7L,(await restarted.GetUsageAsync(a,ct)).TemporaryBytes);
        Assert.Equal(0L,(await restarted.GetUsageAsync(a,ct)).ReservedBytes);
        // Cross-scope physical floor is serialized, not a per-user free-space snapshot.
        disk.Free=170;
        var heldB=await restarted.ReserveAsync(new(b,60,StorageClass.Original,"physical-b",TimeSpan.FromMinutes(2)),ct);
        await Fails(429,()=>restarted.ReserveAsync(new(shared,11,StorageClass.Original,"physical-shared",TimeSpan.FromMinutes(2)),ct));
        await restarted.ReleaseAsync(b,heldB.Id,ct);
        disk.Free=null;await Fails(503,()=>restarted.ReserveAsync(new(b,1,StorageClass.Original,"missing-disk",TimeSpan.FromMinutes(1)),ct));
        disk.Free=1000;
        clock.Advance(TimeSpan.FromSeconds(1));
        await restarted.ReconcileAsync(b,new(0,0,0,clock.GetUtcNow(),false),ct);
        Assert.False((await restarted.GetUsageAsync(b,ct)).EnforcementAvailable);
        await Fails(503,()=>restarted.ReserveAsync(new(b,1,StorageClass.Original,"unverified",TimeSpan.FromMinutes(1)),ct));

        await PublicationAndLookupAsync(source,identity,auth,restarted,ownerP,a,b,asset,clock,ct);

        // Pairing ID is consumed transactionally, then device revoke invalidates access and refresh.
        var pairId=Guid.NewGuid();
        var pair=await identity.EnrollApprovedDeviceAsync(ownerP,pairId,"paired fixture",ct);
        await Fails(409,()=>identity.EnrollApprovedDeviceAsync(ownerP,pairId,"paired fixture",ct));
        Assert.NotNull(await identity.AuthenticateAsync(pair.AccessToken,ct));
        await identity.RevokeDeviceAsync(ownerP,pair.DeviceId,ct);
        Assert.Null(await identity.AuthenticateAsync(pair.AccessToken,ct));
        await Fails(401,()=>identity.RotateAsync(pair.RefreshToken,Ip,ct));
        var rotated=await identity.RotateAsync(memberSession.RefreshToken,Ip,ct);
        Assert.Null(await identity.AuthenticateAsync(memberSession.AccessToken,ct));
        Assert.NotNull(await identity.AuthenticateAsync(rotated.AccessToken,ct));
        await Fails(401,()=>identity.RotateAsync(memberSession.RefreshToken,Ip,ct));
        Assert.Null(await identity.AuthenticateAsync(rotated.AccessToken,ct));
        await Fails(401,()=>identity.RotateAsync(rotated.RefreshToken,Ip,ct));
        Assert.False(await auth.AuthorizeAsync(memberP,b,"files.read",null,ct));

        // Password recovery revokes sessions; one-time code rotates.
        clock.Advance(TimeSpan.FromMinutes(1));
        var fresh=await identity.LoginAsync(member.User.Username,Password,"fresh member",Ip,ct);
        var recovery=await identity.RecoverAsync(member.User.Username,member.RecoveryCode,NewPassword,Ip,ct);
        Assert.NotEqual(member.RecoveryCode,recovery.RecoveryCode);
        Assert.Null(await identity.AuthenticateAsync(fresh.AccessToken,ct));
        await Fails(401,()=>identity.RecoverAsync(member.User.Username,member.RecoveryCode,Password,Ip,ct));
        await Fails(401,()=>identity.LoginAsync(member.User.Username,Password,"fixture",Ip,ct));
        var recovered=await identity.LoginAsync(member.User.Username,NewPassword,"fixture",Ip,ct);
        Assert.NotNull(await identity.AuthenticateAsync(recovered.AccessToken,ct));
        var audit=await identity.ReadAuditAsync(ownerP,0,100,ct);
        Assert.Contains(audit,x=>x.Action=="session.refresh_replay");
        Assert.Contains(audit,x=>x.Action=="quota.limit.set");
        Assert.Contains(audit,x=>x.Action=="share.revoke");
        Assert.Contains(audit,x=>x.Action=="device.revoke");
        Assert.DoesNotContain(secret,JsonSerializer.Serialize(audit));
        Assert.DoesNotContain(ownerSession.AccessToken,JsonSerializer.Serialize(audit));

        // Access expiry, absolute expiry, and persistent rate limit.
        clock.Advance(TimeSpan.FromMinutes(16));
        Assert.Null(await identity.AuthenticateAsync(recovered.AccessToken,ct));
        var expiredPrincipal=new Principal(recovered.UserId,recovered.HouseholdId,recovered.DeviceId,Array.Empty<string>(),recovered.SessionId);
        Assert.True(await auth.AuthorizeAsync(expiredPrincipal,b,"imports.write",null,ct)); // trusted queued job, not HTTP
        var refreshed=await identity.RotateAsync(recovered.RefreshToken,Ip,ct);
        Assert.NotNull(await identity.AuthenticateAsync(refreshed.AccessToken,ct));
        for(var i=0;i<8;i++)await Fails(401,()=>identity.LoginAsync("unknown-fixture",Password,"fixture",Ip,ct));
        await Fails(429,()=>identity.LoginAsync("unknown-fixture",Password,"fixture",Ip,ct));
        var restartedIdentity=new IdentityService(db,clock);
        await Fails(429,()=>restartedIdentity.LoginAsync("unknown-fixture",Password,"fixture",Ip,ct));
        clock.Advance(TimeSpan.FromDays(31));
        Assert.Null(await identity.AuthenticateAsync(refreshed.AccessToken,ct));
        await Fails(401,()=>identity.RotateAsync(refreshed.RefreshToken,Ip,ct));

        await TlsHttpAsync(connection,clock,ct);
        await RuntimeRoleAsync(source,connection,serverId,clock,ct);
    }
    private static async Task PublicationAndLookupAsync(NpgsqlDataSource source,IdentityService identity,
        ResourceAuthorization auth,QuotaLedger quota,Principal actor,OwnerScope scope,OwnerScope other,
        Asset original,ManualClock clock,CancellationToken ct)
    {
        // A failed/ambiguous ReserveAsync receipt can be recovered without allocating.
        var request=new ReservationRequest(scope,12,StorageClass.Derivative,"publication-fixture",TimeSpan.FromMinutes(2));
        Assert.Null(await quota.FindAsync(scope,request.IdempotencyKey,ct));
        Assert.Null(await quota.FindAsync(request,ct));
        var before=await quota.GetUsageAsync(scope,ct);
        Assert.Equal(0L,before.ReservedBytes);
        var held=await quota.ReserveAsync(request,ct);
        Assert.Equal(held.Id,(await quota.FindAsync(scope,request.IdempotencyKey,ct))!.Id);
        Assert.Equal(held.Id,(await quota.FindAsync(request,ct))!.Reservation.Id);
        Assert.Null(await quota.FindAsync(other,request.IdempotencyKey,ct));
        Assert.Null(await quota.GetReceiptAsync(other,held.Id,ct));
        await Fails(409,()=>quota.FindAsync(request with{Bytes=13},ct));
        Assert.Equal(held.Id,(await quota.GetReceiptAsync(scope,held.Id,ct))!.Reservation.Id);

        var queue=new PostgresJobQueue(source);
        var catalog=new PostgresAssetCatalog(source);
        const string type="fixture.security.publication";
        var payload=JsonSerializer.SerializeToElement(new{actor.UserId,actor.DeviceId,actor.SessionId,
            sourceId=original.Id,sourceVersion=original.Version,reservationId=held.Id});
        var job=await queue.EnqueueAsync(new(type,scope,payload,"fixture-publication"),ct);
        var lease=await queue.TryLeaseAsync(Guid.NewGuid(),new[]{type},TimeSpan.FromMinutes(2),ct);
        Assert.NotNull(lease);
        Assert.Equal(job.Id,lease!.Job.Id);
        var registration=new AssetRegistration(scope,"derivative","compression","synthetic-publication-"+job.Id.ToString("N"),
            6,"ready",new string('a',64));
        Guid discarded;
        // Actual core + actual security participants: rollback after all writes.
        await using(var c=await source.OpenConnectionAsync(ct))
        await using(var tx=await c.BeginTransactionAsync(ct))
        {
            var locked=await PostgresJobQueue.LockActiveForPublicationAsync(c,tx,lease,ct);
            await auth.RequirePublicationAsync(c,tx,actor,scope,"compression.create",original.Id,ct);
            var asset=await PostgresAssetCatalog.GetForUpdateAsync(c,tx,scope,original.Id,ct);
            Assert.Equal(original.Version,asset!.Version);
            // Verify serialization with the same identity lock used by revocation.
            await using(var observer=await source.OpenConnectionAsync(ct))
            await using(var observerTx=await observer.BeginTransactionAsync(ct))
            {
                await using var probe=new NpgsqlCommand("SELECT pg_try_advisory_xact_lock(742083190124)",observer,observerTx);
                Assert.False((bool)(await probe.ExecuteScalarAsync(ct))!);
            }
            await quota.CommitForPublicationAsync(c,tx,held,6,ct);
            discarded=(await PostgresAssetCatalog.RegisterWithinAsync(c,tx,registration,ct)).Id;
            await auth.RequirePublicationAsync(c,tx,actor,scope,"compression.create",original.Id,ct);
            await PostgresJobQueue.CompletePublicationAsync(c,tx,locked,ct);
            Assert.Null(await catalog.GetAsync(scope,discarded,ct));
            Assert.Equal(ReservationState.Pending,(await quota.GetReceiptAsync(scope,held.Id,ct))!.Reservation.State);
            Assert.Equal(JobState.Running,(await queue.GetAsync(scope,job.Id,ct))!.State);
            await tx.RollbackAsync(ct);
        }
        Assert.Null(await catalog.GetAsync(scope,discarded,ct));
        Assert.Equal(before.DerivativeBytes,(await quota.GetUsageAsync(scope,ct)).DerivativeBytes);
        Assert.Equal(12L,(await quota.GetUsageAsync(scope,ct)).ReservedBytes);
        Guid published;
        await using(var c=await source.OpenConnectionAsync(ct))
        await using(var tx=await c.BeginTransactionAsync(ct))
        {
            var locked=await PostgresJobQueue.LockActiveForPublicationAsync(c,tx,lease,ct);
            await auth.RequirePublicationAsync(c,tx,actor,scope,"compression.create",original.Id,ct);
            Assert.NotNull(await PostgresAssetCatalog.GetForUpdateAsync(c,tx,scope,original.Id,ct));
            await quota.CommitForPublicationAsync(c,tx,held,6,ct);
            published=(await PostgresAssetCatalog.RegisterWithinAsync(c,tx,registration,ct)).Id;
            await auth.RequirePublicationAsync(c,tx,actor,scope,"compression.create",original.Id,ct);
            await PostgresJobQueue.CompletePublicationAsync(c,tx,locked,ct);
            await tx.CommitAsync(ct);
        }
        Assert.Equal(JobState.Succeeded,(await queue.GetAsync(scope,job.Id,ct))!.State);
        Assert.NotNull(await catalog.GetAsync(scope,published,ct));
        Assert.Equal(before.DerivativeBytes+6,(await quota.GetUsageAsync(scope,ct)).DerivativeBytes);
        Assert.Equal(0L,(await quota.GetUsageAsync(scope,ct)).ReservedBytes);
        var committed=await quota.FindAsync(request,ct);
        Assert.Equal(ReservationState.Committed,committed!.Reservation.State);
        Assert.Equal(6L,committed.ActualBytes);
        await using(var c=await source.OpenConnectionAsync(ct))
        await using(var tx=await c.BeginTransactionAsync(ct))
        {
            await Fails(409,()=>quota.CommitForPublicationAsync(c,tx,held,6,ct));
            await tx.RollbackAsync(ct);
        }
        // An elapsed reservation stays charged and cannot publish a fresh output.
        var shortRequest=new ReservationRequest(scope,2,StorageClass.Derivative,"publication-expired",TimeSpan.FromSeconds(1));
        var shortHold=await quota.ReserveAsync(shortRequest,ct);
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(ReservationState.Expired,(await quota.FindAsync(shortRequest,ct))!.Reservation.State);
        await using(var c=await source.OpenConnectionAsync(ct))
        await using(var tx=await c.BeginTransactionAsync(ct))
        {
            await Fails(409,()=>quota.CommitForPublicationAsync(c,tx,shortHold,1,ct));
            await tx.RollbackAsync(ct);
        }
        await quota.ReleaseAsync(scope,shortHold.Id,ct);
        // Real revocation invalidates the actor, including trusted worker calls.
        var device=await identity.EnrollApprovedDeviceAsync(actor,Guid.NewGuid(),"publication-revoked-fixture",ct);
        var revoked=await Require(identity,device,ct);
        await identity.RevokeDeviceAsync(actor,device.DeviceId,ct);
        await using(var c=await source.OpenConnectionAsync(ct))
        await using(var tx=await c.BeginTransactionAsync(ct))
        {
            await Fails(403,()=>auth.RequirePublicationAsync(c,tx,revoked,scope,"compression.create",original.Id,ct));
            await tx.RollbackAsync(ct);
        }
    }
    private static async Task RuntimeRoleAsync(NpgsqlDataSource migrationSource,string connection,Guid serverId,ManualClock clock,CancellationToken ct)
    {
        // Fresh disposable CI database only; a random login role avoids collisions.
        var name="marb_security_fixture_"+Guid.NewGuid().ToString("N");
        var secret=IdentityRules.NewToken();
        var quoted=new NpgsqlCommandBuilder().QuoteIdentifier(name);
        await using(var c=await migrationSource.OpenConnectionAsync(ct))
        {
            await using(var cmd=new NpgsqlCommand("CREATE ROLE "+quoted+" LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS PASSWORD '"+secret+"'",c))
                await cmd.ExecuteNonQueryAsync(ct);
        }
        // Use the actual accepted core grant operator, not a fixture-only
        // approximation. TLS startup has already applied core.002.
        await CoreDatabasePrivileges.GrantAsync(migrationSource,serverId,name,ct);
        await Fails(409,()=>SecurityDatabasePrivileges.GrantAsync(migrationSource,Guid.NewGuid(),name,ct));
        await Fails(409,()=>SecurityDatabasePrivileges.VerifyRuntimeAsync(migrationSource,serverId,ct));
        var cfg=new NpgsqlConnectionStringBuilder(connection){Username=name,Password=secret,Pooling=false};
        await using var runtime=NpgsqlDataSource.Create(cfg.ConnectionString);
        await Fails(503,()=>SecurityDatabasePrivileges.VerifyRuntimeAsync(runtime,serverId,ct));
        await SecurityDatabasePrivileges.GrantAsync(migrationSource,serverId,name,ct);
        await SecurityDatabasePrivileges.GrantAsync(migrationSource,serverId,name,ct);
        await CoreDatabasePrivileges.VerifyRuntimeAsync(runtime,serverId,ct);
        await SecurityDatabasePrivileges.VerifyRuntimeAsync(runtime,serverId,ct);
        await Fails(409,()=>SecurityDatabasePrivileges.VerifyRuntimeAsync(runtime,Guid.NewGuid(),ct));
        // Even column-level audit changes and grant delegation are outside the runtime allowlist.
        await using(var ownerConnection=await migrationSource.OpenConnectionAsync(ct))
        {
            await using(var cmd=new NpgsqlCommand("GRANT UPDATE(action) ON marb_identity.audit TO "+quoted,ownerConnection))
                await cmd.ExecuteNonQueryAsync(ct);
            await Fails(409,()=>SecurityDatabasePrivileges.VerifyRuntimeAsync(runtime,serverId,ct));
            await Fails(409,()=>SecurityDatabasePrivileges.GrantAsync(migrationSource,serverId,name,ct));
            await using(var cmd=new NpgsqlCommand("REVOKE UPDATE(action) ON marb_identity.audit FROM "+quoted,ownerConnection))
                await cmd.ExecuteNonQueryAsync(ct);
            await using(var cmd=new NpgsqlCommand("REVOKE SELECT ON marb_identity.audit FROM "+quoted,ownerConnection))
                await cmd.ExecuteNonQueryAsync(ct);
            await Fails(503,()=>SecurityDatabasePrivileges.VerifyRuntimeAsync(runtime,serverId,ct));
        }
        await SecurityDatabasePrivileges.GrantAsync(migrationSource,serverId,name,ct);
        await SecurityDatabasePrivileges.VerifyRuntimeAsync(runtime,serverId,ct);
        await using(var c=await runtime.OpenConnectionAsync(ct))
        {
            await using(var cmd=new NpgsqlCommand("SELECT current_user",c))
                Assert.Equal(name,(string)(await cmd.ExecuteScalarAsync(ct))!);
            foreach(var forbidden in new[]{"CREATE TABLE marb_identity.forbidden_fixture(id int)",
                "DELETE FROM marb_identity.audit WHERE false","UPDATE marb_identity.audit SET action='forbidden' WHERE false"})
            {
                await using var cmd=new NpgsqlCommand(forbidden,c);
                var fault=await Assert.ThrowsAsync<PostgresException>(()=>cmd.ExecuteNonQueryAsync(ct));
                Assert.Equal("42501",fault.SqlState);
            }
        }
        // Authenticate and mutate session/audit tables through the actual restricted role.
        var identity=new IdentityService(new IdentityDb(runtime),clock);
        clock.Advance(TimeSpan.FromMinutes(1));
        var token=await identity.LoginAsync("owner",Password,"restricted runtime fixture",Ip,ct);
        var p=await Require(identity,token,ct);
        Assert.Contains(await identity.ReadAuditAsync(p,0,100,ct),a=>a.Action=="session.login");
        // The new publication participants must work with the true deployment
        // role, including core catalog/outbox/job writes. Synthetic bytes only.
        var scope=new OwnerScope(p.HouseholdId,ScopeKind.PrivateUser,p.UserId);
        var db=new IdentityDb(runtime);
        var quota=new QuotaLedger(db,identity,new TestDisk{Free=10000},
            Options.Create(new QuotaOptions{Enabled=true,MinimumFreeBytes=100}),clock);
        await quota.SetLimitAsync(p,scope,1000,ct);
        var prior=await quota.GetUsageAsync(scope,ct);
        Assert.True(prior.EnforcementAvailable);
        var request=new ReservationRequest(scope,5,StorageClass.Derivative,"restricted-publication",TimeSpan.FromMinutes(2));
        var reserved=await quota.ReserveAsync(request,ct);
        var catalog=new PostgresAssetCatalog(runtime);
        var auth=new ResourceAuthorization(db,identity,catalog,clock);
        var original=await catalog.RegisterAsync(new(scope,"file","nextcloud","restricted-original",1,"ready",
            new string('b',64)),ct);
        var queue=new PostgresJobQueue(runtime);
        const string type="fixture.restricted.publication";
        var job=await queue.EnqueueAsync(new(type,scope,JsonSerializer.SerializeToElement(new{original.Id}),"restricted-job"),ct);
        var lease=await queue.TryLeaseAsync(Guid.NewGuid(),new[]{type},TimeSpan.FromMinutes(2),ct);
        Assert.NotNull(lease);
        Guid derivativeId;
        await using(var c=await runtime.OpenConnectionAsync(ct))
        await using(var tx=await c.BeginTransactionAsync(ct))
        {
            var current=await PostgresJobQueue.LockActiveForPublicationAsync(c,tx,lease!,ct);
            await auth.RequirePublicationAsync(c,tx,p,scope,"compression.create",original.Id,ct);
            Assert.NotNull(await PostgresAssetCatalog.GetForUpdateAsync(c,tx,scope,original.Id,ct));
            await quota.CommitForPublicationAsync(c,tx,reserved,3,ct);
            derivativeId=(await PostgresAssetCatalog.RegisterWithinAsync(c,tx,
                new(scope,"derivative","compression","restricted-result",3,"ready",new string('c',64)),ct)).Id;
            await auth.RequirePublicationAsync(c,tx,p,scope,"compression.create",original.Id,ct);
            await PostgresJobQueue.CompletePublicationAsync(c,tx,current,ct);
            await tx.CommitAsync(ct);
        }
        Assert.Equal(3L,(await quota.FindAsync(request,ct))!.ActualBytes);
        Assert.Equal(prior.DerivativeBytes+3,(await quota.GetUsageAsync(scope,ct)).DerivativeBytes);
        Assert.NotNull(await catalog.GetAsync(scope,derivativeId,ct));
        await queue.CancelAsync(scope,job.Id,ct);
        Assert.Equal(JobState.Succeeded,(await queue.GetAsync(scope,job.Id,ct))!.State);
        await identity.LogoutAsync(p,ct);
        Assert.Null(await identity.AuthenticateAsync(token.AccessToken,ct));
    }
    private static async Task<Principal> Require(IdentityService identity,SessionTokens tokens,CancellationToken ct)
    {
        var principal=await identity.AuthenticateAsync(tokens.AccessToken,ct);
        Assert.NotNull(principal);return principal!;
    }
    private static async Task Fails(int status,Func<Task> action)=>
        Assert.Equal(status,(await Assert.ThrowsAsync<MarbException>(action)).Status);

    private static async Task TlsHttpAsync(string connection,ManualClock clock,CancellationToken ct)
    {
        using var rsa=RSA.Create(2048);
        var req=new CertificateRequest("CN=localhost",rsa,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
        using var cert=req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1),DateTimeOffset.UtcNow.AddHours(1));
        await using var app=Program.Build(new[]{"--environment","Production"},new IMarbModule[]{
            new IdentityModule(),new AuthorizationModule(),new QuotaModule()
        },builder=>
        {
            builder.Configuration.AddInMemoryCollection(new Dictionary<string,string?>{
                ["ConnectionStrings:Marb"]=connection,["ConnectionStrings:MarbMigrations"]=null});
            builder.Services.AddSingleton<TimeProvider>(clock);
            builder.WebHost.ConfigureKestrel(o=>o.Listen(IPAddress.Loopback,0,l=>l.UseHttps(cert)));
        });
        await app.StartAsync(ct);
        var address=app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using var handler=new HttpClientHandler{AllowAutoRedirect=false,UseCookies=false,
            ServerCertificateCustomValidationCallback=(_,presented,_,_)=>presented is not null&&
                CryptographicOperations.FixedTimeEquals(cert.GetCertHash(HashAlgorithmName.SHA256),presented.GetCertHash(HashAlgorithmName.SHA256))};
        using var client=new HttpClient(handler){BaseAddress=new Uri(address),Timeout=TimeSpan.FromSeconds(15)};
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);deadline.CancelAfter(TimeSpan.FromSeconds(30));
        while(true)
        {
            using var ready=await client.GetAsync("/health/ready",deadline.Token);
            if(ready.IsSuccessStatusCode)break;
            await Task.Delay(100,deadline.Token);
        }
        using(var denied=await client.GetAsync("/api/v1/auth/me",ct))
            Assert.Equal(HttpStatusCode.Unauthorized,denied.StatusCode);
        using(var denied=await client.GetAsync("/api/v1/quotas",ct))
            Assert.Equal(HttpStatusCode.Unauthorized,denied.StatusCode);
        using(var form=await client.PostAsync("/api/v1/auth/login",
            new FormUrlEncodedContent(new Dictionary<string,string>{{"username","owner"},{"password",Password}}),ct))
            Assert.Equal(HttpStatusCode.UnsupportedMediaType,form.StatusCode);
        using(var cross=new HttpRequestMessage(HttpMethod.Post,"/api/v1/auth/login"))
        {
            cross.Headers.Add("Sec-Fetch-Site","cross-site");
            cross.Content=JsonContent.Create(new IdentityModule.LoginRequest("owner",Password,"fixture"));
            using var blocked=await client.SendAsync(cross,ct);
            Assert.Equal(HttpStatusCode.Forbidden,blocked.StatusCode);
        }
        using var login=await client.PostAsJsonAsync("/api/v1/auth/login",new IdentityModule.LoginRequest("owner",Password,"TLS fixture"),ct);
        Assert.Equal(HttpStatusCode.OK,login.StatusCode);
        Assert.True(login.Headers.CacheControl?.NoStore==true);
        var token=await login.Content.ReadFromJsonAsync<SessionTokens>(cancellationToken:ct);
        Assert.NotNull(token);
        using(var cookies=new HttpRequestMessage(HttpMethod.Get,"/api/v1/auth/me"))
        {
            cookies.Headers.Add("Cookie","marb="+token!.AccessToken);
            using var denied=await client.SendAsync(cookies,ct);
            Assert.Equal(HttpStatusCode.Unauthorized,denied.StatusCode);
        }
        client.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bearer",token!.AccessToken);
        using(var ok=await client.GetAsync("/api/v1/auth/me",ct))
        {
            Assert.Equal(HttpStatusCode.OK,ok.StatusCode);
            var json=await ok.Content.ReadAsStringAsync(ct);
            Assert.DoesNotContain("passwordHash",json);Assert.DoesNotContain("recovery",json);
        }
        using(var incomplete=new StringContent("{\"role\":\"admin\"}",System.Text.Encoding.UTF8,"application/json"))
        using(var rejected=await client.PutAsync("/api/v1/users/"+token.UserId+"/state",incomplete,ct))
            Assert.Equal(HttpStatusCode.BadRequest,rejected.StatusCode);
        using(var loggedOut=await client.PostAsync("/api/v1/auth/logout",null,ct))
            Assert.Equal(HttpStatusCode.NoContent,loggedOut.StatusCode);
        using(var denied=await client.GetAsync("/api/v1/auth/me",ct))
            Assert.Equal(HttpStatusCode.Unauthorized,denied.StatusCode);
        await app.StopAsync(ct);
    }

    private sealed class ManualClock:TimeProvider
    {
        private long ticks=DateTimeOffset.UtcNow.Ticks/10*10;
        public override DateTimeOffset GetUtcNow()=>new(Interlocked.Read(ref ticks),TimeSpan.Zero);
        public void Advance(TimeSpan delta)=>Interlocked.Add(ref ticks,delta.Ticks);
    }
    private sealed class TestDisk:IPhysicalSpaceProbe
    {
        public long? Free {get;set;}
        public long? AvailableBytes()=>Free;
    }
}

using System.Security.Cryptography;
using Microsoft.Extensions.Logging.Abstractions;
using Marb.Contracts;
using Marb.Modules.Photos;
using Marb.Persistence;
using Marb.Modules.Identity;
using Marb.Modules.Authorization;
using Marb.Modules.Quotas;
using Npgsql;
using Xunit;

public sealed class PostgresMetadataTests
{
    public static bool HasDisposableDatabase =>
        Environment.GetEnvironmentVariable("MARB_PHOTOS_TEST_DISPOSABLE")=="1"&&
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MARB_PHOTOS_TEST_CONNECTION"));
    [Fact(Skip="Requires a dedicated fresh disposable PostgreSQL database.",SkipUnless=nameof(HasDisposableDatabase))]
    public async Task IndexedScopePaginationDedupAndRestart()
    {
        var connection=Environment.GetEnvironmentVariable("MARB_PHOTOS_TEST_CONNECTION")!;
        if(!(new NpgsqlConnectionStringBuilder(connection).Database??"").StartsWith("marb_photos_test",StringComparison.Ordinal))
            throw new InvalidOperationException("Refusing non-disposable photo test database.");
        using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var ct=timeout.Token;
        await using var db=NpgsqlDataSource.Create(connection);
        await using(var check=db.CreateCommand("SELECT to_regnamespace('marb_photos') IS NULL AND to_regnamespace('marb_core') IS NULL"))
            Assert.True((bool)(await check.ExecuteScalarAsync(ct))!,"Use a fresh disposable database.");
        var migrations=new[]{MigrationRunner.CoreMigration(),MigrationRunner.IdempotencyMigration(),
            IdentityDb.Migration(),ResourceAuthorization.Migration(),ProviderCredentialStore.OwnershipMigration(),
            ProviderCredentialStore.CanonicalAccountMigration(),QuotaLedger.Migration(),QuotaLedger.ProviderCoverageMigration(),
            PostgresPhotoMetadata.Migration(),PostgresPhotoMetadata.CleanupMigration()};
        await new MigrationRunner(db).ApplyAsync(migrations,ct);
        await new MigrationRunner(db).ApplyAsync(migrations,ct);
        var store=new PostgresPhotoMetadata(db);
        var root=Guid.NewGuid();
        await store.BindRootAsync(root,true,ct);
        await Assert.ThrowsAsync<MarbException>(()=>store.BindRootAsync(Guid.NewGuid(),true,ct));
        var scope=new OwnerScope(Guid.NewGuid(),ScopeKind.PrivateUser,Guid.NewGuid());
        var other=scope with{ScopeId=Guid.NewGuid()};
        var capture=DateTimeOffset.UtcNow;
        var provider=Guid.NewGuid();
        Transfer Make(string hash,DateTimeOffset when,string name)=>new(Guid.NewGuid(),
            new(name,"image/jpeg",4,hash,when,when),provider,capture,4,Guid.NewGuid(),Guid.NewGuid(),
            Guid.NewGuid(),Guid.NewGuid(),true,true);
        var a=Make(new string('a',64),capture,"A.jpg");
        var b=Make(new string('b',64),capture,"B.jpg") with{Favorite=true};
        var c=Make(new string('c',64),capture.AddSeconds(-1),"C.jpg");
        foreach(var tr in new[]{a,b,c})await store.SaveAsync(scope,tr,ct);
        await store.SaveAsync(other,a,ct); // same synthetic hash/id in another private namespace
        Assert.Null(await store.ByAssetAsync(other,b.CatalogId!.Value,ct));
        Assert.Equal(a.Id,(await store.ByHashAsync(scope,a.Input.Sha256,ct))!.Id);
        await Assert.ThrowsAsync<MarbException>(()=>store.SaveAsync(scope,Make(a.Input.Sha256,capture,"dupe.jpg"),ct));
        await store.SaveReceiptAsync(scope,a.Id,new(a.Id,a.Input),ct);
        var album=new PhotoAlbum(Guid.NewGuid(),"Test",[b.CatalogId.Value]);
        await store.SaveAlbumAsync(scope,album,ct);
        // New data source proves DB durability independently of the first store instance.
        await using var reopened=NpgsqlDataSource.Create(connection);
        store=new PostgresPhotoMetadata(reopened);
        await store.BindRootAsync(root,false,ct);
        Assert.Equal(a.Id,(await store.GetReceiptAsync(scope,a.Id,ct))!.UploadId);
        var first=Assert.Single(await store.ListAsync(scope,long.MaxValue,Guid.Empty,1,null,null,null,ct));
        var next=await store.ListAsync(scope,first.CapturedAt.UtcTicks,first.Id,2,null,null,null,ct);
        Assert.Equal(2,next.Count);Assert.DoesNotContain(next,x=>x.Id==first.Id);
        Assert.Equal(c.CatalogId,next[^1].Id);
        Assert.Equal(b.CatalogId,Assert.Single(await store.ListAsync(scope,long.MaxValue,Guid.Empty,10,"B",true,album.AssetIds.ToArray(),ct)).Id);
        Assert.Equal(album.Id,Assert.Single(await store.AlbumsAsync(scope,ct)).Id);
        Assert.Empty(await store.AlbumsAsync(other,ct));
        var expired=new Transfer(Guid.NewGuid(),new("expired.jpg","image/jpeg",4,new string('d',64),capture,capture),
            provider,capture.AddHours(-25));
        await store.SaveAsync(scope,expired,ct);
        Assert.Contains(await store.CleanupCandidatesAsync(capture,100,ct),x=>x.Scope==scope&&x.Id==expired.Id);
        await store.DeferCleanupAsync(scope,expired.Id,capture.AddMinutes(5),ct);
        Assert.DoesNotContain(await store.CleanupCandidatesAsync(capture,100,ct),x=>x.Scope==scope&&x.Id==expired.Id);
        Assert.Contains(await store.CleanupCandidatesAsync(capture.AddMinutes(6),100,ct),x=>x.Scope==scope&&x.Id==expired.Id);

        // Real photo metadata AND core catalog, actual staged bytes, synthetic quota/provider only.
        // Reopen the gateway after an interrupted chunk and reconcile a lost provider response.
        var stageRoot=Directory.CreateTempSubdirectory("marb-photo-pg-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(stageRoot,"stage-id"),root.ToString("D"));
            File.WriteAllText(Path.Combine(stageRoot,"database-bound"),root.ToString("D"));
            var uploadScope=new OwnerScope(Guid.NewGuid(),ScopeKind.PrivateUser,Guid.NewGuid());
            var account=Guid.NewGuid();
            byte[] bytes=[2,4,6,8];
            var input=new PhotoStart("restart.jpg","image/jpeg",bytes.Length,
                Convert.ToHexStringLower(SHA256.HashData(bytes)),capture,capture);
            var options=new PhotoOptions{StagingRoot=stageRoot,ImmichOrigin="https://immich.invalid/"};
            var quotas=new TestQuotas();
            var catalog=new PostgresAssetCatalog(reopened);
            var handler=new ProviderHandler(account,bytes);
            using var http=new HttpClient(handler);
            var immich=new ImmichClient(http,options,new TestAccounts(uploadScope,account),NullLogger<ImmichClient>.Instance);
            var key=Guid.NewGuid();
            using(var journal=new PhotoJournal(options,store))
            {
                var service=new PhotoService(options,journal,immich,quotas,catalog,catalog,quotas);
                Assert.Equal(0L,(await service.StartAsync(uploadScope,key,input,ct)).Offset);
                await Assert.ThrowsAsync<MarbException>(()=>service.AppendAsync(uploadScope,key,0,2,new MemoryStream(bytes[..1]),ct));
                Assert.Equal(0L,(await service.StatusAsync(uploadScope,key,ct)).Offset);
                Assert.Equal(2L,(await service.AppendAsync(uploadScope,key,0,2,new MemoryStream(bytes[..2]),ct)).Offset);
            }
            await using var restartDb=NpgsqlDataSource.Create(connection);
            using(var journal=new PhotoJournal(options,new PostgresPhotoMetadata(restartDb)))
            {
                var restartedCatalog=new PostgresAssetCatalog(restartDb);
                var service=new PhotoService(options,journal,immich,quotas,restartedCatalog,restartedCatalog,quotas);
                Assert.Equal(2L,(await service.StatusAsync(uploadScope,key,ct)).Offset);
                await service.AppendAsync(uploadScope,key,2,2,new MemoryStream(bytes[2..]),ct);
                handler.FailNextUploadResponse=true;
                await Assert.ThrowsAsync<MarbException>(()=>service.FinishAsync(uploadScope,key,ct));
                var pending=(await journal.Metadata.GetAsync(uploadScope,key,ct))!;
                Assert.True(pending.ProviderAttempted);
                Assert.Null(pending.ProviderId);
                await journal.Metadata.SaveAsync(uploadScope,pending with{LeaseExpiresAt=DateTimeOffset.UtcNow.AddSeconds(-1)},ct);
                var finished=await service.FinishAsync(uploadScope,key,ct);
                Assert.True(finished.Verified);
                Assert.NotNull(finished.AssetId);
                var original=await restartedCatalog.GetAsync(uploadScope,finished.AssetId!.Value,ct);
                Assert.NotNull(original);
                Assert.Equal("ready",original.State);
                Assert.Equal(input.Sha256,original.ContentHash);
                Assert.Equal(input.Size,original.LogicalSizeBytes);
                Assert.Null(await restartedCatalog.GetAsync(other,finished.AssetId.Value,ct));
                Assert.False(File.Exists(PhotoJournal.DataPath(journal.Scope(uploadScope),key)));
                Assert.Equal(finished.AssetId,(await service.StartAsync(uploadScope,Guid.NewGuid(),input,ct)).AssetId);
                Assert.Equal(1,handler.Uploads);
                Assert.Equal(1,quotas.Commits);
                Assert.Equal(1,quotas.Releases);
            }
        }
        finally{Directory.Delete(stageRoot,true);}
        // The same named CI gate must also execute the real restricted database,
        // identity, quota and HTTPS gateway path, not just synthetic quota adapters.
        await PhotoRuntimeFixture.RunAsync(db,connection,root,ct);
    }
}

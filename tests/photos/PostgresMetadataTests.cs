using Marb.Contracts;
using Marb.Modules.Photos;
using Marb.Persistence;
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
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct=timeout.Token;
        await using var db=NpgsqlDataSource.Create(connection);
        await using(var check=db.CreateCommand("SELECT to_regnamespace('marb_photos') IS NULL AND to_regnamespace('marb_core') IS NULL"))
            Assert.True((bool)(await check.ExecuteScalarAsync(ct))!,"Use a fresh disposable database.");
        var migrations=new[]{MigrationRunner.CoreMigration(),PostgresPhotoMetadata.Migration(),PostgresPhotoMetadata.CleanupMigration()};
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
    }
}

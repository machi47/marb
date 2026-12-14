using System.Security.Cryptography;
using Marb.Contracts;
using Marb.Modules.Photos;
using Marb.Workers.Media;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

public sealed class CompressionSourceTests
{
    [Fact]
    public async Task OriginalReaderUsesActorCatalogAndConservativePolicy()
    {
        var root=Path.Combine(Path.GetTempPath(),"marb-photo-compression-"+Guid.NewGuid().ToString("N"));
        var scope=new OwnerScope(Guid.NewGuid(),ScopeKind.PrivateUser,Guid.NewGuid());
        var owner=Guid.NewGuid();byte[] bytes=[10,20,30,40];
        var actor=new Principal(scope.ScopeId,scope.HouseholdId,Guid.NewGuid(),["photos.download"],Guid.NewGuid());
        var options=new PhotoOptions{StagingRoot=root,ImmichOrigin="https://immich.invalid/"};
        var quota=new TestQuotas();var catalog=new TestCatalog();var handler=new ProviderHandler(owner,bytes);
        using var http=new HttpClient(handler);
        var client=new ImmichClient(http,options,new TestAccounts(scope,owner),NullLogger<ImmichClient>.Instance);
        var resolver=new ActorAccounts(actor,scope,owner);
        var ct=CancellationToken.None;
        try
        {
            using var journal=new PhotoJournal(options,new TestPhotoMetadata(root));
            var service=new PhotoService(options,journal,client,quota,catalog,catalog,quota);
            var id=Guid.NewGuid();
            var hash=Convert.ToHexStringLower(SHA256.HashData(bytes));
            await service.StartAsync(scope,id,new("fixture.jpg","image/jpeg",bytes.Length,hash,DateTimeOffset.UtcNow,DateTimeOffset.UtcNow),ct);
            await service.AppendAsync(scope,id,0,bytes.Length,new MemoryStream(bytes),ct);
            var result=await service.FinishAsync(scope,id,ct);
            var asset=(await catalog.GetAsync(scope,result.AssetId!.Value,ct))!;
            var reference=(await catalog.ResolveAsync(scope,asset.Id,"immich",ct))!;
            Assert.Equal("ready",asset.State);
            var source=new PhotoCompressionSource(journal,catalog,catalog,resolver,client);
            await using(var snapshot=await source.OpenOriginalAsync(actor,asset,reference,ct))
            {
                Assert.Equal(hash,await ImmichClient.HashAsync(snapshot.Content,bytes.Length,ct));
                Assert.Equal(hash,snapshot.Info.Sha256);
                Assert.True(snapshot.Info.HasPairedAssets);
                Assert.Equal(SourceFormat.Other,snapshot.Info.Format);
            }
            Assert.Equal(actor,resolver.LastActor);
            await Assert.ThrowsAsync<MarbException>(()=>source.OpenOriginalAsync(actor with{SessionId=Guid.NewGuid()},asset,reference,ct));
            await Assert.ThrowsAsync<CompressionFailure>(()=>source.OpenOriginalAsync(actor,asset with{Version=asset.Version+1},reference,ct));
            await Assert.ThrowsAsync<CompressionFailure>(()=>source.OpenOriginalAsync(actor,asset,Guid.NewGuid().ToString("D"),ct));
            handler.WrongOwner=true;
            await Assert.ThrowsAsync<MarbException>(()=>source.OpenOriginalAsync(actor,asset,reference,ct));
        }
        finally{if(Directory.Exists(root))Directory.Delete(root,true);}
    }

    private sealed class ActorAccounts(Principal admitted,OwnerScope allowed,Guid owner):IPhotoActorAccountResolver
    {
        public Principal? LastActor {get;private set;}
        public Task<PhotoMapping> ResolveForActorAsync(Principal actor,OwnerScope scope,string operation,Guid assetId,CancellationToken ct)
        {
            if(actor!=admitted||scope!=allowed||operation!="photos.download"||assetId==Guid.Empty)
                throw new MarbException(403,"denied","Synthetic actor is not admitted.");
            LastActor=actor;return Task.FromResult(new PhotoMapping(owner,"synthetic-key"));
        }
    }
}

using System.Security.Cryptography;
using Marb.Contracts;
using Marb.Modules.Photos;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

public sealed class RecoveryTests
{
    [Fact]
    public async Task LostQuotaResponseAndExpiredStageReleasesExactlyOnce()
    {
        var root=Path.Combine(Path.GetTempPath(),"marb-photo-cleanup-"+Guid.NewGuid().ToString("N"));
        var scope=new OwnerScope(Guid.NewGuid(),ScopeKind.PrivateUser,Guid.NewGuid());
        var owner=Guid.NewGuid();byte[] bytes=[1,2,3,4];
        var options=new PhotoOptions{StagingRoot=root,ImmichOrigin="https://immich.invalid/"};
        var quota=new TestQuotas{FailNextReserveResponse=true};
        var catalog=new TestCatalog();using var http=new HttpClient(new ProviderHandler(owner,bytes));
        var client=new ImmichClient(http,options,new TestAccounts(scope,owner),NullLogger<ImmichClient>.Instance);
        var ct=CancellationToken.None;
        try
        {
            using var journal=new PhotoJournal(options,new TestPhotoMetadata(root));
            var service=new PhotoService(options,journal,client,quota,catalog,catalog,quota);
            var id=Guid.NewGuid();var input=new PhotoStart("a.jpg","image/jpeg",4,Convert.ToHexStringLower(SHA256.HashData(bytes)),DateTimeOffset.UtcNow,DateTimeOffset.UtcNow);
            await Assert.ThrowsAsync<MarbException>(()=>service.StartAsync(scope,id,input,ct));
            var lost=(await journal.Metadata.GetAsync(scope,id,ct))!;
            Assert.True(lost.OriginalReservationAttempted);Assert.Null(lost.OriginalReservation);
            await journal.Metadata.SaveAsync(scope,lost with{LeaseExpiresAt=DateTimeOffset.UtcNow.AddSeconds(-1)},ct);
            Assert.Single(await journal.Metadata.CleanupCandidatesAsync(DateTimeOffset.UtcNow,10,ct));
            var result=await service.AbortAsync(scope,id,ct);
            Assert.True(result.Cancelled);Assert.Equal(1,quota.Releases);
            Assert.True((await service.AbortAsync(scope,id,ct)).Cancelled);Assert.Equal(1,quota.Releases);
            Assert.Empty(await journal.Metadata.CleanupCandidatesAsync(DateTimeOffset.UtcNow,10,ct));
            var next=await service.StartAsync(scope,Guid.NewGuid(),input,ct);
            Assert.NotEqual(id,next.Id);Assert.False(next.Cancelled);
        }
        finally{if(Directory.Exists(root))Directory.Delete(root,true);}
    }

    [Fact]
    public async Task ExpiredLostProviderResponseRecoversOnlyByVerifiedLookup()
    {
        var root=Path.Combine(Path.GetTempPath(),"marb-photo-expired-"+Guid.NewGuid().ToString("N"));
        var scope=new OwnerScope(Guid.NewGuid(),ScopeKind.PrivateUser,Guid.NewGuid());var owner=Guid.NewGuid();
        byte[] bytes=[2,4,6,8];
        var options=new PhotoOptions{StagingRoot=root,ImmichOrigin="https://immich.invalid/"};
        var quota=new TestQuotas();var catalog=new TestCatalog();var handler=new ProviderHandler(owner,bytes);
        using var http=new HttpClient(handler);
        var client=new ImmichClient(http,options,new TestAccounts(scope,owner),NullLogger<ImmichClient>.Instance);
        var ct=CancellationToken.None;
        try
        {
            using var journal=new PhotoJournal(options,new TestPhotoMetadata(root));
            var service=new PhotoService(options,journal,client,quota,catalog,catalog,quota);
            var id=Guid.NewGuid();var input=new PhotoStart("a.jpg","image/jpeg",bytes.Length,Convert.ToHexStringLower(SHA256.HashData(bytes)),DateTimeOffset.UtcNow,DateTimeOffset.UtcNow);
            await service.StartAsync(scope,id,input,ct);
            await service.AppendAsync(scope,id,0,bytes.Length,new MemoryStream(bytes),ct);
            handler.FailNextUploadResponse=true;
            await Assert.ThrowsAsync<MarbException>(()=>service.FinishAsync(scope,id,ct));
            var lost=(await journal.Metadata.GetAsync(scope,id,ct))!;
            Assert.True(lost.ProviderAttempted);Assert.Null(lost.ProviderId);
            await journal.Metadata.SaveAsync(scope,lost with{LeaseExpiresAt=DateTimeOffset.UtcNow.AddSeconds(-1)},ct);
            Assert.Empty(await journal.Metadata.CleanupCandidatesAsync(DateTimeOffset.UtcNow,10,ct));
            quota.ExpireCommit=true;handler.CorruptOriginal=true;
            await Assert.ThrowsAsync<MarbException>(()=>service.FinishAsync(scope,id,ct));
            Assert.Equal(0,quota.Commits);Assert.Equal(0,quota.Releases);
            handler.CorruptOriginal=false;
            var result=await service.FinishAsync(scope,id,ct);
            Assert.True(result.Verified);Assert.Equal(1,handler.Uploads);
            Assert.Equal(1,quota.Commits);Assert.Equal(1,quota.Releases);
        }
        finally{if(Directory.Exists(root))Directory.Delete(root,true);}
    }
}

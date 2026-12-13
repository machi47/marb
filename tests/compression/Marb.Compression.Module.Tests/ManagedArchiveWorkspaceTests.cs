using Marb.Contracts;
using Marb.Modules.Compression;
using Marb.Workers.Media;
using Xunit;

namespace Marb.Compression.Module.Tests;

public sealed class ManagedArchiveWorkspaceTests
{
    [Fact]
    public async Task ExclusiveRootHandlePreventsConcurrentManagedWritersAndRecovery()
    {
        string root=Directory.CreateTempSubdirectory("marb-managed-archive-").FullName;
        try
        {
            var ct=TestContext.Current.CancellationToken;
            var options=new CompressionStorageOptions(root,ManagedArchiveOnly:true);
            await using var first=new ManagedArchiveWorkspaceFence(options);
            await using var second=new ManagedArchiveWorkspaceFence(options);
            var id=Guid.NewGuid();
            var intent=new AttemptIntent(id,Guid.NewGuid(),
                new OwnerScope(Guid.NewGuid(),ScopeKind.PrivateUser,Guid.NewGuid()),
                1,Guid.NewGuid(),Guid.NewGuid(),id,false);
            await Assert.ThrowsAsync<CompressionFailure>(()=>second.FenceAndConfirmQuiescentAsync(intent,ct));
            var lease=await first.TryAcquireAsync(ct);
            Assert.NotNull(lease);
            try
            {
                Assert.Null(await second.TryAcquireAsync(ct));
                Assert.Null(await first.TryAcquireAsync(ct));
                Assert.True(await first.FenceAndConfirmQuiescentAsync(intent,ct));
            }
            finally{await lease!.DisposeAsync();}
            await using var later=await second.TryAcquireAsync(ct);
            Assert.NotNull(later);
            Assert.True(await second.FenceAndConfirmQuiescentAsync(intent,ct));
            Assert.True(File.Exists(Path.Combine(root,".managed-archive.writer.lock")));
        }
        finally{Directory.Delete(root,true);}
    }

    [Fact]
    public async Task ManagedFenceIsExplicitlyOptIn()
    {
        string root=Directory.CreateTempSubdirectory("marb-managed-disabled-").FullName;
        try
        {
            await using var fence=new ManagedArchiveWorkspaceFence(new(root));
            await Assert.ThrowsAsync<CompressionFailure>(async()=>{await fence.TryAcquireAsync(TestContext.Current.CancellationToken);});
        }
        finally{Directory.Delete(root,true);}
    }
}

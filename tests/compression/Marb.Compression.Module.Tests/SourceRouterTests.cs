using Marb.Contracts;
using Marb.Modules.Compression;
using Marb.Workers.Media;
using Xunit;

namespace Marb.Compression.Module.Tests;

public sealed class SourceRouterTests
{
    private static readonly OwnerScope Scope=new(Guid.NewGuid(),ScopeKind.PrivateUser,Guid.NewGuid());
    private static readonly Principal Actor=new(Scope.ScopeId,Scope.HouseholdId,Guid.NewGuid(),[],Guid.NewGuid());
    private static Asset Asset()=>new(Guid.NewGuid(),Scope,"photo","immich",16,"ready",
        new string('a',64),DateTimeOffset.UtcNow,DateTimeOffset.UtcNow,1);

    [Fact]
    public async Task CatalogRouterReauthorizesAndRejectsScopeOrVersionBeforeProviderOpen()
    {
        var asset=Asset();var catalog=new Catalog(asset);var auth=new Authorizer();var reader=new Reader();
        var source=new CatalogCompressionSource(catalog,catalog,auth,[reader]);
        var ct=TestContext.Current.CancellationToken;
        var wrong=Scope with{ScopeId=Guid.NewGuid()};
        await Assert.ThrowsAsync<MarbException>(()=>source.OpenAsync(Actor,wrong,asset.Id,1,ct));
        await Assert.ThrowsAsync<CompressionFailure>(()=>source.OpenAsync(Actor,Scope,asset.Id,2,ct));
        Assert.Equal(0,reader.Opens);
        auth.AllowSource=false;
        await Assert.ThrowsAsync<MarbException>(()=>source.OpenAsync(Actor,Scope,asset.Id,1,ct));
        Assert.Equal(0,reader.Opens);
        auth.AllowSource=true;
        await using var snapshot=await source.OpenAsync(Actor,Scope,asset.Id,1,ct);
        Assert.Equal(1,reader.Opens);
        Assert.Equal(16,snapshot.Info.Bytes);
        Assert.Equal("internal-ref",reader.Reference);
        Assert.Contains("compression.create",auth.Operations);
        Assert.Contains("photos.download",auth.Operations);
    }

    [Fact]
    public async Task MismatchedProviderSnapshotIsDisposed()
    {
        var asset=Asset();var catalog=new Catalog(asset);var reader=new Reader{WrongHash=true};
        var source=new CatalogCompressionSource(catalog,catalog,new Authorizer(),[reader]);
        await Assert.ThrowsAsync<CompressionFailure>(()=>source.OpenAsync(Actor,Scope,asset.Id,1,
            TestContext.Current.CancellationToken));
        Assert.NotNull(reader.Content);
        Assert.False(reader.Content!.CanRead);
    }

    private sealed class Reader:ICompressionProviderSource
    {
        public string Provider=>"immich";
        public int Opens;
        public string? Reference;
        public bool WrongHash;
        public MemoryStream? Content;
        public Task<SourceSnapshot> OpenOriginalAsync(Principal actor,Asset asset,string providerReference,CancellationToken ct)
        {
            Opens++;Reference=providerReference;Content=new MemoryStream(new byte[16],false);
            return Task.FromResult(new SourceSnapshot(Content,new(16,new string(WrongHash?'b':'a',64),
                SourceFormat.Other,DateTimeOffset.UtcNow)));
        }
    }
    private sealed class Authorizer:IResourceAuthorizer
    {
        public bool AllowSource=true;
        public List<string> Operations=[];
        public ValueTask<bool> AuthorizeAsync(Principal principal,OwnerScope scope,string operation,Guid? resourceId,CancellationToken ct)
        {
            Operations.Add(operation);
            return ValueTask.FromResult(scope==Scope&&principal==Actor&&
                (operation=="compression.create"||operation=="photos.download"&&AllowSource));
        }
    }
    private sealed class Catalog(Asset value):IAssetCatalog,IProviderAssetResolver
    {
        public Task<Asset?> GetAsync(OwnerScope scope,Guid id,CancellationToken ct)=>
            Task.FromResult<Asset?>(scope==value.OwnerScope&&id==value.Id?value:null);
        public Task<string?> ResolveAsync(OwnerScope scope,Guid id,string provider,CancellationToken ct)=>
            Task.FromResult<string?>(scope==value.OwnerScope&&id==value.Id&&provider==value.Provider?"internal-ref":null);
        public Task<Asset> RegisterAsync(AssetRegistration registration,CancellationToken ct)=>throw new NotSupportedException();
        public Task<Asset> UpdateAsync(OwnerScope scope,Guid id,long version,long size,string state,string? hash,CancellationToken ct)=>throw new NotSupportedException();
        public Task<Page<Asset>> ListAsync(OwnerScope scope,string? cursor,int limit,CancellationToken ct)=>throw new NotSupportedException();
        public Task<CatalogUsage> GetUsageAsync(OwnerScope scope,CancellationToken ct)=>throw new NotSupportedException();
    }
}

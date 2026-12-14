using System.Text.Json;
using Marb.Contracts;
using Marb.Modules.Photos;

// Only synthetic tests use the disk-backed substitute. Re-open across simulated
// process restarts; production DI always selects PostgresPhotoMetadata.
internal sealed class TestPhotoMetadata(string root):IPhotoMetadata
{
    private static readonly JsonSerializerOptions Json=new(JsonSerializerDefaults.Web);
    private string Dir(OwnerScope scope)
    {
        var path=Path.Combine(root,"test-metadata",scope.HouseholdId.ToString("N"),scope.ScopeId.ToString("N"));
        Directory.CreateDirectory(path);return path;
    }
    private string PathFor(OwnerScope scope,string kind,Guid id)=>Path.Combine(Dir(scope),kind+"-"+id.ToString("N")+".test");
    private static async Task<T?> Read<T>(string path,CancellationToken ct) where T:class =>
        File.Exists(path)?JsonSerializer.Deserialize<T>(await File.ReadAllTextAsync(path,ct),Json):null;
    private static async Task Write<T>(string path,T value,CancellationToken ct)
    {
        var temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try{await File.WriteAllTextAsync(temp,JsonSerializer.Serialize(value,Json),ct);File.Move(temp,path,true);}
        finally{File.Delete(temp);}
    }
    private async Task<List<T>> All<T>(OwnerScope scope,string kind,CancellationToken ct) where T:class
    {
        var list=new List<T>();
        foreach(var p in Directory.EnumerateFiles(Dir(scope),kind+"-*.test"))
            if(await Read<T>(p,ct) is T v)list.Add(v);
        return list;
    }
    public Task BindRootAsync(Guid id,bool mayInitialize,CancellationToken ct)=>Task.CompletedTask;
    public Task<Transfer?> GetAsync(OwnerScope s,Guid id,CancellationToken ct)=>Read<Transfer>(PathFor(s,"transfer",id),ct);
    public async Task<Transfer?> ByHashAsync(OwnerScope s,string hash,CancellationToken ct)=>
        (await All<Transfer>(s,"transfer",ct)).SingleOrDefault(x=>!x.Cancelled&&x.Input.Sha256==hash);
    public async Task<Transfer?> ByAssetAsync(OwnerScope s,Guid id,CancellationToken ct)=>
        (await All<Transfer>(s,"transfer",ct)).SingleOrDefault(x=>x.Verified&&x.CatalogId==id);
    public Task SaveAsync(OwnerScope s,Transfer t,CancellationToken ct)=>Write(PathFor(s,"transfer",t.Id),t,ct);
    public Task<StartReceipt?> GetReceiptAsync(OwnerScope s,Guid key,CancellationToken ct)=>Read<StartReceipt>(PathFor(s,"receipt",key),ct);
    public Task SaveReceiptAsync(OwnerScope s,Guid key,StartReceipt r,CancellationToken ct)=>Write(PathFor(s,"receipt",key),r,ct);
    public async Task<IReadOnlyList<PhotoItem>> ListAsync(OwnerScope s,long ticks,Guid after,int limit,string? query,bool? favorite,Guid[]? membership,CancellationToken ct)=>
        (await All<Transfer>(s,"transfer",ct)).Where(t=>t.Verified).Select(t=>t.Item)
        .Where(a=>(a.CapturedAt.UtcTicks<ticks||(a.CapturedAt.UtcTicks==ticks&&a.Id.CompareTo(after)>0))&&
            (string.IsNullOrEmpty(query)||a.Name.Contains(query,StringComparison.OrdinalIgnoreCase))&&
            (!favorite.HasValue||favorite==a.Favorite)&&(membership is null||membership.Contains(a.Id)))
        .OrderByDescending(a=>a.CapturedAt.UtcTicks).ThenBy(a=>a.Id).Take(limit).ToArray();
    public Task<PhotoAlbum?> GetAlbumAsync(OwnerScope s,Guid id,CancellationToken ct)=>Read<PhotoAlbum>(PathFor(s,"album",id),ct);
    public Task SaveAlbumAsync(OwnerScope s,PhotoAlbum a,CancellationToken ct)=>Write(PathFor(s,"album",a.Id),a,ct);
    public async Task<PhotoAlbum[]> AlbumsAsync(OwnerScope s,CancellationToken ct)=>
        (await All<PhotoAlbum>(s,"album",ct)).OrderBy(a=>a.Name,StringComparer.OrdinalIgnoreCase).ToArray();
    public async Task<IReadOnlyList<CleanupCandidate>> CleanupCandidatesAsync(DateTimeOffset now,int limit,CancellationToken ct)
    {
        var result=new List<CleanupCandidate>();
        var baseDir=Path.Combine(root,"test-metadata");
        if(!Directory.Exists(baseDir))return result;
        foreach(var household in Directory.EnumerateDirectories(baseDir))
        foreach(var user in Directory.EnumerateDirectories(household))
        {
            var scope=new OwnerScope(Guid.ParseExact(Path.GetFileName(household),"N"),ScopeKind.PrivateUser,Guid.ParseExact(Path.GetFileName(user),"N"));
            foreach(var tr in await All<Transfer>(scope,"transfer",ct))
            {
                var deferred=PathFor(scope,"defer",tr.Id);
                if(File.Exists(deferred)&&DateTimeOffset.Parse(await File.ReadAllTextAsync(deferred,ct))>now)continue;
                if(tr.CleanupPending&&(tr.Verified||tr.MayAbort&&(tr.Cancelled||tr.Expiry<=now)))result.Add(new(scope,tr.Id));
                if(result.Count>=limit)return result;
            }
        }
        return result;
    }
    public Task DeferCleanupAsync(OwnerScope scope,Guid id,DateTimeOffset retryAt,CancellationToken ct)=>
        File.WriteAllTextAsync(PathFor(scope,"defer",id),retryAt.ToString("O"),ct);
}

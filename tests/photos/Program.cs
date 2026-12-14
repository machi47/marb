using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Marb.Contracts;
using Marb.Modules.Photos;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

public sealed class PhotoQualification
{
[Fact]
public async Task StageRestartDedupQuotaCatalogAndScope()
{
var ct = CancellationToken.None;
var dir = Path.Combine(Path.GetTempPath(),"marb-photo-test-"+Guid.NewGuid().ToString("N"));
var scope = new OwnerScope(Guid.NewGuid(),ScopeKind.PrivateUser,Guid.NewGuid());
var other = scope with { ScopeId = Guid.NewGuid() };
var provider = Guid.NewGuid();
var fixture = new byte[] { 2,4,6,8,10,12,14,16 };
var checksum = Convert.ToHexStringLower(SHA256.HashData(fixture));
var input = new PhotoStart("synthetic.jpg","image/jpeg",fixture.Length,checksum,DateTimeOffset.UtcNow,DateTimeOffset.UtcNow);
var options = new PhotoOptions { StagingRoot = dir, ImmichOrigin = "https://immich.invalid/" };
var q = new TestQuotas();
var catalog = new TestCatalog();
var handler = new ProviderHandler(provider,fixture);
using var http = new HttpClient(handler);
var client = new ImmichClient(http,options,new TestAccounts(scope,provider),NullLogger<ImmichClient>.Instance);
var id = Guid.NewGuid();
try
{
    using (var journal = new PhotoJournal(options,new TestPhotoMetadata(dir)))
    {
        var service = new PhotoService(options,journal,client,q,catalog,catalog);
        var start = await service.StartAsync(scope,id,input,ct);
        Check(start.Offset==0 && !start.Verified,"initial state");
        await Fails(409,()=>service.AppendAsync(scope,id,0,4,new MemoryStream(fixture[..2]),ct));
        Check((await service.StatusAsync(scope,id,ct)).Offset==0,"interrupted chunk does not advance");
        await Fails(404,()=>service.StatusAsync(other,id,ct));
        await service.AppendAsync(scope,id,0,4,new MemoryStream(fixture[..4]),ct);
        await Fails(409,()=>service.AppendAsync(scope,id,0,4,new MemoryStream(fixture[..4]),ct));
        Check((await service.StatusAsync(scope,id,ct)).Offset==4,"replay does not append");
    }
    using (var journal = new PhotoJournal(options,new TestPhotoMetadata(dir)))
    {
        var service = new PhotoService(options,journal,client,q,catalog,catalog);
        Check((await service.StatusAsync(scope,id,ct)).Offset==4,"offset survives restart");
        await service.AppendAsync(scope,id,4,4,new MemoryStream(fixture[4..]),ct);
        handler.FailNextUploadResponse=true;
        await Fails(503,()=>service.FinishAsync(scope,id,ct));
        await Fails(409,()=>service.AbortAsync(scope,id,ct));
        var result = await service.FinishAsync(scope,id,ct);
        Check(result.Verified && result.AssetId.HasValue && handler.Uploads==2 && q.Commits==1,"lost provider response reconciled");
        var duplicate = await service.StartAsync(scope,Guid.NewGuid(),input,ct);
        Check(duplicate.AssetId==result.AssetId && handler.Uploads==2 && q.Commits==1,"scope dedup");
        await Fails(409,()=>service.StartAsync(scope,id,input with { Name="changed.jpg" },ct));
        var list = await service.ListAsync(scope,null,1,null,null,null,ct);
        Check(list.Items.Count==1 && list.Items[0].Sha256==checksum,"timeline and digest");
        Check((await service.ListAsync(other,null,1,null,null,null,ct)).Items.Count==0,"private timeline");
        var albumId = Guid.NewGuid();
        await service.PutAlbumAsync(scope,albumId,new("Test",[result.AssetId.Value]),ct);
        Check((await service.ListAsync(scope,null,5,null,null,albumId,ct)).Items.Count==1,"album membership");
        await Fails(404,()=>service.PutAlbumAsync(other,Guid.NewGuid(),new("Wrong scope",[result.AssetId.Value]),ct));
        await service.FavoriteAsync(scope,result.AssetId.Value,true,ct);
        Check((await service.ListAsync(scope,null,5,"synthetic",true,null,ct)).Items.Count==1,"favorite and filename search");
        using var media = await service.ReadAsync(scope,result.AssetId.Value,"original",null,ct);
        Check((await media.Content.ReadAsByteArrayAsync(ct)).SequenceEqual(fixture),"original byte equality");
        await Fails(404,()=>service.ReadAsync(other,result.AssetId.Value,"original",null,ct));

        var bad = Guid.NewGuid();
        await service.StartAsync(scope,bad,input with { Sha256=new string('a',64) },ct);
        await service.AppendAsync(scope,bad,0,fixture.Length,new MemoryStream(fixture),ct);
        await Fails(409,()=>service.FinishAsync(scope,bad,ct));
        Check(handler.Uploads==2,"wrong digest rejected before provider");
        Check((await service.AbortAsync(scope,bad,ct)).Cancelled,"stage cancellation");
        Check(!File.Exists(PhotoJournal.DataPath(journal.Scope(scope),bad)),"cancelled stage removed");
        Check((await service.StartAsync(scope,Guid.NewGuid(),input with { Sha256=new string('a',64) },ct)).Id!=bad,"new key after cancel");
    }
    Console.WriteLine("Photo synthetic qualification passed (fake upstream/quota/catalog, NOT device acceptance).");
}
finally { if(Directory.Exists(dir)) Directory.Delete(dir,true); }
}

static void Check(bool pass,string description) { if(!pass) throw new Exception("Failed: "+description); }
static async Task Fails(int status,Func<Task> action) {
    try { await action(); } catch(MarbException e) when(e.Status==status) { return; }
    throw new Exception("Expected HTTP "+status);
}

[Fact]
public async Task ProviderOwnerAndByteIntegrityFailClosed()
{
    var ct=CancellationToken.None;
    var scope=new OwnerScope(Guid.NewGuid(),ScopeKind.PrivateUser,Guid.NewGuid());
    var account=Guid.NewGuid();
    byte[] bytes=[1,2,3,4];
    var handler=new ProviderHandler(account,bytes);
    using var http=new HttpClient(handler);
    var client=new ImmichClient(http,new PhotoOptions { ImmichOrigin="https://immich.invalid/" },
        new TestAccounts(scope,account),NullLogger<ImmichClient>.Instance);
    var mapping=await client.OpenAsync(scope,account,"photos.upload",null,ct);
    var input=new PhotoStart("a.jpg","image/jpeg",bytes.Length,Convert.ToHexStringLower(SHA256.HashData(bytes)),DateTimeOffset.UtcNow,DateTimeOffset.UtcNow);
    await client.VerifyAsync(mapping,handler.AssetId,input,ct);
    handler.WrongOwner=true;
    await Fails(503,()=>client.VerifyAsync(mapping,handler.AssetId,input,ct));
    handler.WrongOwner=false;
    handler.CorruptOriginal=true;
    await Fails(409,()=>client.VerifyAsync(mapping,handler.AssetId,input,ct));
    handler.CorruptOriginal=false;
    await Fails(409,()=>client.VerifyAsync(mapping,handler.AssetId,input with {Size=3},ct));
    await Fails(503,()=>client.OpenAsync(scope,Guid.NewGuid(),"photos.upload",null,ct));
    await Fails(403,()=>client.OpenAsync(scope with {ScopeId=Guid.NewGuid()},null,"photos.upload",null,ct));
}

[Fact]
public async Task MotionPairRequiresTwoVerifiedOwnedAssetsAndReplays()
{
    var ct=CancellationToken.None;
    var root=Path.Combine(Path.GetTempPath(),"marb-photo-pair-"+Guid.NewGuid().ToString("N"));
    var scope=new OwnerScope(Guid.NewGuid(),ScopeKind.PrivateUser,Guid.NewGuid());
    var owner=Guid.NewGuid();
    var opts=new PhotoOptions{StagingRoot=root,ImmichOrigin="https://immich.invalid/"};
    var handler=new PairHandler(owner);
    using var http=new HttpClient(handler);
    var client=new ImmichClient(http,opts,new TestAccounts(scope,owner),NullLogger<ImmichClient>.Instance);
    var quotas=new TestQuotas();var catalog=new TestCatalog();
    try
    {
        Guid still,video,other;
        using(var journal=new PhotoJournal(opts,new TestPhotoMetadata(root)))
        {
            var service=new PhotoService(opts,journal,client,quotas,catalog,catalog);
            async Task<Guid> Upload(string name,string mime,byte[] bytes)
            {
                var id=Guid.NewGuid();
                await service.StartAsync(scope,id,new(name,mime,bytes.Length,Convert.ToHexStringLower(SHA256.HashData(bytes)),DateTimeOffset.UtcNow,DateTimeOffset.UtcNow),ct);
                await service.AppendAsync(scope,id,0,bytes.Length,new MemoryStream(bytes),ct);
                return (await service.FinishAsync(scope,id,ct)).AssetId!.Value;
            }
            still=await Upload("still.jpg","image/jpeg",[1,2,3]);
            video=await Upload("motion.mov","video/quicktime",[4,5,6]);
            other=await Upload("other.mov","video/quicktime",[7,8,9]);
            await Fails(409,()=>service.LinkMotionAsync(scope,video,still,ct));
            await Fails(404,()=>service.LinkMotionAsync(scope,still,Guid.NewGuid(),ct));
            handler.LoseLinkResponse=true;
            await Fails(503,()=>service.LinkMotionAsync(scope,still,video,ct));
            Check((await service.GetAsync(scope,still,ct)).MotionVideoAssetId is null,"unknown provider link is not reported committed");
            await Fails(409,()=>service.LinkMotionAsync(scope,still,other,ct));
        }
        using(var journal=new PhotoJournal(opts,new TestPhotoMetadata(root)))
        {
            var service=new PhotoService(opts,journal,client,quotas,catalog,catalog);
            var result=await service.LinkMotionAsync(scope,still,video,ct);
            Check(result.MotionVideoAssetId==video&&handler.LinkWrites==1,"durable pair intent reconciled without second write");
            await Fails(409,()=>service.LinkMotionAsync(scope,still,other,ct));
            await Fails(404,()=>service.LinkMotionAsync(scope with {ScopeId=Guid.NewGuid()},still,video,ct));
            Check(quotas.Commits==3,"each original charged once, association adds no payload");
        }
    }
    finally{if(Directory.Exists(root))Directory.Delete(root,true);}
}
}
sealed class PairHandler(Guid owner):HttpMessageHandler
{
    private readonly Dictionary<Guid,byte[]> assets=[];
    private readonly Dictionary<Guid,Guid> links=[];
    public bool LoseLinkResponse;
    public int LinkWrites;
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken ct)
    {
        var path=req.RequestUri!.AbsolutePath;
        if(path=="/api/server/version")return Json(new {major=3,minor=4,patch=2});
        if(path=="/api/users/me")return Json(new {id=owner,isAdmin=false});
        if(path=="/api/assets"&&req.Method==HttpMethod.Post)
        {
            var part=((MultipartFormDataContent)req.Content!).Single(x=>x.Headers.ContentDisposition!.Name!.Trim('"')=="assetData");
            var bytes=await part.ReadAsByteArrayAsync(ct);var id=Guid.NewGuid();assets.Add(id,bytes);
            return Json(new {id,status="created"});
        }
        var parts=path.Split('/',StringSplitOptions.RemoveEmptyEntries);
        if(parts.Length>=3&&parts[0]=="api"&&parts[1]=="assets"&&Guid.TryParse(parts[2],out var asset)&&assets.TryGetValue(asset,out var content))
        {
            if(parts.Length==4&&parts[3]=="original")return new(HttpStatusCode.OK){Content=new ByteArrayContent(content)};
            if(req.Method==HttpMethod.Patch)
            {
                using var body=System.Text.Json.JsonDocument.Parse(await req.Content!.ReadAsStringAsync(ct));
                var video=body.RootElement.GetProperty("livePhotoVideoId").GetGuid();
                if(!assets.ContainsKey(video))return new(HttpStatusCode.NotFound);
                links[asset]=video;LinkWrites++;
                if(LoseLinkResponse){LoseLinkResponse=false;throw new HttpRequestException("lost synthetic link response");}
            }
            return Json(new {ownerId=owner,isTrashed=false,isOffline=false,livePhotoVideoId=links.TryGetValue(asset,out var linked)?(Guid?)linked:null});
        }
        return new(HttpStatusCode.NotFound);
    }
    private static HttpResponseMessage Json(object o)=>new(HttpStatusCode.OK){Content=JsonContent.Create(o)};
}
sealed class ProviderHandler(Guid owner,byte[] fixture):HttpMessageHandler
{
    public int Uploads; public bool FailNextUploadResponse, WrongOwner, CorruptOriginal;
    private readonly Guid asset = Guid.NewGuid();
    public Guid AssetId => asset;
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
    {
        var path=request.RequestUri!.AbsolutePath;
        if(path=="/api/server/version") return Json(new {major=3,minor=4,patch=2});
        if(!request.Headers.TryGetValues("x-api-key",out var values) || values.Single()!="synthetic-key")
            return new(HttpStatusCode.Forbidden);
        if(path=="/api/users/me") return Json(new {id=owner,isAdmin=false});
        if(path=="/api/assets/bulk-upload-check" && request.Method==HttpMethod.Post)
        {
            using var doc=System.Text.Json.JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var query=doc.RootElement.GetProperty("assets")[0];
            if(query.GetProperty("checksum").GetString()!=Convert.ToHexStringLower(SHA1.HashData(fixture)))
                return new(HttpStatusCode.BadRequest);
            return Json(new {results=new[]{new{id=query.GetProperty("id").GetString(),action="reject",reason="duplicate",assetId=asset,isTrashed=false}}});
        }
        if(path=="/api/assets" && request.Method==HttpMethod.Post)
        {
            var parts=(MultipartFormDataContent)request.Content!;
            var data=parts.Single(x=>x.Headers.ContentDisposition!.Name!.Trim('"')=="assetData");
            if(!(await data.ReadAsByteArrayAsync(ct)).SequenceEqual(fixture)) throw new Exception("Multipart changed bytes");
            Uploads++;
            if(FailNextUploadResponse){FailNextUploadResponse=false;throw new HttpRequestException("synthetic lost response");}
            return Json(new {id=asset,status=Uploads==1?"created":"duplicate"});
        }
        if(path==$"/api/assets/{asset:D}" && request.Method==HttpMethod.Patch)
            return Json(new {isFavorite=true});
        if(path==$"/api/assets/{asset:D}") return Json(new {ownerId=WrongOwner?Guid.Empty:owner,isTrashed=false,isOffline=false});
        if(path==$"/api/assets/{asset:D}/original")
            return new(HttpStatusCode.OK) {Content=new ByteArrayContent(CorruptOriginal?fixture.Select(b=>(byte)(b^1)).ToArray():fixture)};
        return new(HttpStatusCode.NotFound);
    }
    private static HttpResponseMessage Json(object value)=>new(HttpStatusCode.OK){Content=JsonContent.Create(value)};
}
sealed class TestQuotas:IQuotaReservations,IPhotoExpiredQuotaRecovery
{
    private readonly Dictionary<Guid,Reservation> rows=[];
    public int Commits;
    public int Releases;
    public bool FailNextReserveResponse;
    public bool ExpireCommit;
    public Task<Reservation> RecoverAsync(OwnerScope scope,Guid id,long bytes,CancellationToken ct)
    {
        ExpireCommit=false;return CommitAsync(scope,id,bytes,ct);
    }
    public Task<Reservation> ReserveAsync(ReservationRequest r,CancellationToken ct)
    {
        var existing=rows.Values.SingleOrDefault(x=>x.Scope==r.Scope && x.IdempotencyKey==r.IdempotencyKey);
        if(existing is not null) return Task.FromResult(existing);
        var row=new Reservation(Guid.NewGuid(),r.Scope,r.Bytes,r.Class,DateTimeOffset.UtcNow+r.Lifetime,ReservationState.Pending,r.IdempotencyKey);
        rows.Add(row.Id,row);
        if(FailNextReserveResponse){FailNextReserveResponse=false;throw new MarbException(503,"lost_reservation","Synthetic lost response.");}
        return Task.FromResult(row);
    }
    public Task<Reservation> CommitAsync(OwnerScope scope,Guid id,long actualBytes,CancellationToken ct)
    {
        var row=rows[id]; if(row.Scope!=scope||row.Bytes!=actualBytes)throw new Exception("quota scope or length");
        if(ExpireCommit)throw new MarbException(409,"expired","Synthetic expired reservation.");
        if(row.State==ReservationState.Pending){Commits++;row=row with {State=ReservationState.Committed};rows[id]=row;}
        return Task.FromResult(row);
    }
    public Task<Reservation> ReleaseAsync(OwnerScope scope,Guid id,CancellationToken ct)
    {
        var row=rows[id];if(row.Scope!=scope)throw new Exception("quota scope");
        if(row.State!=ReservationState.Released)Releases++;
        row=row with {State=ReservationState.Released};rows[id]=row;return Task.FromResult(row);
    }
    public Task<StorageUsage> GetUsageAsync(OwnerScope scope,CancellationToken ct)=>
        Task.FromResult(new StorageUsage(scope,null,0,0,0,0,long.MaxValue,true));
}
sealed class TestAccounts(OwnerScope allowed,Guid account):IPhotoAccountResolver
{
    public Task<PhotoMapping> ResolveAsync(OwnerScope scope,string operation,Guid? id,CancellationToken ct)=>
        scope==allowed ? Task.FromResult(new PhotoMapping(account,"synthetic-key")) : throw new MarbException(403,"forbidden","Wrong scope.");
}
sealed class TestCatalog:IAssetCatalog,IProviderAssetResolver
{
    private readonly Dictionary<(OwnerScope,string),Asset> rows=[];
    public Task<Asset> RegisterAsync(AssetRegistration r,CancellationToken ct)
    {
        var key=(r.OwnerScope,r.ProviderReference);
        if(!rows.TryGetValue(key,out var a))
        {
            a=new Asset(Guid.NewGuid(),r.OwnerScope,r.Kind,r.Provider,r.LogicalSizeBytes,r.State,r.ContentHash,DateTimeOffset.UtcNow,DateTimeOffset.UtcNow,1);
            rows.Add(key,a);
        }
        return Task.FromResult(a);
    }
    public Task<string?> ResolveAsync(OwnerScope scope,Guid id,string provider,CancellationToken ct)=>
        Task.FromResult(rows.Where(x=>x.Key.Item1==scope&&x.Value.Id==id&&x.Value.Provider==provider).Select(x=>x.Key.Item2).SingleOrDefault());
    public Task<Asset?> GetAsync(OwnerScope scope,Guid id,CancellationToken ct)=>Task.FromResult(rows.Values.SingleOrDefault(x=>x.OwnerScope==scope && x.Id==id));
    public Task<Asset> UpdateAsync(OwnerScope scope,Guid id,long version,long size,string state,string? hash,CancellationToken ct)=>throw new NotSupportedException();
    public Task<Page<Asset>> ListAsync(OwnerScope scope,string? cursor,int limit,CancellationToken ct)=>throw new NotSupportedException();
    public Task<CatalogUsage> GetUsageAsync(OwnerScope scope,CancellationToken ct)=>throw new NotSupportedException();
}

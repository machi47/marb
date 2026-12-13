using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Marb.Modules.Photos;

/// Test-only synthetic upstream, served over real loopback HTTP. Production always
/// calls pinned Immich with its actual HTTP client; no fixture code enters the module.
internal sealed class PhotoFixtureEngine : IAsyncDisposable
{
    internal sealed record Account(Guid Id,string Key);
    private sealed record Item(Guid Id,Guid Owner,byte[] Bytes,bool Favorite);
    private readonly WebApplication? app;
    public Uri Origin {get;}
    public Account Owner {get;}
    public Account Member {get;}
    private PhotoFixtureEngine(WebApplication? app,Uri origin,Account owner,Account member)
    {this.app=app;Origin=origin;Owner=owner;Member=member;}
    public static async Task<PhotoFixtureEngine> StartAsync(CancellationToken ct)
    {
        if(Environment.GetEnvironmentVariable("MARB_PHOTOS_LIVE_DISPOSABLE")=="1")
            return await StartLiveAsync(ct);
        if(Environment.GetEnvironmentVariable("MARB_PHOTOS_LIVE_ORIGIN") is not null)
            throw new InvalidOperationException("Live fixture requires explicit disposable opt-in.");
        Account NewAccount()=>new(Guid.NewGuid(),Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
        var owner=NewAccount();var member=NewAccount();
        var accounts=new[]{owner,member};
        var rows=new ConcurrentDictionary<Guid,Item>();
        var builder=WebApplication.CreateBuilder(new WebApplicationOptions{Args=[]});
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(o=>o.Listen(IPAddress.Loopback,0));
        var app=builder.Build();
        app.MapGet("/api/server/version",()=>Results.Json(new{major=3,minor=4,patch=2}));
        Account? Auth(HttpContext http)
        {
            if(!http.Request.Headers.TryGetValue("x-api-key",out var value)||value.Count!=1)return null;
            return accounts.SingleOrDefault(x=>x.Key==value[0]);
        }
        Item? Get(HttpContext http,Guid id)=>Auth(http) is Account account&&rows.TryGetValue(id,out var item)&&item.Owner==account.Id?item:null;
        app.MapGet("/api/users/me",(HttpContext http)=>Auth(http) is Account account?
            Results.Json(new{id=account.Id,isAdmin=false}):Results.StatusCode(401));
        app.MapPost("/api/assets",async (HttpContext http)=>
        {
            if(Auth(http) is not Account account)return Results.StatusCode(401);
            var form=await http.Request.ReadFormAsync(http.RequestAborted);
            var file=form.Files.GetFile("assetData");
            if(file is null||file.Length is <=0 or >1048576)return Results.BadRequest();
            using var buffer=new MemoryStream();
            await file.CopyToAsync(buffer,http.RequestAborted);
            var bytes=buffer.ToArray();
            var same=rows.Values.FirstOrDefault(x=>x.Owner==account.Id&&x.Bytes.SequenceEqual(bytes));
            if(same is not null)return Results.Json(new{id=same.Id,status="duplicate"});
            var id=Guid.NewGuid();rows.TryAdd(id,new(id,account.Id,bytes,false));
            return Results.Json(new{id,status="created"});
        });
        app.MapGet("/api/assets/{id:guid}",(HttpContext http,Guid id)=>Get(http,id) is Item item?
            Results.Json(new{ownerId=item.Owner,isOffline=false,isTrashed=false,livePhotoVideoId=(Guid?)null,isFavorite=item.Favorite}):Results.NotFound());
        app.MapGet("/api/assets/{id:guid}/original",(HttpContext http,Guid id)=>Get(http,id) is Item item?
            Results.File(item.Bytes,"image/png",enableRangeProcessing:true):Results.NotFound());
        app.MapPatch("/api/assets/{id:guid}",async (HttpContext http,Guid id)=>
        {
            if(Get(http,id) is not Item item)return Results.NotFound();
            using var json=await JsonDocument.ParseAsync(http.Request.Body,cancellationToken:http.RequestAborted);
            if(!json.RootElement.TryGetProperty("isFavorite",out var favorite)||favorite.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                return Results.BadRequest();
            var next=item with{Favorite=favorite.GetBoolean()};rows[id]=next;
            return Results.Json(new{isFavorite=next.Favorite});
        });
        try
        {
            await app.StartAsync(ct);
            var address=app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            return new PhotoFixtureEngine(app,new Uri(address),owner,member);
        }
        catch{await app.DisposeAsync();throw;}
    }
    // The external runner owns the fresh, digest-pinned engine and both accounts.
    // Never use household data or accept a non-loopback endpoint.
    private static async Task<PhotoFixtureEngine> StartLiveAsync(CancellationToken ct)
    {
        if(!Uri.TryCreate(Environment.GetEnvironmentVariable("MARB_PHOTOS_LIVE_ORIGIN"),UriKind.Absolute,out var origin)||
            origin.Scheme!="http"||origin.Host!="127.0.0.1"||origin.IsDefaultPort||
            origin.AbsolutePath!="/"||origin.UserInfo.Length!=0||origin.Query.Length!=0||origin.Fragment.Length!=0)
            throw new InvalidOperationException("Expected a disposable loopback Immich origin.");
        Account Read(string prefix)
        {
            if(!Guid.TryParse(Environment.GetEnvironmentVariable(prefix+"_ID"),out var id)||id==Guid.Empty||
                Environment.GetEnvironmentVariable(prefix+"_KEY") is not {Length:>0 and <=1024} secret||
                secret.Any(char.IsControl))
                throw new InvalidOperationException("Missing disposable provider account.");
            return new(id,secret);
        }
        var owner=Read("MARB_PHOTOS_LIVE_OWNER");
        var member=Read("MARB_PHOTOS_LIVE_MEMBER");
        if(owner.Id==member.Id||owner.Key==member.Key)throw new InvalidOperationException("Expected two distinct provider accounts.");
        using var handler=new HttpClientHandler{UseProxy=false,AllowAutoRedirect=false,UseCookies=false};
        using var client=new HttpClient(handler){BaseAddress=origin,Timeout=TimeSpan.FromSeconds(15)};
        async Task<JsonDocument> ReadJson(string path,Account? account)
        {
            using var request=new HttpRequestMessage(HttpMethod.Get,path);
            if(account is not null)request.Headers.Add("x-api-key",account.Key);
            using var response=await client.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,ct);
            if(!response.IsSuccessStatusCode)throw new InvalidOperationException("Live fixture endpoint rejected: "+path);
            await using var stream=await response.Content.ReadAsStreamAsync(ct);
            using var buffer=new MemoryStream();
            var chunk=new byte[4096];
            int count;
            while((count=await stream.ReadAsync(chunk,ct))!=0)
            {
                if(buffer.Length+count>1024*1024)throw new InvalidOperationException("Unexpected fixture response size.");
                buffer.Write(chunk,0,count);
            }
            return JsonDocument.Parse(buffer.ToArray());
        }
        using(var version=await ReadJson("/api/server/version",null))
        {
            var v=version.RootElement;
            if(v.GetProperty("major").GetInt32()!=3||v.GetProperty("minor").GetInt32()!=4||v.GetProperty("patch").GetInt32()!=2)
                throw new InvalidOperationException("Provider version differs from adapter pin.");
        }
        foreach(var account in new[]{owner,member})
        {
            using var me=await ReadJson("/api/users/me",account);
            if(me.RootElement.GetProperty("id").GetGuid()!=account.Id||
                me.RootElement.GetProperty("isAdmin").GetBoolean())
                throw new InvalidOperationException("Provider account identity or privilege mismatch.");
            foreach(var trashed in new[]{"false","true"})
            {
                using var stats=await ReadJson("/api/assets/statistics?isTrashed="+trashed,account);
                if(stats.RootElement.GetProperty("total").GetInt64()!=0)
                    throw new InvalidOperationException("Live fixture requires fresh empty accounts.");
            }
        }
        return new PhotoFixtureEngine(null,origin,owner,member);
    }
    public async ValueTask DisposeAsync()
    {
        if(app is null)return;
        try{await app.StopAsync();}finally{await app.DisposeAsync();}
    }
}

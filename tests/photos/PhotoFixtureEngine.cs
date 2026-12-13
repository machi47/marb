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
    private readonly WebApplication app;
    public Uri Origin {get;}
    public Account Owner {get;}
    public Account Member {get;}
    private PhotoFixtureEngine(WebApplication app,Uri origin,Account owner,Account member)
    {this.app=app;Origin=origin;Owner=owner;Member=member;}
    public static async Task<PhotoFixtureEngine> StartAsync(CancellationToken ct)
    {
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
    public async ValueTask DisposeAsync(){try{await app.StopAsync();}finally{await app.DisposeAsync();}}
}

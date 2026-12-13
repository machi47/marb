using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Marb.Contracts;
using Marb.Core;
using Marb.Modules.Authorization;
using Marb.Modules.Identity;
using Marb.Modules.Photos;
using Marb.Modules.Quotas;
using Marb.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Xunit;

internal static class PhotoRuntimeFixture
{
    private const string Password="synthetic photo fixture password 2026";
    private static readonly JsonSerializerOptions Json=new(JsonSerializerDefaults.Web);
    private const string Base="/api/v1/photos";
    // A deterministic, valid 16x16 RGB PNG. Both accounts deliberately upload identical bytes.
    private static readonly byte[] Bytes=Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAABAAAAAQCAIAAACQkWg2AAABlklEQVR4nBXRURVEIQhFUSMYgQhGMAIRiGCEE8EIRiACEYhABCLMG7/ZrMt1jMEcyGAN9kAHNjgDBnfwBj6IQQ5q0IMxJnMikzXZE53Y5EyY3Mmb+CQmOalJzw8IUxBhCVtQwYQjIFzhCS6EkEIJLR9YzIUs1mIvdGGLs2BxF2/hi1jkoha9PrCZG9mszd7oxjZnw+Zu3sY3sclNbXp/QJmKKEvZiiqmHAXlKk9xJZRUSmn9gDENMZaxDTXMOAbGNZ7hRhhplNH2gcM8yGEd9kEPdjgHDvfwDn6IQx7q0OcD/wK/Sr4jv9hfkG/1N/x/Fx44BCQU9Pc94zIvclmXfdGLXc79j9/Lu/glLnmpS98PPOZDHuuxH/qwx3n/5ffxHv6IRz7q0e8DznTEWc521DHn+D/KdZ7jTjjplNP+gWAGEqxgBxpYcOIf/AYv8CCCDCro+EAyE0lWshNNLDn5P/MmL/Ekkkwq6fxAMQspVrELLaw49S/lFq/wIoosquj6QDMbaVazG22sOf2v8Dav8SaabKrp5geIAnAQEbP2+wAAAABJRU5ErkJggg==");

    private static async Task<SessionTokens> LoginAsync(HttpClient client,string user,CancellationToken ct)
    {
        using var response=await client.PostAsJsonAsync("/api/v1/auth/login",new IdentityModule.LoginRequest(user,Password,"photo fixture"),ct);
        Assert.Equal(HttpStatusCode.OK,response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<SessionTokens>(Json,ct))!;
    }
    private static async Task<T> SendAsync<T>(HttpClient client,HttpMethod method,string path,
        string token,CancellationToken ct,object? body=null,Guid? key=null)
    {
        using var request=new HttpRequestMessage(method,path);
        request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",token);
        if(key.HasValue)request.Headers.Add("Idempotency-Key",key.Value.ToString("D"));
        if(body is not null)request.Content=JsonContent.Create(body,options:Json);
        using var result=await client.SendAsync(request,ct);
        Assert.Equal(HttpStatusCode.OK,result.StatusCode);
        return (await result.Content.ReadFromJsonAsync<T>(Json,ct))!;
    }
    private static async Task StatusAsync(HttpClient client,HttpMethod method,string path,
        string? token,HttpStatusCode expected,CancellationToken ct)
    {
        using var request=new HttpRequestMessage(method,path);
        if(token is not null)request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",token);
        using var response=await client.SendAsync(request,ct);
        Assert.Equal(expected,response.StatusCode);
    }
    private static async Task<UploadState> AppendAsync(HttpClient client,string token,Guid upload,int offset,byte[] content,CancellationToken ct)
    {
        using var req=new HttpRequestMessage(HttpMethod.Patch,$"{Base}/uploads/{upload:D}");
        req.Headers.Authorization=new AuthenticationHeaderValue("Bearer",token);
        req.Headers.Add("Upload-Offset",offset.ToString(System.Globalization.CultureInfo.InvariantCulture));
        req.Content=new ByteArrayContent(content);
        req.Content.Headers.ContentType=new MediaTypeHeaderValue("application/octet-stream");
        using var res=await client.SendAsync(req,ct);
        Assert.Equal(HttpStatusCode.OK,res.StatusCode);
        return (await res.Content.ReadFromJsonAsync<UploadState>(Json,ct))!;
    }
    private static async Task<byte[]> OriginalAsync(HttpClient client,string token,string path,string hash,CancellationToken ct,
        int? start=null,int? end=null)
    {
        using var req=new HttpRequestMessage(HttpMethod.Get,path);
        req.Headers.Authorization=new AuthenticationHeaderValue("Bearer",token);
        req.Headers.IfMatch.Add(new EntityTagHeaderValue(PhotoMediaRules.OriginalTag(hash)));
        if(start.HasValue)req.Headers.Range=new RangeHeaderValue(start,end);
        using var response=await client.SendAsync(req,ct);
        Assert.Equal(start.HasValue?HttpStatusCode.PartialContent:HttpStatusCode.OK,response.StatusCode);
        Assert.Equal(PhotoMediaRules.OriginalTag(hash),response.Headers.ETag?.Tag);
        Assert.True(response.Headers.CacheControl?.NoStore);
        return await response.Content.ReadAsByteArrayAsync(ct);
    }
    private static async Task<UploadState> StartAsync(HttpClient client,string token,Guid key,PhotoStart input,CancellationToken ct)=>
        await SendAsync<UploadState>(client,HttpMethod.Post,Base+"/uploads",token,ct,input,key);

    public static async Task RunAsync(NpgsqlDataSource migrationDb,string connection,Guid rootId,CancellationToken ct)
    {
        Guid serverId;
        await using(var q=migrationDb.CreateCommand("SELECT id FROM marb_core.server_identity WHERE singleton=true"))
            serverId=(Guid)(await q.ExecuteScalarAsync(ct))!;
        var role="marb_photo_fixture_"+Guid.NewGuid().ToString("N");
        var roleSecret=Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        // The only role creation is inside the explicitly disposable test database.
        using var quote=new NpgsqlCommandBuilder();
        var quoted=quote.QuoteIdentifier(role);
        await using(var create=migrationDb.CreateCommand($"CREATE ROLE {quoted} LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION PASSWORD '{roleSecret}'"))
            await create.ExecuteNonQueryAsync(ct);
        await CoreDatabasePrivileges.GrantAsync(migrationDb,serverId,role,ct);
        await SecurityDatabasePrivileges.GrantAsync(migrationDb,serverId,role,ct);
        var runtimeConnection=new NpgsqlConnectionStringBuilder(connection){Username=role,Password=roleSecret}.ConnectionString;
        await using var runtime=NpgsqlDataSource.Create(runtimeConnection);
        await Assert.ThrowsAsync<InvalidOperationException>(()=>PhotoDatabasePrivileges.GrantAsync(migrationDb,Guid.NewGuid(),role,ct));
        await Assert.ThrowsAsync<InvalidOperationException>(()=>PhotoDatabasePrivileges.VerifyRuntimeAsync(runtime,serverId,ct));
        await PhotoDatabasePrivileges.GrantAsync(migrationDb,serverId,role,ct);
        await PhotoDatabasePrivileges.VerifyRuntimeAsync(runtime,serverId,ct);
        await using(var elevated=migrationDb.CreateCommand("GRANT DELETE ON marb_photos.transfers TO "+quoted))
            await elevated.ExecuteNonQueryAsync(ct);
        await Assert.ThrowsAsync<InvalidOperationException>(()=>PhotoDatabasePrivileges.VerifyRuntimeAsync(runtime,serverId,ct));
        await using(var fix=migrationDb.CreateCommand("REVOKE DELETE ON marb_photos.transfers FROM "+quoted))
            await fix.ExecuteNonQueryAsync(ct);
        await PhotoDatabasePrivileges.VerifyRuntimeAsync(runtime,serverId,ct);
        foreach(var sql in new[]{"DELETE FROM marb_photos.transfers WHERE false",
            "UPDATE marb_photos.receipts SET record=record WHERE false","CREATE TABLE marb_photos.forbidden(id int)"})
        {
            await using var denied=runtime.CreateCommand(sql);
            var err=await Assert.ThrowsAsync<PostgresException>(()=>denied.ExecuteNonQueryAsync(ct));
            Assert.Equal("42501",err.SqlState);
        }

        var root=Directory.CreateTempSubdirectory("marb-photo-runtime-").FullName;
        var stage=Path.Combine(root,"stage");
        var ring=Path.Combine(root,"ring");
        Directory.CreateDirectory(stage);Directory.CreateDirectory(ring);
        // Reuse the already-bound test DB identity after the preceding gateway fixture stopped.
        File.WriteAllText(Path.Combine(stage,"stage-id"),rootId.ToString("D"));
        File.WriteAllText(Path.Combine(stage,"database-bound"),rootId.ToString("D"));
        if(OperatingSystem.IsLinux())File.SetUnixFileMode(ring,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
        using var key=RSA.Create(2048);
        using var cert=new CertificateRequest("CN=Marb disposable photo fixture",key,
            HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1),DateTimeOffset.UtcNow.AddHours(1));
        try
        {
            var cipher=DataProtectionCredentialCipher.WithCertificate(ring,cert);
            await using var upstream=await PhotoFixtureEngine.StartAsync(ct);
            var identity=new IdentityService(new IdentityDb(runtime),TimeProvider.System);
            await identity.BootstrapOnServerAsync(serverId,"Synthetic photo household","photo-owner","Owner",Password,ct);
            var ownerSession=await identity.LoginAsync("photo-owner",Password,"bootstrap fixture",IPAddress.Loopback,ct);
            var owner=(await identity.AuthenticateAsync(ownerSession.AccessToken,ct))!;
            var invite=await identity.CreateInviteAsync(owner,"member",Guid.NewGuid(),ct);
            await identity.RedeemInviteAsync(invite.Code,"photo-member","Member",Password,IPAddress.Loopback,ct);
            var memberSession=await identity.LoginAsync("photo-member",Password,"bootstrap fixture",IPAddress.Loopback,ct);
            var member=(await identity.AuthenticateAsync(memberSession.AccessToken,ct))!;
            var ownScope=new OwnerScope(owner.HouseholdId,ScopeKind.PrivateUser,owner.UserId);
            var memberScope=new OwnerScope(member.HouseholdId,ScopeKind.PrivateUser,member.UserId);
            var coreCatalog=new PostgresAssetCatalog(runtime);
            var auth=new ResourceAuthorization(new IdentityDb(runtime),identity,coreCatalog,TimeProvider.System);
            using var bindingsServices=new ServiceCollection().AddSingleton<IProviderCredentialCipher>(cipher).BuildServiceProvider();
            var bindings=new ProviderCredentialStore(new IdentityDb(runtime),identity,auth,bindingsServices,TimeProvider.System);

            // Actual integrated quota module, disk probe and protected provider bindings;
            // coverage is attested only in this closed fixture with fresh empty accounts.
            var measuredVolume=Environment.GetEnvironmentVariable("MARB_PHOTOS_LIVE_VOLUME_ROOT")??Path.GetPathRoot(stage)!;
            if(Environment.GetEnvironmentVariable("MARB_PHOTOS_LIVE_DISPOSABLE")=="1"&&
                Environment.GetEnvironmentVariable("MARB_PHOTOS_LIVE_VOLUME_ROOT") is null)
                throw new InvalidOperationException("Live fixture requires verified volume root.");
            var quotaOptions=new QuotaOptions{Enabled=true,VolumeRoot=measuredVolume,MinimumFreeBytes=0,MaxOutstandingPerScope=64};
            var quota=new QuotaLedger(new IdentityDb(runtime),identity,
                new HostPhysicalSpaceProbe(Microsoft.Extensions.Options.Options.Create(quotaOptions)),
                Microsoft.Extensions.Options.Options.Create(quotaOptions),TimeProvider.System);
            foreach(var (scope,account) in new[]{(ownScope,upstream.Owner),(memberScope,upstream.Member)})
            {
                await quota.SetLimitAsync(owner,scope,Bytes.Length*8,ct);
                await bindings.StoreAsync(owner,scope,"immich",account.Id.ToString("D"),account.Key,ct);
                Assert.False((await quota.GetUsageAsync(scope,ct)).EnforcementAvailable);
                await Task.Delay(10,ct);
                await quota.ReconcileAsync(scope,new(0,0,0,DateTimeOffset.UtcNow,true),ct);
                Assert.True((await quota.GetUsageAsync(scope,ct)).EnforcementAvailable);
            }
            var input=new PhotoStart("fixture.png","image/png",Bytes.Length,
                Convert.ToHexStringLower(SHA256.HashData(Bytes)),DateTimeOffset.UtcNow,DateTimeOffset.UtcNow);
            var uploadKey=Guid.NewGuid();
            Guid uploaded;
            SessionTokens tlsOwner,tlsMember;
            // Real canonical gateway twice, not a direct service substitute.
            await using(var gateway=await StartGatewayAsync(runtimeConnection,serverId,stage,measuredVolume,upstream.Origin,cipher,cert,ct))
            {
                var client=gateway.Client;
                await StatusAsync(client,HttpMethod.Get,Base+"/assets",null,HttpStatusCode.Unauthorized,ct);
                tlsOwner=await LoginAsync(client,"photo-owner",ct);
                tlsMember=await LoginAsync(client,"photo-member",ct);
                var initial=await StartAsync(client,tlsOwner.AccessToken,uploadKey,input,ct);
                uploaded=initial.Id;
                Assert.False(initial.Verified);Assert.Equal(0L,initial.Offset);
                Assert.Equal(Bytes.Length*2L,(await quota.GetUsageAsync(ownScope,ct)).ReservedBytes);
                await StatusAsync(client,HttpMethod.Get,$"{Base}/uploads/{uploaded:D}",tlsMember.AccessToken,HttpStatusCode.NotFound,ct);
                var partial=await AppendAsync(client,tlsOwner.AccessToken,uploaded,0,Bytes[..17],ct);
                Assert.Equal(17L,partial.Offset);
                // Stop the actual gateway while a real quota hold and partial stage exist.
            }
            var reopenedCipher=DataProtectionCredentialCipher.WithCertificate(ring,cert);
            await using(var gateway=await StartGatewayAsync(runtimeConnection,serverId,stage,measuredVolume,upstream.Origin,reopenedCipher,cert,ct))
            {
                var client=gateway.Client;
                var state=await SendAsync<UploadState>(client,HttpMethod.Get,$"{Base}/uploads/{uploaded:D}",tlsOwner.AccessToken,ct);
                Assert.Equal(17L,state.Offset);
                await AppendAsync(client,tlsOwner.AccessToken,uploaded,17,Bytes[17..],ct);
                var done=await SendAsync<UploadState>(client,HttpMethod.Post,$"{Base}/uploads/{uploaded:D}/complete",tlsOwner.AccessToken,ct);
                Assert.True(done.Verified);var asset=done.AssetId!.Value;
                var replay=await StartAsync(client,tlsOwner.AccessToken,Guid.NewGuid(),input,ct);
                Assert.Equal(asset,replay.AssetId);
                Assert.Equal(Bytes.Length,(await quota.GetUsageAsync(ownScope,ct)).OriginalBytes);
                Assert.Equal(0L,(await quota.GetUsageAsync(ownScope,ct)).ReservedBytes);
                Assert.Equal(Bytes,await OriginalAsync(client,tlsOwner.AccessToken,$"{Base}/assets/{asset:D}/original",input.Sha256,ct));
                Assert.Equal(Bytes[3..11],await OriginalAsync(client,tlsOwner.AccessToken,$"{Base}/assets/{asset:D}/original",input.Sha256,ct,3,10));
                var foreign=$"{Base}/assets/{asset:D}/original?ownerUserId={owner.UserId:D}";
                await StatusAsync(client,HttpMethod.Get,foreign,tlsMember.AccessToken,HttpStatusCode.Forbidden,ct);
                var grant=await auth.CreateGrantAsync(owner,asset,member.UserId,"photos.download",TimeSpan.FromMinutes(10),Guid.NewGuid(),ct);
                Assert.Equal(Bytes,await OriginalAsync(client,tlsMember.AccessToken,foreign,input.Sha256,ct));
                await auth.RevokeGrantAsync(owner,grant.Id,ct);
                await StatusAsync(client,HttpMethod.Get,foreign,tlsMember.AccessToken,HttpStatusCode.Forbidden,ct);
                var album=Guid.NewGuid();
                await SendAsync<PhotoAlbum>(client,HttpMethod.Put,$"{Base}/albums/{album:D}",tlsOwner.AccessToken,ct,new AlbumInput("Fixture",[asset]));
                var favorite=await SendAsync<PhotoItem>(client,HttpMethod.Put,$"{Base}/assets/{asset:D}/favorite",tlsOwner.AccessToken,ct,new FavoriteInput(true));
                Assert.True(favorite.Favorite);
                var listed=await SendAsync<Page<PhotoItem>>(client,HttpMethod.Get,$"{Base}/assets?albumId={album:D}&favorite=true",tlsOwner.AccessToken,ct);
                Assert.Equal(asset,Assert.Single(listed.Items).Id);
                var memberUpload=await StartAsync(client,tlsMember.AccessToken,Guid.NewGuid(),input,ct);
                await AppendAsync(client,tlsMember.AccessToken,memberUpload.Id,0,Bytes,ct);
                var memberDone=await SendAsync<UploadState>(client,HttpMethod.Post,$"{Base}/uploads/{memberUpload.Id:D}/complete",tlsMember.AccessToken,ct);
                Assert.True(memberDone.Verified);Assert.NotEqual(asset,memberDone.AssetId);
                Assert.Equal(Bytes.Length,(await quota.GetUsageAsync(memberScope,ct)).OriginalBytes);
                // Rotation invalidates coverage. Existing original remains readable using
                // the same verified provider account; new reservations fail closed.
                await bindings.StoreAsync(owner,ownScope,"immich",upstream.Owner.Id.ToString("D"),upstream.Owner.Key,ct);
                Assert.False((await quota.GetUsageAsync(ownScope,ct)).EnforcementAvailable);
                using var blocked=new HttpRequestMessage(HttpMethod.Post,Base+"/uploads");
                blocked.Headers.Authorization=new AuthenticationHeaderValue("Bearer",tlsOwner.AccessToken);
                blocked.Headers.Add("Idempotency-Key",Guid.NewGuid().ToString("D"));
                blocked.Content=JsonContent.Create(input with{Sha256=new string('e',64)});
                using var rejected=await client.SendAsync(blocked,ct);
                Assert.Equal(HttpStatusCode.ServiceUnavailable,rejected.StatusCode);
                Assert.True((await quota.GetUsageAsync(memberScope,ct)).EnforcementAvailable);
                await StatusAsync(client,HttpMethod.Post,"/api/v1/auth/logout",tlsMember.AccessToken,HttpStatusCode.NoContent,ct);
                await StatusAsync(client,HttpMethod.Get,Base+"/assets",tlsMember.AccessToken,HttpStatusCode.Unauthorized,ct);
            }
        }
        finally{Directory.Delete(root,true);}
    }

    private sealed class Gateway(WebApplication app,HttpClient client):IAsyncDisposable
    {
        public HttpClient Client=>client;
        public async ValueTask DisposeAsync()
        {
            client.Dispose();
            try{await app.StopAsync();}finally{await app.DisposeAsync();}
        }
    }
    private static async Task<Gateway> StartGatewayAsync(string connection,Guid serverId,string stage,string volumeRoot,Uri provider,
        IProviderCredentialCipher cipher,X509Certificate2 cert,CancellationToken ct)
    {
        var app=global::Program.Build(["--environment","Production"],[new IdentityModule(),new AuthorizationModule(),new QuotaModule(),new PhotosModule()],builder=>
        {
            builder.Configuration.AddInMemoryCollection(new Dictionary<string,string?>{
                ["ConnectionStrings:Marb"]=connection,["ConnectionStrings:MarbMigrations"]=null,
                ["Marb:Database:RuntimeOnly"]="true",["Marb:Database:ExpectedServerId"]=serverId.ToString("D"),
                ["Marb:Quotas:Enabled"]="true",["Marb:Quotas:VolumeRoot"]=volumeRoot,
                ["Marb:Quotas:MinimumFreeBytes"]="0",["Marb:Quotas:MaxOutstandingPerScope"]="64",
                ["Photos:StagingRoot"]=stage,["Photos:ImmichOrigin"]=provider.AbsoluteUri});
            builder.Services.AddSingleton<IProviderCredentialCipher>(cipher);
            builder.WebHost.ConfigureKestrel(o=>o.Listen(IPAddress.Loopback,0,l=>l.UseHttps(cert)));
        });
        HttpClient? client=null;
        try
        {
            await app.StartAsync(ct);
            var address=app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            var handler=new HttpClientHandler{AllowAutoRedirect=false,UseCookies=false,UseProxy=false,
                ServerCertificateCustomValidationCallback=(_,presented,_,_)=>presented is not null&&
                    CryptographicOperations.FixedTimeEquals(cert.GetCertHash(HashAlgorithmName.SHA256),presented.GetCertHash(HashAlgorithmName.SHA256))};
            client=new HttpClient(handler){BaseAddress=new Uri(address),Timeout=TimeSpan.FromSeconds(30)};
            using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);deadline.CancelAfter(TimeSpan.FromSeconds(30));
            while(true)
            {
                using var ready=await client.GetAsync("/health/ready",deadline.Token);
                if(ready.IsSuccessStatusCode)break;
                await Task.Delay(100,deadline.Token);
            }
            return new Gateway(app,client);
        }
        catch{client?.Dispose();await app.DisposeAsync();throw;}
    }
}

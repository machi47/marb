using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Marb.Contracts;
using Marb.Modules.Authorization;
using Marb.Modules.Files;
using Marb.Modules.Identity;
using Marb.Modules.Quotas;
using Marb.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;

namespace Marb.Files.Tests;

/// <summary>Opt-in, disposable actual canonical Marb.Api process and actual Nextcloud.
/// No test replacement for the gateway, identity, quota, catalog or provider.</summary>
public sealed class LiveGatewayTests
{
    public static bool DisposableFixtureRequested =>
        Environment.GetEnvironmentVariable("MARB_FILES_TEST_DISPOSABLE")=="1";
    private static string Required(string name)=>Environment.GetEnvironmentVariable(name)
        ??throw new InvalidOperationException("Missing disposable fixture configuration: "+name);
    private static readonly string[] DisabledModules=["photos","media","imports","compression","networking","protection","host"];

    [Fact(Skip="Requires isolated disposable PostgreSQL and Nextcloud; skip is not provider acceptance.",
        SkipUnless=nameof(DisposableFixtureRequested))]
    public async Task RealCanonicalGatewayAndNextcloud()
    {
        if(!OperatingSystem.IsLinux())throw new InvalidOperationException("Live fixture requires Linux.");
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(12));var ct=timeout.Token;
        var migration=Required("MARB_FILES_TEST_MIGRATION");
        var runtime=Required("MARB_FILES_TEST_RUNTIME");
        var m=new NpgsqlConnectionStringBuilder(migration);
        var r=new NpgsqlConnectionStringBuilder(runtime);
        if(m.Host!="127.0.0.1"||r.Host!=m.Host||r.Port!=m.Port||r.Database!=m.Database||
           m.Database is null||!m.Database.StartsWith("marb_files_test_",StringComparison.Ordinal)||
           r.Username!="marb_files_runtime"||m.Username==r.Username)
            throw new InvalidOperationException("Refusing non-disposable database.");
        var provider=new Uri(Required("MARB_FILES_TEST_PROVIDER"));
        if(provider.Scheme!="http"||provider.Host!="127.0.0.1"||provider.IsDefaultPort||
           provider.AbsolutePath!="/"||provider.UserInfo.Length!=0||provider.Query.Length!=0||provider.Fragment.Length!=0)
            throw new InvalidOperationException("Fixture provider must be isolated loopback.");
        var aName=Required("MARB_FILES_TEST_ACCOUNT_A");var bName=Required("MARB_FILES_TEST_ACCOUNT_B");
        var aPassword=Required("MARB_FILES_TEST_PASSWORD_A");var bPassword=Required("MARB_FILES_TEST_PASSWORD_B");
        if(!aName.StartsWith("marb-test-",StringComparison.Ordinal)||!bName.StartsWith("marb-test-",StringComparison.Ordinal)||aName==bName)
            throw new InvalidOperationException("Refusing non-synthetic provider identities.");
        var dll=Required("MARB_FILES_TEST_GATEWAY_DLL");
        if(!Path.IsPathFullyQualified(dll)||Path.GetFileName(dll)!="Marb.Api.dll"||!File.Exists(dll))
            throw new InvalidOperationException("Canonical assembled gateway DLL is required.");

        await using var source=NpgsqlDataSource.Create(migration);
        await using(var check=source.CreateCommand("SELECT to_regnamespace('marb_core') IS NULL AND to_regnamespace('marb_identity') IS NULL AND to_regnamespace('marb_quotas') IS NULL"))
            Assert.True((bool)(await check.ExecuteScalarAsync(ct))!,"Disposable database must be fresh.");
        using var upstreamHttp=new HttpClient(new SocketsHttpHandler{AllowAutoRedirect=false,UseProxy=false,UseCookies=false})
            {Timeout=TimeSpan.FromSeconds(60)};
        var dav=new NextcloudDav(upstreamHttp);
        Assert.True(await dav.IsCompatibleAsync(provider,ct),"Exact Nextcloud release must be ready.");
        var aAccount=new NextcloudAccount(provider,aName,aPassword);
        var bAccount=new NextcloudAccount(provider,bName,bPassword);
        Assert.Empty(await dav.ListAsync(aAccount,"",ct));Assert.Empty(await dav.ListAsync(bAccount,"",ct));

        var root=Directory.CreateTempSubdirectory("marb-files-fixture-").FullName;
        const UnixFileMode dirMode=UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute;
        const UnixFileMode fileMode=UnixFileMode.UserRead|UnixFileMode.UserWrite;
        File.SetUnixFileMode(root,dirMode);
        Process? gateway=null;
        try
        {
            string Dir(string name){var path=Path.Combine(root,name);Directory.CreateDirectory(path,dirMode);return path;}
            async Task<string> SecretFile(string name,string value)
            {
                var path=Path.Combine(root,name);await File.WriteAllTextAsync(path,value,ct);File.SetUnixFileMode(path,fileMode);return path;
            }
            var locatorRing=Dir("locator-keys");var providerRing=Dir("provider-keys");var spool=Dir("spool");
            using var encryption=Certificate(false);using var tls=Certificate(true);
            var pfxPassword=Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
            string Pfx(string name,X509Certificate2 cert)
            {
                var path=Path.Combine(root,name);File.WriteAllBytes(path,cert.Export(X509ContentType.Pfx,pfxPassword));File.SetUnixFileMode(path,fileMode);return path;
            }
            var keyPath=Pfx("key.pfx",encryption);var tlsPath=Pfx("tls.pfx",tls);
            var keyPasswordPath=await SecretFile("key-password",pfxPassword);
            var migrationFile=await SecretFile("migration-connection",migration);
            var runtimeFile=await SecretFile("runtime-connection",runtime);
            var common=new Dictionary<string,string>{
                ["Marb__Security__ProviderKeyRingPath"]=providerRing,["Marb__Security__LocatorKeyRingPath"]=locatorRing,
                ["Marb__Security__KeyEncryptionCertificatePath"]=keyPath,["Marb__Security__KeyEncryptionPasswordFile"]=keyPasswordPath,
                ["Marb__Modules__files"]="true",["Files__BaseUri"]=provider.AbsoluteUri,["Files__AllowInternalHttp"]="true",
                ["Files__SpoolRoot"]=spool,["Files__MaximumBytes"]=(32L*1024*1024).ToString(CultureInfo.InvariantCulture),
                ["Marb__Quotas__Enabled"]="true",["Marb__Quotas__VolumeRoot"]=Path.GetPathRoot(root)!,
                ["Marb__Quotas__MinimumFreeBytes"]="0",["Marb__Quotas__MaxOutstandingPerScope"]="64"
            };
            foreach(var module in DisabledModules)common["Marb__Modules__"+module]="false";
            var migrationEnv=new Dictionary<string,string>(common){["Marb__Database__MigrationConnectionFile"]=migrationFile};
            await RunOperatorAsync(dll,root,migrationEnv,["db-migrate","--fresh"],ct);
            Guid serverId;
            await using(var read=source.CreateCommand("SELECT id FROM marb_core.server_identity WHERE singleton=true"))
                serverId=(Guid)(await read.ExecuteScalarAsync(ct))!;
            await RunOperatorAsync(dll,root,migrationEnv,["db-grants","--server-id",serverId.ToString("D"),"--runtime-role",r.Username!],ct);

            // Trusted fixture-only setup, before any gateway writer or provider client.
            var identity=new IdentityService(new IdentityDb(source),TimeProvider.System);
            var ownerName="marb-test-owner";var memberName="marb-test-member";
            var pass=Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
            var owner=await identity.BootstrapOnServerAsync(serverId,"Disposable files fixture",ownerName,"Owner",pass,ct);
            var ownerSession=await identity.LoginAsync(ownerName,pass,"fixture-provisioner",IPAddress.Loopback,ct);
            var principal=await identity.AuthenticateAsync(ownerSession.AccessToken,ct)??throw new InvalidOperationException("Fixture authentication failed.");
            var invite=await identity.CreateInviteAsync(principal,"member",Guid.NewGuid(),ct);
            var member=await identity.RedeemInviteAsync(invite.Code,memberName,"Member",pass,IPAddress.Loopback,ct);
            var a=new OwnerScope(principal.HouseholdId,ScopeKind.PrivateUser,principal.UserId);
            var b=new OwnerScope(principal.HouseholdId,ScopeKind.PrivateUser,member.User.UserId);
            var catalog=new PostgresAssetCatalog(source);
            var auth=new ResourceAuthorization(new IdentityDb(source),identity,catalog,TimeProvider.System);
            using var protectedServices=new ServiceCollection().AddSingleton<IProviderCredentialCipher>(
                DataProtectionCredentialCipher.WithCertificate(providerRing,encryption)).BuildServiceProvider();
            var bindings=new ProviderCredentialStore(new IdentityDb(source),identity,auth,protectedServices,TimeProvider.System);
            await bindings.StoreAsync(principal,a,"nextcloud",aName,aPassword,ct);
            await bindings.StoreAsync(principal,b,"nextcloud",bName,bPassword,ct);
            var options=Options.Create(new QuotaOptions{Enabled=true,VolumeRoot=Path.GetPathRoot(root)!,MinimumFreeBytes=0,MaxOutstandingPerScope=64});
            var ledger=new QuotaLedger(new IdentityDb(source),identity,new HostPhysicalSpaceProbe(options),options,TimeProvider.System);
            // Both provider accounts were independently observed empty; no other providers
            // are bound in this disposable fixture. Do not generalize this baseline to production.
            await ledger.SetLimitAsync(principal,a,64L*1024*1024,ct);
            await ledger.SetLimitAsync(principal,b,2048,ct);
            await ledger.ReconcileAsync(a,new ProviderUsageSnapshot(0,0,0,DateTimeOffset.UtcNow,true),ct);
            await ledger.ReconcileAsync(b,new ProviderUsageSnapshot(0,0,0,DateTimeOffset.UtcNow,true),ct);
            await identity.LogoutAsync(principal,ct);

            var port=FreePort();var origin=new Uri($"https://127.0.0.1:{port}/");
            var env=new Dictionary<string,string>(common){
                ["Marb__Database__RuntimeOnly"]="true",["Marb__Database__ExpectedServerId"]=serverId.ToString("D"),
                ["Marb__Database__RuntimeConnectionFile"]=runtimeFile,["ASPNETCORE_URLS"]=origin.AbsoluteUri.TrimEnd('/'),
                ["Kestrel__Certificates__Default__Path"]=tlsPath,["Kestrel__Certificates__Default__Password"]=pfxPassword
            };
            using var handler=new HttpClientHandler{AllowAutoRedirect=false,UseCookies=false,UseProxy=false,
                ServerCertificateCustomValidationCallback=(_,cert,_,errors)=>cert is not null&&
                    (errors&~SslPolicyErrors.RemoteCertificateChainErrors)==SslPolicyErrors.None&&
                    CryptographicOperations.FixedTimeEquals(SHA256.HashData(cert.RawData),SHA256.HashData(tls.RawData))};
            using var client=new HttpClient(handler){BaseAddress=origin,Timeout=TimeSpan.FromMinutes(3)};
            gateway=Start(dll,root,env,[]);
            await ReadyAsync(gateway,client,ct);
            var ownerToken=Text(await JsonAsync(client,"POST","/api/v1/auth/login",null,new{username=ownerName,password=pass,deviceName="files test"},200,ct),"accessToken");
            var memberToken=Text(await JsonAsync(client,"POST","/api/v1/auth/login",null,new{username=memberName,password=pass,deviceName="files test"},200,ct),"accessToken");
            Assert.Equal(serverId,Guid.Parse(Text(await JsonAsync(client,"GET","/api/v1/server",ownerToken,null,200,ct),"id")));
            await JsonAsync(client,"GET","/api/v1/files",null,null,401,ct);
            var folder=await JsonAsync(client,"POST","/api/v1/files/folders",ownerToken,new{folder=(string?)null,name="synthetic"},200,ct,Key());
            var loc=Text(folder,"locator");
            var data=new byte[5*1024*1024+37];new Random(1337).NextBytes(data);
            var digest=Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
            var begin=new{folder=loc,name="payload.bin",sizeBytes=data.LongLength,sha256=digest};var key=Key();
            var up=await JsonAsync(client,"POST","/api/v1/files/uploads",ownerToken,begin,200,ct,key);
            var upload=Text(up,"id");var path="/api/v1/files/uploads/"+upload;
            const int split=4*1024*1024;
            // A 4 MiB real HTTP request proves the canonical route metadata overrides
            // the gateway's 1 MiB default, without relaxing unrelated endpoints.
            await ChunkAsync(client,path,ownerToken,data.AsMemory(0,split),0,200,ct);
            await ChunkAsync(client,path,ownerToken,data.AsMemory(0,split),0,200,ct);
            await ChunkAsync(client,path,ownerToken,data.AsMemory(split,1),split+1,409,ct);
            await JsonAsync(client,"GET",path,memberToken,null,404,ct);
            var pending=await JsonAsync(client,"GET","/api/v1/files/uploads",ownerToken,null,200,ct);
            Assert.Contains(pending.GetProperty("items").EnumerateArray(),x=>Text(x,"id")==upload&&x.GetProperty("receivedBytes").GetInt64()==split);

            // Restart actual canonical process with same database, spool and protected keys.
            await StopAsync(gateway);gateway=null;
            gateway=Start(dll,root,env,[]);
            await ReadyAsync(gateway,client,ct);
            Assert.Equal(split,(await JsonAsync(client,"GET",path,ownerToken,null,200,ct)).GetProperty("receivedBytes").GetInt64());
            Assert.Equal(upload,Text(await JsonAsync(client,"POST","/api/v1/files/uploads",ownerToken,begin,200,ct,key),"id"));
            await ChunkAsync(client,path,ownerToken,data.AsMemory(split),split,200,ct);
            var complete=await JsonAsync(client,"POST",path+"/complete",ownerToken,null,200,ct);
            Assert.Equal("complete",Text(complete,"state"));var file=complete.GetProperty("file");
            var asset=Text(file,"assetId");var id=Text(file,"id");var etag=Text(file,"etag");
            var content="/api/v1/files/content?locator="+Uri.EscapeDataString(Text(file,"locator"));
            await VerifyContentAsync(client,content,ownerToken,data,etag,ct);
            var shared="/api/v1/files/shared/"+a.ScopeId.ToString("D")+"/"+asset;
            await JsonAsync(client,"GET",shared,memberToken,null,403,ct);
            var g1=await JsonAsync(client,"POST","/api/v1/shares",ownerToken,new{resourceId=asset,granteeId=b.ScopeId,operation="files.read",lifetimeMinutes=10},200,ct,Key());
            var g2=await JsonAsync(client,"POST","/api/v1/shares",ownerToken,new{resourceId=asset,granteeId=b.ScopeId,operation="files.download",lifetimeMinutes=10},200,ct,Key());
            Assert.Equal(asset,Text(await JsonAsync(client,"GET",shared,memberToken,null,200,ct),"assetId"));
            await VerifyContentAsync(client,shared+"/content",memberToken,data,etag,ct);
            await JsonAsync(client,"DELETE","/api/v1/shares/"+Text(g2,"id"),ownerToken,null,204,ct);
            await JsonAsync(client,"GET",shared+"/content",memberToken,null,403,ct);
            await JsonAsync(client,"DELETE","/api/v1/shares/"+Text(g1,"id"),ownerToken,null,204,ct);
            await JsonAsync(client,"GET",shared,memberToken,null,403,ct);
            var before=await ledger.GetUsageAsync(a,ct);
            var trash=await JsonAsync(client,"POST","/api/v1/files/trash",ownerToken,new{locator=Text(file,"locator"),etag},200,ct,Key());
            Assert.Equal("trashed",Text(trash,"state"));
            Assert.Equal(before.OriginalBytes,(await ledger.GetUsageAsync(a,ct)).OriginalBytes);
            var restored=await JsonAsync(client,"POST","/api/v1/files/trash/"+Text(trash,"id")+"/restore",ownerToken,null,200,ct);
            Assert.Equal(id,Text(restored,"id"));Assert.Equal(asset,Text(restored,"assetId"));
            await VerifyContentAsync(client,"/api/v1/files/content?locator="+Uri.EscapeDataString(Text(restored,"locator")),ownerToken,data,Text(restored,"etag"),ct);
            Assert.Equal(data.LongLength,(await ledger.GetUsageAsync(a,ct)).OriginalBytes);

            // Two distinct requests compete for a scope with capacity for one pair of holds.
            var small=new byte[1024];var smallHash=Convert.ToHexString(SHA256.HashData(small)).ToLowerInvariant();
            async Task<(int Status,JsonElement? Result)> ReserveAsync(string name)
            {
                using var request=Message("POST","/api/v1/files/uploads",memberToken,new{folder=(string?)null,name,sizeBytes=1024,sha256=smallHash},Key());
                using var response=await client.SendAsync(request,ct);
                return ((int)response.StatusCode,response.IsSuccessStatusCode?await ReadJsonAsync(response,ct):null);
            }
            var results=await Task.WhenAll(ReserveAsync("race-a.bin"),ReserveAsync("race-b.bin"));
            var won=Assert.Single(results.Where(x=>x.Status==200));
            Assert.Single(results.Where(x=>x.Status==429));
            await JsonAsync(client,"DELETE","/api/v1/files/uploads/"+Text(won.Result!.Value,"id"),memberToken,null,200,ct);
            Assert.Equal(0,(await ledger.GetUsageAsync(b,ct)).ReservedBytes);
        }
        finally
        {
            if(gateway is not null)await StopAsync(gateway);
            Directory.Delete(root,true);
        }
    }

    private static X509Certificate2 Certificate(bool forTls)
    {
        using var rsa=RSA.Create(2048);
        var request=new CertificateRequest(forTls?"CN=127.0.0.1":"CN=Marb Files Fixture Key",rsa,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
        if(forTls)
        {
            var names=new SubjectAlternativeNameBuilder();names.AddIpAddress(IPAddress.Loopback);request.CertificateExtensions.Add(names.Build());
        }
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false,false,0,true));
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5),DateTimeOffset.UtcNow.AddHours(2));
    }
    private static int FreePort(){using var listener=new TcpListener(IPAddress.Loopback,0);listener.Start();return ((IPEndPoint)listener.LocalEndpoint).Port;}
    private static string Key()=>Guid.NewGuid().ToString("D");
    private static string Text(JsonElement node,string key)=>node.GetProperty(key).GetString()??throw new InvalidOperationException("Missing response field.");
    private static Process Start(string dll,string root,Dictionary<string,string> env,IReadOnlyList<string> args)
    {
        var start=new ProcessStartInfo("dotnet"){WorkingDirectory=root,UseShellExecute=false,RedirectStandardOutput=true,RedirectStandardError=true,CreateNoWindow=true};
        // Keep only normal execution environment, not parent gateway settings.
        foreach(var key in start.Environment.Keys.Where(k=>k.StartsWith("Marb__",StringComparison.OrdinalIgnoreCase)||
            k.StartsWith("Files__",StringComparison.OrdinalIgnoreCase)||k.StartsWith("ConnectionStrings__",StringComparison.OrdinalIgnoreCase)||
            k.StartsWith("Kestrel__",StringComparison.OrdinalIgnoreCase)||k.StartsWith("ASPNETCORE_",StringComparison.OrdinalIgnoreCase)||
            k.Equals("DOTNET_ENVIRONMENT",StringComparison.OrdinalIgnoreCase)).ToArray())start.Environment.Remove(key);
        start.Environment["ASPNETCORE_ENVIRONMENT"]="Production";
        foreach(var entry in env)start.Environment[entry.Key]=entry.Value;
        start.ArgumentList.Add(dll);foreach(var arg in args)start.ArgumentList.Add(arg);
        var p=Process.Start(start)??throw new InvalidOperationException("Could not start canonical gateway.");
        p.OutputDataReceived+=(_,_)=>{};p.ErrorDataReceived+=(_,_)=>{};p.BeginOutputReadLine();p.BeginErrorReadLine();
        return p;
    }
    private static async Task RunOperatorAsync(string dll,string root,Dictionary<string,string> env,IReadOnlyList<string> args,CancellationToken ct)
    {
        using var p=Start(dll,root,env,args);
        try{await p.WaitForExitAsync(ct);if(p.ExitCode!=0)throw new InvalidOperationException("Canonical operator failed at "+args[0]+" (exit "+p.ExitCode+").");}
        finally{if(!p.HasExited){p.Kill(entireProcessTree:true);await p.WaitForExitAsync(CancellationToken.None);}}
    }
    private static async Task StopAsync(Process p)
    {
        try{if(!p.HasExited)p.Kill(entireProcessTree:true);await p.WaitForExitAsync(CancellationToken.None);}
        finally{p.Dispose();}
    }
    private static async Task ReadyAsync(Process p,HttpClient client,CancellationToken ct)
    {
        for(int i=0;i<90;i++)
        {
            if(p.HasExited)throw new InvalidOperationException("Canonical gateway exited before readiness.");
            try{using var response=await client.GetAsync("/health/ready",ct);if(response.StatusCode==HttpStatusCode.OK)return;}
            catch(HttpRequestException){}
            await Task.Delay(TimeSpan.FromSeconds(1),ct);
        }
        throw new InvalidOperationException("Canonical gateway did not become ready.");
    }
    private static HttpRequestMessage Message(string method,string path,string? bearer,object? body=null,string? key=null)
    {
        var req=new HttpRequestMessage(new HttpMethod(method),path);
        if(bearer is not null)req.Headers.Authorization=new AuthenticationHeaderValue("Bearer",bearer);
        if(key is not null)req.Headers.Add("Idempotency-Key",key);
        if(body is not null)req.Content=JsonContent.Create(body);
        return req;
    }
    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response,CancellationToken ct)=>
        (await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken:ct));
    private static async Task<JsonElement> JsonAsync(HttpClient client,string method,string path,string? bearer,object? body,int expected,CancellationToken ct,string? key=null)
    {
        using var request=Message(method,path,bearer,body,key);using var response=await client.SendAsync(request,ct);
        Assert.True((int)response.StatusCode==expected,$"Unexpected {method} status {(int)response.StatusCode}; expected {expected}.");
        return expected==200?await ReadJsonAsync(response,ct):default;
    }
    private static async Task ChunkAsync(HttpClient client,string path,string token,ReadOnlyMemory<byte> bytes,long offset,int expected,CancellationToken ct)
    {
        using var request=Message("PUT",path,token);
        request.Content=new ByteArrayContent(bytes.ToArray());
        request.Content.Headers.ContentType=new MediaTypeHeaderValue("application/octet-stream");
        request.Headers.Add("Upload-Offset",offset.ToString(CultureInfo.InvariantCulture));
        using var response=await client.SendAsync(request,ct);Assert.Equal(expected,(int)response.StatusCode);
    }
    private static async Task VerifyContentAsync(HttpClient client,string path,string token,byte[] bytes,string etag,CancellationToken ct)
    {
        using(var request=Message("GET",path,token))
        {
            request.Headers.IfMatch.Add(EntityTagHeaderValue.Parse(etag));
            using var response=await client.SendAsync(request,ct);Assert.Equal(HttpStatusCode.OK,response.StatusCode);
            Assert.Equal(bytes,await response.Content.ReadAsByteArrayAsync(ct));
        }
        using(var request=Message("GET",path,token))
        {
            request.Headers.IfMatch.Add(EntityTagHeaderValue.Parse(etag));request.Headers.Range=new RangeHeaderValue(10,29);
            using var response=await client.SendAsync(request,ct);Assert.Equal(HttpStatusCode.PartialContent,response.StatusCode);
            Assert.Equal(bytes[10..30],await response.Content.ReadAsByteArrayAsync(ct));
        }
    }
}

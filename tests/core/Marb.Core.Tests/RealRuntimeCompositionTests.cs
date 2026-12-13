#if MARB_TEST_SECURITY
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Hosting;
#if MARB_TEST_HOST
using Marb.Host.Shared;
#endif
using Marb.Contracts;
using Marb.Core;
using Marb.Modules.Identity;
using Marb.Modules.Authorization;
using Marb.Modules.Quotas;
using Marb.Persistence;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Marb.Core.Tests;

// Uses the actual accepted security modules, not a fake authorizer or quota.
// Only executes inside the existing opt-in disposable core cluster.
internal static class RealRuntimeCompositionTests
{
    public static async Task RunAsync(DatabaseFixture fixture,CancellationToken ct)
    {
        var suffix=Guid.NewGuid().ToString("N");
        var database="marb_core_test_security_"+suffix;
        var role="marb_core_test_role_"+suffix;
        var secret=Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(24));
        var adminConfig=new NpgsqlConnectionStringBuilder(fixture.Connection){Database=database,Pooling=false};
        var runtimeConfig=new NpgsqlConnectionStringBuilder(adminConfig.ConnectionString)
            {Username=role,Password=secret,Pooling=false};
        bool databaseCreated=false,roleCreated=false;
        async Task AdminAsync(string sql,CancellationToken token)
        {
            await using var command=fixture.Db.CreateCommand(sql);
            command.CommandTimeout=15;
            await command.ExecuteNonQueryAsync(token);
        }
        try
        {
            // Identifiers and secret are generated hex only; no supplied SQL input.
            await AdminAsync("CREATE DATABASE "+database,ct);databaseCreated=true;
            await AdminAsync("CREATE ROLE "+role+" LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS PASSWORD '"+secret+"'",ct);
            roleCreated=true;
            var modules=new List<IMarbModule>{new IdentityModule(),new AuthorizationModule(),new QuotaModule()};
            var expectedParticipants=new List<string>{"core","identity"};
#if MARB_TEST_COMPRESSION
            modules.Add(new Marb.Modules.Compression.CompressionModule());
            expectedParticipants.Add("compression");
#endif
#if MARB_TEST_PHOTOS
            modules.Add(new Marb.Modules.Photos.PhotosModule());
            expectedParticipants.Add("photos");
#endif
#if MARB_TEST_HOST
            modules.Add(new HostGatewayModule());
            var platform=new SyntheticHost();
#endif
            IReadOnlyList<DatabaseMigration> manifest;
            IReadOnlyList<RuntimePrivilegeParticipant> participants;
            await using(var registration=Program.Build(["--environment","Development"],modules,b=>
                b.Configuration["ConnectionStrings:Marb"]=adminConfig.ConnectionString))
            {
                manifest=registration.Services.GetServices<DatabaseMigration>().ToArray();
                participants=RuntimePrivilegeParticipant.Order(registration.Services.GetServices<RuntimePrivilegeParticipant>());
            }
            Assert.Equal(expectedParticipants,participants.Select(p=>p.Id));
            await using var admin=NpgsqlDataSource.Create(adminConfig.ConnectionString);
            var server=await new MigrationRunner(admin).ApplyVerifiedAsync(manifest,true,null,ct);
            // Core grants alone are intentionally insufficient for a real security gateway.
            await participants[0].GrantAsync(admin,server,role,ct);
            using var rsa=RSA.Create(2048);
            var certRequest=new CertificateRequest("CN=marb-core-fixture",rsa,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
            var san=new SubjectAlternativeNameBuilder();san.AddIpAddress(IPAddress.Loopback);
            certRequest.CertificateExtensions.Add(san.Build());
            using var cert=certRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1),DateTimeOffset.UtcNow.AddMinutes(30));
            await using(var gateway=Program.Build(["--environment","Production"],
                modules,b=>
                {
                    b.Configuration["ConnectionStrings:Marb"]=runtimeConfig.ConnectionString;
                    b.Configuration["ConnectionStrings:MarbMigrations"]=null;
                    b.Configuration["Marb:Database:MigrationConnectionFile"]=null;
                    b.Configuration["Marb:Database:RuntimeOnly"]="true";
                    b.Configuration["Marb:Database:ExpectedServerId"]=server.ToString("D");
                    b.WebHost.ConfigureKestrel(k=>k.Listen(IPAddress.Loopback,0,listen=>listen.UseHttps(cert)));
#if MARB_TEST_HOST
                    b.Services.AddSingleton<IHostPlatform>(platform);
#endif
                }))
            {
                var runtime=gateway.Services.GetRequiredService<NpgsqlDataSource>();
                await participants[0].VerifyAsync(runtime,server,ct);
                await Assert.ThrowsAsync<MarbException>(()=>participants[1].VerifyAsync(runtime,server,ct));
                var queue=gateway.Services.GetRequiredService<IJobQueue>();
                var lookup=gateway.Services.GetRequiredService<IJobRequestLookup>();
                var scope=new OwnerScope(Guid.NewGuid(),ScopeKind.PrivateUser,Guid.NewGuid());
                var request=new JobRequest("fixture.runtime.gated",scope,
                    System.Text.Json.JsonSerializer.SerializeToElement(new{synthetic=true}),"fixture-gated",1);
                await gateway.StartAsync(ct);
                var address=gateway.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
                using var handler=new HttpClientHandler
                {
                    // Exact ephemeral fixture leaf only; no general certificate bypass.
                    ServerCertificateCustomValidationCallback=(request,leaf,_,_)=>
                        request.RequestUri?.Host=="127.0.0.1" && request.RequestUri.Scheme=="https" &&
                        leaf is not null && leaf.RawData.AsSpan().SequenceEqual(cert.RawData)
                };
                using var http=new HttpClient(handler){BaseAddress=new Uri(address),Timeout=TimeSpan.FromSeconds(10)};
                // Missing real grants cannot be confused with an empty queue or a
                // provider failure. Verify both HTTP readiness and worker admission.
                using(var blocked=await http.GetAsync("/health/ready",ct))
                    Assert.Equal(HttpStatusCode.ServiceUnavailable,blocked.StatusCode);
                Assert.Null(await queue.TryLeaseAsync(Guid.NewGuid(),[request.Type],TimeSpan.FromMinutes(1),ct));
                Assert.Equal(503,(await Assert.ThrowsAsync<MarbException>(()=>queue.EnqueueAsync(request,ct))).Status);
                Assert.Equal(503,(await Assert.ThrowsAsync<MarbException>(()=>lookup.FindAsync(request,ct))).Status);
                await participants[1].GrantAsync(admin,server,role,ct);
                await participants[1].VerifyAsync(runtime,server,ct);
                // If feature schemas are selected, identity grants alone cannot
                // make the gateway ready. Use the real owner grants, not blanket DML.
                if(participants.Count>2)
                {
                    using var stillBlocked=await http.GetAsync("/health/ready",ct);
                    Assert.Equal(HttpStatusCode.ServiceUnavailable,stillBlocked.StatusCode);
                    foreach(var feature in participants.Skip(2))
                    {
                        await Assert.ThrowsAsync<InvalidOperationException>(()=>feature.VerifyAsync(runtime,server,ct));
                        await feature.GrantAsync(admin,server,role,ct);
                        await feature.VerifyAsync(runtime,server,ct);
                    }
                }
                while(true)
                {
                    using var ready=await http.GetAsync("/health/ready",ct);
                    if(ready.IsSuccessStatusCode) break;
                    Assert.Equal(HttpStatusCode.ServiceUnavailable,ready.StatusCode);
                    await Task.Delay(100,ct);
                }
                using(var denied=await http.GetAsync("/api/v1/server",ct))
                    Assert.Equal(HttpStatusCode.Unauthorized,denied.StatusCode);
                // Real identity authority with the actual restricted DB account.
                var identity=gateway.Services.GetRequiredService<IdentityService>();
                const string password="Synthetic-fixture-password!5";
                await identity.BootstrapOnServerAsync(server,"Fixture household","fixtureowner","Fixture owner",password,ct);
                async Task<SessionTokens> LoginAsync(string username)
                {
                    using var response=await http.PostAsJsonAsync("/api/v1/auth/login",
                        new IdentityModule.LoginRequest(username,password,"Fixture device"),ct);
                    Assert.Equal(HttpStatusCode.OK,response.StatusCode);
                    return (await response.Content.ReadFromJsonAsync<SessionTokens>(cancellationToken:ct))!;
                }
                var owner=await LoginAsync("fixtureowner");
                var principal=await identity.AuthenticateAsync(owner.AccessToken,ct);
                Assert.NotNull(principal);
                http.DefaultRequestHeaders.Authorization=new("Bearer",owner.AccessToken);
                using(var accepted=await http.GetAsync("/api/v1/server",ct))
                    Assert.Equal(HttpStatusCode.OK,accepted.StatusCode);
#if MARB_TEST_HOST
                // Host owner provides real SCM/IPC separately. This fixture tests
                // real TLS, real security authority, route projection and replay.
                using(var ok=await http.GetAsync("/api/v1/host/status",ct))
                {
                    Assert.Equal(HttpStatusCode.OK,ok.StatusCode);
                    Assert.DoesNotContain("fixture_private_reason",await ok.Content.ReadAsStringAsync(ct));
                }
                var invite=await identity.CreateInviteAsync(principal,"member",Guid.NewGuid(),ct);
                await identity.RedeemInviteAsync(invite.Code,"fixturemember","Fixture member",password,IPAddress.Loopback,ct);
                var member=await LoginAsync("fixturemember");
                http.DefaultRequestHeaders.Authorization=new("Bearer",member.AccessToken);
                using(var denied=await http.GetAsync("/api/v1/host/status",ct))
                    Assert.Equal(HttpStatusCode.Forbidden,denied.StatusCode);
                http.DefaultRequestHeaders.Add("Idempotency-Key","fixture-profile");
                using(var denied=await http.PutAsJsonAsync("/api/v1/host/profile",new{profile="Gaming"},ct))
                    Assert.Equal(HttpStatusCode.Forbidden,denied.StatusCode);
                http.DefaultRequestHeaders.Authorization=new("Bearer",owner.AccessToken);
                using(var changed=await http.PutAsJsonAsync("/api/v1/host/profile",new{profile="Gaming"},ct))
                {
                    Assert.Equal(HttpStatusCode.OK,changed.StatusCode);
                    using var replay=await http.PutAsJsonAsync("/api/v1/host/profile",new{profile="Gaming"},ct);
                    Assert.Equal(HttpStatusCode.OK,replay.StatusCode);
                    Assert.Equal(await changed.Content.ReadAsStringAsync(ct),await replay.Content.ReadAsStringAsync(ct));
                }
                Assert.Equal(1,platform.Changes);
                await identity.LogoutAsync(principal,ct);
                using(var revoked=await http.GetAsync("/api/v1/host/status",ct))
                    Assert.Equal(HttpStatusCode.Unauthorized,revoked.StatusCode);
#endif
                var job=await queue.EnqueueAsync(request,ct);
                Assert.Equal(job.Id,(await lookup.FindAsync(request,ct))!.Id);
                var lease=await queue.TryLeaseAsync(Guid.NewGuid(),[request.Type],TimeSpan.FromMinutes(1),ct);
                Assert.NotNull(lease);
                Assert.True(await queue.CompleteAsync(lease,new(LeaseOutcome.Succeeded),ct));
                await gateway.StopAsync(ct);
            }
        }
        finally
        {
            using var cleanup=new CancellationTokenSource(TimeSpan.FromSeconds(30));
            // Only the fresh fixture-owned database and role named above.
            if(databaseCreated) await AdminAsync("DROP DATABASE "+database,cleanup.Token);
            if(roleCreated) await AdminAsync("DROP ROLE "+role,cleanup.Token);
        }
    }
#if MARB_TEST_HOST
    private sealed class SyntheticHost:IHostPlatform
    {
        private ProfileMode profile=ProfileMode.Auto;
        public int Changes {get;private set;}
        private HostSnapshot Snapshot()
        {
            var now=DateTimeOffset.UtcNow;
            return new(now,true,true,new(true,100,200,false),new(profile,profile,false,true,true,1,now),
                [new("fixture",ComponentState.Healthy,true,"fixture_private_reason")]);
        }
        public ValueTask<HostSnapshot> GetStatusAsync(CancellationToken ct)=>ValueTask.FromResult(Snapshot());
        public ValueTask<HostSnapshot> SetProfileAsync(ProfileMode mode,CancellationToken ct)
        {profile=mode;Changes++;return ValueTask.FromResult(Snapshot());}
        public ValueTask RequestRecoveryAsync(CancellationToken ct)=>throw new NotSupportedException();
    }
#endif
}
#endif

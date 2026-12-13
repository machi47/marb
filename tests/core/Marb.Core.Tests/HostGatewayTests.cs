#if MARB_TEST_HOST
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Marb.Contracts;
using Marb.Core;
using Marb.Host.Shared;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Marb.Core.Tests;

// The platform double is a test-only IPC seam; real Windows supervisor is qualified by lane 02.
internal static class HostGatewayTests
{
    public static async Task RunAsync(DatabaseFixture fixture,CancellationToken ct)
    {
        var platform=new FixtureHost();
        var module=new FixtureSecurity(platform);
        await using var app=Program.Build(["--environment","Development","--urls","http://127.0.0.1:0"],
            [module,new HostGatewayModule()],b=>b.Configuration["ConnectionStrings:Marb"]=fixture.Connection);
        await app.StartAsync(ct);
        using var http=new HttpClient { BaseAddress=new Uri(app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!.Addresses.Single()),Timeout=TimeSpan.FromSeconds(10) };
        while(true)
        {
            using var ready=await http.GetAsync("/health/ready",ct);
            if(ready.IsSuccessStatusCode) break;
            await Task.Delay(100,ct);
        }
        using(var denied=await http.GetAsync("/api/v1/host/status",ct))
            Assert.Equal(HttpStatusCode.Unauthorized,denied.StatusCode);
        http.DefaultRequestHeaders.Add("X-Fixture-Role","member");
        using(var denied=await http.GetAsync("/api/v1/host/status",ct))
            Assert.Equal(HttpStatusCode.Forbidden,denied.StatusCode);
        http.DefaultRequestHeaders.Remove("X-Fixture-Role");
        http.DefaultRequestHeaders.Add("X-Fixture-Role","admin");
        using(var ok=await http.GetAsync("/api/v1/host/status",ct))
        {
            Assert.Equal(HttpStatusCode.OK,ok.StatusCode);
            var json=await ok.Content.ReadAsStringAsync(ct);
            Assert.DoesNotContain("synthetic_private_reason",json);
        }
        using(var missing=await http.PutAsJsonAsync("/api/v1/host/profile",new{profile="Gaming"},ct))
            Assert.Equal(HttpStatusCode.BadRequest,missing.StatusCode);
        http.DefaultRequestHeaders.Add("Idempotency-Key","profile-fixture");
        using(var changed=await http.PutAsJsonAsync("/api/v1/host/profile",new{profile="Gaming"},ct))
        {
            Assert.Equal(HttpStatusCode.OK,changed.StatusCode);
            var body=await changed.Content.ReadAsStringAsync(ct);
            using var replay=await http.PutAsJsonAsync("/api/v1/host/profile",new{profile="Gaming"},ct);
            Assert.Equal(body,await replay.Content.ReadAsStringAsync(ct));
            using var conflict=await http.PutAsJsonAsync("/api/v1/host/profile",new{profile="Paused"},ct);
            Assert.Equal(HttpStatusCode.Conflict,conflict.StatusCode);
        }
        Assert.Equal(1,platform.Changes);
        await app.StopAsync(ct);
    }
    private sealed class FixtureSecurity(FixtureHost host):IMarbModule
    {
        private readonly Principal principal=new(Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),[],Guid.NewGuid());
        public string Id=>"fixture.host-auth";
        public void RegisterServices(IServiceCollection s,IConfiguration c)
        {
            s.AddSingleton<IHostPlatform>(host);
            s.AddScoped<ICurrentPrincipal>(sp=>new FixturePrincipal(sp.GetRequiredService<IHttpContextAccessor>(),principal));
            s.AddScoped<IResourceAuthorizer>(sp=>new FixtureAuthorizer(sp.GetRequiredService<IHttpContextAccessor>()));
        }
        public void MapEndpoints(RouteGroupBuilder routes) {}
    }
    private sealed class FixturePrincipal(IHttpContextAccessor accessor,Principal principal):ICurrentPrincipal
    {
        public ValueTask<Principal?> GetAsync(CancellationToken ct)=>ValueTask.FromResult(
            accessor.HttpContext?.Request.Headers.ContainsKey("X-Fixture-Role")==true?principal:null);
    }
    private sealed class FixtureAuthorizer(IHttpContextAccessor accessor):IResourceAuthorizer
    {
        public ValueTask<bool> AuthorizeAsync(Principal p,OwnerScope scope,string operation,Guid? id,CancellationToken ct)=>
            ValueTask.FromResult(string.Equals(accessor.HttpContext?.Request.Headers["X-Fixture-Role"].ToString(),
                "admin",StringComparison.Ordinal) && operation is "host.read" or "host.manage" &&
                scope.Kind==ScopeKind.HouseholdLibrary && scope.ScopeId==p.HouseholdId);
    }
    private sealed class FixtureHost:IHostPlatform
    {
        private ProfileMode profile=ProfileMode.Auto;
        public int Changes {get;private set;}
        private HostSnapshot Snapshot()
        {
            var now=DateTimeOffset.UtcNow;
            return new(now,true,true,new(true,100,200,false),new(profile,profile,false,true,true,1,now),
                [new("fixture",ComponentState.Healthy,true,"synthetic_private_reason")]);
        }
        public ValueTask<HostSnapshot> GetStatusAsync(CancellationToken ct)=>ValueTask.FromResult(Snapshot());
        public ValueTask<HostSnapshot> SetProfileAsync(ProfileMode mode,CancellationToken ct)
        { profile=mode;Changes++;return ValueTask.FromResult(Snapshot()); }
        public ValueTask RequestRecoveryAsync(CancellationToken ct)=>throw new NotSupportedException();
    }
}
#endif

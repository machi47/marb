using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Marb.Contracts;
using Marb.Core;
using Marb.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Marb.Core.Tests;

// A single class shares the DB fixture with its own tests; no production test identities.
public sealed class GatewayTests
{
    // Called from the shared PersistenceTests class to avoid multiple fresh-DB fixtures.
    public static async Task RunAsync(DatabaseFixture fixture,CancellationToken ct)
    {
        await using(var app=Create(fixture,null))
        {
            await app.StartAsync(ct);
            using var client=Client(app);
            await Ready(client,ct);
            using var denied=await client.GetAsync("/api/v1/server",ct);
            Assert.Equal(HttpStatusCode.Unauthorized,denied.StatusCode);
            Assert.Equal("application/problem+json",denied.Content.Headers.ContentType?.MediaType);
            using var doc=JsonDocument.Parse(await denied.Content.ReadAsStringAsync(ct));
            Assert.Equal("unauthenticated",doc.RootElement.GetProperty("code").GetString());
            Assert.True(denied.Headers.TryGetValues("X-Correlation-Id",out var ids));
            Assert.Equal(ids!.Single(),doc.RootElement.GetProperty("correlationId").GetString());
            await app.StopAsync(ct);
        }

        var testModule=new TestModule();
        await using var gateway=Create(fixture,new[]{testModule});
        await gateway.StartAsync(ct);
        using var http=Client(gateway);
        await Ready(http,ct);
        using(var denied=await http.GetAsync("/api/v1/test-module/"+testModule.UserId,ct))
            Assert.Equal(HttpStatusCode.Unauthorized,denied.StatusCode);
        http.DefaultRequestHeaders.Add("X-Marb-Test-Subject","owner");
        var scope=new OwnerScope(testModule.HouseholdId,ScopeKind.PrivateUser,testModule.UserId);
        var queue=new PostgresJobQueue(fixture.Db);
        var job=await queue.EnqueueAsync(new JobRequest("fixture.http",scope,
            JsonSerializer.SerializeToElement(new{test="synthetic"}),Guid.NewGuid().ToString("N")),ct);
        using(var ok=await http.GetAsync("/api/v1/jobs/"+job.Id,ct))
        {
            Assert.Equal(HttpStatusCode.OK,ok.StatusCode);
            var body=await ok.Content.ReadAsStringAsync(ct);
            Assert.DoesNotContain("payload",body);
            Assert.DoesNotContain("fence",body);
        }
        using(var ok=await http.GetAsync("/api/v1/test-module/"+testModule.UserId,ct))
            Assert.Equal(HttpStatusCode.OK,ok.StatusCode);
        using(var blocked=await http.GetAsync("/api/v1/test-module/"+Guid.NewGuid(),ct))
            Assert.Equal(HttpStatusCode.Forbidden,blocked.StatusCode);
        using(var blocked=await http.GetAsync("/api/v1/jobs/"+job.Id+"?scopeId="+Guid.NewGuid(),ct))
            Assert.Equal(HttpStatusCode.Forbidden,blocked.StatusCode);
        using(var missingKey=await http.PostAsync("/api/v1/jobs/"+job.Id+"/cancel",null,ct))
            Assert.Equal(HttpStatusCode.BadRequest,missingKey.StatusCode);
        http.DefaultRequestHeaders.Add("Idempotency-Key","cancel-fixture");
        using(var cancelled=await http.PostAsync("/api/v1/jobs/"+job.Id+"/cancel",null,ct))
        {
            Assert.Equal(HttpStatusCode.OK,cancelled.StatusCode);
            var body=await cancelled.Content.ReadAsStringAsync(ct);
            using var replay=await http.PostAsync("/api/v1/jobs/"+job.Id+"/cancel",null,ct);
            Assert.Equal(HttpStatusCode.OK,replay.StatusCode);
            Assert.Equal(body,await replay.Content.ReadAsStringAsync(ct));
        }
        using(var invalid=await http.GetAsync("/api/v1/jobs?limit=101",ct))
            Assert.Equal(HttpStatusCode.BadRequest,invalid.StatusCode);
        using(var caps=JsonDocument.Parse(await http.GetStringAsync("/api/v1/capabilities",ct)))
        {
            var values=caps.RootElement.EnumerateArray().ToArray();
            Assert.Contains(values,v=>v.GetProperty("id").GetString()=="photos" &&
                v.GetProperty("state").GetString()=="Unavailable");
            Assert.Contains(values,v=>v.GetProperty("id").GetString()=="fixture" &&
                v.GetProperty("state").GetString()=="Available");
        }
        using(var storage=JsonDocument.Parse(await http.GetStringAsync("/api/v1/storage",ct)))
        {
            Assert.False(storage.RootElement.GetProperty("enforcementAvailable").GetBoolean());
            Assert.Equal(JsonValueKind.Null,storage.RootElement.GetProperty("quota").ValueKind);
        }
        using(var schema=JsonDocument.Parse(await http.GetStringAsync("/openapi/v1.json",ct)))
        {
            var paths=schema.RootElement.GetProperty("paths");
            foreach(var route in new[]{"/health/live","/health/ready","/api/v1/server","/api/v1/capabilities",
                "/api/v1/jobs","/api/v1/jobs/{id}","/api/v1/jobs/{id}/cancel","/api/v1/storage",
                "/api/v1/storage/assets","/api/v1/storage/assets/{id}"})
                Assert.True(paths.TryGetProperty(route,out _),route);
        }
        await gateway.StopAsync(ct);
    }
    private static WebApplication Create(DatabaseFixture fixture,IReadOnlyList<IMarbModule>? modules)=>
        Program.Build(new[]{"--environment","Development","--urls","http://127.0.0.1:0"},modules,b=>
            b.Configuration.AddInMemoryCollection(new Dictionary<string,string?>{
                ["ConnectionStrings:Marb"]=fixture.Connection,["ConnectionStrings:MarbMigrations"]=null}));
    private static HttpClient Client(WebApplication app)
    {
        var address=app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        return new HttpClient{BaseAddress=new Uri(address),Timeout=TimeSpan.FromSeconds(10)};
    }
    private static async Task Ready(HttpClient client,CancellationToken ct)
    {
        using var live=await client.GetAsync("/health/live",ct);
        Assert.Equal(HttpStatusCode.OK,live.StatusCode);
        using var budget=CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(20));
        while(true)
        {
            using var ready=await client.GetAsync("/health/ready",budget.Token);
            if(ready.IsSuccessStatusCode) return;
            Assert.Equal(HttpStatusCode.ServiceUnavailable,ready.StatusCode);
            await Task.Delay(100,budget.Token);
        }
    }
    private sealed class TestModule:IMarbModule
    {
        public Guid UserId {get;}=Guid.NewGuid();
        public Guid HouseholdId {get;}=Guid.NewGuid();
        public string Id=>"fixture";
        public void RegisterServices(IServiceCollection services,IConfiguration config)
        {
            services.AddScoped<ICurrentPrincipal>(sp=>new TestPrincipal(
                sp.GetRequiredService<IHttpContextAccessor>(),new Principal(UserId,HouseholdId,
                    Guid.Parse("11111111-1111-4111-8111-111111111111"),Array.Empty<string>(),
                    Guid.Parse("22222222-2222-4222-8222-222222222222"))));
            services.AddScoped<IResourceAuthorizer>(_=>new TestAuthorizer());
            services.AddScoped<IProviderHealth>(_=>new TestHealth());
        }
        public void MapEndpoints(RouteGroupBuilder routes)=>
            routes.MapGet("/test-module/{scopeId:guid}",async (Guid scopeId,HttpContext http)=>
            {
                await ModuleComposition.RequireScopeAsync(http,new(HouseholdId,ScopeKind.PrivateUser,scopeId),"fixture.read");
                return Results.Ok();
            });
    }
    private sealed class TestPrincipal(IHttpContextAccessor accessor,Principal principal):ICurrentPrincipal
    {
        public ValueTask<Principal?> GetAsync(CancellationToken ct)=>
            ValueTask.FromResult<Principal?>(accessor.HttpContext?.Request.Headers["X-Marb-Test-Subject"]=="owner"?principal:null);
    }
    private sealed class TestAuthorizer:IResourceAuthorizer
    {
        public ValueTask<bool> AuthorizeAsync(Principal principal,OwnerScope scope,string operation,Guid? id,CancellationToken ct)=>
            ValueTask.FromResult(scope.Kind==ScopeKind.PrivateUser && scope.ScopeId==principal.UserId &&
                scope.HouseholdId==principal.HouseholdId);
    }
    private sealed class TestHealth:IProviderHealth
    {
        public string CapabilityId=>"fixture";
        public ValueTask<Capability> CheckAsync(CancellationToken ct)=>
            ValueTask.FromResult(new Capability(CapabilityId,CapabilityState.Available,null,"1"));
    }
}

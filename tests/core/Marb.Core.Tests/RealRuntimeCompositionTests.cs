#if MARB_TEST_SECURITY
using System.Net;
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
            var modules=new IMarbModule[]{new IdentityModule(),new AuthorizationModule(),new QuotaModule()};
            IReadOnlyList<DatabaseMigration> manifest;
            IReadOnlyList<RuntimePrivilegeParticipant> participants;
            await using(var registration=Program.Build(["--environment","Development"],modules,b=>
                b.Configuration["ConnectionStrings:Marb"]=adminConfig.ConnectionString))
            {
                manifest=registration.Services.GetServices<DatabaseMigration>().ToArray();
                participants=RuntimePrivilegeParticipant.Order(registration.Services.GetServices<RuntimePrivilegeParticipant>());
            }
            Assert.Equal(new[]{"core","identity"},participants.Select(p=>p.Id));
            await using var admin=NpgsqlDataSource.Create(adminConfig.ConnectionString);
            var server=await new MigrationRunner(admin).ApplyVerifiedAsync(manifest,true,null,ct);
            // Core grants alone are intentionally insufficient for a real security gateway.
            await participants[0].GrantAsync(admin,server,role,ct);
            await using(var gateway=Program.Build(["--environment","Development","--urls","http://127.0.0.1:0"],
                modules,b=>
                {
                    b.Configuration["ConnectionStrings:Marb"]=runtimeConfig.ConnectionString;
                    b.Configuration["ConnectionStrings:MarbMigrations"]=null;
                    b.Configuration["Marb:Database:MigrationConnectionFile"]=null;
                    b.Configuration["Marb:Database:RuntimeOnly"]="true";
                    b.Configuration["Marb:Database:ExpectedServerId"]=server.ToString("D");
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
                using var http=new HttpClient{BaseAddress=new Uri(address),Timeout=TimeSpan.FromSeconds(5)};
                // Missing real grants cannot be confused with an empty queue or a
                // provider failure. Verify both HTTP readiness and worker admission.
                using(var blocked=await http.GetAsync("/health/ready",ct))
                    Assert.Equal(HttpStatusCode.ServiceUnavailable,blocked.StatusCode);
                Assert.Null(await queue.TryLeaseAsync(Guid.NewGuid(),[request.Type],TimeSpan.FromMinutes(1),ct));
                Assert.Equal(503,(await Assert.ThrowsAsync<MarbException>(()=>queue.EnqueueAsync(request,ct))).Status);
                Assert.Equal(503,(await Assert.ThrowsAsync<MarbException>(()=>lookup.FindAsync(request,ct))).Status);
                await participants[1].GrantAsync(admin,server,role,ct);
                await participants[1].VerifyAsync(runtime,server,ct);
                while(true)
                {
                    using var ready=await http.GetAsync("/health/ready",ct);
                    if(ready.IsSuccessStatusCode) break;
                    Assert.Equal(HttpStatusCode.ServiceUnavailable,ready.StatusCode);
                    await Task.Delay(100,ct);
                }
                using(var denied=await http.GetAsync("/api/v1/server",ct))
                    Assert.Equal(HttpStatusCode.Unauthorized,denied.StatusCode);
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
}
#endif

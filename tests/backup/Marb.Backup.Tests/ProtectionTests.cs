using System.Text.Json;
using Marb.Contracts;
using Marb.Modules.Backup;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Marb.Backup.Tests;

public sealed class ProtectionTests
{
    private static readonly Guid Household = Guid.Parse("b9e4539c-1851-41cc-b8b3-4e1f165d03bd");
    private static readonly Guid Server = Guid.Parse("105470fb-31aa-4d47-a2cf-6ab0f02cc2b1");
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private sealed class Clock : TimeProvider { public override DateTimeOffset GetUtcNow() => Now; }
    private static ProtectionOptions Options(string directory) => new(Household,Server,directory,TimeSpan.FromHours(24),TimeSpan.FromHours(2));
    private static Task Write(string directory, object value) => File.WriteAllTextAsync(Path.Combine(directory,"status.json"),JsonSerializer.Serialize(value));
    [Fact]
    public async Task VerifiedStatusIsOnlyAsFreshAsCaptureAndNoSensitiveIds()
    {
        var directory=Directory.CreateTempSubdirectory().FullName;
        try
        {
            var reader=new FileProtectionStatusSource(Options(directory),new Clock());
            Assert.Equal("unavailable",(await reader.ReadAsync(ProtectionKind.Backup,default)).State);
            await Write(directory,new {format=1,serverId=Server.ToString("D"),state="verified-export",updatedAt=Now,lastVerifiedAt=Now,capturedAt=Now.AddHours(-2)});
            var valid=await reader.ReadAsync(ProtectionKind.Backup,default);
            Assert.Equal("verified-export",valid.State);Assert.False(valid.IsStale);
            await Write(directory,new {format=1,serverId=Server.ToString("D"),state="verified-export",updatedAt=Now,lastVerifiedAt=Now,capturedAt=Now.AddHours(-25)});
            Assert.Equal("stale",(await reader.ReadAsync(ProtectionKind.Backup,default)).State);
            await Write(directory,new {format=1,serverId=Server.ToString("D"),state="failed",updatedAt=Now,lastVerifiedAt=Now.AddHours(-1),capturedAt=Now.AddHours(-2),errorCode="insufficient_capacity"});
            var failed=await reader.ReadAsync(ProtectionKind.Backup,default);
            Assert.Equal("failed",failed.State);Assert.Equal("insufficient_capacity",failed.Reason);Assert.NotNull(failed.LastVerifiedAt);
            await Write(directory,new {format=1,serverId=Server.ToString("D"),state="verified-export",updatedAt=Now,lastVerifiedAt=Now,capturedAt=Now.AddHours(-2),snapshotId="private"});
            Assert.Equal("unavailable",(await reader.ReadAsync(ProtectionKind.Backup,default)).State);
        }
        finally {Directory.Delete(directory,true);}
    }
    [Fact]
    public async Task WrongServerAndStuckJobFailClosed()
    {
        var directory=Directory.CreateTempSubdirectory().FullName;
        try
        {
            var reader=new FileProtectionStatusSource(Options(directory),new Clock());
            await Write(directory,new {format=1,serverId=Guid.NewGuid(),state="running",updatedAt=Now});
            Assert.Equal("unavailable",(await reader.ReadAsync(ProtectionKind.Backup,default)).State);
            await Write(directory,new {format=1,serverId=Server,state="running",updatedAt=Now.AddHours(-3)});
            Assert.Equal("stale",(await reader.ReadAsync(ProtectionKind.Backup,default)).State);
        }
        finally {Directory.Delete(directory,true);}
    }
    private sealed class PrincipalReader(Principal? principal) : ICurrentPrincipal
    {public ValueTask<Principal?> GetAsync(CancellationToken cancellationToken)=>ValueTask.FromResult(principal);}
    private sealed class Authorizer(bool allowed) : IResourceAuthorizer
    {
        public string? Operation; public OwnerScope? Scope;
        public ValueTask<bool> AuthorizeAsync(Principal principal,OwnerScope scope,string operation,Guid? resourceId,CancellationToken cancellationToken)
        { Operation=operation;Scope=scope;return ValueTask.FromResult(allowed); }
    }
    private sealed class StatusSource : IProtectionStatusSource
    {
        public int Reads;
        public ValueTask<ProtectionReport> ReadAsync(ProtectionKind kind,CancellationToken cancellationToken)
        { Reads++;return ValueTask.FromResult(new ProtectionReport("unavailable",null,null,null,true,"host_status_not_reported")); }
    }
    [Fact]
    public async Task HostStatusRequiresCurrentHouseholdAdminGateBeforeRead()
    {
        var source=new StatusSource();var auth=new Authorizer(false);
        var principal=new Principal(Guid.NewGuid(),Household,Guid.NewGuid(),Array.Empty<string>(),Guid.NewGuid());
        using var services=new ServiceCollection().AddSingleton<ICurrentPrincipal>(new PrincipalReader(principal)).AddSingleton<IResourceAuthorizer>(auth).BuildServiceProvider();
        var http=new DefaultHttpContext{RequestServices=services};
        var ex=await Assert.ThrowsAsync<MarbException>(()=>ProtectionModule.GetStatusAsync(http,Options("/not-used"),source,ProtectionKind.Backup));
        Assert.Equal(403,ex.Status);Assert.Equal(0,source.Reads);Assert.Equal("backups.write",auth.Operation);
        Assert.Equal(new OwnerScope(Household,ScopeKind.HouseholdLibrary,Household),auth.Scope);
        var allowed=new Authorizer(true);
        using var allowedServices=new ServiceCollection().AddSingleton<ICurrentPrincipal>(new PrincipalReader(principal)).AddSingleton<IResourceAuthorizer>(allowed).BuildServiceProvider();
        http.RequestServices=allowedServices;
        await ProtectionModule.GetStatusAsync(http,Options("/not-used"),source,ProtectionKind.Replication);
        Assert.Equal("replication.write",allowed.Operation);Assert.Equal(1,source.Reads);
        Assert.Equal("no-store",http.Response.Headers["Cache-Control"].ToString());
        var foreign=Options("/not-used") with {HouseholdId=Guid.NewGuid()};
        ex=await Assert.ThrowsAsync<MarbException>(()=>ProtectionModule.GetStatusAsync(http,foreign,source,ProtectionKind.Backup));
        Assert.Equal(403,ex.Status);Assert.Equal(1,source.Reads);
    }
}

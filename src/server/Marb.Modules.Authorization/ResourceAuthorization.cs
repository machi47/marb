using Marb.Contracts;
using Marb.Modules.Identity;
using Marb.Persistence;
using Npgsql;
using static Marb.Modules.Identity.IdentityDb;

namespace Marb.Modules.Authorization;

/// Known operation keys only. No prefix/wildcard authorization and no role claims
/// from a request. Add new operations through contract coordination.
public static class Operations
{
    private static readonly HashSet<string> Reads=new(StringComparer.Ordinal)
    {
        "jobs.read","storage.read","photos.read","photos.download","files.read","files.list","files.download",
        "media.read","media.list","media.playback","media.stream","media.download","imports.read","compression.read",
        "backups.read","backup.read","replication.read","shares.read","quotas.read"
    };
    private static readonly HashSet<string> Writes=new(StringComparer.Ordinal)
    {
        "jobs.cancel","photos.upload","photos.create","photos.update","photos.delete","photos.favorite","photos.albums.write",
        "files.create","files.update","files.delete","files.share","files.restore","files.upload","files.write","files.move","files.copy",
        "media.create","media.update","media.delete","media.write","media.progress","imports.write","imports.create","imports.cancel",
        "compression.create","compression.write","compression.cancel","compression.update","backups.create","backups.write",
        "backup.create","backup.write","backup.restore","replication.create","replication.write","replication.cancel",
        "shares.manage"
    };
    // These are physical-server operations, not private asset permissions.
    private static readonly HashSet<string> AdminOnly=new(StringComparer.Ordinal)
    {
        "host.read","host.manage","backups.admin.read","replication.admin.read"
    };
    public static bool IsAdminOnly(string? operation)=>operation is not null&&AdminOnly.Contains(operation);
    public static bool IsKnown(string? operation)=>IsRead(operation)||IsWrite(operation)||IsAdminOnly(operation);
    private static readonly HashSet<string> Grantable=new(StringComparer.Ordinal)
    {
        "photos.read","photos.download","files.read","files.download","media.read","media.playback","media.stream"
    };
    public static bool IsRead(string? operation)=>operation is not null&&Reads.Contains(operation);
    public static bool IsWrite(string? operation)=>operation is not null&&Writes.Contains(operation);
    public static bool IsGrantable(string? operation)=>operation is not null&&Grantable.Contains(operation);
}
public sealed record ResourceGrant(Guid Id,OwnerScope OwnerScope,Guid ResourceId,Guid GranteeId,string Operation,
    DateTimeOffset ExpiresAt,DateTimeOffset? RevokedAt);

public sealed class ResourceAuthorization(IdentityDb db,IdentityService identity,IAssetCatalog catalog,TimeProvider clock):IResourceAuthorizer
{
    public static DatabaseMigration Migration()
    {
        using var stream=typeof(ResourceAuthorization).Assembly.GetManifestResourceStream(
            "Marb.Modules.Authorization.Migrations.001_authorization.sql")??throw new InvalidOperationException("Missing authorization migration.");
        using var reader=new StreamReader(stream);
        // Runner orders lexical IDs; identity.001 must precede this foreign-key dependent migration.
        return new("identity.002-authorization",reader.ReadToEnd());
    }
    public async ValueTask<bool> AuthorizeAsync(Principal principal,OwnerScope scope,string operation,Guid? resourceId,CancellationToken ct)
    {
        if(!principal.IsValid||!scope.IsValid||principal.HouseholdId!=scope.HouseholdId||
           !Operations.IsKnown(operation)||resourceId==Guid.Empty)return false;
        await using var c=await db.OpenAsync(ct);
        return await AuthorizeWithinAsync(c,null,principal,scope,operation,resourceId,ct);
    }
    internal async Task<bool> AuthorizeWithinAsync(NpgsqlConnection c,NpgsqlTransaction? tx,Principal p,OwnerScope scope,string op,Guid? resource,CancellationToken ct)
    {
        if(!p.IsValid||!scope.IsValid||p.HouseholdId!=scope.HouseholdId||
           !Operations.IsKnown(op)||resource==Guid.Empty)return false;
        string role;
        try { role=await identity.RequireCurrentAsync(c,tx,p,false,ct,requireFreshAccess:Operations.IsAdminOnly(op)); }
        catch(MarbException e) when(e.Status is 401 or 403){return false;}
        if(Operations.IsAdminOnly(op))
            return role==IdentityRules.Admin&&scope.Kind==ScopeKind.HouseholdLibrary&&resource is null;
        // Reject known canonical resource IDs when the claimed scope differs.
        // Uncatalogued feature-local IDs still require a scoped provider lookup.
        if(resource is Guid knownId)
        {
            var sql=op is "jobs.read" or "jobs.cancel"
                ?"SELECT household_id,scope_kind,scope_id FROM marb_core.jobs WHERE id=@id"
                :"SELECT household_id,scope_kind,scope_id FROM marb_core.assets WHERE id=@id";
            var actual=await OneAsync(c,tx,sql,row=>new KnownScope(new OwnerScope(row.GetGuid(0),
                Enum.Parse<ScopeKind>(row.GetString(1)),row.GetGuid(2))),ct,("id",knownId));
            if(actual is not null&&actual.Scope!=scope)return false;
        }
        // Consumers must still resolve/query the resource under the canonical scope.
        // A supplied UUID never proves ownership.
        if(scope.Kind==ScopeKind.PrivateUser&&scope.ScopeId==p.UserId)return true;
        if(scope.Kind==ScopeKind.HouseholdLibrary&&(Operations.IsRead(op)||role==IdentityRules.Admin))return true;
        // No blanket admin access to private assets. No list or wildcard grant.
        // Granted alias scopes require a future canonical catalog mapping; deny for now.
        if(scope.Kind!=ScopeKind.PrivateUser||resource is not Guid id||!Operations.IsGrantable(op))return false;
        var grant=await OneAsync(c,tx,"""
            SELECT g.id FROM marb_authorization.grants g
            JOIN marb_identity.users owner ON owner.id=g.scope_id AND owner.household_id=g.household_id
            JOIN marb_core.assets a ON a.id=g.resource_id AND a.household_id=g.household_id
              AND a.scope_kind=g.scope_kind AND a.scope_id=g.scope_id
            WHERE g.household_id=@h AND g.scope_kind='PrivateUser' AND g.scope_id=@scope AND g.resource_id=@resource
              AND g.grantee_id=@u AND g.operation=@op AND g.revoked_at IS NULL AND g.expires_at>@now AND NOT owner.disabled
            LIMIT 1
            """,row=>new Existing(row.GetGuid(0)),ct,("h",scope.HouseholdId),("scope",scope.ScopeId),("resource",id),
            ("u",p.UserId),("op",op),("now",clock.GetUtcNow()));
        return grant is not null;
    }
    /// Trusted server participant for lane 01/07's existing publication transaction.
    /// Actor must come from the authoritative stored job payload, never a client claim.
    /// Hold current security state until caller commits or rolls back. No provider I/O.
    /// The caller independently locks/verifies the original catalog version and the
    /// current job lease. Recheck immediately before terminal completion (time expiry).
    public async Task RequirePublicationAsync(NpgsqlConnection c,NpgsqlTransaction tx,Principal actor,
        OwnerScope scope,string operation,Guid? originalAssetId,CancellationToken ct)
    {
        RequirePublicationTransaction(c,tx);
        if(!Operations.IsWrite(operation)||Operations.IsAdminOnly(operation))
            throw IdentityRules.Forbidden();
        await LockSecurityStateAsync(c,tx,ct);
        if(!await AuthorizeWithinAsync(c,tx,actor,scope,operation,originalAssetId,ct))
            throw IdentityRules.Forbidden();
        if(originalAssetId is Guid id&&await OneAsync(c,tx,"""
            SELECT id FROM marb_core.assets WHERE id=@id AND household_id=@h
                AND scope_kind=@kind AND scope_id=@scope
            """,row=>new Existing(row.GetGuid(0)),ct,("id",id),("h",scope.HouseholdId),
            ("kind",scope.Kind.ToString()),("scope",scope.ScopeId)) is null)
            throw IdentityRules.Forbidden();
    }
    private sealed record Existing(Guid Id);
    private sealed record KnownScope(OwnerScope Scope);
    private const string GrantColumns="id,household_id,scope_kind,scope_id,resource_id,grantee_id,operation,expires_at,revoked_at";
    private static ResourceGrant ReadGrant(NpgsqlDataReader row)=>
        new(row.GetGuid(0),new(row.GetGuid(1),Enum.Parse<ScopeKind>(row.GetString(2)),row.GetGuid(3)),row.GetGuid(4),row.GetGuid(5),
            row.GetString(6),Time(row,7),row.IsDBNull(8)?null:Time(row,8));

    public async Task<ResourceGrant> CreateGrantAsync(Principal p,Guid resourceId,Guid granteeId,string operation,TimeSpan lifetime,Guid requestId,CancellationToken ct)
    {
        if(!p.IsValid||resourceId==Guid.Empty||granteeId==Guid.Empty||granteeId==p.UserId||requestId==Guid.Empty||
           !Operations.IsGrantable(operation)||lifetime<TimeSpan.FromMinutes(1)||lifetime>TimeSpan.FromDays(30))throw IdentityRules.Bad();
        var scope=new OwnerScope(p.HouseholdId,ScopeKind.PrivateUser,p.UserId);
        // Use the actual scoped catalog, not a provider ID or request scope.
        var asset=await catalog.GetAsync(scope,resourceId,ct);
        if(asset is null||asset.OwnerScope!=scope)throw IdentityRules.Forbidden();
        if(!operation.StartsWith(asset.Kind switch
        {
            "photo" or "video" when asset.Provider=="immich"=>"photos.",
            "file" or "folder"=>"files.",
            "media" or "movie" or "show" or "music" or "video"=>"media.",
            _=>"$unsupported"
        },StringComparison.Ordinal))throw IdentityRules.Bad();
        return await db.WriteAsync(async(c,tx)=>
        {
            await identity.RequireCurrentAsync(c,tx,p,false,ct);
            var existing=await OneAsync(c,tx,$"SELECT {GrantColumns} FROM marb_authorization.grants WHERE id=@id",ReadGrant,ct,("id",requestId));
            if(existing is not null)
            {
                await using var replay=Command(c,tx,"SELECT lifetime_ticks FROM marb_authorization.grants WHERE id=@id",("id",requestId));
                var ticks=(long)(await replay.ExecuteScalarAsync(ct))!;
                if(existing.OwnerScope!=scope||existing.ResourceId!=resourceId||existing.GranteeId!=granteeId||existing.Operation!=operation||ticks!=lifetime.Ticks)
                    throw IdentityRules.Conflict();
                return existing;
            }
            var grantee=await OneAsync(c,tx,"SELECT id FROM marb_identity.users WHERE id=@u AND household_id=@h AND NOT disabled",
                row=>new Existing(row.GetGuid(0)),ct,("u",granteeId),("h",p.HouseholdId));
            var canonical=await OneAsync(c,tx,"SELECT id FROM marb_core.assets WHERE id=@id AND household_id=@h AND scope_kind='PrivateUser' AND scope_id=@u",
                row=>new Existing(row.GetGuid(0)),ct,("id",resourceId),("h",p.HouseholdId),("u",p.UserId));
            if(grantee is null||canonical is null)throw IdentityRules.Forbidden();
            var expiry=clock.GetUtcNow().Add(lifetime);
            await ExecAsync(c,tx,"""
                INSERT INTO marb_authorization.grants(id,household_id,scope_kind,scope_id,resource_id,grantee_id,issuer_id,operation,expires_at,lifetime_ticks)
                VALUES(@id,@h,'PrivateUser',@u,@resource,@grantee,@u,@op,@expiry,@ticks)
                """,ct,("id",requestId),("h",p.HouseholdId),("u",p.UserId),("resource",resourceId),("grantee",granteeId),("op",operation),("expiry",expiry),("ticks",lifetime.Ticks));
            await AuditAsync(c,tx,clock.GetUtcNow(),p.HouseholdId,p.UserId,requestId,"share.create",ct);
            return new ResourceGrant(requestId,scope,resourceId,granteeId,operation,expiry,null);
        },ct);
    }
    public Task RevokeGrantAsync(Principal p,Guid id,CancellationToken ct)=>db.WriteAsync(async(c,tx)=>
    {
        await identity.RequireCurrentAsync(c,tx,p,false,ct);
        var grant=await OneAsync(c,tx,$"SELECT {GrantColumns} FROM marb_authorization.grants WHERE id=@id AND household_id=@h AND issuer_id=@u",
            ReadGrant,ct,("id",id),("h",p.HouseholdId),("u",p.UserId));
        if(grant is null)throw IdentityRules.Forbidden();
        var count=await ExecAsync(c,tx,"UPDATE marb_authorization.grants SET revoked_at=@now WHERE id=@id AND revoked_at IS NULL",ct,("now",clock.GetUtcNow()),("id",id));
        if(count>0)await AuditAsync(c,tx,clock.GetUtcNow(),p.HouseholdId,p.UserId,id,"share.revoke",ct);
        return true;
    },ct);
    public async Task<IReadOnlyList<ResourceGrant>> ListGrantsAsync(Principal p,CancellationToken ct)
    {
        await using var c=await db.OpenAsync(ct);
        await identity.RequireCurrentAsync(c,null,p,false,ct);
        return await ManyAsync(c,null,$"""
            SELECT {GrantColumns} FROM marb_authorization.grants
            WHERE household_id=@h AND (issuer_id=@u OR grantee_id=@u) AND revoked_at IS NULL AND expires_at>@now
            ORDER BY expires_at,id LIMIT 100
            """,ReadGrant,ct,("h",p.HouseholdId),("u",p.UserId),("now",clock.GetUtcNow()));
    }
}

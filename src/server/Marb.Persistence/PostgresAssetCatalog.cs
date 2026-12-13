using Marb.Contracts;
using Npgsql;
using NpgsqlTypes;

namespace Marb.Persistence;

public sealed class PostgresAssetCatalog(NpgsqlDataSource db) : IAssetCatalog, IProviderAssetResolver
{
    private static Asset Read(NpgsqlDataReader r) => new(r.Uuid("id"),r.ReadScope(),r.Text("kind"),
        r.Text("provider"),r.Long("logical_size_bytes"),r.Text("state"),r.OptionalText("content_hash"),
        r.Time("created_at"),r.Time("updated_at"),r.Long("version"));
    private static void Validate(long size,string state,string? hash)
    {
        if(size<0) throw new MarbException(400,"invalid_size","Byte count cannot be negative.");
        Sql.Token(state);
        if(hash is not null && (hash.Length!=64 || !hash.All(Uri.IsHexDigit)))
            throw new MarbException(400,"invalid_hash","Expected a SHA-256 hexadecimal hash.");
    }
    private static void BindContent(NpgsqlCommand cmd,long size,string state,string? hash)
    {
        Validate(size,state,hash);
        cmd.Parameters.AddWithValue("bytes",size);
        cmd.Parameters.AddWithValue("state",state);
        cmd.Add("hash",NpgsqlDbType.Text,hash?.ToLowerInvariant());
    }
    // The outbox event and catalog write commit together. No payload copy.
    private const string EventSql = """
        , event AS (
          INSERT INTO marb_core.outbox(id,topic,aggregate_id,payload)
          SELECT @event,'asset.changed',id,jsonb_build_object('version',version,'householdId',household_id,
                 'scopeKind',scope_kind,'scopeId',scope_id) FROM changed
          RETURNING id
        ) SELECT * FROM changed
        """;
    public async Task<Asset> RegisterAsync(AssetRegistration registration,CancellationToken ct)
    {
        await using var conn=await db.OpenConnectionAsync(ct);
        return await RegisterCoreAsync(conn,null,registration,ct);
    }

    /// Trusted publication participant. Provider metadata and the outbox event are
    /// inserted in the supplied transaction; no independently committed effect.
    public static Task<Asset> RegisterWithinAsync(NpgsqlConnection conn,NpgsqlTransaction tx,
        AssetRegistration registration,CancellationToken ct)
    {
        PublicationTransaction.Require(conn,tx);
        return RegisterCoreAsync(conn,tx,registration,ct);
    }
    private static async Task<Asset> RegisterCoreAsync(NpgsqlConnection conn,NpgsqlTransaction? tx,
        AssetRegistration registration,CancellationToken ct)
    {
        Sql.Token(registration.Kind); Sql.Token(registration.Provider);
        if (string.IsNullOrWhiteSpace(registration.ProviderReference) || registration.ProviderReference.Length>1024)
            throw new MarbException(400,"invalid_provider_reference","Invalid provider reference.");
        await using(var cmd=new NpgsqlCommand("""
            WITH changed AS (
              INSERT INTO marb_core.assets(id,household_id,scope_kind,scope_id,kind,provider,provider_reference,
                  logical_size_bytes,state,content_hash)
              VALUES(@id,@household,@kind,@scope,@assetKind,@provider,@reference,@bytes,@state,@hash)
              ON CONFLICT(household_id,scope_kind,scope_id,provider,provider_reference) DO NOTHING
              RETURNING *
            )
            """+EventSql,conn,tx))
        {
            cmd.AddScope(registration.OwnerScope);
            cmd.Parameters.AddWithValue("id",Guid.NewGuid());cmd.Parameters.AddWithValue("event",Guid.NewGuid());
            cmd.Parameters.AddWithValue("assetKind",registration.Kind);cmd.Parameters.AddWithValue("provider",registration.Provider);
            cmd.Parameters.AddWithValue("reference",registration.ProviderReference);
            BindContent(cmd,registration.LogicalSizeBytes,registration.State,registration.ContentHash);
            var inserted=await cmd.ReadAsync(Read,ct);
            if(inserted.Count==1) return inserted[0];
        }
        await using var existing=new NpgsqlCommand("SELECT * FROM marb_core.assets WHERE "+Sql.Scope+
            " AND provider=@provider AND provider_reference=@reference",conn,tx);
        existing.AddScope(registration.OwnerScope);
        existing.Parameters.AddWithValue("provider",registration.Provider);
        existing.Parameters.AddWithValue("reference",registration.ProviderReference);
        var asset=(await existing.ReadAsync(Read,ct)).SingleOrDefault();
        if(asset is null || asset.Kind!=registration.Kind || asset.LogicalSizeBytes!=registration.LogicalSizeBytes ||
            asset.State!=registration.State || asset.ContentHash!=registration.ContentHash?.ToLowerInvariant())
            throw new MarbException(409,"asset_reference_conflict","Provider reference already registered with different metadata.");
        return asset;
    }
    public async Task<string?> ResolveAsync(OwnerScope scope,Guid assetId,string provider,CancellationToken ct)
    {
        Sql.Token(provider);
        await using var cmd=db.CreateCommand("SELECT provider_reference FROM marb_core.assets WHERE "+Sql.Scope+" AND id=@id AND provider=@provider");
        cmd.AddScope(scope);cmd.Parameters.AddWithValue("id",assetId);cmd.Parameters.AddWithValue("provider",provider);
        return await cmd.ExecuteScalarAsync(ct) as string;
    }
    /// Locks the exact scoped original for version/hash validation in the same
    /// publication transaction. A caller still owns authorization and quota.
    public static async Task<Asset?> GetForUpdateAsync(NpgsqlConnection conn,NpgsqlTransaction tx,
        OwnerScope scope,Guid id,CancellationToken ct)
    {
        PublicationTransaction.Require(conn,tx);
        await using var cmd=new NpgsqlCommand("SELECT * FROM marb_core.assets WHERE "+Sql.Scope+
            " AND id=@id FOR UPDATE",conn,tx);
        cmd.AddScope(scope);cmd.Parameters.AddWithValue("id",id);
        return (await cmd.ReadAsync(Read,ct)).SingleOrDefault();
    }
    public async Task<Asset?> GetAsync(OwnerScope scope,Guid id,CancellationToken ct)
    {
        await using var cmd=db.CreateCommand("SELECT * FROM marb_core.assets WHERE "+Sql.Scope+" AND id=@id");
        cmd.AddScope(scope);cmd.Parameters.AddWithValue("id",id);
        return (await cmd.ReadAsync(Read,ct)).SingleOrDefault();
    }
    public async Task<Asset> UpdateAsync(OwnerScope scope,Guid id,long expectedVersion,long logicalSizeBytes,
        string state,string? contentHash,CancellationToken ct)
    {
        await using var cmd=db.CreateCommand("""
            WITH changed AS (
              UPDATE marb_core.assets SET logical_size_bytes=@bytes,state=@state,content_hash=@hash,
              version=version+1,updated_at=clock_timestamp() WHERE
            """+" "+Sql.Scope+" AND id=@id AND version=@version RETURNING *)"+EventSql);
        cmd.AddScope(scope);cmd.Parameters.AddWithValue("id",id);
        cmd.Parameters.AddWithValue("version",expectedVersion);cmd.Parameters.AddWithValue("event",Guid.NewGuid());
        BindContent(cmd,logicalSizeBytes,state,contentHash);
        var changed=(await cmd.ReadAsync(Read,ct)).SingleOrDefault();
        return changed??throw new MarbException(409,"asset_version_conflict","Asset missing or version changed.");
    }
    public async Task<Page<Asset>> ListAsync(OwnerScope scope,string? cursor,int limit,CancellationToken ct)
    {
        await using var cmd=db.CreateCommand("SELECT * FROM marb_core.assets WHERE "+Sql.Scope+
            " AND (@cursor IS NULL OR id>@cursor) ORDER BY id LIMIT @limit");
        cmd.AddScope(scope);cmd.PageParams(cursor,limit);
        return Sql.Page(await cmd.ReadAsync(Read,ct),limit,a=>a.Id);
    }
    public async Task<CatalogUsage> GetUsageAsync(OwnerScope scope,CancellationToken ct)
    {
        await using var cmd=db.CreateCommand("SELECT count(*) AS count,COALESCE(sum(logical_size_bytes),0)::bigint AS bytes FROM marb_core.assets WHERE "+Sql.Scope);
        cmd.AddScope(scope);
        return (await cmd.ReadAsync(r=>new CatalogUsage(r.Long("count"),r.Long("bytes")),ct)).Single();
    }
}

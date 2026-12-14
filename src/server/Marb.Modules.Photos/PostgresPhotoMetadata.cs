using System.Text.Json;
using Marb.Contracts;
using Marb.Persistence;
using Npgsql;
using NpgsqlTypes;

namespace Marb.Modules.Photos;

internal sealed class PostgresPhotoMetadata(NpgsqlDataSource db) : IPhotoMetadata
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private const string ScopeSql="household_id=@h AND user_id=@u";
    private const string TransferSelect="SELECT record FROM marb_photos.transfers WHERE "+ScopeSql;
    private static DatabaseMigration ReadMigration(string id,string name,string dependency)
    {
        using var stream=typeof(PostgresPhotoMetadata).Assembly.GetManifestResourceStream(
            "Marb.Modules.Photos.Migrations."+name)??throw new InvalidOperationException("Photo migration missing.");
        using var reader=new StreamReader(stream);
        return new(id,reader.ReadToEnd(),[dependency]);
    }
    public static DatabaseMigration Migration()=>ReadMigration("photos.001","001_photos.sql","core.001");
    public static DatabaseMigration CleanupMigration()=>ReadMigration("photos.002","002_cleanup.sql","photos.001");
    private static T Parse<T>(string json) where T:class =>
        JsonSerializer.Deserialize<T>(json,Json) ?? throw PhotoErrors.Unavailable("Photo metadata is invalid.");
    private NpgsqlCommand Scoped(string sql,OwnerScope scope)
    {
        if(!scope.IsValid||scope.Kind!=ScopeKind.PrivateUser)throw PhotoErrors.Invalid("Invalid private photo scope.");
        var cmd=db.CreateCommand(sql);
        cmd.Parameters.AddWithValue("h",scope.HouseholdId);
        cmd.Parameters.AddWithValue("u",scope.ScopeId);
        return cmd;
    }
    private static void Arg(NpgsqlCommand cmd,string name,NpgsqlDbType type,object? value) =>
        cmd.Parameters.Add(name,type).Value=value??DBNull.Value;
    private static void Record<T>(NpgsqlCommand cmd,T value)=>
        Arg(cmd,"record",NpgsqlDbType.Jsonb,JsonSerializer.Serialize(value,Json));
    private static async Task<T?> One<T>(NpgsqlCommand cmd,CancellationToken ct) where T:class =>
        await cmd.ExecuteScalarAsync(ct) is string json ? Parse<T>(json) : null;

    public async Task BindRootAsync(Guid rootId,bool mayInitialize,CancellationToken ct)
    {
        // Once the DB and stage root have been paired, neither a blank database nor
        // a new directory can silently replace one side of that consistency boundary.
        if(mayInitialize)
        {
            await using var insert=db.CreateCommand(
                "INSERT INTO marb_photos.stage_identity(singleton,root_id) VALUES(true,@id) ON CONFLICT DO NOTHING");
            insert.Parameters.AddWithValue("id",rootId);
            await insert.ExecuteNonQueryAsync(ct);
        }
        await using var read=db.CreateCommand("SELECT root_id FROM marb_photos.stage_identity WHERE singleton=true");
        if(await read.ExecuteScalarAsync(ct) is not Guid bound||bound!=rootId)
            throw PhotoErrors.Unavailable("Photo metadata and stage volume do not belong to the same backup set.");
    }
    public async Task<Transfer?> GetAsync(OwnerScope scope,Guid id,CancellationToken ct)
    {
        await using var cmd=Scoped(TransferSelect+" AND id=@id",scope);
        cmd.Parameters.AddWithValue("id",id);return await One<Transfer>(cmd,ct);
    }
    public async Task<Transfer?> ByHashAsync(OwnerScope scope,string hash,CancellationToken ct)
    {
        await using var cmd=Scoped(TransferSelect+" AND sha256=@hash AND NOT cancelled",scope);
        cmd.Parameters.AddWithValue("hash",hash);return await One<Transfer>(cmd,ct);
    }
    public async Task<Transfer?> ByAssetAsync(OwnerScope scope,Guid assetId,CancellationToken ct)
    {
        await using var cmd=Scoped(TransferSelect+" AND asset_id=@id AND verified",scope);
        cmd.Parameters.AddWithValue("id",assetId);return await One<Transfer>(cmd,ct);
    }
    public async Task SaveAsync(OwnerScope scope,Transfer t,CancellationToken ct)
    {
        await using var cmd=Scoped("""
            INSERT INTO marb_photos.transfers AS prior
              (household_id,user_id,id,sha256,size_bytes,capture_ticks,name,provider_user_id,
               asset_id,verified,cancelled,favorite,expires_at,cleanup_pending,record)
            VALUES (@h,@u,@id,@hash,@size,@ticks,@name,@provider,@asset,@verified,@cancelled,
                    @favorite,@expiry,@cleanup,@record)
            ON CONFLICT (household_id,user_id,id) DO UPDATE SET
              asset_id=EXCLUDED.asset_id,verified=EXCLUDED.verified,cancelled=EXCLUDED.cancelled,
              favorite=EXCLUDED.favorite,expires_at=EXCLUDED.expires_at,
              cleanup_pending=EXCLUDED.cleanup_pending,record=EXCLUDED.record
            WHERE prior.sha256=EXCLUDED.sha256 AND prior.size_bytes=EXCLUDED.size_bytes
              AND prior.capture_ticks=EXCLUDED.capture_ticks AND prior.name=EXCLUDED.name
              AND prior.provider_user_id=EXCLUDED.provider_user_id
              AND (NOT prior.verified OR EXCLUDED.verified)
              AND (NOT prior.cancelled OR EXCLUDED.cancelled)
              AND (prior.asset_id IS NULL OR prior.asset_id=EXCLUDED.asset_id)
            """,scope);
        cmd.Parameters.AddWithValue("id",t.Id);
        cmd.Parameters.AddWithValue("hash",t.Input.Sha256);
        cmd.Parameters.AddWithValue("size",t.Input.Size);
        cmd.Parameters.AddWithValue("ticks",t.Input.CapturedAt.UtcTicks);
        cmd.Parameters.AddWithValue("name",t.Input.Name);
        cmd.Parameters.AddWithValue("provider",t.ProviderUserId);
        Arg(cmd,"asset",NpgsqlDbType.Uuid,t.CatalogId);
        cmd.Parameters.AddWithValue("verified",t.Verified);
        cmd.Parameters.AddWithValue("cancelled",t.Cancelled);
        cmd.Parameters.AddWithValue("favorite",t.Favorite);
        cmd.Parameters.AddWithValue("expiry",t.Expiry.ToUniversalTime());
        cmd.Parameters.AddWithValue("cleanup",t.CleanupPending);
        Record(cmd,t);
        try
        {
            if(await cmd.ExecuteNonQueryAsync(ct)!=1)throw PhotoErrors.Conflict("Photo state changed; reconciliation required.");
        }
        catch(PostgresException e) when(e.SqlState=="23505")
        {throw PhotoErrors.Conflict("A scoped photo identity or digest already exists.");}
    }
    public async Task<StartReceipt?> GetReceiptAsync(OwnerScope scope,Guid key,CancellationToken ct)
    {
        await using var cmd=Scoped("SELECT record FROM marb_photos.receipts WHERE "+ScopeSql+" AND id=@id",scope);
        cmd.Parameters.AddWithValue("id",key);return await One<StartReceipt>(cmd,ct);
    }
    public async Task SaveReceiptAsync(OwnerScope scope,Guid key,StartReceipt receipt,CancellationToken ct)
    {
        await using var cmd=Scoped("""
            INSERT INTO marb_photos.receipts(household_id,user_id,id,transfer_id,record)
            VALUES (@h,@u,@id,@transfer,@record) ON CONFLICT DO NOTHING
            """,scope);
        cmd.Parameters.AddWithValue("id",key);cmd.Parameters.AddWithValue("transfer",receipt.UploadId);
        Record(cmd,receipt);
        if(await cmd.ExecuteNonQueryAsync(ct)==0 && await GetReceiptAsync(scope,key,ct)!=receipt)
            throw PhotoErrors.Conflict("Photo idempotency key changed.");
    }
    public async Task<IReadOnlyList<PhotoItem>> ListAsync(OwnerScope scope,long ticks,Guid after,int limit,
        string? query,bool? favorite,Guid[]? membership,CancellationToken ct)
    {
        // Cursor contains only opaque Marb IDs and UTC ticks. No unbounded in-memory library scan.
        await using var cmd=Scoped(TransferSelect+"""
             AND verified AND (capture_ticks<@ticks OR (capture_ticks=@ticks AND asset_id>@after))
             AND (@q IS NULL OR strpos(lower(name),lower(@q))>0)
             AND (@fav IS NULL OR favorite=@fav)
             AND (@members IS NULL OR asset_id=ANY(@members))
             ORDER BY capture_ticks DESC,asset_id LIMIT @limit
            """,scope);
        cmd.Parameters.AddWithValue("ticks",ticks);cmd.Parameters.AddWithValue("after",after);
        Arg(cmd,"q",NpgsqlDbType.Text,string.IsNullOrEmpty(query)?null:query);
        Arg(cmd,"fav",NpgsqlDbType.Boolean,favorite);
        Arg(cmd,"members",NpgsqlDbType.Array|NpgsqlDbType.Uuid,membership);
        cmd.Parameters.AddWithValue("limit",limit);
        var items=new List<PhotoItem>(limit);
        await using var reader=await cmd.ExecuteReaderAsync(ct);
        while(await reader.ReadAsync(ct))items.Add(Parse<Transfer>(reader.GetString(0)).Item);
        return items;
    }
    public async Task<PhotoAlbum?> GetAlbumAsync(OwnerScope scope,Guid id,CancellationToken ct)
    {
        await using var cmd=Scoped("SELECT record FROM marb_photos.albums WHERE "+ScopeSql+" AND id=@id",scope);
        cmd.Parameters.AddWithValue("id",id);return await One<PhotoAlbum>(cmd,ct);
    }
    public async Task SaveAlbumAsync(OwnerScope scope,PhotoAlbum album,CancellationToken ct)
    {
        await using var cmd=Scoped("""
            INSERT INTO marb_photos.albums(household_id,user_id,id,name,record)
            VALUES(@h,@u,@id,@name,@record) ON CONFLICT DO NOTHING
            """,scope);
        cmd.Parameters.AddWithValue("id",album.Id);cmd.Parameters.AddWithValue("name",album.Name);Record(cmd,album);
        if(await cmd.ExecuteNonQueryAsync(ct)==0)
        {
            var prior=await GetAlbumAsync(scope,album.Id,ct);
            if(prior is null||prior.Name!=album.Name||!prior.AssetIds.SequenceEqual(album.AssetIds))
                throw PhotoErrors.Conflict("Album identity already exists with different contents.");
        }
    }
    public async Task<PhotoAlbum[]> AlbumsAsync(OwnerScope scope,CancellationToken ct)
    {
        await using var cmd=Scoped("SELECT record FROM marb_photos.albums WHERE "+ScopeSql+" ORDER BY name,id LIMIT 1001",scope);
        var rows=new List<PhotoAlbum>();
        await using var reader=await cmd.ExecuteReaderAsync(ct);
        while(await reader.ReadAsync(ct))
        {
            if(rows.Count==1000)throw PhotoErrors.Unavailable("Album catalog exceeds current supported limit.");
            rows.Add(Parse<PhotoAlbum>(reader.GetString(0)));
        }
        return rows.ToArray();
    }
    public async Task<IReadOnlyList<CleanupCandidate>> CleanupCandidatesAsync(DateTimeOffset now,int limit,CancellationToken ct)
    {
        if(limit is <1 or >100)throw new ArgumentOutOfRangeException(nameof(limit));
        await using var cmd=db.CreateCommand("""
            SELECT household_id,user_id,id FROM marb_photos.transfers
            WHERE cleanup_pending AND next_cleanup_at<=@now AND
                (verified OR (NOT COALESCE((record->>'providerAttempted')::boolean,false)
                 AND (record->>'providerId') IS NULL AND NOT COALESCE((record->>'charged')::boolean,false)
                 AND asset_id IS NULL AND (cancelled OR expires_at<=@now)))
            ORDER BY next_cleanup_at,expires_at,household_id,user_id,id LIMIT @limit
            """);
        cmd.Parameters.AddWithValue("now",now.ToUniversalTime());cmd.Parameters.AddWithValue("limit",limit);
        var result=new List<CleanupCandidate>(limit);
        await using var reader=await cmd.ExecuteReaderAsync(ct);
        while(await reader.ReadAsync(ct))result.Add(new(new(reader.GetGuid(0),ScopeKind.PrivateUser,reader.GetGuid(1)),reader.GetGuid(2)));
        return result;
    }
    public async Task DeferCleanupAsync(OwnerScope scope,Guid id,DateTimeOffset retryAt,CancellationToken ct)
    {
        await using var cmd=Scoped("UPDATE marb_photos.transfers SET next_cleanup_at=@retry WHERE "+ScopeSql+" AND id=@id",scope);
        cmd.Parameters.AddWithValue("id",id);cmd.Parameters.AddWithValue("retry",retryAt.ToUniversalTime());
        await cmd.ExecuteNonQueryAsync(ct);
    }
}

using Npgsql;

namespace Marb.Modules.Photos;

/// <summary>
/// Explicit host-local migration/operator seam. The runtime account may modify
/// only the photo tables needed for normal uploads; no DDL, deletes or grants.
/// This does not provision users, reconcile quotas or access provider payloads.
/// </summary>
public static class PhotoDatabasePrivileges
{
    private static readonly string[] Tables = ["stage_identity","transfers","receipts","albums"];
    private static readonly string[] Mutable = ["transfers"];
    private const string RoleCheck = """
        SELECT EXISTS(
            SELECT 1 FROM pg_catalog.pg_roles r
            WHERE r.rolname=@role AND r.rolcanlogin AND NOT r.rolsuper
              AND NOT r.rolcreaterole AND NOT r.rolcreatedb AND NOT r.rolreplication AND NOT r.rolbypassrls
              AND NOT EXISTS(SELECT 1 FROM pg_catalog.pg_auth_members m WHERE m.member=r.oid)
              AND NOT EXISTS(SELECT 1 FROM pg_catalog.pg_database d WHERE d.datname=current_database() AND d.datdba=r.oid)
              AND NOT pg_catalog.has_database_privilege(r.oid,current_database(),'CREATE')
              AND EXISTS(SELECT 1 FROM pg_catalog.pg_namespace n WHERE n.nspname='marb_photos'
                    AND n.nspowner<>r.oid
                    AND NOT pg_catalog.has_schema_privilege(r.oid,n.oid,'CREATE')
                    AND NOT pg_catalog.has_schema_privilege(r.oid,n.oid,'USAGE WITH GRANT OPTION'))
        )
        """;
    private const string ExcessCheck = """
        SELECT EXISTS(
            SELECT 1 FROM pg_catalog.pg_class c
            JOIN pg_catalog.pg_namespace n ON n.oid=c.relnamespace
            JOIN pg_catalog.pg_roles r ON r.rolname=@role
            WHERE n.nspname='marb_photos' AND c.relkind IN ('r','p','v','m','f')
              AND (c.relowner=r.oid
                OR pg_catalog.has_table_privilege(r.oid,c.oid,'DELETE')
                OR pg_catalog.has_table_privilege(r.oid,c.oid,'TRUNCATE')
                OR pg_catalog.has_table_privilege(r.oid,c.oid,'TRIGGER')
                OR pg_catalog.has_table_privilege(r.oid,c.oid,'REFERENCES')
                OR pg_catalog.has_any_column_privilege(r.oid,c.oid,'REFERENCES')
                OR pg_catalog.has_any_column_privilege(r.oid,c.oid,'SELECT WITH GRANT OPTION')
                OR pg_catalog.has_any_column_privilege(r.oid,c.oid,'INSERT WITH GRANT OPTION')
                OR pg_catalog.has_any_column_privilege(r.oid,c.oid,'UPDATE WITH GRANT OPTION')
                OR (NOT (c.relname::text=ANY(@tables)) AND
                     (pg_catalog.has_any_column_privilege(r.oid,c.oid,'SELECT')
                       OR pg_catalog.has_any_column_privilege(r.oid,c.oid,'INSERT')))
                OR (NOT (c.relname::text=ANY(@mutable)) AND pg_catalog.has_any_column_privilege(r.oid,c.oid,'UPDATE')))
        ) OR EXISTS (
            SELECT 1 FROM pg_catalog.pg_class c
            JOIN pg_catalog.pg_namespace n ON n.oid=c.relnamespace
            JOIN pg_catalog.pg_roles r ON r.rolname=@role
            WHERE n.nspname='marb_photos' AND c.relkind='S'
              AND (c.relowner=r.oid OR pg_catalog.has_sequence_privilege(r.oid,c.oid,'USAGE')
                OR pg_catalog.has_sequence_privilege(r.oid,c.oid,'SELECT')
                OR pg_catalog.has_sequence_privilege(r.oid,c.oid,'UPDATE'))
        )
        """;
    private const string RequiredCheck = """
        SELECT pg_catalog.has_schema_privilege(@role,'marb_photos','USAGE')
          AND pg_catalog.has_schema_privilege(@role,'marb_core','USAGE')
          AND pg_catalog.has_table_privilege(@role,'marb_core.server_identity','SELECT')
          AND NOT EXISTS(
            SELECT 1 FROM unnest(@tables) AS t(name)
            WHERE NOT COALESCE(pg_catalog.has_table_privilege(@role,'marb_photos.'||t.name,'SELECT'),false)
               OR NOT COALESCE(pg_catalog.has_table_privilege(@role,'marb_photos.'||t.name,'INSERT'),false))
          AND NOT EXISTS(
            SELECT 1 FROM unnest(@mutable) AS t(name)
            WHERE NOT COALESCE(pg_catalog.has_table_privilege(@role,'marb_photos.'||t.name,'UPDATE'),false))
        """;

    private static async Task<bool> CheckAsync(NpgsqlConnection c,NpgsqlTransaction tx,string sql,string role,CancellationToken ct)
    {
        await using var cmd=new NpgsqlCommand(sql,c,tx){CommandTimeout=15};
        cmd.Parameters.AddWithValue("role",role);
        cmd.Parameters.AddWithValue("tables",Tables);
        cmd.Parameters.AddWithValue("mutable",Mutable);
        return await cmd.ExecuteScalarAsync(ct) is true;
    }
    private static async Task ExecuteAsync(NpgsqlConnection c,NpgsqlTransaction tx,string sql,CancellationToken ct)
    {
        await using var cmd=new NpgsqlCommand(sql,c,tx){CommandTimeout=30};
        await cmd.ExecuteNonQueryAsync(ct);
    }
    private static async Task<string> RequireServerAsync(NpgsqlConnection c,NpgsqlTransaction tx,Guid expected,CancellationToken ct)
    {
        if(expected==Guid.Empty)throw new InvalidOperationException("Expected server identity required.");
        await using var check=new NpgsqlCommand("SELECT id FROM marb_core.server_identity WHERE singleton=true",c,tx);
        if(await check.ExecuteScalarAsync(ct) is not Guid id||id!=expected)
            throw new InvalidOperationException("Photo database server identity does not match.");
        await using var current=new NpgsqlCommand("SELECT current_user",c,tx);
        return await current.ExecuteScalarAsync(ct) as string??throw new InvalidOperationException("Runtime role missing.");
    }
    private static void ValidateRole(string role)
    {
        if(string.IsNullOrWhiteSpace(role)||role.Length>63||
           !role.All(ch=>char.IsAsciiLetterOrDigit(ch)||ch is '_' or '-'))
            throw new ArgumentException("Invalid photo database runtime role.");
    }

    public static async Task GrantAsync(NpgsqlDataSource migrationSource,Guid expectedServerId,string runtimeRole,CancellationToken ct)
    {
        ValidateRole(runtimeRole);
        await using var c=await migrationSource.OpenConnectionAsync(ct);
        await using var tx=await c.BeginTransactionAsync(ct);
        await ExecuteAsync(c,tx,"SELECT pg_advisory_xact_lock(742083190123)",ct);
        if(await RequireServerAsync(c,tx,expectedServerId,ct)==runtimeRole||
           !await CheckAsync(c,tx,RoleCheck,runtimeRole,ct))
            throw new InvalidOperationException("Photo runtime role is missing, privileged or owns the schema.");
        // Only lane-owned schema. No role creation, broad future grants or peer writes.
        await ExecuteAsync(c,tx,"REVOKE ALL ON SCHEMA marb_photos FROM PUBLIC",ct);
        await ExecuteAsync(c,tx,"REVOKE ALL ON ALL TABLES IN SCHEMA marb_photos FROM PUBLIC",ct);
        await ExecuteAsync(c,tx,"REVOKE ALL ON ALL SEQUENCES IN SCHEMA marb_photos FROM PUBLIC",ct);
        if(await CheckAsync(c,tx,ExcessCheck,runtimeRole,ct))
            throw new InvalidOperationException("Photo runtime role has excessive privileges; operator review required.");
        using var quote=new NpgsqlCommandBuilder();
        var role=quote.QuoteIdentifier(runtimeRole);
        await ExecuteAsync(c,tx,"GRANT USAGE ON SCHEMA marb_photos TO "+role,ct);
        await ExecuteAsync(c,tx,"GRANT SELECT,INSERT ON marb_photos.stage_identity,marb_photos.receipts,marb_photos.albums TO "+role,ct);
        await ExecuteAsync(c,tx,"GRANT SELECT,INSERT,UPDATE ON marb_photos.transfers TO "+role,ct);
        if(!await CheckAsync(c,tx,RequiredCheck,runtimeRole,ct))
            throw new InvalidOperationException("Required photo runtime grants are missing.");
        await tx.CommitAsync(ct);
    }

    public static async Task VerifyRuntimeAsync(NpgsqlDataSource runtimeSource,Guid expectedServerId,CancellationToken ct)
    {
        await using var c=await runtimeSource.OpenConnectionAsync(ct);
        await using var tx=await c.BeginTransactionAsync(ct);
        await ExecuteAsync(c,tx,"SET TRANSACTION READ ONLY",ct);
        var role=await RequireServerAsync(c,tx,expectedServerId,ct);
        if(!await CheckAsync(c,tx,RoleCheck,role,ct)||
           await CheckAsync(c,tx,ExcessCheck,role,ct)||
           !await CheckAsync(c,tx,RequiredCheck,role,ct))
            throw new InvalidOperationException("Photo runtime role is elevated or lacks exact privileges.");
        await tx.CommitAsync(ct);
    }
}

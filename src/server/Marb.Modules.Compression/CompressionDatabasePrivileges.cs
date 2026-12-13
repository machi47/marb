using Npgsql;

namespace Marb.Modules.Compression;

/// Host-local migration operator hook. Compression owns these three tables only.
/// Never run as the gateway or grant DDL/DELETE to its runtime login.
public static class CompressionDatabasePrivileges
{
    private const string RoleCheck="""
        SELECT EXISTS(
          SELECT 1 FROM pg_catalog.pg_roles r
          WHERE r.rolname=@role AND r.rolcanlogin AND NOT r.rolsuper
            AND NOT r.rolcreaterole AND NOT r.rolcreatedb AND NOT r.rolreplication AND NOT r.rolbypassrls
            AND NOT EXISTS(SELECT 1 FROM pg_catalog.pg_auth_members m WHERE m.member=r.oid)
            AND NOT EXISTS(SELECT 1 FROM pg_catalog.pg_database d WHERE d.datname=current_database() AND d.datdba=r.oid)
            AND NOT pg_catalog.has_database_privilege(r.oid,current_database(),'CREATE')
            AND NOT EXISTS(SELECT 1 FROM pg_catalog.pg_namespace n WHERE n.nspname='marb_compression'
                AND (n.nspowner=r.oid OR pg_catalog.has_schema_privilege(r.oid,n.oid,'CREATE')
                    OR pg_catalog.has_schema_privilege(r.oid,n.oid,'USAGE WITH GRANT OPTION')))
        )
        """;
    private const string ExcessCheck="""
        SELECT EXISTS(
          SELECT 1 FROM pg_catalog.pg_class c
          JOIN pg_catalog.pg_namespace n ON n.oid=c.relnamespace
          JOIN pg_catalog.pg_roles r ON r.rolname=@role
          WHERE n.nspname='marb_compression' AND c.relkind IN ('r','p','v','m','f')
            AND (c.relowner=r.oid
                OR pg_catalog.has_table_privilege(r.oid,c.oid,'DELETE')
                OR pg_catalog.has_table_privilege(r.oid,c.oid,'TRUNCATE')
                OR pg_catalog.has_table_privilege(r.oid,c.oid,'TRIGGER')
                OR pg_catalog.has_table_privilege(r.oid,c.oid,'REFERENCES')
                OR pg_catalog.has_table_privilege(r.oid,c.oid,'SELECT WITH GRANT OPTION')
                OR pg_catalog.has_table_privilege(r.oid,c.oid,'INSERT WITH GRANT OPTION')
                OR pg_catalog.has_table_privilege(r.oid,c.oid,'UPDATE WITH GRANT OPTION')
                OR pg_catalog.has_any_column_privilege(r.oid,c.oid,'SELECT WITH GRANT OPTION')
                OR pg_catalog.has_any_column_privilege(r.oid,c.oid,'INSERT WITH GRANT OPTION')
                OR pg_catalog.has_any_column_privilege(r.oid,c.oid,'UPDATE WITH GRANT OPTION')
                OR pg_catalog.has_any_column_privilege(r.oid,c.oid,'REFERENCES')
                OR (c.relname NOT IN ('admissions','attempts','publications')
                    AND (pg_catalog.has_any_column_privilege(r.oid,c.oid,'SELECT')
                        OR pg_catalog.has_any_column_privilege(r.oid,c.oid,'INSERT')))
                OR (c.relname NOT IN ('admissions','attempts')
                    AND pg_catalog.has_any_column_privilege(r.oid,c.oid,'UPDATE')))
        ) OR EXISTS(
          SELECT 1 FROM pg_catalog.pg_class c
          JOIN pg_catalog.pg_namespace n ON n.oid=c.relnamespace
          JOIN pg_catalog.pg_roles r ON r.rolname=@role
          WHERE n.nspname='marb_compression' AND c.relkind='S'
            AND (c.relowner=r.oid OR pg_catalog.has_sequence_privilege(r.oid,c.oid,'USAGE')
              OR pg_catalog.has_sequence_privilege(r.oid,c.oid,'SELECT')
              OR pg_catalog.has_sequence_privilege(r.oid,c.oid,'UPDATE'))
        )
        """;
    private const string RequiredCheck="""
        SELECT pg_catalog.has_schema_privilege(@role,'marb_compression','USAGE')
          AND NOT EXISTS(SELECT 1 FROM unnest(ARRAY['admissions','attempts','publications']) AS t(name)
              WHERE NOT (pg_catalog.has_table_privilege(@role,'marb_compression.'||t.name,'SELECT')
                     AND pg_catalog.has_table_privilege(@role,'marb_compression.'||t.name,'INSERT')))
          AND NOT EXISTS(SELECT 1 FROM unnest(ARRAY['admissions','attempts']) AS t(name)
              WHERE NOT pg_catalog.has_table_privilege(@role,'marb_compression.'||t.name,'UPDATE'))
        """;

    private static async Task<bool> CheckAsync(NpgsqlConnection c,NpgsqlTransaction? tx,string sql,string role,CancellationToken ct)
    {
        await using var cmd=new NpgsqlCommand(sql,c,tx){CommandTimeout=30};
        cmd.Parameters.AddWithValue("role",role);
        return await cmd.ExecuteScalarAsync(ct) is true;
    }
    private static async Task<string> RoleAsync(NpgsqlConnection c,NpgsqlTransaction? tx,CancellationToken ct)
    {
        await using var cmd=new NpgsqlCommand("SELECT current_user",c,tx);
        return await cmd.ExecuteScalarAsync(ct) as string??throw new InvalidOperationException("Missing database role.");
    }
    private static async Task ServerAsync(NpgsqlConnection c,NpgsqlTransaction? tx,Guid expected,CancellationToken ct)
    {
        await using var cmd=new NpgsqlCommand("SELECT id FROM marb_core.server_identity WHERE singleton=true",c,tx);
        if(expected==Guid.Empty||await cmd.ExecuteScalarAsync(ct) is not Guid id||id!=expected)
            throw new InvalidOperationException("Database server identity does not match.");
    }
    private static async Task RequireRoleAsync(NpgsqlConnection c,NpgsqlTransaction? tx,string role,CancellationToken ct)
    {
        if(!await CheckAsync(c,tx,RoleCheck,role,ct)||await CheckAsync(c,tx,ExcessCheck,role,ct))
            throw new InvalidOperationException("Compression runtime role is elevated or has excess privileges.");
    }
    public static async Task GrantAsync(NpgsqlDataSource migrationSource,Guid expectedServerId,string runtimeRole,CancellationToken ct)
    {
        if(string.IsNullOrWhiteSpace(runtimeRole)||runtimeRole.Length>63||
            !runtimeRole.All(ch=>char.IsAsciiLetterOrDigit(ch)||ch is '_' or '-'))
            throw new InvalidOperationException("Invalid runtime role.");
        await using var c=await migrationSource.OpenConnectionAsync(ct);
        await using var tx=await c.BeginTransactionAsync(ct);
        await CompressionPublicationJournal.ExecuteAsync(c,tx,"SELECT pg_advisory_xact_lock(742083190123)",ct);
        await ServerAsync(c,tx,expectedServerId,ct);
        if(await RoleAsync(c,tx,ct)==runtimeRole)throw new InvalidOperationException("Separate migration role required.");
        await CompressionPublicationJournal.ExecuteAsync(c,tx,"REVOKE ALL ON SCHEMA marb_compression FROM PUBLIC",ct);
        await CompressionPublicationJournal.ExecuteAsync(c,tx,"REVOKE ALL ON ALL TABLES IN SCHEMA marb_compression FROM PUBLIC",ct);
        await RequireRoleAsync(c,tx,runtimeRole,ct);
        string role=new NpgsqlCommandBuilder().QuoteIdentifier(runtimeRole);
        await CompressionPublicationJournal.ExecuteAsync(c,tx,"GRANT USAGE ON SCHEMA marb_compression TO "+role,ct);
        await CompressionPublicationJournal.ExecuteAsync(c,tx,"GRANT SELECT,INSERT,UPDATE ON marb_compression.admissions,marb_compression.attempts TO "+role,ct);
        await CompressionPublicationJournal.ExecuteAsync(c,tx,"GRANT SELECT,INSERT ON marb_compression.publications TO "+role,ct);
        if(!await CheckAsync(c,tx,RequiredCheck,runtimeRole,ct))
            throw new InvalidOperationException("Compression runtime grants missing.");
        await tx.CommitAsync(ct);
    }
    public static async Task VerifyRuntimeAsync(NpgsqlDataSource runtimeSource,Guid expectedServerId,CancellationToken ct)
    {
        await using var c=await runtimeSource.OpenConnectionAsync(ct);
        await ServerAsync(c,null,expectedServerId,ct);
        string role=await RoleAsync(c,null,ct);
        await RequireRoleAsync(c,null,role,ct);
        if(!await CheckAsync(c,null,RequiredCheck,role,ct))
            throw new InvalidOperationException("Compression runtime grants missing.");
    }
}

using Npgsql;

namespace Marb.Persistence;

/// Local operator only. Core schema is owned by the migration role; runtime has
/// exact DML needed by queue/catalog/outbox/replay and read-only identity/ledger.
/// No role creation, superuser grants, DDL, DELETE or schema ownership.
public static class CoreDatabasePrivileges
{
    private const string RoleCheck="""
        SELECT EXISTS(
            SELECT 1 FROM pg_catalog.pg_roles r
            WHERE r.rolname=@role AND r.rolcanlogin AND NOT r.rolsuper
              AND NOT r.rolcreaterole AND NOT r.rolcreatedb AND NOT r.rolreplication AND NOT r.rolbypassrls
              AND NOT EXISTS(SELECT 1 FROM pg_catalog.pg_auth_members m WHERE m.member=r.oid)
              AND NOT EXISTS(SELECT 1 FROM pg_catalog.pg_database d WHERE d.datname=current_database() AND d.datdba=r.oid)
              AND NOT pg_catalog.has_database_privilege(r.oid,current_database(),'CREATE')
              AND NOT EXISTS(SELECT 1 FROM pg_catalog.pg_namespace n
                  WHERE n.nspname='marb_core' AND (n.nspowner=r.oid OR pg_catalog.has_schema_privilege(r.oid,n.oid,'CREATE')))
        )
        """;
    private const string ExcessCheck="""
        SELECT EXISTS(
            SELECT 1 FROM pg_catalog.pg_class c
            JOIN pg_catalog.pg_namespace n ON n.oid=c.relnamespace
            JOIN pg_catalog.pg_roles r ON r.rolname=@role
            WHERE n.nspname='marb_core' AND c.relkind IN ('r','p','v','m','f')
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
                OR (c.relname NOT IN ('jobs','assets','outbox','idempotency')
                    AND (pg_catalog.has_any_column_privilege(r.oid,c.oid,'INSERT')
                      OR pg_catalog.has_any_column_privilege(r.oid,c.oid,'UPDATE')))
                OR (c.relname NOT IN ('jobs','assets','outbox','idempotency','server_identity','schema_migrations')
                    AND pg_catalog.has_any_column_privilege(r.oid,c.oid,'SELECT')))
        )
        """;
    private const string RequiredCheck="""
        SELECT pg_catalog.has_schema_privilege(@role,'marb_core','USAGE')
          AND NOT pg_catalog.has_schema_privilege(@role,'marb_core','USAGE WITH GRANT OPTION')
          AND pg_catalog.has_table_privilege(@role,'marb_core.server_identity','SELECT')
          AND pg_catalog.has_table_privilege(@role,'marb_core.schema_migrations','SELECT')
          AND NOT EXISTS (
              SELECT 1 FROM unnest(ARRAY['jobs','assets','outbox','idempotency']) AS t(name)
              WHERE NOT (pg_catalog.has_table_privilege(@role,'marb_core.'||t.name,'SELECT')
                AND pg_catalog.has_table_privilege(@role,'marb_core.'||t.name,'INSERT')
                AND pg_catalog.has_table_privilege(@role,'marb_core.'||t.name,'UPDATE')))
        """;
    private static async Task<bool> CheckAsync(NpgsqlConnection c,NpgsqlTransaction? tx,string sql,string role,CancellationToken ct)
    {
        await using var cmd=new NpgsqlCommand(sql,c,tx);
        cmd.Parameters.AddWithValue("role",role);
        return await cmd.ExecuteScalarAsync(ct) is true;
    }
    private static async Task ExecuteAsync(NpgsqlConnection c,NpgsqlTransaction tx,string sql,CancellationToken ct)
    {
        await using var cmd=new NpgsqlCommand(sql,c,tx){CommandTimeout=60};
        await cmd.ExecuteNonQueryAsync(ct);
    }
    private static void ValidateRoleName(string role)
    {
        if(string.IsNullOrWhiteSpace(role)||role.Length>63||!role.All(ch=>char.IsAsciiLetterOrDigit(ch)||ch is '_' or '-'))
            throw new InvalidOperationException("Invalid runtime database role.");
    }
    private static async Task<string> CurrentRoleAsync(NpgsqlConnection c,NpgsqlTransaction? tx,CancellationToken ct)
    {
        await using var cmd=new NpgsqlCommand("SELECT current_user",c,tx);
        return await cmd.ExecuteScalarAsync(ct) as string??throw new InvalidOperationException("Missing database role.");
    }
    public static async Task GrantAsync(NpgsqlDataSource migrationSource,Guid expectedServerId,string runtimeRole,CancellationToken ct)
    {
        ValidateRoleName(runtimeRole);
        if(expectedServerId==Guid.Empty) throw new InvalidOperationException("Expected server identity required.");
        await using var c=await migrationSource.OpenConnectionAsync(ct);
        await using var tx=await c.BeginTransactionAsync(ct);
        await ExecuteAsync(c,tx,"SELECT pg_advisory_xact_lock(742083190123)",ct);
        if(await MigrationRunner.ReadIdentityAsync(c,tx,ct)!=expectedServerId)
            throw new InvalidOperationException("Database server identity does not match.");
        if(await CurrentRoleAsync(c,tx,ct)==runtimeRole || !await CheckAsync(c,tx,RoleCheck,runtimeRole,ct))
            throw new InvalidOperationException("Runtime database role is missing or elevated.");
        // Explicit operator action; no other schemas or user payload touched.
        await ExecuteAsync(c,tx,"REVOKE ALL ON SCHEMA marb_core FROM PUBLIC",ct);
        await ExecuteAsync(c,tx,"REVOKE ALL ON ALL TABLES IN SCHEMA marb_core FROM PUBLIC",ct);
        if(await CheckAsync(c,tx,ExcessCheck,runtimeRole,ct))
            throw new InvalidOperationException("Runtime role has excessive core grants; operator review required.");
        var role=new NpgsqlCommandBuilder().QuoteIdentifier(runtimeRole);
        await ExecuteAsync(c,tx,"GRANT USAGE ON SCHEMA marb_core TO "+role,ct);
        await ExecuteAsync(c,tx,"GRANT SELECT ON marb_core.server_identity,marb_core.schema_migrations TO "+role,ct);
        await ExecuteAsync(c,tx,"GRANT SELECT,INSERT,UPDATE ON marb_core.jobs,marb_core.assets,marb_core.outbox,marb_core.idempotency TO "+role,ct);
        if(!await CheckAsync(c,tx,RequiredCheck,runtimeRole,ct))
            throw new InvalidOperationException("Required runtime core grants are missing.");
        await tx.CommitAsync(ct);
    }
    public static async Task VerifyRuntimeAsync(NpgsqlDataSource source,Guid expectedServerId,CancellationToken ct)
    {
        await using var c=await source.OpenConnectionAsync(ct);
        if(await MigrationRunner.ReadIdentityAsync(c,null,ct)!=expectedServerId)
            throw new InvalidOperationException("Database server identity does not match.");
        var role=await CurrentRoleAsync(c,null,ct);
        if(!await CheckAsync(c,null,RoleCheck,role,ct)||await CheckAsync(c,null,ExcessCheck,role,ct)||
            !await CheckAsync(c,null,RequiredCheck,role,ct))
            throw new InvalidOperationException("Runtime database role is missing, elevated or lacks exact core grants.");
    }
}

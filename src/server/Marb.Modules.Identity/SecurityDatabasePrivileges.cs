using Marb.Contracts;
using Npgsql;
using static Marb.Modules.Identity.IdentityDb;

namespace Marb.Modules.Identity;

/// Host-local operator only. Run with the configured migration role after the
/// core migration runner has applied all security schemas. Never an HTTP route.
public static class SecurityDatabasePrivileges
{
    private const string Schemas="marb_identity,marb_authorization,marb_quotas";
    // These lists are also the verification allowlist. Adding a new security table
    // requires an explicit decision about its runtime privileges.
    private const string ReadInsertTables="marb_identity.household,marb_identity.used_refresh,marb_identity.approved_enrollments,marb_identity.audit,marb_quotas.deletions";
    private const string MutableTables="marb_identity.users,marb_identity.devices,marb_identity.sessions,marb_identity.invites,marb_identity.rate_buckets,marb_authorization.grants,marb_authorization.provider_bindings,marb_quotas.accounts,marb_quotas.reservations";
    private static readonly string[] Grants =
    [
        "GRANT USAGE ON SCHEMA "+Schemas+" TO ",
        "GRANT SELECT,INSERT ON "+ReadInsertTables+" TO ",
        "GRANT SELECT,INSERT,UPDATE ON "+MutableTables+" TO ",
        "GRANT USAGE,SELECT ON SEQUENCE marb_identity.audit_id_seq TO "
    ];
    private static readonly string[] AllowedTables=(ReadInsertTables+","+MutableTables).Split(',');
    private static readonly string[] WritableTables=MutableTables.Split(',');
    private static MarbException WrongServer()=>new(409,"server_identity_mismatch","The selected database is not the expected Marb server.");
    private static MarbException UnsafeRole()=>new(409,"unsafe_runtime_role","Runtime database role is missing, privileged, or not isolated.");
    private static MarbException MissingGrants()=>new(503,"security_runtime_grants_missing","Required security database privileges are missing.");
    public static async Task RequireServerAsync(NpgsqlConnection c,NpgsqlTransaction? tx,Guid expected,CancellationToken ct)
    {
        if(expected==Guid.Empty)throw WrongServer();
        await using var cmd=Command(c,tx,"SELECT id FROM marb_core.server_identity WHERE singleton=true");
        if(await cmd.ExecuteScalarAsync(ct) is not Guid actual||actual!=expected)throw WrongServer();
    }
    private static void ValidateName(string runtimeRole)
    {
        if(string.IsNullOrWhiteSpace(runtimeRole)||runtimeRole.Length>63||
           !runtimeRole.All(ch=>char.IsAsciiLetterOrDigit(ch)||ch is '_' or '-'))throw UnsafeRole();
    }
    private static async Task<bool> CheckRoleAsync(NpgsqlConnection c,NpgsqlTransaction? tx,string role,CancellationToken ct)
    {
        await using var cmd=Command(c,tx,"""
            SELECT EXISTS(
              SELECT 1 FROM pg_catalog.pg_roles r
              WHERE r.rolname=@role AND r.rolcanlogin AND NOT r.rolsuper
                AND NOT r.rolcreaterole AND NOT r.rolcreatedb AND NOT r.rolreplication AND NOT r.rolbypassrls
                AND NOT EXISTS(SELECT 1 FROM pg_catalog.pg_auth_members m WHERE m.member=r.oid)
                AND NOT EXISTS(SELECT 1 FROM pg_catalog.pg_database d WHERE d.datname=current_database() AND d.datdba=r.oid)
                AND NOT pg_catalog.has_database_privilege(r.oid,current_database(),'CREATE')
                AND NOT EXISTS(SELECT 1 FROM pg_catalog.pg_namespace n
                    WHERE n.nspname IN ('marb_identity','marb_authorization','marb_quotas','marb_core')
                      AND (n.nspowner=r.oid OR pg_catalog.has_schema_privilege(r.oid,n.oid,'CREATE')
                       OR pg_catalog.has_schema_privilege(r.oid,n.oid,'USAGE WITH GRANT OPTION')))
            )
            """,("role",role));
        return await cmd.ExecuteScalarAsync(ct) is true;
    }
    private static async Task<bool> HasExcessAsync(NpgsqlConnection c,NpgsqlTransaction? tx,string role,CancellationToken ct)
    {
        await using var cmd=Command(c,tx,"""
            SELECT EXISTS(
              SELECT 1 FROM pg_catalog.pg_class c
              JOIN pg_catalog.pg_namespace n ON n.oid=c.relnamespace
              JOIN pg_catalog.pg_roles r ON r.rolname=@role
              WHERE n.nspname IN ('marb_identity','marb_authorization','marb_quotas')
                AND c.relkind IN ('r','p','v','m','f')
                AND (c.relowner=r.oid
                  OR pg_catalog.has_table_privilege(r.oid,c.oid,'TRUNCATE')
                  OR pg_catalog.has_table_privilege(r.oid,c.oid,'DELETE')
                  OR pg_catalog.has_table_privilege(r.oid,c.oid,'TRIGGER')
                  OR pg_catalog.has_table_privilege(r.oid,c.oid,'REFERENCES')
                  OR pg_catalog.has_table_privilege(r.oid,c.oid,'SELECT WITH GRANT OPTION')
                  OR pg_catalog.has_table_privilege(r.oid,c.oid,'INSERT WITH GRANT OPTION')
                  OR pg_catalog.has_table_privilege(r.oid,c.oid,'UPDATE WITH GRANT OPTION')
                  OR pg_catalog.has_any_column_privilege(r.oid,c.oid,'SELECT WITH GRANT OPTION')
                  OR pg_catalog.has_any_column_privilege(r.oid,c.oid,'INSERT WITH GRANT OPTION')
                  OR pg_catalog.has_any_column_privilege(r.oid,c.oid,'UPDATE WITH GRANT OPTION')
                  OR pg_catalog.has_any_column_privilege(r.oid,c.oid,'REFERENCES')
                  OR (NOT ((n.nspname::text||'.'||c.relname::text)=ANY(@allowed))
                       AND (pg_catalog.has_any_column_privilege(r.oid,c.oid,'SELECT')
                         OR pg_catalog.has_any_column_privilege(r.oid,c.oid,'INSERT')))
                  OR (NOT ((n.nspname::text||'.'||c.relname::text)=ANY(@mutable))
                       AND pg_catalog.has_any_column_privilege(r.oid,c.oid,'UPDATE')))
            ) OR EXISTS (
              SELECT 1 FROM pg_catalog.pg_class c
              JOIN pg_catalog.pg_namespace n ON n.oid=c.relnamespace
              JOIN pg_catalog.pg_roles r ON r.rolname=@role
              WHERE n.nspname IN ('marb_identity','marb_authorization','marb_quotas') AND c.relkind='S'
                AND (c.relowner=r.oid
                  OR pg_catalog.has_sequence_privilege(r.oid,c.oid,'UPDATE')
                  OR pg_catalog.has_sequence_privilege(r.oid,c.oid,'USAGE WITH GRANT OPTION')
                  OR pg_catalog.has_sequence_privilege(r.oid,c.oid,'SELECT WITH GRANT OPTION')
                  OR ((n.nspname<>'marb_identity' OR c.relname<>'audit_id_seq')
                      AND (pg_catalog.has_sequence_privilege(r.oid,c.oid,'USAGE')
                        OR pg_catalog.has_sequence_privilege(r.oid,c.oid,'SELECT'))))
            )
            """,("role",role),("allowed",AllowedTables),("mutable",WritableTables));
        return await cmd.ExecuteScalarAsync(ct) is true;
    }
    private static async Task RequireGrantsAsync(NpgsqlConnection c,NpgsqlTransaction? tx,string role,CancellationToken ct)
    {
        await using var cmd=Command(c,tx,"""
            SELECT pg_catalog.has_schema_privilege(@role,'marb_core','USAGE')
              AND pg_catalog.has_table_privilege(@role,'marb_core.server_identity','SELECT')
              AND pg_catalog.has_table_privilege(@role,'marb_core.assets','SELECT')
              AND pg_catalog.has_table_privilege(@role,'marb_core.jobs','SELECT')
              AND NOT EXISTS (SELECT 1 FROM unnest(ARRAY['marb_identity','marb_authorization','marb_quotas']) AS s(name)
                  WHERE NOT COALESCE(pg_catalog.has_schema_privilege(@role,s.name,'USAGE'),false))
              AND NOT EXISTS (SELECT 1 FROM unnest(@allowed) AS t(name)
                  WHERE NOT COALESCE(pg_catalog.has_table_privilege(@role,t.name,'SELECT'),false)
                     OR NOT COALESCE(pg_catalog.has_table_privilege(@role,t.name,'INSERT'),false))
              AND NOT EXISTS (SELECT 1 FROM unnest(@mutable) AS t(name)
                  WHERE NOT COALESCE(pg_catalog.has_table_privilege(@role,t.name,'UPDATE'),false))
              AND pg_catalog.has_sequence_privilege(@role,'marb_identity.audit_id_seq','USAGE')
              AND pg_catalog.has_sequence_privilege(@role,'marb_identity.audit_id_seq','SELECT')
            """,("role",role),("allowed",AllowedTables),("mutable",WritableTables));
        if(await cmd.ExecuteScalarAsync(ct) is not true)throw MissingGrants();
    }
    public static async Task GrantAsync(NpgsqlDataSource migrationSource,Guid expectedServerId,string runtimeRole,CancellationToken ct)
    {
        ValidateName(runtimeRole);
        await using var c=await migrationSource.OpenConnectionAsync(ct);
        await using var tx=await c.BeginTransactionAsync(ct);
        await ExecAsync(c,tx,"SELECT pg_advisory_xact_lock(742083190123)",ct);
        await RequireServerAsync(c,tx,expectedServerId,ct);
        await using(var current=Command(c,tx,"SELECT current_user"))
            if(string.Equals(await current.ExecuteScalarAsync(ct) as string,runtimeRole,StringComparison.Ordinal))throw UnsafeRole();
        if(!await CheckRoleAsync(c,tx,runtimeRole,ct))throw UnsafeRole();
        // Role identifier is validated and quoted; SQL commands are fixed.
        var role=new NpgsqlCommandBuilder().QuoteIdentifier(runtimeRole);
        await ExecAsync(c,tx,"REVOKE ALL ON SCHEMA "+Schemas+" FROM PUBLIC",ct);
        await ExecAsync(c,tx,"REVOKE ALL ON ALL TABLES IN SCHEMA "+Schemas+" FROM PUBLIC",ct);
        await ExecAsync(c,tx,"REVOKE ALL ON ALL SEQUENCES IN SCHEMA "+Schemas+" FROM PUBLIC",ct);
        // Refuse excessive privileges rather than silently rewriting arbitrary grants.
        if(await HasExcessAsync(c,tx,runtimeRole,ct))throw UnsafeRole();
        foreach(var grant in Grants)await ExecAsync(c,tx,grant+role,ct);
        await RequireGrantsAsync(c,tx,runtimeRole,ct);
        await tx.CommitAsync(ct);
    }
    /// <summary>Read-only verification under the actual connected runtime role.
    /// Compose alongside CoreDatabasePrivileges.VerifyRuntimeAsync before public ingress.
    /// Never auto-provision privileges or accept a migrator/superuser in this path.</summary>
    public static async Task VerifyRuntimeAsync(NpgsqlDataSource runtimeSource,Guid expectedServerId,CancellationToken ct)
    {
        await using var c=await runtimeSource.OpenConnectionAsync(ct);
        await RequireServerAsync(c,null,expectedServerId,ct);
        await using var current=Command(c,null,"SELECT current_user");
        var role=await current.ExecuteScalarAsync(ct) as string??throw UnsafeRole();
        if(!await CheckRoleAsync(c,null,role,ct)||await HasExcessAsync(c,null,role,ct))throw UnsafeRole();
        await RequireGrantsAsync(c,null,role,ct);
    }
}

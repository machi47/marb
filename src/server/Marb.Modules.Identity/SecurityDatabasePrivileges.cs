using Marb.Contracts;
using Npgsql;
using static Marb.Modules.Identity.IdentityDb;

namespace Marb.Modules.Identity;

/// Host-local operator only. Run with the configured migration role after the
/// core migration runner has applied all security schemas. Never an HTTP route.
public static class SecurityDatabasePrivileges
{
    private const string Schemas="marb_identity,marb_authorization,marb_quotas";
    // Deliberately enumerate exact table privileges. No DELETE in the hot path,
    // no DDL, no owner grant, no write privilege to the immutable audit history.
    private static readonly string[] Grants =
    [
        "GRANT USAGE ON SCHEMA "+Schemas+" TO ",
        "GRANT SELECT,INSERT ON marb_identity.household TO ",
        "GRANT SELECT,INSERT,UPDATE ON marb_identity.users,marb_identity.devices,marb_identity.sessions,marb_identity.invites,marb_identity.rate_buckets TO ",
        "GRANT SELECT,INSERT ON marb_identity.used_refresh,marb_identity.approved_enrollments,marb_identity.audit TO ",
        "GRANT USAGE,SELECT ON SEQUENCE marb_identity.audit_id_seq TO ",
        "GRANT SELECT,INSERT,UPDATE ON marb_authorization.grants,marb_authorization.provider_bindings TO ",
        "GRANT SELECT,INSERT,UPDATE ON marb_quotas.accounts,marb_quotas.reservations TO ",
        "GRANT SELECT,INSERT ON marb_quotas.deletions TO "
    ];
    private static MarbException WrongServer()=>new(409,"server_identity_mismatch","The selected database is not the expected Marb server.");
    private static MarbException UnsafeRole()=>new(409,"unsafe_runtime_role","Runtime database role is missing, privileged, or not isolated.");
    public static async Task RequireServerAsync(NpgsqlConnection c,NpgsqlTransaction? tx,Guid expected,CancellationToken ct)
    {
        if(expected==Guid.Empty)throw WrongServer();
        await using var cmd=Command(c,tx,"SELECT id FROM marb_core.server_identity WHERE singleton=true");
        if(await cmd.ExecuteScalarAsync(ct) is not Guid actual||actual!=expected)throw WrongServer();
    }
    public static async Task GrantAsync(NpgsqlDataSource migrationSource,Guid expectedServerId,string runtimeRole,CancellationToken ct)
    {
        if(string.IsNullOrWhiteSpace(runtimeRole)||runtimeRole.Length>63||
           !runtimeRole.All(ch=>char.IsAsciiLetterOrDigit(ch)||ch is '_' or '-'))throw UnsafeRole();
        await using var c=await migrationSource.OpenConnectionAsync(ct);
        await using var tx=await c.BeginTransactionAsync(ct);
        // Same migration lock: schema grants cannot race a migration transaction.
        await ExecAsync(c,tx,"SELECT pg_advisory_xact_lock(742083190123)",ct);
        await RequireServerAsync(c,tx,expectedServerId,ct);
        await using(var check=Command(c,tx,"""
            SELECT EXISTS(
              SELECT 1 FROM pg_catalog.pg_roles r
              WHERE r.rolname=@role AND r.rolcanlogin AND NOT r.rolsuper
                AND NOT r.rolcreaterole AND NOT r.rolcreatedb AND NOT r.rolreplication AND NOT r.rolbypassrls
                AND r.rolname<>current_user
                AND NOT EXISTS(SELECT 1 FROM pg_catalog.pg_auth_members m WHERE m.member=r.oid)
                AND NOT EXISTS(SELECT 1 FROM pg_catalog.pg_database d WHERE d.datname=current_database() AND d.datdba=r.oid)
                AND NOT EXISTS(SELECT 1 FROM pg_catalog.pg_namespace n
                    WHERE n.nspname IN ('marb_identity','marb_authorization','marb_quotas','marb_core') AND n.nspowner=r.oid)
                AND NOT pg_catalog.has_database_privilege(r.oid,current_database(),'CREATE')
                AND NOT EXISTS(SELECT 1 FROM pg_catalog.pg_namespace n
                    WHERE n.nspname IN ('marb_identity','marb_authorization','marb_quotas','marb_core')
                      AND pg_catalog.has_schema_privilege(r.oid,n.oid,'CREATE'))
            )
            """,("role",runtimeRole)))
            if(await check.ExecuteScalarAsync(ct) is not true)throw UnsafeRole();
        // Role identifier is validated and quoted; SQL commands are fixed.
        var role=new NpgsqlCommandBuilder().QuoteIdentifier(runtimeRole);
        await ExecAsync(c,tx,"REVOKE ALL ON SCHEMA "+Schemas+" FROM PUBLIC",ct);
        await ExecAsync(c,tx,"REVOKE ALL ON ALL TABLES IN SCHEMA "+Schemas+" FROM PUBLIC",ct);
        await ExecAsync(c,tx,"REVOKE ALL ON ALL SEQUENCES IN SCHEMA "+Schemas+" FROM PUBLIC",ct);
        // Refuse a previously overprivileged role rather than silently rewriting
        // arbitrary privileges; exact expected owner and grants are host policy.
        await using(var check=Command(c,tx,"""
            SELECT EXISTS(
              SELECT 1 FROM pg_catalog.pg_class c
              JOIN pg_catalog.pg_namespace n ON n.oid=c.relnamespace
              JOIN pg_catalog.pg_roles r ON r.rolname=@role
              WHERE n.nspname IN ('marb_identity','marb_authorization','marb_quotas')
                AND c.relkind IN ('r','p')
                AND (c.relowner=r.oid
                  OR pg_catalog.has_table_privilege(r.oid,c.oid,'TRUNCATE')
                  OR pg_catalog.has_table_privilege(r.oid,c.oid,'DELETE')
                  OR pg_catalog.has_table_privilege(r.oid,c.oid,'TRIGGER')
                  OR pg_catalog.has_table_privilege(r.oid,c.oid,'REFERENCES')
                  OR (n.nspname='marb_identity' AND c.relname='audit'
                      AND pg_catalog.has_table_privilege(r.oid,c.oid,'UPDATE')))
            )
            """,("role",runtimeRole)))
            if(await check.ExecuteScalarAsync(ct) is true)throw UnsafeRole();
        foreach(var grant in Grants)await ExecAsync(c,tx,grant+role,ct);
        // Core is owned by lane 01; its runtime grants are a required precondition.
        await using(var check=Command(c,tx,"""
            SELECT pg_catalog.has_schema_privilege(@role,'marb_core','USAGE')
              AND pg_catalog.has_table_privilege(@role,'marb_core.server_identity','SELECT')
              AND pg_catalog.has_table_privilege(@role,'marb_core.assets','SELECT')
              AND pg_catalog.has_table_privilege(@role,'marb_core.jobs','SELECT')
            """,("role",runtimeRole)))
            if(await check.ExecuteScalarAsync(ct) is not true)
                throw new MarbException(503,"core_runtime_grants_missing","Core runtime database grants are missing.");
        await tx.CommitAsync(ct);
    }
}

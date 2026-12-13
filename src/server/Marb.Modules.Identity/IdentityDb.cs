using Marb.Persistence;
using Npgsql;

namespace Marb.Modules.Identity;

public sealed class IdentityDb(NpgsqlDataSource source)
{
    public static DatabaseMigration Migration()
    {
        using var stream = typeof(IdentityDb).Assembly.GetManifestResourceStream(
            "Marb.Modules.Identity.Migrations.001_identity.sql") ?? throw new InvalidOperationException("Missing identity migration.");
        using var reader = new StreamReader(stream);
        return new("identity.001", reader.ReadToEnd());
    }

    public async Task<T> WriteAsync<T>(Func<NpgsqlConnection,NpgsqlTransaction,Task<T>> action, CancellationToken ct)
    {
        await using var c = await source.OpenConnectionAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        // One household per installation; serialize security state changes, not password hashing.
        await LockSecurityStateAsync(c,tx,ct);
        var value = await action(c, tx);
        await tx.CommitAsync(ct);
        return value;
    }

    /// Caller-owned publication transactions must use READ COMMITTED so a
    /// lock wait cannot preserve an earlier security snapshot.
    public static void RequirePublicationTransaction(NpgsqlConnection c,NpgsqlTransaction tx)
    {
        ArgumentNullException.ThrowIfNull(c);
        ArgumentNullException.ThrowIfNull(tx);
        if(c.State!=System.Data.ConnectionState.Open||!ReferenceEquals(tx.Connection,c)||
           tx.IsolationLevel!=System.Data.IsolationLevel.ReadCommitted)
            throw new InvalidOperationException("Active READ COMMITTED publication transaction required.");
    }
    /// All role/session/grant/provider mutations already take this same lock.
    /// Call after module intent/job locks and before source/quota locks.
    public static Task LockSecurityStateAsync(NpgsqlConnection c,NpgsqlTransaction tx,CancellationToken ct)
    {
        RequirePublicationTransaction(c,tx);
        return ExecAsync(c,tx,"SELECT pg_advisory_xact_lock(742083190124)",ct);
    }

    public ValueTask<NpgsqlConnection> OpenAsync(CancellationToken ct) => source.OpenConnectionAsync(ct);

    public static NpgsqlCommand Command(NpgsqlConnection c, NpgsqlTransaction? tx, string sql,
        params (string Key, object Value)[] args)
    {
        var cmd = new NpgsqlCommand(sql, c, tx) { CommandTimeout = 10 };
        foreach (var (key, value) in args) cmd.Parameters.AddWithValue(key,value);
        return cmd;
    }

    public static async Task<int> ExecAsync(NpgsqlConnection c,NpgsqlTransaction? tx,string sql,CancellationToken ct,
        params (string Key,object Value)[] args)
    {
        await using var cmd = Command(c,tx,sql,args);
        return await cmd.ExecuteNonQueryAsync(ct);
    }

    public static async Task<T?> OneAsync<T>(NpgsqlConnection c,NpgsqlTransaction? tx,string sql,
        Func<NpgsqlDataReader,T> map,CancellationToken ct,params (string Key,object Value)[] args) where T:class
    {
        await using var cmd = Command(c,tx,sql,args);
        await using var row = await cmd.ExecuteReaderAsync(ct);
        return await row.ReadAsync(ct) ? map(row) : null;
    }

    public static async Task<IReadOnlyList<T>> ManyAsync<T>(NpgsqlConnection c,NpgsqlTransaction? tx,string sql,
        Func<NpgsqlDataReader,T> map,CancellationToken ct,params (string Key,object Value)[] args)
    {
        await using var cmd = Command(c,tx,sql,args);
        await using var rows = await cmd.ExecuteReaderAsync(ct);
        var result = new List<T>();
        while(await rows.ReadAsync(ct)) result.Add(map(rows));
        return result;
    }

    public static Task AuditAsync(NpgsqlConnection c,NpgsqlTransaction tx,DateTimeOffset now,
        Guid household,Guid actor,Guid target,string action,CancellationToken ct) =>
        ExecAsync(c,tx,"""
            INSERT INTO marb_identity.audit(occurred_at,household_id,actor_id,target_id,action)
            VALUES(@now,@h,NULLIF(@actor,'00000000-0000-0000-0000-000000000000'::uuid),
            NULLIF(@target,'00000000-0000-0000-0000-000000000000'::uuid),@action)
            """,ct,("now",now),("h",household),("actor",actor),("target",target),("action",action));

    public static DateTimeOffset Time(NpgsqlDataReader row,int i) => new(row.GetDateTime(i),TimeSpan.Zero);
}

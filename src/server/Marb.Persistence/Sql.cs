using System.Text.RegularExpressions;
using Marb.Contracts;
using Npgsql;
using NpgsqlTypes;

namespace Marb.Persistence;

internal static partial class Sql
{
    internal const string Scope = "household_id=@household AND scope_kind=@kind AND scope_id=@scope";
    internal static void AddScope(this NpgsqlCommand cmd, OwnerScope scope)
    {
        if (!scope.IsValid) throw new MarbException(400,"invalid_scope","Invalid owner scope.");
        cmd.Parameters.AddWithValue("household", scope.HouseholdId);
        cmd.Parameters.AddWithValue("kind", scope.Kind.ToString());
        cmd.Parameters.AddWithValue("scope", scope.ScopeId);
    }
    internal static void Add(this NpgsqlCommand cmd, string name, NpgsqlDbType type, object? value) =>
        cmd.Parameters.AddWithValue(name, type, value ?? DBNull.Value);
    internal static Guid Uuid(this NpgsqlDataReader r, string name) => r.GetGuid(r.GetOrdinal(name));
    internal static string Text(this NpgsqlDataReader r, string name) => r.GetString(r.GetOrdinal(name));
    internal static string? OptionalText(this NpgsqlDataReader r, string name) =>
        r.IsDBNull(r.GetOrdinal(name)) ? null : r.Text(name);
    internal static int Int(this NpgsqlDataReader r, string name) => r.GetInt32(r.GetOrdinal(name));
    internal static long Long(this NpgsqlDataReader r, string name) => r.GetInt64(r.GetOrdinal(name));
    internal static bool Bool(this NpgsqlDataReader r, string name) => r.GetBoolean(r.GetOrdinal(name));
    internal static DateTimeOffset Time(this NpgsqlDataReader r, string name) =>
        new(r.GetDateTime(r.GetOrdinal(name)), TimeSpan.Zero);
    internal static OwnerScope ReadScope(this NpgsqlDataReader r) =>
        new(r.Uuid("household_id"), Enum.Parse<ScopeKind>(r.Text("scope_kind")), r.Uuid("scope_id"));

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._:-]{0,127}$", RegexOptions.CultureInvariant)]
    private static partial Regex TokenPattern();
    internal static void Token(string value)
    {
        if (value is null || !TokenPattern().IsMatch(value))
            throw new MarbException(400,"invalid_token","Invalid token format.");
    }
    internal static void LeaseDuration(TimeSpan value)
    {
        if (value < TimeSpan.FromSeconds(1) || value > TimeSpan.FromMinutes(10))
            throw new MarbException(400,"invalid_lease","Lease duration must be between one second and ten minutes.");
    }
    internal static Guid? Cursor(string? cursor)
    {
        if (cursor is null) return null;
        if (cursor.Length != 32 || !Guid.TryParseExact(cursor,"N",out var id))
            throw new MarbException(400,"invalid_cursor","Invalid pagination cursor.");
        return id;
    }
    internal static void PageParams(this NpgsqlCommand cmd, string? cursor, int limit)
    {
        if (limit is < 1 or > 100) throw new MarbException(400,"invalid_limit","Limit must be between 1 and 100.");
        cmd.Add("cursor",NpgsqlDbType.Uuid,Cursor(cursor));
        cmd.Parameters.AddWithValue("limit",limit+1);
    }
    internal static Page<T> Page<T>(List<T> items, int limit, Func<T,Guid> id)
    {
        if (items.Count <= limit) return new(items,null);
        items.RemoveAt(limit);
        return new(items,id(items[^1]).ToString("N"));
    }
    internal static async Task<List<T>> ReadAsync<T>(this NpgsqlCommand cmd, Func<NpgsqlDataReader,T> map, CancellationToken ct)
    {
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var rows = new List<T>();
        while (await reader.ReadAsync(ct)) rows.Add(map(reader));
        return rows;
    }
}

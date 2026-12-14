using Npgsql;

namespace Marb.Persistence;

/// Explicit trusted, module-owned privilege provisioner and read-only runtime
/// verifier. The maintenance command uses the actual migration connection;
/// the gateway only invokes VerifyAsync with its actual restricted connection.
/// A participant never changes another module's schema or opens an HTTP endpoint.
public sealed record RuntimePrivilegeParticipant(
    string Id,
    Func<NpgsqlDataSource,Guid,string,CancellationToken,Task> GrantAsync,
    Func<NpgsqlDataSource,Guid,CancellationToken,Task> VerifyAsync)
{
    public static IReadOnlyList<RuntimePrivilegeParticipant> Order(IEnumerable<RuntimePrivilegeParticipant> entries)
    {
        var ordered=entries.OrderBy(x=>x.Id switch {"core"=>0,"identity"=>1,_=>2})
            .ThenBy(x=>x.Id,StringComparer.Ordinal).ToArray();
        if(ordered.Length>64 || ordered.Any(x=>string.IsNullOrWhiteSpace(x.Id) || x.Id.Length>80 ||
            x.GrantAsync is null || x.VerifyAsync is null) ||
            ordered.Select(x=>x.Id).Distinct(StringComparer.Ordinal).Count()!=ordered.Length)
            throw new InvalidOperationException("Invalid module database privilege registrations.");
        return ordered;
    }
}

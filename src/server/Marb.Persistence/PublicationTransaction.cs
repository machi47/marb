using Marb.Contracts;
using Npgsql;

namespace Marb.Persistence;

/// Internal server-to-server boundary; never pass SQL connections or transactions
/// through HTTP. Each participant must use this exact caller-owned local transaction.
internal static class PublicationTransaction
{
    internal static void Require(NpgsqlConnection connection,NpgsqlTransaction transaction)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(transaction);
        if(connection.State!=System.Data.ConnectionState.Open ||
            !ReferenceEquals(transaction.Connection,connection))
            throw new InvalidOperationException("An active local PostgreSQL transaction is required.");
    }
    internal static MarbException LeaseLost()=>new(409,"job_publication_lease_lost",
        "The job is no longer eligible for publication.");
}

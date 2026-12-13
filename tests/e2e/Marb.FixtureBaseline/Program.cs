using System.Net;
using System.Text.Json;
using Marb.Contracts;
using Marb.Modules.Identity;
using Marb.Modules.Quotas;
using Microsoft.Extensions.Options;
using Npgsql;

// Test-only. Never deploy this executable or use it to attest real household
// storage. The caller first stops the gateway, checks actual fresh provider
// accounts, all managed storage locations and zero pending writes.
internal static class Program
{
    private sealed record ScopeObservation(Guid HouseholdId, Guid UserId, long OriginalBytes);
    private sealed record Observation(Guid ServerId, string VolumeRoot, ScopeObservation[] Scopes);

    public static async Task<int> Main(string[] args)
    {
        try
        {
            if (Environment.GetEnvironmentVariable("MARB_CI_EPHEMERAL_DB") != "1" ||
                Environment.GetEnvironmentVariable("MARB_NEXTCLOUD_FIXTURE") != "1" ||
                args.Length != 2 || !OperatingSystem.IsLinux())
                throw new InvalidOperationException("Disposable fixture required.");
            var connection = new NpgsqlConnectionStringBuilder(await File.ReadAllTextAsync(args[0]));
            if (connection.Host != "127.0.0.1" || connection.Database != "marb_e2e_test_files" ||
                connection.Username != "marb_runtime" || connection.Port < 1024)
                throw new InvalidOperationException("Expected isolated runtime database.");
            var observation = JsonSerializer.Deserialize<Observation>(
                await File.ReadAllTextAsync(args[1]), new JsonSerializerOptions(JsonSerializerDefaults.Web))
                ?? throw new InvalidOperationException("Missing fixture observation.");
            if (observation.ServerId == Guid.Empty || observation.Scopes.Length != 2 ||
                observation.Scopes.Select(s => s.UserId).Distinct().Count() != 2 ||
                observation.Scopes.Select(s => s.HouseholdId).Distinct().Count() != 1 ||
                observation.Scopes.Any(s => s.UserId == Guid.Empty || s.HouseholdId == Guid.Empty ||
                    s.OriginalBytes is < 0 or > 1024 * 1024))
                throw new InvalidOperationException("Invalid fixture observation.");
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var ct = deadline.Token;
            await using var db = NpgsqlDataSource.Create(connection.ConnectionString);
            await using (var c = await db.OpenConnectionAsync(ct))
            {
                await SecurityDatabasePrivileges.RequireServerAsync(c, null, observation.ServerId, ct);
                await using var command = c.CreateCommand();
                command.CommandText = """
                    SELECT count(*) FROM marb_identity.users
                    WHERE username IN ('marb-test-owner','marb-test-member')
                    AND household_id=@household AND id=ANY(@users) AND NOT disabled
                    """;
                command.Parameters.AddWithValue("household", observation.Scopes[0].HouseholdId);
                command.Parameters.AddWithValue("users", observation.Scopes.Select(s => s.UserId).ToArray());
                if (await command.ExecuteScalarAsync(ct) is not long users || users != 2)
                    throw new InvalidOperationException("Not the expected fresh synthetic accounts.");
                command.Parameters.Clear();
                command.CommandText = "SELECT count(*) FROM marb_authorization.provider_bindings WHERE revoked_at IS NULL";
                if (await command.ExecuteScalarAsync(ct) is not long bindings || bindings != 2)
                    throw new InvalidOperationException("Unexpected provider coverage.");
                command.CommandText = "SELECT count(*) FROM marb_authorization.provider_bindings WHERE provider='nextcloud' AND revoked_at IS NULL";
                if (await command.ExecuteScalarAsync(ct) is not long nextcloud || nextcloud != 2)
                    throw new InvalidOperationException("Unexpected provider binding.");
                command.CommandText = "SELECT count(*) FROM marb_quotas.reservations";
                if (await command.ExecuteScalarAsync(ct) is not long reservations || reservations != 0)
                    throw new InvalidOperationException("Fixture contains existing reservations.");
            }
            var options = Options.Create(new QuotaOptions { Enabled = true,
                VolumeRoot = observation.VolumeRoot, MinimumFreeBytes = 16 * 1024 * 1024 });
            var probe = new HostPhysicalSpaceProbe(options);
            if (probe.AvailableBytes() is not long free || free < 32 * 1024 * 1024)
                throw new InvalidOperationException("Actual fixture volume unavailable.");
            var identityDb = new IdentityDb(db);
            var clock = TimeProvider.System;
            var ledger = new QuotaLedger(identityDb, new IdentityService(identityDb, clock), probe, options, clock);
            foreach (var s in observation.Scopes)
            {
                var scope = new OwnerScope(s.HouseholdId, ScopeKind.PrivateUser, s.UserId);
                await ledger.ReconcileAsync(scope, new ProviderUsageSnapshot(s.OriginalBytes, 0, 0,
                    clock.GetUtcNow(), true), ct);
                var usage = await ledger.GetUsageAsync(scope, ct);
                if (!usage.EnforcementAvailable || usage.OriginalBytes != s.OriginalBytes ||
                    usage.DerivativeBytes != 0 || usage.TemporaryBytes != 0 || usage.ReservedBytes != 0)
                    throw new InvalidOperationException("Actual fixture quota coverage not established.");
                Console.WriteLine("PASS: fixture scope reconciled by real quota ledger.");
            }
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("Fixture quota reconciliation failed (" + ex.GetType().Name + ").");
            return 1;
        }
    }
}

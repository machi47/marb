using Marb.Persistence;
using Npgsql;
using Xunit;

namespace Marb.Core.Tests;

public sealed class DatabaseFixture : IAsyncLifetime
{
    public string Connection { get; }
    public NpgsqlDataSource Db { get; }
    public DatabaseFixture()
    {
        Connection=Environment.GetEnvironmentVariable("MARB_CORE_TEST_CONNECTION")
            ??throw new InvalidOperationException("MARB_CORE_TEST_CONNECTION must identify a fresh disposable database.");
        var config=new NpgsqlConnectionStringBuilder(Connection);
        if(Environment.GetEnvironmentVariable("MARB_CORE_TEST_DISPOSABLE")!="1" ||
            !(config.Database??"").StartsWith("marb_core_test",StringComparison.Ordinal))
            throw new InvalidOperationException("Refusing to test against a non-disposable database.");
        Db=NpgsqlDataSource.Create(Connection);
    }
    public async ValueTask InitializeAsync()
    {
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await using(var cmd=Db.CreateCommand("SELECT to_regnamespace('marb_core') IS NULL"))
            Assert.True((bool)(await cmd.ExecuteScalarAsync(timeout.Token))!,"Use a fresh database for each test run.");
        // Prove concurrent fresh migration startup and stable identity, rather than mocking SQL.
        var migrations=new[]{MigrationRunner.CoreMigration(),MigrationRunner.IdempotencyMigration()};
        await Task.WhenAll(Enumerable.Range(0,4).Select(_=>
            new MigrationRunner(Db).ApplyAsync(migrations,timeout.Token)));
        await using var count=Db.CreateCommand("SELECT count(*) FROM marb_core.schema_migrations");
        Assert.Equal(2L,(long)(await count.ExecuteScalarAsync(timeout.Token))!);
    }
    public ValueTask DisposeAsync()=>Db.DisposeAsync(); // no destructive cleanup of any database
}

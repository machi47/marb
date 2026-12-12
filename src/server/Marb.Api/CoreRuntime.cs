using Marb.Persistence;
using Npgsql;

public sealed record HealthResponse(string Status);

public sealed class CoreRuntime(NpgsqlDataSource db, IConfiguration config,
    IEnumerable<DatabaseMigration> migrations, PostgresJobQueue jobs,
    ILogger<CoreRuntime> logger) : BackgroundService
{
    private int ready;
    public bool Ready => Volatile.Read(ref ready) == 1;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    using var timeout=CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                    timeout.CancelAfter(TimeSpan.FromSeconds(90));
                    var migrationConnection=config.GetConnectionString("MarbMigrations");
                    if (string.IsNullOrWhiteSpace(migrationConnection))
                        await new MigrationRunner(db).ApplyAsync(migrations,timeout.Token);
                    else
                    {
                        await using var migrationDb=NpgsqlDataSource.Create(migrationConnection);
                        await new MigrationRunner(migrationDb).ApplyAsync(migrations,timeout.Token);
                    }
                    Volatile.Write(ref ready,1);
                    logger.LogInformation("Core migrations applied.");
                    break;
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    // Never include SQL, connection strings, payloads or exception messages.
                    logger.LogError("Core initialization failed ({ErrorType}); retrying.",ex.GetType().Name);
                    await Task.Delay(TimeSpan.FromSeconds(5),stoppingToken);
                }
            }
            using var timer=new PeriodicTimer(TimeSpan.FromSeconds(5));
            do
            {
                try
                {
                    // Each batch is bounded. Additional batches are recovered on later ticks.
                    using var timeout=CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                    timeout.CancelAfter(TimeSpan.FromSeconds(10));
                    await jobs.RecoverExpiredAsync(timeout.Token);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogWarning("Job recovery failed ({ErrorType}).",ex.GetType().Name);
                }
            } while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch(OperationCanceledException) when(stoppingToken.IsCancellationRequested) {}
        finally { Volatile.Write(ref ready,0); }
    }

    public async Task<bool> ProbeAsync(CancellationToken ct)
    {
        if (!Ready) return false;
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            await using var cmd=db.CreateCommand("SELECT id FROM marb_core.server_identity WHERE singleton=true");
            cmd.CommandTimeout=2;
            return await cmd.ExecuteScalarAsync(timeout.Token) is Guid;
        }
        catch(Exception ex) when (!ct.IsCancellationRequested && (ex is NpgsqlException || ex is TimeoutException || ex is OperationCanceledException))
        {
            return false;
        }
    }
}

using Marb.Persistence;
using Npgsql;

public sealed record HealthResponse(string Status);

public sealed class CoreRuntime(NpgsqlDataSource db, IConfiguration config, DatabaseRuntimeMode mode,
    IEnumerable<DatabaseMigration> migrations,IEnumerable<RuntimePrivilegeParticipant> privileges, PostgresJobQueue jobs,
    ILogger<CoreRuntime> logger) : BackgroundService
{
    private int ready;
    private int identityMismatch;
    private Guid serverId;
    public bool Ready => Volatile.Read(ref ready) == 1 && Volatile.Read(ref identityMismatch)==0;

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
                    if(mode.RuntimeOnly)
                    {
                        serverId=await new MigrationRunner(db).VerifyRuntimeAsync(migrations,mode.ExpectedServerId!.Value,timeout.Token);
                        foreach(var participant in RuntimePrivilegeParticipant.Order(privileges))
                            await participant.VerifyAsync(db,serverId,timeout.Token);
                    }
                    else
                    {
                        var migrationConnection=DatabaseConfiguration.ReadMigration(config);
                        if(string.IsNullOrWhiteSpace(migrationConnection))
                            await ApplyAsync(db,timeout.Token);
                        else
                        {
                            await using var migrationDb=NpgsqlDataSource.Create(migrationConnection);
                            await ApplyAsync(migrationDb,timeout.Token);
                        }
                        await using var read=db.CreateCommand("SELECT id FROM marb_core.server_identity WHERE singleton=true");
                        if(await read.ExecuteScalarAsync(timeout.Token) is not Guid id || id==Guid.Empty ||
                            mode.ExpectedServerId is Guid expected && id!=expected)
                            throw new InvalidOperationException("Runtime database server identity does not match.");
                        serverId=id;
                    }
                    Volatile.Write(ref ready,1);
                    logger.LogInformation("Core database verified.");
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
                    if(await ProbeAsync(timeout.Token)) await jobs.RecoverExpiredAsync(timeout.Token);
                    if(Volatile.Read(ref identityMismatch)!=0) break;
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

    private async Task ApplyAsync(NpgsqlDataSource source,CancellationToken ct)
    {
        var runner=new MigrationRunner(source);
        if(mode.ExpectedServerId is Guid expected)
            await runner.ApplyVerifiedAsync(migrations,false,expected,ct);
        else await runner.ApplyAsync(migrations,ct);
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
            if(await cmd.ExecuteScalarAsync(timeout.Token) is not Guid id || id==Guid.Empty) return false;
            if(id==serverId) return true;
            if(Interlocked.Exchange(ref identityMismatch,1)==0)
                logger.LogError("Core database identity changed; controlled restart required.");
            return false;
        }
        catch(Exception ex) when (!ct.IsCancellationRequested && (ex is NpgsqlException || ex is TimeoutException || ex is OperationCanceledException))
        {
            return false;
        }
    }
}

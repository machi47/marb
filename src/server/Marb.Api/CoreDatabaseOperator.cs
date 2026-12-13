using Marb.Contracts;
using Marb.Core;
using Marb.Persistence;
using Npgsql;

/// Explicit host-local maintenance modes, no HTTP listener or credentials on CLI.
/// Host must stop writers during migration and protect migration configuration.
internal static class CoreDatabaseOperator
{
    public static async Task<int> RunAsync(string[] args)
    {
        var migrate=args[0]=="db-migrate";
        var fresh=false;Guid? expected=null;string? role=null;
        for(var i=1;i<args.Length;i++)
        {
            if(args[i]=="--fresh" && migrate && !fresh && !expected.HasValue) fresh=true;
            else if(args[i]=="--server-id" && !fresh && !expected.HasValue && i+1<args.Length &&
                Guid.TryParseExact(args[++i],"D",out var id) && id!=Guid.Empty) expected=id;
            else if(args[i]=="--runtime-role" && !migrate && role is null && i+1<args.Length) role=args[++i];
            else return Usage();
        }
        if(migrate?(fresh==expected.HasValue):(fresh||!expected.HasValue||string.IsNullOrWhiteSpace(role))) return Usage();
        using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(3));
        ConsoleCancelEventHandler cancel=(_,e)=>{e.Cancel=true;timeout.Cancel();};
        Console.CancelKeyPress+=cancel;
        try
        {
            var configuration=new ConfigurationBuilder().SetBasePath(Directory.GetCurrentDirectory())
                .AddJsonFile("appsettings.json",optional:true).AddEnvironmentVariables().Build();
            var connection=DatabaseConfiguration.ReadMigration(configuration);
            if(string.IsNullOrWhiteSpace(connection))
                throw new InvalidOperationException("Migration connection must be explicitly configured.");
            WindowsGatewayService.RejectAmbient(configuration);
            await using var db=NpgsqlDataSource.Create(connection);
            var services=new ServiceCollection();
            services.AddSingleton(MigrationRunner.CoreMigration());
            services.AddSingleton(MigrationRunner.IdempotencyMigration());
            var modules=BuiltInModules.Create(configuration);
            services.RegisterMarbModules(configuration,modules);
            RuntimePrivilegeComposition.Register(services,modules);
            // Construct only explicit migration/grant metadata; no hosted worker or HTTP starts.
            await using var provider=services.BuildServiceProvider();
            if(migrate)
            {
                var server=await new MigrationRunner(db).ApplyVerifiedAsync(provider.GetServices<DatabaseMigration>(),
                    fresh,expected,timeout.Token);
                Console.WriteLine("Marb database migrated. Server ID: "+server.ToString("D"));
            }
            else
            {
                foreach(var participant in RuntimePrivilegeParticipant.Order(
                    provider.GetServices<RuntimePrivilegeParticipant>()))
                    await participant.GrantAsync(db,expected!.Value,role!,timeout.Token);
                Console.WriteLine("Marb runtime database grants provisioned.");
            }
            return 0;
        }
        catch(Exception ex)
        {
            // Exception messages may include host paths or DB identifiers; never emit them here.
            Console.Error.WriteLine("Marb database operator failed ("+ex.GetType().Name+"). Review protected host configuration and database state.");
            return 1;
        }
        finally { Console.CancelKeyPress-=cancel; }
    }
    private static int Usage()
    {
        Console.Error.WriteLine("Usage: Marb.Api db-migrate (--fresh | --server-id UUID) | db-grants --server-id UUID --runtime-role ROLE");
        return 2;
    }
}

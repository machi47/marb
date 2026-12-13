using Marb.Contracts;
using Marb.Modules.Authorization;
using Marb.Persistence;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using System.Net;
using Npgsql;
using System.Security.Cryptography;

namespace Marb.Modules.Identity.Operator;

/// A local, interactive administration executable. The host starts it in its
/// protected execution context with the same DB/network access as the gateway.
/// It is not an HTTP server, does not read passwords from command-line args,
/// never applies migrations itself, and never accepts raw SQL or arbitrary commands.
public static class OperatorProgram
{
    public static async Task<int> Main(string[] args)
    {
        if(args.Length<2||!Guid.TryParseExact(args[1],"D",out var serverId)||serverId==Guid.Empty||
            !((args[0] is "bootstrap" or "bind-provider" or "revoke-provider")&&args.Length==2||args[0]=="grant-runtime"&&args.Length==3))
        {
            Console.Error.WriteLine("Usage: marb-security bootstrap <server-uuid>");
            Console.Error.WriteLine("       marb-security grant-runtime <server-uuid> <runtime-role>");
            Console.Error.WriteLine("       marb-security bind-provider <server-uuid>");
            Console.Error.WriteLine("       marb-security revoke-provider <server-uuid>");
            return 2;
        }
        // Prevent accidental credential leakage into a pipeline, redirected log or
        // service transcript. Physical host console/session auditing remains host policy.
        if(Console.IsInputRedirected||Console.IsOutputRedirected)
        {
            Console.Error.WriteLine("A local interactive terminal is required; redirected I/O is refused.");
            return 2;
        }
        using var cancellation=new CancellationTokenSource(TimeSpan.FromMinutes(10));
        ConsoleCancelEventHandler cancel=(_,e)=>{e.Cancel=true;cancellation.Cancel();};
        Console.CancelKeyPress+=cancel;
        try
        {
            var command=args[0];
            // Config files are host-managed, exactly as the canonical gateway.
            // No credentials on the CLI; environment may provide file paths.
            var configuration=new ConfigurationBuilder()
                .SetBasePath(Directory.GetCurrentDirectory())
                .AddJsonFile("appsettings.json",optional:true)
                .AddEnvironmentVariables().Build();
            ProtectedLocalSecrets.RequireConfiguredServer(configuration,serverId);
            var connection=ProtectedLocalSecrets.ReadConnection(configuration,command=="grant-runtime");
            var config=new NpgsqlConnectionStringBuilder(connection)
            {
                IncludeErrorDetail=false,Timeout=5,CommandTimeout=15,ApplicationName="marb-security"
            };
            // Avoid logging connection string or its builder. Never pass it to a subprocess.
            await using var source=NpgsqlDataSource.Create(config.ConnectionString);
            await using(var c=await source.OpenConnectionAsync(cancellation.Token))
                await SecurityDatabasePrivileges.RequireServerAsync(c,null,serverId,cancellation.Token);
            Console.WriteLine("Selected Marb server: "+serverId.ToString("D"));
            Console.Write("Type the full server UUID to confirm: ");
            if(!Guid.TryParseExact(Console.ReadLine(),"D",out var confirmation)||confirmation!=serverId)
            {
                Console.Error.WriteLine("Server confirmation did not match.");
                return 2;
            }
            if(command=="grant-runtime")
            {
                await SecurityDatabasePrivileges.GrantAsync(source,serverId,args[2],cancellation.Token);
                Console.WriteLine("Security-schema runtime grants applied.");
                return 0;
            }
            // Runtime operator commands may never be run as the DDL owner.
            // The grant command above is the only privileged maintenance path.
            await SecurityDatabasePrivileges.VerifyRuntimeAsync(source,serverId,cancellation.Token);
            if(command is "bind-provider" or "revoke-provider")
                return await ProviderBindingAsync(source,configuration,command=="bind-provider",cancellation.Token);
            Console.Write("Household name: ");var household=IdentityRules.Label(Console.ReadLine());
            Console.Write("Administrator username: ");var username=IdentityRules.Username(Console.ReadLine());
            Console.Write("Administrator display name: ");var display=IdentityRules.Label(Console.ReadLine());
            var password=ReadPassword("New password (at least 15 characters): ",cancellation.Token);
            IdentityRules.NewPassword(password);
            var confirmed=ReadPassword("Confirm password: ",cancellation.Token);
            if(!string.Equals(password,confirmed,StringComparison.Ordinal))
            {
                Console.Error.WriteLine("Passwords did not match.");
                return 2;
            }
            var identity=new IdentityService(new IdentityDb(source),TimeProvider.System);
            var enrolled=await identity.BootstrapOnServerAsync(serverId,household,username,display,password,cancellation.Token);
            // The method has committed. The recovery code is returned exactly once.
            Console.WriteLine("Household created. Save this one-time recovery code in an independent secure vault.");
            Console.WriteLine("Do not copy it to logs, screenshots, chat, or the Marb server.");
            Console.WriteLine(enrolled.RecoveryCode);
            return 0;
        }
        catch(MarbException e)
        {
            Console.Error.WriteLine("Operation refused: "+e.Code);
            return 1;
        }
        catch(OperationCanceledException)
        {
            Console.Error.WriteLine("Operation cancelled or timed out. Check household state before retrying.");
            return 1;
        }
        catch(Exception e) when(e is NpgsqlException or IOException or InvalidOperationException or ArgumentException or CryptographicException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine("Operation failed ("+e.GetType().Name+"). No secret details logged.");
            return 1;
        }
        finally{Console.CancelKeyPress-=cancel;}
    }

    private static async Task<int> ProviderBindingAsync(NpgsqlDataSource source,IConfiguration configuration,bool bind,CancellationToken ct)
    {
        var db=new IdentityDb(source);var clock=TimeProvider.System;
        var identity=new IdentityService(db,clock);
        Console.Write("Marb administrator username: ");
        var name=IdentityRules.Username(Console.ReadLine());
        var password=ReadPassword("Marb administrator password: ",ct);
        var tokens=await identity.LoginAsync(name,password,"Local security operator",IPAddress.Loopback,ct);
        Principal? principal=null;
        try
        {
            principal=await identity.AuthenticateAsync(tokens.AccessToken,ct)??throw IdentityRules.Invalid();
            if(await identity.CurrentRoleAsync(principal,ct)!=IdentityRules.Admin)throw IdentityRules.Forbidden();
            Console.Write("Provider (immich / nextcloud / jellyfin): ");
            var provider=Console.ReadLine()??"";
            if(provider is not ("immich" or "nextcloud" or "jellyfin"))throw IdentityRules.Bad();
            Console.Write("Private Marb user UUID, or 'shared' for household library: ");
            var target=Console.ReadLine();
            OwnerScope scope;
            if(target=="shared")scope=new(principal.HouseholdId,ScopeKind.HouseholdLibrary,principal.HouseholdId);
            else if(Guid.TryParseExact(target,"D",out var id)&&id!=Guid.Empty)
                scope=new(principal.HouseholdId,ScopeKind.PrivateUser,id);
            else throw IdentityRules.Bad();
            // Exactly the provider ring/application used by the actual composed
            // gateway. Do not create another independent key ring by default.
            using var ring=bind?ProtectedKeyRing.OpenForHost(configuration):null;
            var registrations=new ServiceCollection();
            if(ring is not null)
                registrations.AddSingleton<IProviderCredentialCipher>(new DataProtectionCredentialCipher(ring.Provider));
            using var services=registrations.BuildServiceProvider();
            var store=new ProviderCredentialStore(db,identity,
                new ResourceAuthorization(db,identity,new PostgresAssetCatalog(source),clock),services,clock);
            if(bind)
            {
                Console.Write("Exact upstream non-admin account ID (verify in provider first): ");
                var account=Console.ReadLine()??"";
                Console.WriteLine("Verify this dedicated provider account belongs only to the selected Marb scope and has no engine admin rights.");
                Console.Write("Type VERIFIED to attest the provider account mapping: ");
                if(Console.ReadLine()!="VERIFIED"){Console.Error.WriteLine("No mapping written.");return 2;}
                var secret=ReadPassword("Provider credential (masked): ",ct);
                await store.StoreAsync(principal,scope,provider,account,secret,ct);
                Console.WriteLine("Encrypted local mapping recorded. Actual provider access must still be qualified.");
            }
            else
            {
                Console.Write("Type REVOKE to remove local credential access: ");
                if(Console.ReadLine()!="REVOKE"){Console.Error.WriteLine("No mapping changed.");return 2;}
                await store.RevokeAsync(principal,scope,provider,ct);
                Console.WriteLine("Local credential revoked; revoke the actual credential in the provider too.");
            }
            return 0;
        }
        finally
        {
            if(principal is not null)
            {
                using var cleanup=new CancellationTokenSource(TimeSpan.FromSeconds(10));
                try{await identity.RevokeDeviceAsync(principal,tokens.DeviceId,cleanup.Token);}
                catch{Console.Error.WriteLine("Operator-session cleanup not confirmed; revoke the Local security operator device in Marb.");}
            }
        }
    }

    private static string ReadPassword(string prompt,CancellationToken ct)
    {
        var buffer=new char[1024];var length=0;
        Console.Write(prompt);
        try
        {
            while(true)
            {
                ct.ThrowIfCancellationRequested();
                // Console.ReadKey blocks until an input event; Ctrl+C cancels the
                // operation. No terminal input is passed to shell parsing.
                if(!Console.KeyAvailable){Thread.Sleep(20);continue;}
                var key=Console.ReadKey(intercept:true);
                if(key.Key==ConsoleKey.Enter){Console.WriteLine();return new string(buffer,0,length);}
                if(key.Key==ConsoleKey.Backspace)
                {
                    if(length>0)buffer[--length]='\0';
                    continue;
                }
                if(key.KeyChar=='\0'||char.IsControl(key.KeyChar))continue;
                if(length==buffer.Length)throw IdentityRules.Bad();
                buffer[length++]=key.KeyChar;
            }
        }
        finally{CryptographicOperations.ZeroMemory(System.Runtime.InteropServices.MemoryMarshal.AsBytes(buffer.AsSpan()));}
    }
}

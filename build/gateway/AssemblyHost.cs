using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Serialization;
using Marb.Core;
using Marb.Persistence;
using Marb.Modules.Identity;
using Marb.Modules.Authorization;
using Marb.Modules.Quotas;
using Marb.Modules.Networking.Gateway;
using Marb.Modules.Photos;
using Marb.Modules.Files;
using Marb.Modules.Media;
using Marb.Modules.Imports;
using Marb.Modules.Compression;
using Marb.Modules.Backup;
using Marb.Networking;
using Microsoft.AspNetCore.DataProtection;
using Npgsql;

namespace Marb.Assembly;

/// Explicit, Linux/WSL-only composition of peer-owned modules. Never publishes
/// provider ports or starts an unqualified native worker. No runtime reflection.
public static class AssemblyHost
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 12
    };

    public sealed record HostSettings(
        string Origin, string[] ListenAddresses, Guid? ExpectedServerId,
        string IngressPfx, string IngressPasswordFile,
        string KeyEncryptionPfx, string KeyEncryptionPasswordFile,
        string GatewayKeyDirectory, string ProviderKeyDirectory,
        string RuntimeConnectionFile, string MigrationConnectionFile,
        Dictionary<string,string?>? Settings);
    public sealed record BootstrapInput(string HouseholdName, string Username, string DisplayName, string Password);

    private static readonly string[] AllowedPrefixes = [
        "Photos:", "Files:", "Marb:Media:", "Marb:Imports:", "Marb:Quotas:",
        "Compression:", "Protection:"
    ];

    private static string PrivateDirectory(string path)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("Linux/WSL gateway only.");
        if (!Path.IsPathFullyQualified(path) || Path.GetFullPath(path) != path)
            throw new InvalidOperationException("Absolute normalized private directory required.");
        var dir = new DirectoryInfo(path);
        if (!dir.Exists || File.GetUnixFileMode(path) != (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute))
            throw new UnauthorizedAccessException("Private directory mode 0700 required.");
        for (DirectoryInfo? p=dir; p is not null; p=p.Parent)
            if ((p.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new UnauthorizedAccessException("Linked private directories prohibited.");
        return path;
    }

    private static string PrivateFile(string path)
    {
        if (!Path.IsPathFullyQualified(path) || Path.GetFullPath(path) != path)
            throw new InvalidOperationException("Absolute normalized private file required.");
        PrivateDirectory(Path.GetDirectoryName(path)!);
        var info = new FileInfo(path);
        if (!info.Exists || (info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 ||
            File.GetUnixFileMode(path) != (UnixFileMode.UserRead | UnixFileMode.UserWrite))
            throw new UnauthorizedAccessException("Private regular file mode 0600 required.");
        return path;
    }

    private static async Task<byte[]> ReadPrivateAsync(string path, int limit, CancellationToken ct)
    {
        await using var stream = new FileStream(PrivateFile(path), FileMode.Open, FileAccess.Read, FileShare.Read,
            4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (stream.Length <= 0 || stream.Length > limit) throw new InvalidOperationException("Private input size invalid.");
        byte[] data = new byte[checked((int)stream.Length)];
        await stream.ReadExactlyAsync(data, ct);
        if (stream.ReadByte() != -1) throw new IOException("Private input changed.");
        return data;
    }

    private static async Task<T> ReadJsonAsync<T>(string path, CancellationToken ct) where T:class
    {
        byte[] bytes = await ReadPrivateAsync(path, 64*1024, ct);
        try { return JsonSerializer.Deserialize<T>(bytes, Json) ?? throw new InvalidOperationException("Private JSON absent."); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static async Task<string> SecretAsync(string path, CancellationToken ct)
    {
        byte[] bytes = await ReadPrivateAsync(path, 16*1024, ct);
        try
        {
            var value = new System.Text.UTF8Encoding(false,true).GetString(bytes).TrimEnd('\r','\n');
            if (value.Length == 0 || value.Any(char.IsControl))
                throw new InvalidOperationException("Invalid protected secret.");
            return value;
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static Dictionary<string,string?> Config(HostSettings settings, string runtime, string migration)
    {
        var values = new Dictionary<string,string?>(StringComparer.OrdinalIgnoreCase);
        if (settings.Settings is {Count: > 128}) throw new InvalidOperationException("Too many module settings.");
        foreach (var pair in settings.Settings ?? new())
        {
            if (pair.Key != "Marb:DisplayName" && !AllowedPrefixes.Any(prefix=>pair.Key.StartsWith(prefix,StringComparison.Ordinal)))
                throw new InvalidOperationException("Unapproved module setting.");
            if (pair.Key.Length>256 || pair.Value?.Length>4096 || !values.TryAdd(pair.Key,pair.Value))
                throw new InvalidOperationException("Invalid or duplicate module setting.");
        }
        values["ConnectionStrings:Marb"]=runtime;
        values["ConnectionStrings:MarbMigrations"]=migration;
        return values;
    }

    private static async Task VerifyCanonicalAsync(NpgsqlDataSource db, Guid? expected, CancellationToken ct)
    {
        await using var cmd=db.CreateCommand("SELECT id FROM marb_core.server_identity WHERE singleton=true");
        cmd.CommandTimeout=5;
        if (await cmd.ExecuteScalarAsync(ct) is not Guid id || id==Guid.Empty || (expected.HasValue && expected!=id))
            throw new InvalidOperationException("Canonical server identity mismatch.");
    }

    public static IReadOnlyList<IMarbModule> Modules() =>
        [new IdentityModule(),new AuthorizationModule(),new QuotaModule(),new NetworkingModule(),
         new PhotosModule(),new FilesModule(),new MediaModule(),new ImportModule(),
         new CompressionModule(),new ProtectionModule()];

    public static async Task<int> Main(string[] args)
    {
        if (args.Length!=2 && args.Length!=4 || args[0] is not ("serve" or "bootstrap") ||
            (args[0]=="serve" && args.Length!=2) || (args[0]=="bootstrap" && args.Length!=4))
        {
            Console.Error.WriteLine("Usage: Marb.Gateway serve CONFIG | bootstrap CONFIG PRIVATE_INPUT PRIVATE_RECOVERY_OUTPUT");
            return 2;
        }
        try
        {
            using var limit=new CancellationTokenSource(TimeSpan.FromMinutes(3));
            var ct=limit.Token;
            var settings=await ReadJsonAsync<HostSettings>(args[1],ct);
            var bind=settings.ListenAddresses.Select(IPAddress.Parse).ToArray();
            var gatewayKeys=PrivateDirectory(settings.GatewayKeyDirectory);
            var providerKeys=PrivateDirectory(settings.ProviderKeyDirectory);
            if (gatewayKeys==providerKeys || gatewayKeys.StartsWith(providerKeys+"/",StringComparison.Ordinal) ||
                providerKeys.StartsWith(gatewayKeys+"/",StringComparison.Ordinal))
                throw new InvalidOperationException("Separate key directories required.");
            var runtime=await SecretAsync(settings.RuntimeConnectionFile,ct);
            var migration=await SecretAsync(settings.MigrationConnectionFile,ct);
            // Production host provisioning supplies separate restricted roles. A shared
            // role is deliberately rejected by this composition, including bootstrap.
            var a=new NpgsqlConnectionStringBuilder(runtime);
            var b=new NpgsqlConnectionStringBuilder(migration);
            if (string.IsNullOrWhiteSpace(a.Username) || string.IsNullOrWhiteSpace(b.Username) ||
                string.Equals(a.Username,b.Username,StringComparison.Ordinal) ||
                a.Host!=b.Host || a.Port!=b.Port || a.Database!=b.Database)
                throw new InvalidOperationException("Separate runtime/migration roles on one database required.");
            using var ingress=await IngressCertificateStore.LoadExistingAsync(settings.IngressPfx,
                await SecretAsync(settings.IngressPasswordFile,ct),TimeProvider.System,ct);
            using var key=await IngressCertificateStore.LoadExistingAsync(settings.KeyEncryptionPfx,
                await SecretAsync(settings.KeyEncryptionPasswordFile,ct),TimeProvider.System,ct);
            using var rsa=key.GetRSAPrivateKey();
            if (rsa is null || ingress.RawData.AsSpan().SequenceEqual(key.RawData))
                throw new InvalidOperationException("Independent RSA key-encryption certificate required.");
            var config=Config(settings,runtime,migration);
            await using var app=global::Program.Build(["--environment","Production"], Modules(), builder=>
            {
                // Only host-owned protected settings; no environment/CLI override of
                // provider origin, auth, storage or listening policy.
                builder.Configuration.Sources.Clear();
                builder.Configuration.AddInMemoryCollection(config);
                builder.ConfigurePrivateMarbIngress(settings.Origin,bind,ingress,settings.ExpectedServerId);
                builder.Services.AddDataProtection().SetApplicationName("Marb.Gateway.v1")
                    .PersistKeysToFileSystem(new DirectoryInfo(gatewayKeys)).ProtectKeysWithCertificate(key);
                builder.Services.AddSingleton<IProviderCredentialCipher>(
                    DataProtectionCredentialCipher.WithCertificate(providerKeys,key));
            });
            // Run migrations under the separate DDL role before opening a listener
            // or allowing one-time bootstrap. Core hosted startup rechecks them.
            await using (var ddl=NpgsqlDataSource.Create(migration))
                await new MigrationRunner(ddl).ApplyAsync(app.Services.GetServices<DatabaseMigration>(),ct);
            await VerifyCanonicalAsync(app.Services.GetRequiredService<NpgsqlDataSource>(),settings.ExpectedServerId,ct);
            if (args[0]=="bootstrap")
            {
                var input=await ReadJsonAsync<BootstrapInput>(args[2],ct);
                var destination=args[3];
                if (!Path.IsPathFullyQualified(destination) || Path.GetFullPath(destination)!=destination)
                    throw new InvalidOperationException("Private output path must be absolute.");
                PrivateDirectory(Path.GetDirectoryName(destination)!);
                // Reserve a new protected output before making the durable DB change.
                // Never overwrite an existing recovery file or print a recovery code.
                await using var output=new FileStream(destination,new FileStreamOptions {
                    Mode=FileMode.CreateNew,Access=FileAccess.Write,Share=FileShare.None,
                    UnixCreateMode=UnixFileMode.UserRead|UnixFileMode.UserWrite,
                    Options=FileOptions.Asynchronous|FileOptions.WriteThrough});
                var enrollment=await app.Services.GetRequiredService<IdentityService>()
                    .BootstrapAsync(input.HouseholdName,input.Username,input.DisplayName,input.Password,ct);
                await JsonSerializer.SerializeAsync(output,enrollment,Json,ct);
                await output.FlushAsync(ct);
                output.Flush(flushToDisk:true);
                Console.WriteLine("Household bootstrap committed; recovery output written to protected file.");
                return 0;
            }
            limit.CancelAfter(Timeout.InfiniteTimeSpan);
            await app.RunAsync();
            return 0;
        }
        catch(Exception error)
        {
            // Connection strings, secrets, paths and provider exception messages are
            // deliberately not emitted. Inspect protected host diagnostics separately.
            Console.Error.WriteLine($"Gateway operation failed ({error.GetType().Name}).");
            return 1;
        }
    }
}

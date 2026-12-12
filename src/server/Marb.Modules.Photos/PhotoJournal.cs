using System.Text.Json;
using Marb.Contracts;
namespace Marb.Modules.Photos;

// Single active gateway per staging root. Durable intent records are separate from engine payload.
// No user-supplied filesystem paths are accepted. Protect the root with host ACLs.
internal sealed class PhotoJournal : IDisposable
{
    private readonly string? root;
    private readonly FileStream? lease;
    private readonly SemaphoreSlim[] gates = Enumerable.Range(0,64).Select(_ => new SemaphoreSlim(1,1)).ToArray();
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public PhotoJournal(PhotoOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.StagingRoot)) return;
        if (!Path.IsPathFullyQualified(options.StagingRoot))
            throw new InvalidOperationException("Photo staging root must be an absolute host-managed path.");
        root = Path.GetFullPath(options.StagingRoot);
        Directory.CreateDirectory(root);
        lease = new FileStream(Path.Combine(root,"gateway.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }
    public string Scope(OwnerScope scope)
    {
        if (root is null) throw PhotoErrors.Unavailable("Photo staging storage is not configured.");
        if (!scope.IsValid || scope.Kind != ScopeKind.PrivateUser)
            throw PhotoErrors.Invalid("Only a valid private photo scope is supported.");
        var dir = Path.Combine(root, scope.HouseholdId.ToString("N"), scope.ScopeId.ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }
    public async Task<IDisposable> EnterAsync(OwnerScope scope, CancellationToken ct)
    {
        var index = (uint)HashCode.Combine(scope.HouseholdId,scope.ScopeId) % (uint)gates.Length;
        var gate = gates[index];
        await gate.WaitAsync(ct);
        return new Releaser(gate);
    }
    private sealed class Releaser(SemaphoreSlim gate) : IDisposable { public void Dispose() => gate.Release(); }
    public static string TransferPath(string dir, Guid id) => Path.Combine(dir, $"upload-{id:N}.json");
    public static string DataPath(string dir, Guid id) => Path.Combine(dir, $"upload-{id:N}.part");
    public static string ReceiptPath(string dir, Guid id) => Path.Combine(dir, $"key-{id:N}.json");
    public static string AlbumPath(string dir, Guid id) => Path.Combine(dir, $"album-{id:N}.json");
    public static async Task<T?> ReadAsync<T>(string path, CancellationToken ct) where T:class
    {
        if (!File.Exists(path)) return null;
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 16384, true);
        return await JsonSerializer.DeserializeAsync<T>(stream, Json, ct) ?? throw PhotoErrors.Unavailable("Photo journal is damaged.");
    }
    public static async Task WriteAsync<T>(string path, T value, CancellationToken ct)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None,16384,true))
            {
                await JsonSerializer.SerializeAsync(stream,value,Json,ct);
                await stream.FlushAsync(ct);
                stream.Flush(flushToDisk:true);
            }
            File.Move(temp,path,overwrite:true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
    public static Task SaveAsync(string dir, Transfer value, CancellationToken ct) =>
        WriteAsync(TransferPath(dir,value.Id),value,ct);
    public static async IAsyncEnumerable<Transfer> Transfers(string dir,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var path in Directory.EnumerateFiles(dir,"upload-*.json"))
        {
            ct.ThrowIfCancellationRequested();
            var item = await ReadAsync<Transfer>(path,ct);
            if (item is not null) yield return item;
        }
    }
    public void Dispose() { lease?.Dispose(); foreach (var gate in gates) gate.Dispose(); }
}

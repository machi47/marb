using Marb.Contracts;
namespace Marb.Modules.Photos;

// Payloads remain on the stage volume; PostgreSQL is the sole production metadata authority.
// File lock excludes another gateway using this physical root. Do not clone or share its marker
// across live gateways. Root and DB must be restored together from a consistent backup.
internal sealed class PhotoJournal : IDisposable
{
    private readonly string? root;
    private readonly FileStream? lease;
    private readonly Guid rootId;
    private readonly SemaphoreSlim bindingGate=new(1,1);
    private readonly SemaphoreSlim[] gates=Enumerable.Range(0,64).Select(_=>new SemaphoreSlim(1,1)).ToArray();
    public IPhotoMetadata Metadata {get;}
    public PhotoJournal(PhotoOptions options,IPhotoMetadata metadata)
    {
        Metadata=metadata;
        if(string.IsNullOrWhiteSpace(options.StagingRoot))return;
        if(!Path.IsPathFullyQualified(options.StagingRoot))throw new InvalidOperationException("Photo staging root must be absolute.");
        root=Path.GetFullPath(options.StagingRoot);
        Directory.CreateDirectory(root);
        lease=new FileStream(Path.Combine(root,"gateway.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
        try
        {
            // No automatic migration of legacy experimental file metadata. Never ignore existing files.
            if(Directory.EnumerateFiles(root,"upload-*.json",SearchOption.AllDirectories).Any() ||
               Directory.EnumerateFiles(root,"key-*.json",SearchOption.AllDirectories).Any() ||
               Directory.EnumerateFiles(root,"album-*.json",SearchOption.AllDirectories).Any())
                throw new InvalidOperationException("Legacy photo journal requires an offline migration before this stage root can be used.");
            var marker=Path.Combine(root,"stage-id");
            if(File.Exists(marker))
            {
                if(!Guid.TryParseExact(File.ReadAllText(marker),"D",out rootId)||rootId==Guid.Empty)
                    throw new InvalidOperationException("Invalid photo stage identity.");
            }
            else
            {
                if(Directory.EnumerateFiles(root,"*.part",SearchOption.AllDirectories).Any()||File.Exists(Path.Combine(root,"database-bound")))
                    throw new InvalidOperationException("Stage payloads exist without a photo stage identity.");
                rootId=Guid.NewGuid();
                WriteMarker(marker,rootId.ToString("D"));
            }
        }
        catch {lease.Dispose();throw;}
    }
    private static void WriteMarker(string path,string value)
    {
        using var stream=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None);
        stream.Write(System.Text.Encoding.UTF8.GetBytes(value));stream.Flush(true);
    }
    public async Task EnsureBoundAsync(CancellationToken ct)
    {
        if(root is null)throw PhotoErrors.Unavailable("Photo staging storage is not configured.");
        await bindingGate.WaitAsync(ct);
        try
        {
            var marker=Path.Combine(root,"database-bound");
            var bound=File.Exists(marker);
            var mayInitialize=!bound&&!Directory.EnumerateFiles(root,"*.part",SearchOption.AllDirectories).Any();
            await Metadata.BindRootAsync(rootId,mayInitialize,ct);
            if(!bound)WriteMarker(marker,rootId.ToString("D"));
            else if(File.ReadAllText(marker)!=rootId.ToString("D"))
                throw PhotoErrors.Unavailable("Photo stage binding marker is invalid.");
        }
        finally{bindingGate.Release();}
    }
    public string Scope(OwnerScope scope)
    {
        if(root is null)throw PhotoErrors.Unavailable("Photo staging storage is not configured.");
        if(!scope.IsValid||scope.Kind!=ScopeKind.PrivateUser)throw PhotoErrors.Invalid("Only a valid private photo scope is supported.");
        var dir=Path.Combine(root,scope.HouseholdId.ToString("N"),scope.ScopeId.ToString("N"));
        Directory.CreateDirectory(dir);return dir;
    }
    public async Task<IDisposable> EnterAsync(OwnerScope scope,CancellationToken ct)
    {
        var gate=gates[(uint)HashCode.Combine(scope.HouseholdId,scope.ScopeId)%(uint)gates.Length];
        await gate.WaitAsync(ct);
        try{await EnsureBoundAsync(ct);return new Releaser(gate);}
        catch{gate.Release();throw;}
    }
    private sealed class Releaser(SemaphoreSlim gate):IDisposable{public void Dispose()=>gate.Release();}
    public static string DataPath(string dir,Guid id)=>Path.Combine(dir,$"upload-{id:N}.part");
    public void Dispose(){lease?.Dispose();bindingGate.Dispose();foreach(var gate in gates)gate.Dispose();}
}

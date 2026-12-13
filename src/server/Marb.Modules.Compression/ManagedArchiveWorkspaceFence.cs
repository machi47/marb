using Marb.Workers.Media;

namespace Marb.Modules.Compression;

/// <summary>
/// Opt-in local managed-code archive worker. One cooperating writer/reconciler per
/// protected local root, across processes. Hold the same OS file handle BEFORE
/// allocating any durable attempt and until all synchronous/async writes stop.
/// No native process may be launched in this mode. Host must stop old workers
/// before switching protocols and must attest a local, non-shared filesystem.
/// </summary>
public sealed class ManagedArchiveWorkspaceFence(CompressionStorageOptions options)
    : ICompressionWorkspaceFence,IAsyncDisposable
{
    public const string Protocol="managed-archive-v1";
    private FileStream? held;
    private readonly SemaphoreSlim gate=new(1,1);

    public async ValueTask<IAsyncDisposable?> TryAcquireAsync(CancellationToken ct)
    {
        if(!options.ManagedArchiveOnly||!(OperatingSystem.IsWindows()||OperatingSystem.IsLinux()))
            throw new CompressionFailure("compression_storage_unavailable");
        // Validate private, absolute, existing root and reject all parent reparse
        // points using the actual store's checks. Never accept a caller path.
        _=new CompressionArtifactStore(options);
        await gate.WaitAsync(ct);
        try
        {
            if(held is not null)return null;
            string path=Path.Combine(Path.GetFullPath(options.RootPath!),".managed-archive.writer.lock");
            if(File.Exists(path)&&(File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)
                throw new CompressionFailure("compression_storage_unavailable");
            try
            {
                // FileShare.None uses OS-enforced sharing on Windows and the
                // cooperating .NET Unix file lock. Keep this inode/name forever;
                // deleting/replacing a lock file can split the writer domain.
                var stream=new FileStream(path,FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None,4096,
                    FileOptions.Asynchronous);
                if((File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)
                {
                    await stream.DisposeAsync();
                    throw new CompressionFailure("compression_storage_unavailable");
                }
                held=stream;
                return new Lease(this,stream);
            }
            catch(IOException){return null;}
        }
        finally{gate.Release();}
    }

    internal void RequireHeld()
    {
        if(held is null||held.SafeFileHandle.IsClosed)
            throw new CompressionFailure("workspace_writer_required");
    }

    public Task<bool> FenceAndConfirmQuiescentAsync(AttemptIntent intent,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        RequireHeld();
        // The coordinator first verifies the durable attempt protocol and policy,
        // terminal/superseded job, and matching scoped IDs under its row lock.
        // Holding this root-wide handle proves no cooperating managed worker is
        // still executing. It is NOT evidence of native process death.
        return Task.FromResult(intent.AttemptId!=Guid.Empty&&intent.ObjectId==intent.AttemptId);
    }

    private async ValueTask ReleaseAsync(FileStream stream)
    {
        await gate.WaitAsync();
        try
        {
            if(ReferenceEquals(held,stream))
            {
                held=null;
                await stream.DisposeAsync();
            }
        }
        finally{gate.Release();}
    }
    public async ValueTask DisposeAsync()
    {
        await gate.WaitAsync();
        try
        {
            var stream=held;held=null;
            if(stream is not null)await stream.DisposeAsync();
        }
        finally{gate.Release();}
    }
    private sealed class Lease(ManagedArchiveWorkspaceFence owner,FileStream stream):IAsyncDisposable
    {
        public ValueTask DisposeAsync()=>owner.ReleaseAsync(stream);
    }
}

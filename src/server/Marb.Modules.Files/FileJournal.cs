using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Marb.Contracts;

namespace Marb.Modules.Files;

/// <summary>Local durable spool; not a provider directory or a competing quota ledger.
/// Deployment must create and exclusively protect the spool root before startup.
/// All writes for a scope hold its OS file lease; this is a single-host, local-volume design.</summary>
public sealed class FileJournal(FilesConfiguration config)
{
    private static readonly JsonSerializerOptions Json=new(JsonSerializerDefaults.Web);
    internal static string Key(OwnerScope scope,string key)
    {
        if(string.IsNullOrEmpty(key)||key.Length>128||key.Any(c=>!char.IsAsciiLetterOrDigit(c)&&c is not ('-' or '_' or '.')))
            throw new MarbException(400,"files_idempotency_required","A valid Idempotency-Key is required.");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{scope.HouseholdId:N}/{scope.ScopeId:N}/{key}"))).ToLowerInvariant();
    }
    internal static Guid UploadId(string key)=>new(Convert.FromHexString(key[..32]));
    internal static string ScopeKey(OwnerScope scope)=>scope.HouseholdId.ToString("N")+"-"+scope.ScopeId.ToString("N");

    internal string Root()
    {
        var path=config.SpoolRoot;
        if(string.IsNullOrWhiteSpace(path)||!Path.IsPathFullyQualified(path)||!Directory.Exists(path))
            throw new MarbException(503,"files_spool_unavailable","Secure file transfer storage is not configured.");
        var directory=new DirectoryInfo(Path.GetFullPath(path));
        for(var d=directory;d is not null;d=d.Parent)
            if((d.Attributes&FileAttributes.ReparsePoint)!=0)
                throw new MarbException(503,"files_spool_unsafe","File transfer storage is unsafe.");
        if(!OperatingSystem.IsWindows() && (File.GetUnixFileMode(directory.FullName)&
            (UnixFileMode.GroupRead|UnixFileMode.GroupWrite|UnixFileMode.GroupExecute|
             UnixFileMode.OtherRead|UnixFileMode.OtherWrite|UnixFileMode.OtherExecute))!=0)
            throw new MarbException(503,"files_spool_unsafe","File transfer storage permissions are unsafe.");
        return directory.FullName;
    }
    internal string ScopeDirectory(OwnerScope scope)
    {
        var path=Path.Combine(Root(),ScopeKey(scope));
        if(!Directory.Exists(path))
        {
            if(OperatingSystem.IsWindows()) Directory.CreateDirectory(path);
            else Directory.CreateDirectory(path,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
        }
        CheckNoLink(path);
        return path;
    }
    internal static void CheckNoLink(string path)
    {
        try
        {
            if((File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)
                throw new MarbException(503,"files_spool_unsafe","File transfer storage is unsafe.");
        }
        catch(FileNotFoundException){}
        catch(DirectoryNotFoundException){}
    }
    internal string UploadPath(OwnerScope scope,Guid id,string extension)=>Path.Combine(ScopeDirectory(scope),id.ToString("N")+extension);
    internal string ReceiptPath(OwnerScope scope,string key)=>Path.Combine(ScopeDirectory(scope),"request-"+key+".json");
    internal async Task<FileStream> LockAsync(OwnerScope scope,CancellationToken ct)
    {
        var path=Path.Combine(ScopeDirectory(scope),"scope.lock");
        for(int i=0;i<50;i++)
        {
            ct.ThrowIfCancellationRequested();
            CheckNoLink(path);
            try{return new FileStream(path,FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None,4096,FileOptions.Asynchronous);}
            catch(IOException) when(i<49){await Task.Delay(100,ct);}
            catch(IOException){break;}
        }
        throw new MarbException(429,"files_scope_busy","Another file mutation is running. Retry.");
    }
    internal static async Task<T?> ReadAsync<T>(string path,CancellationToken ct) where T:class
    {
        CheckNoLink(path);
        if(!File.Exists(path))return null;
        await using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,4096,FileOptions.Asynchronous);
        if(stream.Length>128*1024)throw new MarbException(503,"files_journal_invalid","File transfer state needs repair.");
        try{return await JsonSerializer.DeserializeAsync<T>(stream,Json,ct)??throw new JsonException();}
        catch(JsonException){throw new MarbException(503,"files_journal_invalid","File transfer state needs repair.");}
    }
    internal static async Task WriteAsync<T>(string path,T value,CancellationToken ct)
    {
        CheckNoLink(path);
        var tmp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            await using(var stream=new FileStream(tmp,FileMode.CreateNew,FileAccess.Write,FileShare.None,4096,
                FileOptions.Asynchronous|FileOptions.WriteThrough))
            {
                await JsonSerializer.SerializeAsync(stream,value,Json,ct);
                await stream.FlushAsync(ct);
                stream.Flush(true);
            }
            File.Move(tmp,path,true);
        }
        finally{if(File.Exists(tmp))File.Delete(tmp);}
    }
    internal static FileStream OpenBytes(string path,FileMode mode,FileAccess access)
    {
        CheckNoLink(path);
        return new FileStream(path,mode,access,FileShare.None,128*1024,FileOptions.Asynchronous|FileOptions.SequentialScan);
    }
    internal static void DeleteBytes(string path)
    {
        CheckNoLink(path);
        File.Delete(path);
    }
}

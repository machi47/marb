using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Microsoft.Extensions.Configuration;

namespace Marb.Modules.Identity;

/// <summary>Trusted host-local secret file reader. Never exposed over HTTP.
/// File owners and parents are part of the host trust boundary; this is not
/// protection against a malicious physical administrator.</summary>
public static class ProtectedLocalSecrets
{
    private static InvalidOperationException Invalid()=>new("Protected host secret configuration is invalid or unavailable.");
    public static string RequireDirectory(string? path)
    {
        if(string.IsNullOrWhiteSpace(path)||!Path.IsPathFullyQualified(path)||!Directory.Exists(path))
            throw Invalid();
        var full=Path.GetFullPath(path);
        var info=new DirectoryInfo(full);
        RejectLinks(info);
        if(OperatingSystem.IsLinux())
        {
            if(File.GetUnixFileMode(full)!=(UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute))
                throw Invalid();
        }
        else if(OperatingSystem.IsWindows())RequireWindowsAcl(info);
        else throw Invalid();
        return full;
    }
    public static string RequireFile(string? path,bool requirePrivateParent=true)
    {
        if(string.IsNullOrWhiteSpace(path)||!Path.IsPathFullyQualified(path)||!File.Exists(path)||Directory.Exists(path))
            throw Invalid();
        var full=Path.GetFullPath(path);
        var info=new FileInfo(full);
        RejectLinks(info);
        if(requirePrivateParent)RequireDirectory(info.DirectoryName);
        if(OperatingSystem.IsLinux())
        {
            var mode=File.GetUnixFileMode(full);
            if(mode!=UnixFileMode.UserRead&&mode!=(UnixFileMode.UserRead|UnixFileMode.UserWrite))throw Invalid();
        }
        else if(OperatingSystem.IsWindows())RequireWindowsAcl(info);
        else throw Invalid();
        return full;
    }
    private static void RejectLinks(FileSystemInfo info)
    {
        if((info.Attributes&FileAttributes.ReparsePoint)!=0||info.LinkTarget is not null)throw Invalid();
        for(var parent=info is DirectoryInfo d?d.Parent:((FileInfo)info).Directory;parent is not null;parent=parent.Parent)
            if((parent.Attributes&FileAttributes.ReparsePoint)!=0||parent.LinkTarget is not null)throw Invalid();
    }
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void RequireWindowsAcl(FileSystemInfo info)
    {
        using var identity=WindowsIdentity.GetCurrent();
        var service=identity.User??throw Invalid();
        var allowed=new HashSet<SecurityIdentifier>
        {
            service,new(WellKnownSidType.LocalSystemSid,null),new(WellKnownSidType.BuiltinAdministratorsSid,null)
        };
        // The actual lane02 SCM service uses the fixed virtual account
        // NT SERVICE\\MarbGateway. Permit its ACEs during an elevated local
        // administrative operation, not arbitrary configured SIDs. Under the
        // service token itself, its SID is already the current user above.
        if(new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
        {
            try
            {
                var serviceSid=(SecurityIdentifier)new NTAccount("NT SERVICE","MarbGateway")
                    .Translate(typeof(SecurityIdentifier));
                allowed.Add(serviceSid);
            }
            catch(IdentityNotMappedException) { /* service not installed yet */ }
        }
        FileSystemSecurity security=info is DirectoryInfo d?d.GetAccessControl():((FileInfo)info).GetAccessControl();
        if(security.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner||!allowed.Contains(owner))throw Invalid();
        foreach(FileSystemAccessRule rule in security.GetAccessRules(true,true,typeof(SecurityIdentifier)))
            if(rule.AccessControlType==AccessControlType.Allow&&
               (rule.IdentityReference is not SecurityIdentifier sid||!allowed.Contains(sid)))throw Invalid();
    }
    /// <summary>Bounded private-file read; caller must zero returned bytes.</summary>
    public static byte[] ReadBytes(string? path,int maximumBytes)
    {
        if(maximumBytes is <1 or >1024*1024)throw Invalid();
        var full=RequireFile(path);
        using var input=new FileStream(full,FileMode.Open,FileAccess.Read,FileShare.Read);
        if(input.Length<1||input.Length>maximumBytes)throw Invalid();
        var bytes=new byte[(int)input.Length];
        try
        {
            input.ReadExactly(bytes);
            if(input.ReadByte()!=-1)throw Invalid();
            return bytes;
        }
        catch{CryptographicOperations.ZeroMemory(bytes);throw;}
    }
    public static string ReadText(string? path,int maximumBytes)
    {
        var bytes=ReadBytes(path,maximumBytes);
        try
        {
            var text=new UTF8Encoding(false,true).GetString(bytes).TrimEnd('\r','\n');
            if(text.Length==0||text.Any(char.IsControl))throw Invalid();
            return text;
        }
        finally{CryptographicOperations.ZeroMemory(bytes);}
    }
    /// <summary>Use the canonical gateway secret-file names. Inline settings
    /// are a development/explicit host compatibility input, never CLI args.</summary>
    public static string ReadConnection(IConfiguration configuration,bool migration)
    {
        var inline=configuration.GetConnectionString(migration?"MarbMigrations":"Marb");
        var file=configuration[migration?"Marb:Database:MigrationConnectionFile":"Marb:Database:RuntimeConnectionFile"];
        if(!string.IsNullOrWhiteSpace(inline)&&!string.IsNullOrWhiteSpace(file))throw Invalid();
        if(!string.IsNullOrWhiteSpace(file))return ReadText(file,16*1024);
        if(string.IsNullOrWhiteSpace(inline)||inline.Length>16*1024||inline.Any(char.IsControl))throw Invalid();
        return inline;
    }
    public static void RequireConfiguredServer(IConfiguration config,Guid expected)
    {
        if(expected==Guid.Empty)throw Invalid();
        if(config["Marb:Database:ExpectedServerId"] is string configured&&
           (!Guid.TryParseExact(configured,"D",out var id)||id!=expected))throw Invalid();
    }
}

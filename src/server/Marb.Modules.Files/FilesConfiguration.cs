using System.Collections.ObjectModel;
using Marb.Contracts;
using Microsoft.Extensions.Configuration;

namespace Marb.Modules.Files;

public sealed class FilesConfiguration
{
    public const int ChunkBytes = 8 * 1024 * 1024;
    public const long HardMaximumBytes = 64L * 1024 * 1024 * 1024;
    public string? SpoolRoot { get; }
    public long MaximumBytes { get; }
    public IReadOnlyDictionary<OwnerScope,NextcloudAccount> Accounts { get; }

    public FilesConfiguration(IConfiguration config)
    {
        var section=config.GetSection("Files");
        SpoolRoot=section["SpoolRoot"];
        MaximumBytes=section.GetValue<long?>("MaximumBytes") ?? 2L*1024*1024*1024;
        if(MaximumBytes<1 || MaximumBytes>HardMaximumBytes)
            throw new InvalidOperationException("Invalid files upload limit.");
        var accounts=new Dictionary<OwnerScope,NextcloudAccount>();
        var ids=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var allowHttp=section.GetValue<bool>("AllowInternalHttp");
        foreach(var entry in section.GetSection("Accounts").GetChildren())
        {
            if(!Guid.TryParse(entry["HouseholdId"],out var household)||!Guid.TryParse(entry["UserId"],out var user)||
               !Uri.TryCreate(entry["BaseUri"],UriKind.Absolute,out var uri)||
               uri.Scheme!="https" && !(allowHttp && uri.Scheme=="http") ||
               uri.UserInfo.Length!=0||uri.Query.Length!=0||uri.Fragment.Length!=0||!uri.AbsolutePath.EndsWith('/'))
                throw new InvalidOperationException("Invalid files account binding.");
            var scope=new OwnerScope(household,ScopeKind.PrivateUser,user);
            var username=entry["Username"]; var password=entry["AppPassword"];
            if(!scope.IsValid||string.IsNullOrEmpty(username)||username.Length>128||
               username.Any(c=>!char.IsAsciiLetterOrDigit(c)&&c is not ('-' or '_' or '.'))||
               username is "." or ".." || string.IsNullOrEmpty(password) ||
               !ids.Add(uri.AbsoluteUri+"\n"+username) ||
               !accounts.TryAdd(scope,new NextcloudAccount(uri,username,password)))
                throw new InvalidOperationException("Invalid or duplicate files account binding.");
        }
        Accounts=new ReadOnlyDictionary<OwnerScope,NextcloudAccount>(accounts);
    }

    internal NextcloudAccount Account(OwnerScope scope)=>Accounts.TryGetValue(scope,out var account)?account:
        throw new MarbException(503,"files_account_unavailable","No private file provider account is configured.");
}

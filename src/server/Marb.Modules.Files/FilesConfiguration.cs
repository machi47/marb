using System.Security.Cryptography;
using System.Text;
using Marb.Contracts;
using Marb.Modules.Authorization;
using Microsoft.Extensions.Configuration;

namespace Marb.Modules.Files;

public sealed class FilesConfiguration
{
    public const int ChunkBytes = 8 * 1024 * 1024;
    public const long HardMaximumBytes = 64L * 1024 * 1024 * 1024;
    public string? SpoolRoot { get; }
    public long MaximumBytes { get; }
    public Uri? BaseUri { get; }

    public FilesConfiguration(IConfiguration config)
    {
        var section=config.GetSection("Files");
        SpoolRoot=section["SpoolRoot"];
        MaximumBytes=section.GetValue<long?>("MaximumBytes") ?? 2L*1024*1024*1024;
        if(MaximumBytes<1 || MaximumBytes>HardMaximumBytes)
            throw new InvalidOperationException("Invalid files upload limit.");
        if(section["BaseUri"] is string raw)
        {
            if(!Uri.TryCreate(raw,UriKind.Absolute,out var uri)||
               (uri.Scheme!="https" && !(section.GetValue<bool>("AllowInternalHttp") && uri.Scheme=="http")) ||
               uri.UserInfo.Length!=0||uri.Query.Length!=0||uri.Fragment.Length!=0||!uri.AbsolutePath.EndsWith('/'))
                throw new InvalidOperationException("Invalid files provider origin.");
            BaseUri=uri;
        }
    }

    internal NextcloudAccount Account(ProviderCredential credential)
    {
        var username=credential.AccountReference;
        if(BaseUri is null||credential.Provider!="nextcloud"||string.IsNullOrEmpty(username)||username.Length>128||
           username.Any(c=>!char.IsAsciiLetterOrDigit(c)&&c is not ('-' or '_' or '.'))||
           username is "." or ".."||string.IsNullOrEmpty(credential.Secret))
            throw new MarbException(503,"files_account_unavailable","No compatible private file provider account is configured.");
        return new NextcloudAccount(BaseUri,username,credential.Secret);
    }
    internal static string Binding(NextcloudAccount account)=>Convert.ToHexString(
        SHA256.HashData(Encoding.UTF8.GetBytes(account.BaseUri.AbsoluteUri+"\n"+account.User))).ToLowerInvariant();
}

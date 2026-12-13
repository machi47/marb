using System.Security.Cryptography;
using Marb.Contracts;
using Microsoft.Extensions.DependencyInjection;
#if MARB_IMPORT_PROTECTED_SOURCE
using Marb.Modules.Authorization;
#endif

namespace Marb.Modules.Imports;

/// Source URLs may carry signed query credentials. Use the same host-owned
/// protected persistent secret cipher as provider credentials, with a distinct
/// purpose and scope. No AddDataProtection or ephemeral/plaintext fallback.
internal interface IImportSourceProtector
{
    bool IsConfigured { get; }
    string Protect(OwnerScope scope, string admissionDigest, string url);
    string Unprotect(OwnerScope scope, string admissionDigest, string ciphertext);
}
internal sealed class ImportSourceProtector(IServiceProvider services) : IImportSourceProtector
{
#if MARB_IMPORT_PROTECTED_SOURCE
    private IProviderCredentialCipher Cipher() =>
        services.GetService<IProviderCredentialCipher>() ?? throw Missing();
    public bool IsConfigured => services.GetService<IProviderCredentialCipher>() is not null;
    public string Protect(OwnerScope scope, string admissionDigest, string url) =>
        Cipher().Protect(scope, "marb-import-source-v1", admissionDigest, url);
    public string Unprotect(OwnerScope scope, string admissionDigest, string ciphertext)
    {
        try { return Cipher().Unprotect(scope, "marb-import-source-v1", admissionDigest, ciphertext); }
        catch (CryptographicException) { throw Missing(); }
    }
#else
    public bool IsConfigured => false;
    public string Protect(OwnerScope scope, string admissionDigest, string url) => throw Missing();
    public string Unprotect(OwnerScope scope, string admissionDigest, string ciphertext) => throw Missing();
#endif
    private static MarbException Missing() =>
        new(503, "import_source_protection_unavailable", "Protected import source storage is unavailable.");
}

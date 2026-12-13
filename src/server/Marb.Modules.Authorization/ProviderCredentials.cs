using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Marb.Contracts;
using Marb.Modules.Identity;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using static Marb.Modules.Identity.IdentityDb;

namespace Marb.Modules.Authorization;

public sealed record ProviderCredential(string Provider,string AccountReference,string Secret)
{
    public override string ToString()=>"[REDACTED provider credential]";
}
public interface IProviderCredentialCipher
{
    string Protect(OwnerScope scope,string provider,string accountReference,string secret);
    string Unprotect(OwnerScope scope,string provider,string accountReference,string ciphertext);
}
/// Host must explicitly register a protected persistent provider. No ephemeral,
/// plaintext or auto-generated unencrypted key-ring fallback.
public sealed class DataProtectionCredentialCipher(IDataProtectionProvider provider):IProviderCredentialCipher
{
    public static DataProtectionCredentialCipher WithCertificate(string protectedKeyDirectory,X509Certificate2 certificate)
    {
        if(!Path.IsPathFullyQualified(protectedKeyDirectory)||!Directory.Exists(protectedKeyDirectory)||!certificate.HasPrivateKey)
            throw new InvalidOperationException("Protected key directory and key-encryption certificate required.");
        var dp=DataProtectionProvider.Create(new DirectoryInfo(protectedKeyDirectory),b=>
            b.SetApplicationName("Marb.ProviderCredentials.v1").ProtectKeysWithCertificate(certificate));
        return new(dp);
    }
    private IDataProtector Protector(OwnerScope s,string providerName,string accountReference)
    {
        var accountHash=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(accountReference)));
        return provider.CreateProtector($"marb-provider-v1/{s.HouseholdId:D}/{s.Kind}/{s.ScopeId:D}/{providerName}/{accountHash}");
    }
    public string Protect(OwnerScope scope,string providerName,string accountReference,string secret)=>
        Protector(scope,providerName,accountReference).Protect(secret);
    public string Unprotect(OwnerScope scope,string providerName,string accountReference,string ciphertext)=>
        Protector(scope,providerName,accountReference).Unprotect(ciphertext);
}

/// Only internal, trusted adapters may use these credentials. Never pass a result
/// to the gateway or a client. Provider-side revoke/provision is a separate verified step.
public sealed class ProviderCredentialStore(IdentityDb db,IdentityService identity,ResourceAuthorization authorizer,
    IServiceProvider services,TimeProvider clock)
{
    private static bool ValidProvider(string? value)=>value is "immich" or "nextcloud" or "jellyfin";
    private static bool ValidReference(string provider,string? reference)=>
        provider=="nextcloud"
        ?reference is {Length:>=1 and <=128}&&reference is not ("." or "..")&&
            reference.All(c=>char.IsAsciiLetterOrDigit(c)||c is '-' or '_' or '.')
        :(Guid.TryParseExact(reference,"D",out var id)||Guid.TryParseExact(reference,"N",out id))&&id!=Guid.Empty;
    private static bool MatchesOperation(string provider,string operation)=>
        (Operations.IsRead(operation)||Operations.IsWrite(operation))&&
        operation.StartsWith(provider switch
        {
            "immich"=>"photos.",
            "nextcloud"=>"files.",
            "jellyfin"=>"media.",
            _=>"$unsupported"
        },StringComparison.Ordinal);
    private static bool ValidScope(OwnerScope s)=>s.IsValid&&s.Kind is ScopeKind.PrivateUser or ScopeKind.HouseholdLibrary;
    private static MarbException Unavailable()=>new(503,"provider_identity_unavailable","Provider identity is not configured or available.");
    private IProviderCredentialCipher Cipher()
    {
        try{return services.GetService<IProviderCredentialCipher>()??throw Unavailable();}
        catch(Exception e) when(e is IOException or UnauthorizedAccessException or CryptographicException or InvalidOperationException)
        {throw Unavailable();}
    }
    private sealed record Binding(string Reference,string Ciphertext);
    private sealed record Existing(Guid Id);
    public static Marb.Persistence.DatabaseMigration CanonicalAccountMigration()
    {
        using var stream=typeof(ProviderCredentialStore).Assembly.GetManifestResourceStream(
            "Marb.Modules.Authorization.Migrations.003_canonical_accounts.sql")??throw new InvalidOperationException("Missing canonical account migration.");
        using var reader=new StreamReader(stream);
        return new("identity.004-canonical-accounts",reader.ReadToEnd(),["identity.003-provider-ownership"]);
    }
    public static Marb.Persistence.DatabaseMigration OwnershipMigration()
    {
        using var stream=typeof(ProviderCredentialStore).Assembly.GetManifestResourceStream(
            "Marb.Modules.Authorization.Migrations.002_provider_ownership.sql")??throw new InvalidOperationException("Missing provider ownership migration.");
        using var reader=new StreamReader(stream);
        return new("identity.003-provider-ownership",reader.ReadToEnd(),["identity.002-authorization"]);
    }

    public async Task StoreAsync(Principal admin,OwnerScope scope,string provider,string accountReference,string secret,CancellationToken ct)
    {
        if(!ValidScope(scope)||scope.HouseholdId!=admin.HouseholdId||!ValidProvider(provider)||
           !ValidReference(provider,accountReference)||
           string.IsNullOrEmpty(secret)||secret.Length>8192||secret.Any(char.IsControl))throw IdentityRules.Bad();
        await db.WriteAsync(async(c,tx)=>
        {
            await identity.RequireCurrentAsync(c,tx,admin,true,ct);
            if(scope.Kind==ScopeKind.PrivateUser&&await OneAsync(c,tx,
                "SELECT id FROM marb_identity.users WHERE id=@u AND household_id=@h AND NOT disabled",
                row=>new Existing(row.GetGuid(0)),ct,("u",scope.ScopeId),("h",scope.HouseholdId)) is null)
                throw IdentityRules.Forbidden();
            var protectedValue=Cipher().Protect(scope,provider,accountReference,secret);
            try
            {
                var changed=await ExecAsync(c,tx,"""
                    INSERT INTO marb_authorization.provider_bindings(household_id,scope_kind,scope_id,provider,account_reference,protected_credential,updated_at,revoked_at)
                    VALUES(@h,@kind,@scope,@provider,@ref,@secret,@now,NULL)
                    ON CONFLICT(household_id,scope_kind,scope_id,provider) DO UPDATE SET
                    protected_credential=EXCLUDED.protected_credential,updated_at=EXCLUDED.updated_at,revoked_at=NULL
                    WHERE marb_authorization.provider_bindings.account_reference=EXCLUDED.account_reference
                    """,ct,("h",scope.HouseholdId),("kind",scope.Kind.ToString()),("scope",scope.ScopeId),("provider",provider),
                    ("ref",accountReference),("secret",protectedValue),("now",clock.GetUtcNow()));
                // An account reference is a permanent identity, not a mutable label. Rebinding
                // would reinterpret old provider paths/catalog references under another account.
                if(changed!=1)throw IdentityRules.Conflict();
            }
            catch(Npgsql.PostgresException e) when(e.SqlState=="23505"){throw IdentityRules.Conflict();}
            await AuditAsync(c,tx,clock.GetUtcNow(),scope.HouseholdId,admin.UserId,scope.ScopeId,"provider.binding.set",ct);
            return true;
        },ct);
    }
    public Task<ProviderCredential> ResolveAsync(Principal p,OwnerScope scope,string provider,string operation,Guid? resourceId,CancellationToken ct)
    {
        if(!ValidScope(scope)||!ValidProvider(provider))throw Unavailable();
        if(!MatchesOperation(provider,operation))throw IdentityRules.Forbidden();
        return db.WriteAsync(async(c,tx)=>
        {
            if(!await authorizer.AuthorizeWithinAsync(c,tx,p,scope,operation,resourceId,ct))throw IdentityRules.Forbidden();
            // A grantee can use only the provider associated with the authorized catalog asset.
            if(scope.Kind==ScopeKind.PrivateUser&&scope.ScopeId!=p.UserId)
            {
                if(resourceId is not Guid resource||await OneAsync(c,tx,"""
                    SELECT id FROM marb_core.assets WHERE id=@id AND household_id=@h AND scope_kind='PrivateUser'
                    AND scope_id=@scope AND provider=@provider
                    """,row=>new Existing(row.GetGuid(0)),ct,("id",resource),("h",scope.HouseholdId),
                    ("scope",scope.ScopeId),("provider",provider)) is null)throw IdentityRules.Forbidden();
            }
            var row=await OneAsync(c,tx,"""
                SELECT account_reference,protected_credential FROM marb_authorization.provider_bindings
                WHERE household_id=@h AND scope_kind=@kind AND scope_id=@scope AND provider=@provider AND revoked_at IS NULL
                """,r=>new Binding(r.GetString(0),r.GetString(1)),ct,("h",scope.HouseholdId),("kind",scope.Kind.ToString()),
                ("scope",scope.ScopeId),("provider",provider));
            if(row is null)throw Unavailable();
            try{return new ProviderCredential(provider,row.Reference,Cipher().Unprotect(scope,provider,row.Reference,row.Ciphertext));}
            catch(CryptographicException){throw Unavailable();}
        },ct);
    }
    public Task RevokeAsync(Principal admin,OwnerScope scope,string provider,CancellationToken ct)
    {
        if(!ValidScope(scope)||scope.HouseholdId!=admin.HouseholdId||!ValidProvider(provider))throw IdentityRules.Bad();
        return db.WriteAsync(async(c,tx)=>
        {
            await identity.RequireCurrentAsync(c,tx,admin,true,ct);
            var n=await ExecAsync(c,tx,"""
                UPDATE marb_authorization.provider_bindings SET revoked_at=@now,updated_at=@now,protected_credential=NULL
                WHERE household_id=@h AND scope_kind=@kind AND scope_id=@scope AND provider=@provider AND revoked_at IS NULL
                """,ct,("h",scope.HouseholdId),("kind",scope.Kind.ToString()),("scope",scope.ScopeId),("provider",provider),("now",clock.GetUtcNow()));
            if(n>0)await AuditAsync(c,tx,clock.GetUtcNow(),scope.HouseholdId,admin.UserId,scope.ScopeId,"provider.binding.revoke",ct);
            return true;
        },ct);
    }
}

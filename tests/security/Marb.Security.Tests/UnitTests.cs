using System.Text;
using System.Security.Cryptography;
using Marb.Contracts;
using Marb.Modules.Identity;
using Marb.Modules.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.DataProtection;
using Npgsql;
using Xunit;

namespace Marb.Security.Tests;

public sealed class UnitTests
{
    [Fact]
    public void CredentialFormatsAndPasswordPolicy()
    {
        var token=IdentityRules.NewToken();
        Assert.Equal(64,token.Length);
        Assert.Equal(32,IdentityRules.Digest(token).Length);
        Assert.NotEqual(token,IdentityRules.NewToken());
        Assert.Equal(SHA256.HashData(Convert.FromHexString(token)),IdentityRules.Digest(token));
        Assert.Null(IdentityRules.TryDigest(token+"a"));
        Assert.Null(IdentityRules.TryDigest(new string('g',64)));
        Assert.Null(IdentityRules.TryDigest(null));
        Assert.Equal("example.user",IdentityRules.Username("Example.User"));
        Assert.Throws<MarbException>(()=>IdentityRules.Username("a/b"));
        Assert.Throws<MarbException>(()=>IdentityRules.NewPassword("too-short"));
        Assert.Throws<MarbException>(()=>IdentityRules.NewPassword(new string('a',1025)));
        IdentityRules.NewPassword("A fixture passphrase");
        Assert.Throws<MarbException>(()=>IdentityRules.Role("superuser"));
    }

    [Fact]
    public void SecretRecordsAndErrorsRedactCredentials()
    {
        var secret=IdentityRules.NewToken();
        var p=new SessionTokens(Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),secret,secret,
            DateTimeOffset.UtcNow,DateTimeOffset.UtcNow);
        Assert.DoesNotContain(secret,p.ToString());
        Assert.DoesNotContain(secret,new OneTimeCode(Guid.NewGuid(),secret,DateTimeOffset.UtcNow).ToString());
        Assert.DoesNotContain(secret,new ProviderCredential("fixture","opaque",secret).ToString());
        Assert.DoesNotContain(secret,new IdentityModule.LoginRequest("fixture",secret,"test").ToString());
        Assert.DoesNotContain(secret,new IdentityModule.RefreshRequest(secret).ToString());
        Assert.DoesNotContain(secret,new IdentityModule.RecoveryRequest("fixture",secret,secret).ToString());
        Assert.DoesNotContain(secret,IdentityRules.Invalid().ToString());
    }

    [Fact]
    public async Task BearerRejectsAnonymousCookieQueryAndPlainHttpWithoutDatabase()
    {
        await using var db=NpgsqlDataSource.Create("Host=127.0.0.1;Port=1;Database=synthetic_unreachable;Username=fixture;Timeout=1");
        var service=new IdentityService(new IdentityDb(db),TimeProvider.System);
        var ctx=new DefaultHttpContext();
        ctx.Request.Scheme="https";
        var accessor=new HttpContextAccessor{HttpContext=ctx};
        try
        {
            var bearer=new BearerPrincipal(accessor,service);
            var ct=TestContext.Current.CancellationToken;
            Assert.Null(await bearer.GetAsync(ct));
            ctx.Request.Headers.Cookie="marb=synthetic";
            ctx.Request.QueryString=new QueryString("?access_token="+IdentityRules.NewToken());
            Assert.Null(await bearer.GetAsync(ct));
            ctx.Request.Headers.Authorization="Bearer bad";
            Assert.Null(await bearer.GetAsync(ct));
            ctx.Request.Headers.Authorization="Bearer "+IdentityRules.NewToken();
            ctx.Request.Scheme="http";
            Assert.Null(await bearer.GetAsync(ct));
        }
        finally{accessor.HttpContext=null;}
    }

    [Fact]
    public async Task CredentialBodyRejectsCsrfUnknownPropertiesAndOversizedChunkedInput()
    {
        var ct=TestContext.Current.CancellationToken;
        var request=Context("application/json","{\"username\":\"test\",\"password\":\"fixture-secret\",\"deviceName\":\"device\"}");
        var parsed=await IdentityModule.ReadBodyAsync<IdentityModule.LoginRequest>(request,ct);
        Assert.Equal("test",parsed.Username);
        Assert.Equal("no-store",request.Response.Headers.CacheControl.ToString());
        request=Context("application/json","{}");request.Request.Headers["Sec-Fetch-Site"]="cross-site";
        Assert.Equal(403,(await Assert.ThrowsAsync<MarbException>(()=>IdentityModule.ReadBodyAsync<IdentityModule.LoginRequest>(request,ct))).Status);
        request=Context("application/x-www-form-urlencoded","username=test&password=fixture-secret");
        Assert.Equal(415,(await Assert.ThrowsAsync<MarbException>(()=>IdentityModule.ReadBodyAsync<IdentityModule.LoginRequest>(request,ct))).Status);
        request=Context("application/json","{\"role\":\"admin\",\"extra\":true}");
        Assert.Equal(400,(await Assert.ThrowsAsync<MarbException>(()=>IdentityModule.ReadBodyAsync<IdentityModule.CreateInviteRequest>(request,ct))).Status);
        request=Context("application/json",new string('a',16385));request.Request.ContentLength=null;
        Assert.Equal(413,(await Assert.ThrowsAsync<MarbException>(()=>IdentityModule.ReadBodyAsync<IdentityModule.LoginRequest>(request,ct))).Status);
    }

    private static DefaultHttpContext Context(string type,string body)
    {
        var ctx=new DefaultHttpContext();ctx.Request.Scheme="https";ctx.Request.Method="POST";
        ctx.Request.ContentType=type;ctx.Request.Body=new MemoryStream(Encoding.UTF8.GetBytes(body));
        return ctx;
    }

    [Fact]
    public void ProviderCipherPurposeIsBoundToScopeAccountAndProvider()
    {
        // Ephemeral provider only in this synthetic unit test. Production requires protected persistent keys.
        var cipher=new DataProtectionCredentialCipher(new EphemeralDataProtectionProvider());
        var scope=new OwnerScope(Guid.NewGuid(),ScopeKind.PrivateUser,Guid.NewGuid());
        var secret=IdentityRules.NewToken();
        var ciphertext=cipher.Protect(scope,"nextcloud","synthetic-account",secret);
        Assert.DoesNotContain(secret,ciphertext);
        Assert.Equal(secret,cipher.Unprotect(scope,"nextcloud","synthetic-account",ciphertext));
        Assert.ThrowsAny<CryptographicException>(()=>cipher.Unprotect(scope with{ScopeId=Guid.NewGuid()},"nextcloud","synthetic-account",ciphertext));
        Assert.ThrowsAny<CryptographicException>(()=>cipher.Unprotect(scope,"immich","synthetic-account",ciphertext));
        Assert.ThrowsAny<CryptographicException>(()=>cipher.Unprotect(scope,"nextcloud","other",ciphertext));
        Assert.True(Operations.IsGrantable("files.read"));
        Assert.False(Operations.IsGrantable("files.delete"));
        Assert.False(Operations.IsRead("files.*"));
    }
}

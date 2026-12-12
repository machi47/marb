using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Marb.Contracts;

namespace Marb.Modules.Identity;

public sealed record UserInfo(Guid UserId, Guid HouseholdId, string Username, string DisplayName, string Role, bool Disabled);
public sealed record DeviceInfo(Guid DeviceId, Guid UserId, string DisplayName, DateTimeOffset CreatedAt, DateTimeOffset? RevokedAt);
public sealed record AuditInfo(long Id, DateTimeOffset OccurredAt, Guid? ActorId, Guid? TargetId, string Action);
public sealed record SessionTokens(Guid UserId, Guid HouseholdId, Guid DeviceId, Guid SessionId,
    string AccessToken, string RefreshToken, DateTimeOffset AccessExpiresAt, DateTimeOffset RefreshExpiresAt)
{
    public override string ToString() => $"SessionTokens {{ SessionId = {SessionId}, credentials = [REDACTED] }}";
}
public sealed record RecoveryEnrollment(UserInfo User, string RecoveryCode)
{
    public override string ToString() => "RecoveryEnrollment { credentials = [REDACTED] }";
}
public sealed record OneTimeCode(Guid InviteId,string Code, DateTimeOffset ExpiresAt)
{
    public override string ToString() => "OneTimeCode { credentials = [REDACTED] }";
}

public sealed record InviteInfo(Guid InviteId,string Role,DateTimeOffset ExpiresAt,DateTimeOffset? ConsumedAt);
public static partial class IdentityRules
{
    public const string Admin = "admin";
    public const string Member = "member";
    public static MarbException Invalid() => new(401,"invalid_credentials","Credentials are invalid or expired.");
    public static MarbException Forbidden() => new(403,"forbidden","Access is not permitted.");
    public static MarbException Conflict() => new(409,"identity_conflict","The requested identity change conflicts with current state.");
    public static MarbException Bad() => new(400,"invalid_identity_input","Invalid identity input.");
    public static MarbException Limited() => new(429,"rate_limited","Too many attempts; retry later.");

    [GeneratedRegex("^[a-z0-9][a-z0-9._-]{2,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex UserPattern();
    public static string Username(string? value)
    {
        if(value is null || value.Length>64) throw Bad();
        var name=value.Trim().ToLowerInvariant();
        if(!UserPattern().IsMatch(name)) throw Bad();
        return name;
    }
    public static string Label(string? value)
    {
        if(string.IsNullOrWhiteSpace(value)||value.Length>100||value.Any(char.IsControl)) throw Bad();
        return value.Trim();
    }
    public static string Role(string? role) => role is Admin or Member ? role : throw Bad();
    public static bool AcceptablePassword(string? password) =>
        password is not null && password.Length is >0 and <=1024 && Encoding.UTF8.GetByteCount(password)<=1024;
    public static void NewPassword(string? password)
    {
        if(!AcceptablePassword(password))throw Bad();
        var length=0;
        foreach(var rune in password!.EnumerateRunes())length++;
        if(length<15)throw Bad();
    }
    public static string NewToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
    public static byte[]? TryDigest(string? token)
    {
        if(token is null || token.Length!=64 || token.Any(c=>!(c is >= '0' and <= '9' or >= 'a' and <= 'f'))) return null;
        return SHA256.HashData(Convert.FromHexString(token));
    }
    public static byte[] Digest(string? token) => TryDigest(token) ?? throw Invalid();
    public static int Bucket(string input,int offset)
    {
        var hash=SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return offset+((hash[0]*256+hash[1])%4096);
    }
}

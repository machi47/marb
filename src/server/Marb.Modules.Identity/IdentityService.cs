using Marb.Contracts;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using Npgsql;
using System.Net;
using System.Security.Cryptography;
using static Marb.Modules.Identity.IdentityDb;
using static Marb.Modules.Identity.IdentityRules;

namespace Marb.Modules.Identity;

/// All credential mutations and administrative decisions are transactional. This service
/// is server-internal; BootstrapAsync is deliberately NOT mapped onto HTTP.
public sealed class IdentityService
{
    private readonly IdentityDb db;
    private readonly TimeProvider clock;
    private readonly PasswordHasher<string> hasher = new(Options.Create(new PasswordHasherOptions { IterationCount=210_000 }));
    private readonly SemaphoreSlim passwordSlots = new(4,4);
    private readonly string dummyHash;
    public IdentityService(IdentityDb db,TimeProvider clock)
    {
        this.db=db;this.clock=clock;
        dummyHash=hasher.HashPassword("dummy",NewToken());
    }

    private sealed record Account(UserInfo User,string Hash,byte[] Recovery);
    private sealed record Live(Principal Principal,string Role,DateTimeOffset AbsoluteExpiry);
    private sealed record Refresh(Guid SessionId,Guid Household,Guid User,Guid Device,DateTimeOffset Expiry,bool Replayed,bool Active);
    private const string AccountColumns="id,household_id,username,display_name,role,disabled,password_hash,recovery_hash";
    private const string LiveJoin="""
        FROM marb_identity.sessions s
        JOIN marb_identity.devices d ON d.id=s.device_id AND d.user_id=s.user_id AND d.household_id=s.household_id
        JOIN marb_identity.users u ON u.id=s.user_id AND u.household_id=s.household_id
        """;
    private const string LiveWhere="s.revoked_at IS NULL AND d.revoked_at IS NULL AND NOT u.disabled AND s.absolute_expires_at>@now";
    private DateTimeOffset Now => clock.GetUtcNow();
    private static UserInfo ReadUser(NpgsqlDataReader r) => new(r.GetGuid(0),r.GetGuid(1),r.GetString(2),r.GetString(3),r.GetString(4),r.GetBoolean(5));
    private static Account ReadAccount(NpgsqlDataReader r) => new(ReadUser(r),r.GetString(6),r.GetFieldValue<byte[]>(7));
    private static Live ReadLive(NpgsqlDataReader r) =>
        new(new(r.GetGuid(0),r.GetGuid(1),r.GetGuid(2),new[]{ "role:"+r.GetString(4) },r.GetGuid(3)),r.GetString(4),Time(r,5));

    private async Task<string> HashAsync(string username,string password,CancellationToken ct)
    {
        await passwordSlots.WaitAsync(ct);
        try { ct.ThrowIfCancellationRequested();return hasher.HashPassword(username,password); }
        finally { passwordSlots.Release(); }
    }
    private async Task<PasswordVerificationResult> VerifyAsync(string username,string password,string hash,CancellationToken ct)
    {
        await passwordSlots.WaitAsync(ct);
        try
        {
            ct.ThrowIfCancellationRequested();
            return hasher.VerifyHashedPassword(username,hash,password);
        }
        finally { passwordSlots.Release(); }
    }

    // Fixed bounded database buckets; all anonymous credential operations share the global limit.
    // Direct transport address only; never trust user-supplied forwarding headers.
    public async Task LimitAsync(string purpose,string? subject,IPAddress? address,CancellationToken ct)
    {
        var now=Now.ToUnixTimeSeconds()/60;
        var keys=new List<(int Key,int Max)>{(0,100),(Bucket(address?.ToString()??"unknown",4097),25)};
        if(subject is not null)keys.Add((Bucket(purpose+":"+subject,1),8));
        var allowed=await db.WriteAsync(async(c,tx)=>
        {
            var ok=true;
            foreach(var (key,max) in keys)
            {
                await using var cmd=Command(c,tx,"""
                    INSERT INTO marb_identity.rate_buckets(bucket,minute,attempts) VALUES(@key,@minute,1)
                    ON CONFLICT(bucket) DO UPDATE SET minute=EXCLUDED.minute,
                    attempts=CASE WHEN marb_identity.rate_buckets.minute=EXCLUDED.minute
                    THEN LEAST(marb_identity.rate_buckets.attempts+1,1001) ELSE 1 END
                    RETURNING attempts
                    """,("key",key),("minute",now));
                var attempts=(int)(await cmd.ExecuteScalarAsync(ct))!;
                ok &= attempts<=max;
            }
            return ok;
        },ct);
        if(!allowed) throw Limited();
    }

    private async Task<Account?> FindAsync(string username,CancellationToken ct)
    {
        await using var c=await db.OpenAsync(ct);
        return await OneAsync(c,null,$"SELECT {AccountColumns} FROM marb_identity.users WHERE username=@name",
            ReadAccount,ct,("name",username));
    }

    // Trusted in-process callers only. Local operator uses the server-fenced overload.
    public Task<RecoveryEnrollment> BootstrapAsync(string householdName,string username,string displayName,string password,CancellationToken ct)=>
        BootstrapCoreAsync(null,householdName,username,displayName,password,ct);
    public Task<RecoveryEnrollment> BootstrapOnServerAsync(Guid expectedServerId,string householdName,string username,string displayName,string password,CancellationToken ct)
    {
        if(expectedServerId==Guid.Empty)throw Bad();
        return BootstrapCoreAsync(expectedServerId,householdName,username,displayName,password,ct);
    }
    private async Task<RecoveryEnrollment> BootstrapCoreAsync(Guid? expectedServerId,string householdName,string username,string displayName,string password,CancellationToken ct)
    {
        householdName=Label(householdName); username=Username(username); displayName=Label(displayName);NewPassword(password);
        var hash=await HashAsync(username,password,ct);var code=NewToken();var h=Guid.NewGuid();var u=Guid.NewGuid();
        return await db.WriteAsync(async(c,tx)=>
        {
            if(expectedServerId is Guid serverId)
                await SecurityDatabasePrivileges.RequireServerAsync(c,tx,serverId,ct);
            var inserted=await ExecAsync(c,tx,"INSERT INTO marb_identity.household(id,display_name) VALUES(@h,@name) ON CONFLICT(singleton) DO NOTHING",ct,("h",h),("name",householdName));
            if(inserted!=1) throw Conflict();
            await InsertUserAsync(c,tx,h,u,username,displayName,Admin,hash,Digest(code),ct);
            await AuditAsync(c,tx,Now,h,Guid.Empty,u,"household.bootstrap",ct);
            return new RecoveryEnrollment(new(u,h,username,displayName,Admin,false),code);
        },ct);
    }
    private static async Task InsertUserAsync(NpgsqlConnection c,NpgsqlTransaction tx,Guid h,Guid u,
        string name,string label,string role,string hash,byte[] recovery,CancellationToken ct)
    {
        var n=await ExecAsync(c,tx,"""
            INSERT INTO marb_identity.users(id,household_id,username,display_name,role,password_hash,recovery_hash)
            VALUES(@u,@h,@name,@label,@role,@hash,@recovery) ON CONFLICT(username) DO NOTHING
            """,ct,("u",u),("h",h),("name",name),("label",label),("role",role),("hash",hash),("recovery",recovery));
        if(n!=1) throw Conflict();
    }

    public async Task<SessionTokens> LoginAsync(string? username,string? password,string deviceName,IPAddress? ip,CancellationToken ct)
    {
        var name=Username(username);
        await LimitAsync("login",name,ip,ct);
        deviceName=Label(deviceName);
        if(!AcceptablePassword(password)) throw Invalid();
        var account=await FindAsync(name,ct);
        var result=await VerifyAsync(name,password!,account?.Hash??dummyHash,ct);
        if(account is null||account.User.Disabled||result==PasswordVerificationResult.Failed) throw Invalid();
        var upgraded=result==PasswordVerificationResult.SuccessRehashNeeded ? await HashAsync(name,password!,ct) : account.Hash;
        return await db.WriteAsync(async(c,tx)=>
        {
            var current=await OneAsync(c,tx,$"SELECT {AccountColumns} FROM marb_identity.users WHERE id=@u",ReadAccount,ct,("u",account.User.UserId));
            if(current is null||current.User.Disabled||current.Hash!=account.Hash) throw Invalid();
            if(upgraded!=account.Hash)
                await ExecAsync(c,tx,"UPDATE marb_identity.users SET password_hash=@hash WHERE id=@u",ct,("hash",upgraded),("u",current.User.UserId));
            var session=await NewDeviceAsync(c,tx,current.User.HouseholdId,current.User.UserId,deviceName,ct);
            await AuditAsync(c,tx,Now,current.User.HouseholdId,current.User.UserId,session.DeviceId,"session.login",ct);
            return session;
        },ct);
    }

    private async Task<SessionTokens> NewDeviceAsync(NpgsqlConnection c,NpgsqlTransaction tx,Guid household,Guid user,string name,CancellationToken ct)
    {
        var now=Now;var d=Guid.NewGuid();var s=Guid.NewGuid();var access=NewToken();var refresh=NewToken();
        var expires=now.AddMinutes(15);var absolute=now.AddDays(30);
        await ExecAsync(c,tx,"INSERT INTO marb_identity.devices(id,household_id,user_id,display_name,created_at) VALUES(@d,@h,@u,@name,@now)",
            ct,("d",d),("h",household),("u",user),("name",name),("now",now));
        await ExecAsync(c,tx,"""
            INSERT INTO marb_identity.sessions(id,household_id,user_id,device_id,access_hash,refresh_hash,access_expires_at,absolute_expires_at)
            VALUES(@s,@h,@u,@d,@a,@r,@expires,@absolute)
            """,ct,("s",s),("h",household),("u",user),("d",d),("a",Digest(access)),("r",Digest(refresh)),("expires",expires),("absolute",absolute));
        return new(user,household,d,s,access,refresh,expires,absolute);
    }

    public async ValueTask<Principal?> AuthenticateAsync(string? accessToken,CancellationToken ct)
    {
        var digest=TryDigest(accessToken);if(digest is null)return null;
        await using var c=await db.OpenAsync(ct);
        var value=await OneAsync(c,null,"SELECT s.user_id,s.household_id,s.device_id,s.id,u.role,s.absolute_expires_at "+
            LiveJoin+" WHERE "+LiveWhere+" AND s.access_expires_at>@now AND s.access_hash=@hash",ReadLive,ct,("now",Now),("hash",digest));
        return value?.Principal;
    }

    // Revalidate DB identity/role; never grant based on a caller-provided Permissions collection.
    public async Task<string?> CurrentRoleAsync(Principal principal,CancellationToken ct)
    {
        if(!principal.IsValid)return null;
        await using var c=await db.OpenAsync(ct);
        return (await FindLiveAsync(c,null,principal,ct))?.Role;
    }
    private Task<Live?> FindLiveAsync(NpgsqlConnection c,NpgsqlTransaction? tx,Principal p,CancellationToken ct,bool requireFreshAccess=true) =>
        OneAsync(c,tx,"SELECT s.user_id,s.household_id,s.device_id,s.id,u.role,s.absolute_expires_at "+
            LiveJoin+" WHERE "+LiveWhere+(requireFreshAccess?" AND s.access_expires_at>@now":"")+" AND s.id=@s AND s.user_id=@u AND s.household_id=@h AND s.device_id=@d",
            ReadLive,ct,("now",Now),("s",p.SessionId),("u",p.UserId),("h",p.HouseholdId),("d",p.DeviceId));
    public async Task<string> RequireCurrentAsync(NpgsqlConnection c,NpgsqlTransaction? tx,Principal p,bool admin,CancellationToken ct,bool requireFreshAccess=true)
    {
        if(!p.IsValid)throw Invalid();
        var live=await FindLiveAsync(c,tx,p,ct,requireFreshAccess);
        if(live is null)throw Invalid();
        if(admin&&live.Role!=Admin)throw Forbidden();
        return live.Role;
    }

    public async Task<SessionTokens> RotateAsync(string? refreshToken,IPAddress? ip,CancellationToken ct)
    {
        await LimitAsync("refresh",null,ip,ct);
        var digest=Digest(refreshToken);
        var response=await db.WriteAsync<SessionTokens?>(async(c,tx)=>
        {
            var now=Now;
            var row=await OneAsync(c,tx,"""
                SELECT s.id,s.household_id,s.user_id,s.device_id,s.absolute_expires_at,
                s.refresh_hash<>@hash, s.revoked_at IS NULL AND d.revoked_at IS NULL AND NOT u.disabled
                """+" "+LiveJoin+" "+"""
                 WHERE s.refresh_hash=@hash OR EXISTS(SELECT 1 FROM marb_identity.used_refresh old
                 WHERE old.token_hash=@hash AND old.session_id=s.id)
                """,r=>new Refresh(r.GetGuid(0),r.GetGuid(1),r.GetGuid(2),r.GetGuid(3),Time(r,4),r.GetBoolean(5),r.GetBoolean(6)),
                ct,("hash",digest));
            if(row is null||!row.Active||row.Expiry<=now)return null;
            if(row.Replayed)
            {
                await ExecAsync(c,tx,"UPDATE marb_identity.sessions SET revoked_at=@now WHERE id=@s AND revoked_at IS NULL",ct,("now",now),("s",row.SessionId));
                await AuditAsync(c,tx,now,row.Household,row.User,row.SessionId,"session.refresh_replay",ct);
                return null; // commit replay revocation before returning generic 401
            }
            var a=NewToken();var r=NewToken();var expires=now.AddMinutes(15);if(expires>row.Expiry)expires=row.Expiry;
            await ExecAsync(c,tx,"INSERT INTO marb_identity.used_refresh(token_hash,session_id) VALUES(@hash,@s)",ct,("hash",digest),("s",row.SessionId));
            await ExecAsync(c,tx,"UPDATE marb_identity.sessions SET access_hash=@a,refresh_hash=@r,access_expires_at=@expires WHERE id=@s",
                ct,("a",Digest(a)),("r",Digest(r)),("expires",expires),("s",row.SessionId));
            return new(row.User,row.Household,row.Device,row.SessionId,a,r,expires,row.Expiry);
        },ct);
        return response??throw Invalid();
    }

    public Task LogoutAsync(Principal p,CancellationToken ct)=>db.WriteAsync(async(c,tx)=>
    {
        await RequireCurrentAsync(c,tx,p,false,ct);
        await ExecAsync(c,tx,"UPDATE marb_identity.sessions SET revoked_at=@now WHERE id=@s",ct,("now",Now),("s",p.SessionId));
        await AuditAsync(c,tx,Now,p.HouseholdId,p.UserId,p.SessionId,"session.logout",ct);
        return true;
    },ct);

    public Task<OneTimeCode> CreateInviteAsync(Principal p,string role,Guid requestId,CancellationToken ct)
    {
        role=Role(role);if(requestId==Guid.Empty)throw Bad();
        return db.WriteAsync(async(c,tx)=>
        {
            await RequireCurrentAsync(c,tx,p,true,ct);
            var now=Now;var code=NewToken();var expiry=now.AddHours(24);
            var inserted=await ExecAsync(c,tx,"""
                INSERT INTO marb_identity.invites(id,token_hash,household_id,issuer_id,role,expires_at)
                VALUES(@id,@hash,@h,@u,@role,@expiry) ON CONFLICT(id) DO NOTHING
                """,ct,("id",requestId),("hash",Digest(code)),("h",p.HouseholdId),("u",p.UserId),("role",role),("expiry",expiry));
            if(inserted!=1)throw Conflict(); // never persist/replay plaintext invite code
            await AuditAsync(c,tx,now,p.HouseholdId,p.UserId,requestId,"invite.create."+role,ct);
            return new OneTimeCode(requestId,code,expiry);
        },ct);
    }
    public async Task<IReadOnlyList<InviteInfo>> ListInvitesAsync(Principal p,CancellationToken ct)
    {
        await using var c=await db.OpenAsync(ct);
        await RequireCurrentAsync(c,null,p,true,ct);
        return await ManyAsync(c,null,"SELECT id,role,expires_at,consumed_at FROM marb_identity.invites WHERE household_id=@h ORDER BY expires_at DESC LIMIT 100",
            row=>new InviteInfo(row.GetGuid(0),row.GetString(1),Time(row,2),row.IsDBNull(3)?null:Time(row,3)),ct,("h",p.HouseholdId));
    }
    public Task RevokeInviteAsync(Principal p,Guid id,CancellationToken ct)=>db.WriteAsync(async(c,tx)=>
    {
        await RequireCurrentAsync(c,tx,p,true,ct);
        var existing=await OneAsync(c,tx,"SELECT id FROM marb_identity.invites WHERE id=@id AND household_id=@h",
            row=>new UserId(row.GetGuid(0)),ct,("id",id),("h",p.HouseholdId));
        if(existing is null)throw Forbidden();
        var n=await ExecAsync(c,tx,"UPDATE marb_identity.invites SET consumed_at=@now WHERE id=@id AND consumed_at IS NULL",
            ct,("id",id),("now",Now));
        if(n>0)await AuditAsync(c,tx,Now,p.HouseholdId,p.UserId,id,"invite.revoke",ct);
        return true;
    },ct);
    private sealed record Invite(Guid Household,Guid Issuer,string Role);
    public async Task<RecoveryEnrollment> RedeemInviteAsync(string? code,string username,string displayName,string password,IPAddress? ip,CancellationToken ct)
    {
        await LimitAsync("invite",null,ip,ct);
        var digest=Digest(code);username=Username(username);displayName=Label(displayName);NewPassword(password);
        var hash=await HashAsync(username,password,ct);var recovery=NewToken();var u=Guid.NewGuid();
        return await db.WriteAsync(async(c,tx)=>
        {
            var now=Now;
            var invite=await OneAsync(c,tx,"""
                SELECT i.household_id,i.issuer_id,i.role FROM marb_identity.invites i
                JOIN marb_identity.users u ON u.id=i.issuer_id AND u.household_id=i.household_id
                WHERE i.token_hash=@hash AND i.expires_at>@now AND i.consumed_at IS NULL AND NOT u.disabled AND u.role='admin'
                """,r=>new Invite(r.GetGuid(0),r.GetGuid(1),r.GetString(2)),ct,("hash",digest),("now",now));
            if(invite is null)throw Invalid();
            await InsertUserAsync(c,tx,invite.Household,u,username,displayName,invite.Role,hash,Digest(recovery),ct);
            await ExecAsync(c,tx,"UPDATE marb_identity.invites SET consumed_at=@now WHERE token_hash=@hash",ct,("now",now),("hash",digest));
            await AuditAsync(c,tx,now,invite.Household,u,invite.Issuer,"invite.redeem",ct);
            return new RecoveryEnrollment(new(u,invite.Household,username,displayName,invite.Role,false),recovery);
        },ct);
    }

    // Called only by lane 09's approved, one-time pairing state machine. The durable
    // unique pairing ID prevents duplicate enrollment even if transport state is lost.
    // The client never supplies a Principal to any public identity endpoint.
    public Task<SessionTokens> EnrollApprovedDeviceAsync(Principal inviter,Guid pairingId,string deviceName,CancellationToken ct)
    {
        if(pairingId==Guid.Empty)throw Bad();
        deviceName=Label(deviceName);
        return db.WriteAsync(async(c,tx)=>
        {
            await RequireCurrentAsync(c,tx,inviter,false,ct);
            var existing=await OneAsync(c,tx,"SELECT pairing_id FROM marb_identity.approved_enrollments WHERE pairing_id=@id",
                row=>new UserId(row.GetGuid(0)),ct,("id",pairingId));
            if(existing is not null)throw Conflict();
            var tokens=await NewDeviceAsync(c,tx,inviter.HouseholdId,inviter.UserId,deviceName,ct);
            await ExecAsync(c,tx,"""
                INSERT INTO marb_identity.approved_enrollments(pairing_id,issuer_session_id,enrolled_device_id,consumed_at)
                VALUES(@id,@session,@device,@now)
                """,ct,("id",pairingId),("session",inviter.SessionId),("device",tokens.DeviceId),("now",Now));
            await AuditAsync(c,tx,Now,inviter.HouseholdId,inviter.UserId,tokens.DeviceId,"pairing.enroll",ct);
            return tokens;
        },ct);
    }

    public async Task<RecoveryEnrollment> RecoverAsync(string username,string? recoveryCode,string newPassword,IPAddress? ip,CancellationToken ct)
    {
        username=Username(username);await LimitAsync("recovery",username,ip,ct);
        var digest=Digest(recoveryCode);NewPassword(newPassword);
        var hash=await HashAsync(username,newPassword,ct);var next=NewToken();
        return await db.WriteAsync(async(c,tx)=>
        {
            var account=await OneAsync(c,tx,$"SELECT {AccountColumns} FROM marb_identity.users WHERE username=@name",ReadAccount,ct,("name",username));
            if(account is null||account.User.Disabled||!CryptographicOperations.FixedTimeEquals(account.Recovery,digest))throw Invalid();
            await ReplacePasswordAsync(c,tx,account.User,hash,Digest(next),ct);
            await AuditAsync(c,tx,Now,account.User.HouseholdId,account.User.UserId,account.User.UserId,"password.recover",ct);
            return new RecoveryEnrollment(account.User,next);
        },ct);
    }

    public async Task<RecoveryEnrollment> ChangePasswordAsync(Principal p,string? oldPassword,string newPassword,IPAddress? ip,CancellationToken ct)
    {
        await LimitAsync("password",p.UserId.ToString(),ip,ct);
        if(!AcceptablePassword(oldPassword))throw Invalid();NewPassword(newPassword);
        Account? account;
        await using(var c=await db.OpenAsync(ct))
            account=await OneAsync(c,null,$"SELECT {AccountColumns} FROM marb_identity.users WHERE id=@u AND household_id=@h",ReadAccount,ct,("u",p.UserId),("h",p.HouseholdId));
        if(account is null||account.User.Disabled||await VerifyAsync(account.User.Username,oldPassword!,account.Hash,ct)==PasswordVerificationResult.Failed)throw Invalid();
        var hash=await HashAsync(account.User.Username,newPassword,ct);var next=NewToken();
        return await db.WriteAsync(async(c,tx)=>
        {
            await RequireCurrentAsync(c,tx,p,false,ct);
            var current=await OneAsync(c,tx,$"SELECT {AccountColumns} FROM marb_identity.users WHERE id=@u",ReadAccount,ct,("u",p.UserId));
            if(current is null||current.Hash!=account.Hash)throw Invalid();
            await ReplacePasswordAsync(c,tx,current.User,hash,Digest(next),ct);
            await AuditAsync(c,tx,Now,p.HouseholdId,p.UserId,p.UserId,"password.change",ct);
            return new RecoveryEnrollment(current.User,next);
        },ct);
    }
    private async Task ReplacePasswordAsync(NpgsqlConnection c,NpgsqlTransaction tx,UserInfo user,string hash,byte[] recovery,CancellationToken ct)
    {
        await ExecAsync(c,tx,"UPDATE marb_identity.users SET password_hash=@hash,recovery_hash=@recovery WHERE id=@u",
            ct,("hash",hash),("recovery",recovery),("u",user.UserId));
        await ExecAsync(c,tx,"UPDATE marb_identity.sessions SET revoked_at=@now WHERE user_id=@u AND revoked_at IS NULL",ct,("now",Now),("u",user.UserId));
        await ExecAsync(c,tx,"UPDATE marb_identity.invites SET consumed_at=@now WHERE issuer_id=@u AND consumed_at IS NULL",ct,("now",Now),("u",user.UserId));
    }

    public async Task<IReadOnlyList<UserInfo>> ListUsersAsync(Principal p,CancellationToken ct)
    {
        await using var c=await db.OpenAsync(ct);
        await RequireCurrentAsync(c,null,p,true,ct);
        return await ManyAsync(c,null,"SELECT id,household_id,username,display_name,role,disabled FROM marb_identity.users WHERE household_id=@h ORDER BY username LIMIT 1000",
            ReadUser,ct,("h",p.HouseholdId));
    }
    public async Task<UserInfo> GetUserAsync(Principal p,CancellationToken ct)
    {
        await using var c=await db.OpenAsync(ct);
        await RequireCurrentAsync(c,null,p,false,ct);
        return await OneAsync(c,null,"SELECT id,household_id,username,display_name,role,disabled FROM marb_identity.users WHERE id=@u AND household_id=@h",
            ReadUser,ct,("u",p.UserId),("h",p.HouseholdId))??throw Invalid();
    }
    public Task<UserInfo> SetUserStateAsync(Principal p,Guid target,string role,bool disabled,CancellationToken ct)
    {
        role=Role(role);
        return db.WriteAsync(async(c,tx)=>
        {
            await RequireCurrentAsync(c,tx,p,true,ct);
            var user=await OneAsync(c,tx,"SELECT id,household_id,username,display_name,role,disabled FROM marb_identity.users WHERE id=@u AND household_id=@h",
                ReadUser,ct,("u",target),("h",p.HouseholdId))??throw Forbidden();
            if(user.Role==Admin&&!user.Disabled&&(role!=Admin||disabled))
            {
                await using var cmd=Command(c,tx,"SELECT count(*) FROM marb_identity.users WHERE household_id=@h AND role='admin' AND NOT disabled",("h",p.HouseholdId));
                if((long)(await cmd.ExecuteScalarAsync(ct))!<=1)throw Conflict();
            }
            if(user.Role==role&&user.Disabled==disabled)return user;
            await ExecAsync(c,tx,"UPDATE marb_identity.users SET role=@role,disabled=@disabled WHERE id=@u",ct,("role",role),("disabled",disabled),("u",target));
            await ExecAsync(c,tx,"UPDATE marb_identity.sessions SET revoked_at=@now WHERE user_id=@u AND revoked_at IS NULL",ct,("now",Now),("u",target));
            await ExecAsync(c,tx,"UPDATE marb_identity.invites SET consumed_at=@now WHERE issuer_id=@u AND consumed_at IS NULL",ct,("now",Now),("u",target));
            await AuditAsync(c,tx,Now,p.HouseholdId,p.UserId,target,"user.state."+role+(disabled?".disabled":".enabled"),ct);
            return user with {Role=role,Disabled=disabled};
        },ct);
    }
    public async Task<IReadOnlyList<DeviceInfo>> ListDevicesAsync(Principal p,Guid user,CancellationToken ct)
    {
        await using var c=await db.OpenAsync(ct);
        await RequireCurrentAsync(c,null,p,user!=p.UserId,ct);
        return await ManyAsync(c,null,"SELECT id,user_id,display_name,created_at,revoked_at FROM marb_identity.devices WHERE household_id=@h AND user_id=@u ORDER BY created_at DESC LIMIT 1000",
            r=>new DeviceInfo(r.GetGuid(0),r.GetGuid(1),r.GetString(2),Time(r,3),r.IsDBNull(4)?null:Time(r,4)),ct,("h",p.HouseholdId),("u",user));
    }
    public Task RevokeDeviceAsync(Principal p,Guid device,CancellationToken ct)=>db.WriteAsync(async(c,tx)=>
    {
        var role=await RequireCurrentAsync(c,tx,p,false,ct);
        var result=await OneAsync(c,tx,"SELECT user_id FROM marb_identity.devices WHERE id=@d AND household_id=@h",
            r=>new UserId(r.GetGuid(0)),ct,("d",device),("h",p.HouseholdId));
        if(result is null||(result.Id!=p.UserId&&role!=Admin))throw Forbidden();
        var n=await ExecAsync(c,tx,"UPDATE marb_identity.devices SET revoked_at=@now WHERE id=@d AND revoked_at IS NULL",ct,("now",Now),("d",device));
        await ExecAsync(c,tx,"UPDATE marb_identity.sessions SET revoked_at=@now WHERE device_id=@d AND revoked_at IS NULL",ct,("now",Now),("d",device));
        if(n>0)await AuditAsync(c,tx,Now,p.HouseholdId,p.UserId,device,"device.revoke",ct);
        return true;
    },ct);
    private sealed record UserId(Guid Id);
    public async Task<IReadOnlyList<AuditInfo>> ReadAuditAsync(Principal p,long after,int limit,CancellationToken ct)
    {
        if(after<0||limit is <1 or >100)throw Bad();
        await using var c=await db.OpenAsync(ct);
        await RequireCurrentAsync(c,null,p,true,ct);
        return await ManyAsync(c,null,"SELECT id,occurred_at,actor_id,target_id,action FROM marb_identity.audit WHERE household_id=@h AND id>@after ORDER BY id LIMIT @limit",
            r=>new AuditInfo(r.GetInt64(0),Time(r,1),r.IsDBNull(2)?null:r.GetGuid(2),r.IsDBNull(3)?null:r.GetGuid(3),r.GetString(4)),
            ct,("h",p.HouseholdId),("after",after),("limit",limit));
    }
}

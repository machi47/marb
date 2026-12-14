using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Marb.Modules.Networking;

public enum PairState { Offered, Claimed, Approved, Rejected, Consumed }
public sealed class PairingFault(string code, int status) : Exception(code)
{
    public string Code { get; } = code;
    public int Status { get; } = status;
}

// Caller is derived from the existing authenticated Marb session, never JSON input.
public readonly record struct PairOwner(Guid HouseholdId, Guid UserId, Guid DeviceId, Guid SessionId)
{
    public bool Valid => HouseholdId != Guid.Empty && UserId != Guid.Empty &&
        DeviceId != Guid.Empty && SessionId != Guid.Empty;
}
public sealed record PairOffer(Guid PairingId, Guid ServerId, string Origin, string Fingerprint,
    DateTimeOffset ExpiresAt, string Secret)
{
    public override string ToString() => "PairOffer [redacted]";
}
public sealed record PairClaim(Guid PairingId, string ClaimSecret, string ComparisonCode, DateTimeOffset ExpiresAt)
{
    public override string ToString() => "PairClaim [redacted]";
}
public sealed record PairView(Guid PairingId, PairState State, string? DeviceName, string? ComparisonCode,
    DateTimeOffset ExpiresAt)
{
    public override string ToString() => "PairView [redacted]";
}
public sealed record Enrollment(Guid PairingId, PairOwner Owner, string DeviceName);

/// Single-gateway ephemeral invitation store. Restart intentionally invalidates all outstanding
/// invitations. Durable device/session issuance belongs to identity; no credentials are minted here.
/// Claim/redeem are deliberately one-shot: if a response is lost, start a fresh invitation.
public sealed class PairingStore(GatewayIdentity identity, TimeProvider clock)
{
    private const int MaxInvites = 512, MaxPerUser = 8;
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);
    private readonly object gate = new();
    private readonly Dictionary<Guid, Entry> entries = new();
    private readonly byte[] offerKey = RandomNumberGenerator.GetBytes(32);
    private bool invalidated;
    private sealed class Entry
    {
        public required Guid Id;
        public required PairOwner Owner;
        public required string IdempotencyKey;
        public required DateTimeOffset Expires;
        public PairState State;
        public byte[]? ClaimHash;
        public string? Name;
        public string? Code;
    }
    private static PairingFault Invalid() => new("pairing_invalid_or_expired", 404);
    private static string Token(byte[] bytes) => Convert.ToHexString(bytes).ToLowerInvariant();
    private string OfferToken(Guid id) => Token(HMACSHA256.HashData(offerKey, id.ToByteArray()));
    private static byte[]? Digest(string? token)
    {
        if (token is null || token.Length != 64 || !token.All(Uri.IsHexDigit)) return null;
        return SHA256.HashData(Convert.FromHexString(token));
    }
    private static bool Verify(string? token, byte[]? expected)
    {
        var actual = Digest(token);
        return actual is not null && expected is not null &&
            CryptographicOperations.FixedTimeEquals(actual, expected);
    }
    private void Prune(DateTimeOffset now)
    {
        foreach (var id in entries.Where(x => x.Value.Expires <= now).Select(x => x.Key).ToArray())
            entries.Remove(id);
    }
    /// Permanently invalidate this process's offers, including callers holding
    /// a previously resolved GatewayStateSnapshot. No new offers after this.
    public void Invalidate()
    {
        lock (gate)
        {
            if (invalidated) return;
            invalidated = true;
            CryptographicOperations.ZeroMemory(offerKey);
            foreach (var entry in entries.Values)
                if (entry.ClaimHash is not null) CryptographicOperations.ZeroMemory(entry.ClaimHash);
            entries.Clear();
        }
    }
    private void EnsureAvailable(DateTimeOffset now)
    {
        if (invalidated) throw new PairingFault("pairing_identity_changed", 503);
        if (identity.ValidUntil <= now) throw new PairingFault("ingress_certificate_expired", 503);
    }
    private Entry Find(Guid id, DateTimeOffset now)
    {
        EnsureAvailable(now);
        Prune(now);
        return entries.TryGetValue(id, out var e) ? e : throw Invalid();
    }
    private static void CheckOwner(PairOwner owner, Entry e)
    {
        if (!owner.Valid || e.Owner != owner) throw Invalid();
    }
    private PairOffer Offer(Entry e) => new(e.Id, identity.ServerId, identity.Origin.AbsoluteUri,
        identity.Fingerprint, e.Expires, OfferToken(e.Id));

    public PairOffer Create(PairOwner owner, string idempotencyKey)
    {
        if (!owner.Valid) throw new PairingFault("unauthenticated", 401);
        if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 128 ||
            idempotencyKey.Any(c => c < 33 || c > 126))
            throw new PairingFault("invalid_idempotency_key", 400);
        lock (gate)
        {
            var now = clock.GetUtcNow();
            EnsureAvailable(now);
            Prune(now);
            var prior = entries.Values.FirstOrDefault(e => e.Owner == owner && e.IdempotencyKey == idempotencyKey);
            if (prior is not null)
            {
                if (prior.State != PairState.Offered) throw new PairingFault("pairing_already_claimed", 409);
                return Offer(prior);
            }
            if (entries.Count >= MaxInvites || entries.Values.Count(e =>
                e.Owner.HouseholdId == owner.HouseholdId && e.Owner.UserId == owner.UserId) >= MaxPerUser)
                throw new PairingFault("pairing_capacity", 429);
            var e = new Entry { Id = Guid.NewGuid(), Owner = owner, IdempotencyKey = idempotencyKey,
                Expires = now + Lifetime, State = PairState.Offered };
            entries.Add(e.Id, e);
            return Offer(e);
        }
    }

    public PairClaim Claim(Guid id, Guid serverId, string? fingerprint, string? secret, string? deviceName)
    {
        if (serverId != identity.ServerId || !string.Equals(fingerprint, identity.Fingerprint, StringComparison.OrdinalIgnoreCase))
            throw Invalid();
        if (string.IsNullOrWhiteSpace(deviceName) || deviceName.Length > 80 || deviceName.Any(char.IsControl))
            throw new PairingFault("invalid_device_name", 400);
        lock (gate)
        {
            var e = Find(id, clock.GetUtcNow());
            if (e.State != PairState.Offered || !Verify(secret, Digest(OfferToken(id)))) throw Invalid();
            var claimSecret = Token(RandomNumberGenerator.GetBytes(32));
            e.ClaimHash = Digest(claimSecret);
            e.Name = deviceName.Trim();
            e.Code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6", CultureInfo.InvariantCulture);
            e.State = PairState.Claimed;
            return new PairClaim(id, claimSecret, e.Code, e.Expires);
        }
    }

    public PairView Inspect(PairOwner owner, Guid id)
    {
        lock (gate)
        {
            var e = Find(id, clock.GetUtcNow());
            CheckOwner(owner, e);
            return new(e.Id, e.State, e.Name, e.Code, e.Expires);
        }
    }

    public void Decide(PairOwner owner, Guid id, bool approve, string? comparisonCode)
    {
        lock (gate)
        {
            var e = Find(id, clock.GetUtcNow());
            CheckOwner(owner, e);
            if (!approve)
            {
                if (e.State == PairState.Consumed) throw Invalid();
                e.State = PairState.Rejected; // Claimant can observe rejection; never redeem.
                return;
            }
            if (e.State is not (PairState.Claimed or PairState.Approved) ||
                comparisonCode is null || comparisonCode != e.Code)
                throw new PairingFault("pairing_comparison_mismatch", 409);
            e.State = PairState.Approved;
        }
    }

    public PairState Poll(Guid id, string? claimSecret)
    {
        lock (gate)
        {
            var e = Find(id, clock.GetUtcNow());
            if (!Verify(claimSecret, e.ClaimHash)) throw Invalid();
            return e.State;
        }
    }

    // Linearization point: no duplicate issuance even with simultaneous requests or
    // cancellation after identity commits. Identity must revalidate inviter and persist
    // enrollment/session atomically; an orphaned device on lost response is revocable.
    public Enrollment Consume(Guid id, string? claimSecret)
    {
        lock (gate)
        {
            var e = Find(id, clock.GetUtcNow());
            if (!Verify(claimSecret, e.ClaimHash)) throw Invalid();
            if (e.State != PairState.Approved) throw new PairingFault("pairing_not_approved", 409);
            e.State = PairState.Consumed;
            e.ClaimHash = null;
            return new Enrollment(id, e.Owner, e.Name!);
        }
    }
}

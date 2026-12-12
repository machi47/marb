using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Marb.Modules.Networking;
using Marb.Networking;

using Xunit;

public sealed class NetworkingTests
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
    private static void Fails(Action action, string code)
    {
        try { action(); }
        catch (PairingFault fault) when (fault.Code == code) { return; }
        throw new InvalidOperationException("Expected " + code);
    }
    private static void BadOrigin(string value)
    {
        try { GatewayIdentity.ValidateOrigin(value); }
        catch (ArgumentException) { return; }
        throw new InvalidOperationException("Unsafe origin accepted");
    }

    [Fact]
    public void IngressIdentityAndPrivateAddresses()
    {
        var clock = new FakeClock();
        using var cert = Ingress.CreateLocalCertificate("https://127.0.0.1:8443", clock);
        var id = Guid.NewGuid();
        var identity = new GatewayIdentity(id, "https://127.0.0.1:8443", cert, clock);
        Check(identity.Fingerprint == Convert.ToHexString(SHA256.HashData(cert.RawData)).ToLowerInvariant(), "DER pin");
        foreach (var invalid in new[] { "http://127.0.0.1", "https://host/path", "https://u:p@host", "https://host?q=1", "https://host#x", "https://0.0.0.0", "https://[::]", "https://224.0.0.1" })
            BadOrigin(invalid);
        Check(Ingress.IsLocalAddress(IPAddress.Parse("192.168.2.5")), "LAN");
        Check(Ingress.IsLocalAddress(IPAddress.Parse("100.64.0.1")), "tailnet CGNAT range");
        Check(!Ingress.IsLocalAddress(IPAddress.Parse("8.8.8.8")), "public bind denied");
        Check(!Ingress.IsLocalAddress(IPAddress.Any), "wildcard denied");
    }
    [Fact]
    public void PairingIsScopedExpiringAndSingleUseUnderConcurrency()
    {
        var clock = new FakeClock();
        using var cert = Ingress.CreateLocalCertificate("https://127.0.0.1:8443", clock);
        var id = Guid.NewGuid();
        var identity = new GatewayIdentity(id, "https://127.0.0.1:8443", cert, clock);
        var owner = new PairOwner(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var other = owner with { HouseholdId = Guid.NewGuid() };
        var differentSession = owner with { SessionId = Guid.NewGuid() };
        var store = new PairingStore(identity, clock);
        var offer = store.Create(owner, "offer-1");
        Check(offer == store.Create(owner, "offer-1"), "scoped idempotency");
        Check(!offer.ToString().Contains(offer.Secret), "redacted offer");
        Fails(() => store.Inspect(other, offer.PairingId), "pairing_invalid_or_expired");
        Fails(() => store.Inspect(differentSession, offer.PairingId), "pairing_invalid_or_expired");
        Fails(() => store.Claim(offer.PairingId, Guid.NewGuid(), offer.Fingerprint, offer.Secret, "Phone"), "pairing_invalid_or_expired");
        Fails(() => store.Claim(offer.PairingId, id, new string('a', 64), offer.Secret, "Phone"), "pairing_invalid_or_expired");
        Fails(() => store.Claim(offer.PairingId, id, offer.Fingerprint, new string('b', 64), "Phone"), "pairing_invalid_or_expired");
        PairClaim? claim = null;
        int wins = 0;
        Parallel.For(0, 64, _ =>
        {
            try
            {
                var result = store.Claim(offer.PairingId, id, offer.Fingerprint, offer.Secret, "Phone");
                Interlocked.Exchange(ref claim, result);
                Interlocked.Increment(ref wins);
            }
            catch (PairingFault f) when (f.Code == "pairing_invalid_or_expired") { }
        });
        Check(wins == 1 && claim is not null, "exactly one claimant");
        var proof = claim!;
        Check(!proof.ToString().Contains(proof.ClaimSecret), "redacted claim");
        Fails(() => store.Create(owner, "offer-1"), "pairing_already_claimed");
        Fails(() => store.Poll(offer.PairingId, offer.Secret), "pairing_invalid_or_expired");
        Fails(() => store.Consume(offer.PairingId, proof.ClaimSecret), "pairing_not_approved");
        Fails(() => store.Decide(other, offer.PairingId, true, proof.ComparisonCode), "pairing_invalid_or_expired");
        Fails(() => store.Decide(owner, offer.PairingId, true, proof.ComparisonCode + "0"), "pairing_comparison_mismatch");
        store.Decide(owner, offer.PairingId, true, proof.ComparisonCode);
        store.Decide(owner, offer.PairingId, true, proof.ComparisonCode);
        Check(store.Poll(offer.PairingId, proof.ClaimSecret) == PairState.Approved, "approved");
        wins = 0;
        Parallel.For(0, 64, _ =>
        {
            try
            {
                var enrollment = store.Consume(offer.PairingId, proof.ClaimSecret);
                Check(enrollment.Owner == owner && enrollment.DeviceName == "Phone", "scoped enrollment");
                Interlocked.Increment(ref wins);
            }
            catch (PairingFault f) when (f.Code == "pairing_invalid_or_expired") { }
        });
        Check(wins == 1, "exactly one redemption");
        Fails(() => store.Consume(offer.PairingId, proof.ClaimSecret), "pairing_invalid_or_expired");
        
        var rejected = store.Create(owner, "reject");
        var rejectedClaim = store.Claim(rejected.PairingId, id, rejected.Fingerprint, rejected.Secret, "Tablet");
        store.Decide(owner, rejected.PairingId, false, null);
        Check(store.Poll(rejected.PairingId, rejectedClaim.ClaimSecret) == PairState.Rejected, "rejection observable");
        Fails(() => store.Consume(rejected.PairingId, rejectedClaim.ClaimSecret), "pairing_not_approved");
        var expired = store.Create(owner, "expire");
        clock.Advance(TimeSpan.FromMinutes(5));
        Fails(() => store.Claim(expired.PairingId, id, expired.Fingerprint, expired.Secret, "Phone"), "pairing_invalid_or_expired");
        var fresh = store.Create(owner, "new");
        var restarted = new PairingStore(identity, clock);
        Fails(() => restarted.Claim(fresh.PairingId, id, fresh.Fingerprint, fresh.Secret, "Phone"), "pairing_invalid_or_expired");
        var alien = new PairingStore(new GatewayIdentity(Guid.NewGuid(), identity.Origin.AbsoluteUri, cert, clock), clock);
        Fails(() => alien.Claim(fresh.PairingId, id, fresh.Fingerprint, fresh.Secret, "Phone"), "pairing_invalid_or_expired");
        for (var i = 0; i < 7; i++) store.Create(owner, "limit-" + i);
        Fails(() => store.Create(owner, "limit-over"), "pairing_capacity");
    }
    [Fact]
    public async Task TailscalePathParsingAndUnavailableProbe()
    {
        const string status = """
        {"Version":"1.106.4-tabcdef","BackendState":"Running","Self":{"DNSName":"example.test-tailnet.ts.net."},
        "CurrentTailnet":{"MagicDNSEnabled":true},"CertDomains":["example.test-tailnet.ts.net"],"Health":[],
        "Peer":{"direct":{"Active":true,"CurAddr":"192.0.2.1:1","Relay":"test","TailscaleIPs":["100.64.0.10"]},"derp":{"Active":true,"Relay":"test"},
        "peerrelay":{"Active":true,"PeerRelay":"test","Relay":"test"},"idle":{"Active":false,"CurAddr":"192.0.2.2:1"}}}
        """;
        var summary = TailscaleStatus.Parse(status);
        Check(summary.State == TailnetState.Running && summary.MagicDnsEnabled && summary.HttpsAvailable, "daemon status");
        Check(TailscaleStatus.Parse(status, IPAddress.Parse("100.64.0.10")).ObservedPeerPath == PeerPath.Direct, "actual transport peer");
        Check(TailscaleStatus.Parse(status, IPAddress.Loopback).ObservedPeerPath == PeerPath.Unknown, "no assumed proxy peer");
        Check(summary.DirectPeers == 1 && summary.DerpPeers == 1 && summary.PeerRelayPeers == 1 && summary.UnknownPeers == 1, "path classification");
        Check(TailscaleStatus.Parse(status.Replace("1.106.4", "1.106.5")).State == TailnetState.UnsupportedVersion, "schema version");
        Check(TailscaleStatus.Parse(status.Replace("\"Health\":[]", "\"Health\":[\"synthetic\"]")).State == TailnetState.Degraded, "degraded");
        Check(TailscaleStatus.Parse("{").State == TailnetState.Unavailable, "malformed JSON");
        Check(TailscaleStatus.Parse(new string(' ', TailscaleStatus.MaxOutputChars + 1)).State == TailnetState.Unavailable, "output bound");
        Check((await new TailscaleProbe(null).ReadAsync()).State == TailnetState.Disabled, "optional VPN");
        var absent = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "tailscale");
        Check((await new TailscaleProbe(absent).ReadAsync()).State == TailnetState.Unavailable, "missing executable");
    }
}

sealed class FakeClock : TimeProvider
{
    private DateTimeOffset now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => now;
    public void Advance(TimeSpan amount) => now += amount;
}

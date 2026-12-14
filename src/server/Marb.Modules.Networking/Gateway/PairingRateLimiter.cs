using System.Net;
using System.Security.Cryptography;

namespace Marb.Modules.Networking.Gateway;

/// Fixed-memory per-transport-peer and global limit. No raw address retained.
/// Buckets deliberately collide conservatively. Reverse proxies without verified
/// peer identity share a bucket rather than accepting spoofable forwarded headers.
public sealed class PairingRateLimiter(TimeProvider clock)
{
    private readonly object gate = new();
    private readonly byte[] key = RandomNumberGenerator.GetBytes(32);
    private readonly int[] attempts = new int[4096];
    private long? started;
    private int total;
    public bool TryAcquire(IPAddress? peer)
    {
        var address = peer?.IsIPv4MappedToIPv6 == true ? peer.MapToIPv4() : peer;
        var digest = HMACSHA256.HashData(key, address?.GetAddressBytes() ?? Array.Empty<byte>());
        var bucket = ((digest[0] << 8) | digest[1]) % attempts.Length;
        lock (gate)
        {
            var now = clock.GetTimestamp();
            if (started is null || clock.GetElapsedTime(started.Value, now) >= TimeSpan.FromMinutes(1))
            {
                Array.Clear(attempts);
                total = 0;
                started = now;
            }
            if (total >= 600 || attempts[bucket] >= 60) return false;
            total++;
            attempts[bucket]++;
            return true;
        }
    }
}

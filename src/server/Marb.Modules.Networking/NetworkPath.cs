using System.Net;

namespace Marb.Modules.Networking;

public sealed record NetworkPathSnapshot(string Path, string State, DateTimeOffset ObservedAt);

/// Trusted local host service or protected host IPC adapter. Never remotely dial
/// arbitrary addresses; peer comes from the actual request transport only.
public interface INetworkPathProbe
{
    ValueTask<NetworkPathSnapshot> InspectAsync(IPAddress? transportPeer, CancellationToken cancellation);
}

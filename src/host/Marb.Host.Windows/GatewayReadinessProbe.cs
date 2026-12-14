using System.Net;
using System.Text.Json;
using Marb.Host.Shared;

namespace Marb.Host.Windows;

public sealed record GatewayReadiness(bool Live, bool Ready, bool AnonymousDenied)
{
    public bool ActivationReady => Live && Ready && AnonymousDenied;
}

/// <summary>
/// Fixed local checks against the actual core HTTP contract. Only an approved
/// machine leaf is accepted; no arbitrary URL, proxy, credential, redirect or
/// globally weakened certificate validation. Core's runtime-only readiness
/// checks the expected database identity; this is not provider qualification.
/// </summary>
public static class GatewayReadinessProbe
{
    public static Uri LocalOrigin(WindowsIngressBinding binding)
    {
        var origin = binding.Validate();
        var addresses = binding.Addresses(requireAssigned: true);
        var loopback = addresses.Contains(IPAddress.Loopback) ? IPAddress.Loopback :
            addresses.Contains(IPAddress.IPv6Loopback) ? IPAddress.IPv6Loopback :
            throw new InvalidDataException("Gateway must bind an explicit loopback address for host qualification.");
        return new UriBuilder(Uri.UriSchemeHttps, loopback.ToString(), origin.Port).Uri;
    }

    public static async Task<GatewayReadiness> ReadAsync(WindowsIngressBinding binding, TimeProvider clock,
        CancellationToken cancellationToken)
    {
        var origin = LocalOrigin(binding);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        var token = deadline.Token;
        using var handler = new HttpClientHandler
        {
            UseProxy = false, AllowAutoRedirect = false, UseCookies = false,
            ServerCertificateCustomValidationCallback = (request, leaf, _, _) =>
                leaf is not null && request.RequestUri is Uri uri &&
                uri.Scheme == Uri.UriSchemeHttps && uri.Host == origin.Host && uri.Port == origin.Port &&
                IngressLeafValidation.MatchesPinnedLeaf(leaf, binding.Fingerprint, uri.IdnHost, clock)
        };
        using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        try
        {
            var live = await ReadStatusAsync(http, new Uri(origin, "health/live"), "live", token).ConfigureAwait(false);
            if (!live) return new(false, false, false);
            var ready = await ReadStatusAsync(http, new Uri(origin, "health/ready"), "ready", token).ConfigureAwait(false);
            if (!ready) return new(true, false, false);
            // The real core /api/v1/server endpoint requires a live session.
            // Do not transmit credentials; prove anonymous access is denied.
            using var response = await http.GetAsync(new Uri(origin, "api/v1/server"),
                HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            return new(true, true, response.StatusCode == HttpStatusCode.Unauthorized);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested &&
            ex is HttpRequestException or IOException or JsonException or OperationCanceledException)
        {
            return new(false, false, false);
        }
    }

    private static async Task<bool> ReadStatusAsync(HttpClient client, Uri url, string status, CancellationToken ct)
    {
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.OK ||
            response.Content.Headers.ContentType?.MediaType != "application/json" ||
            response.Content.Headers.ContentLength is > 4096) return false;
        await using var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var bytes = new byte[4097];
        int used = 0;
        while (used < bytes.Length)
        {
            var count = await body.ReadAsync(bytes.AsMemory(used), ct).ConfigureAwait(false);
            if (count == 0) break;
            used += count;
        }
        if (used is < 1 or > 4096) return false;
        using var json = JsonDocument.Parse(bytes.AsMemory(0, used), new JsonDocumentOptions { MaxDepth = 4 });
        var root = json.RootElement;
        return root.ValueKind == JsonValueKind.Object && root.EnumerateObject().Count() == 1 &&
            root.TryGetProperty("status", out var value) && value.ValueKind == JsonValueKind.String &&
            value.GetString() == status;
    }
}

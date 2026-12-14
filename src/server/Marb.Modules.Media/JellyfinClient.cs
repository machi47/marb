using System.Buffers;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Marb.Contracts;
using Microsoft.Extensions.Options;

namespace Marb.Modules.Media;

internal sealed class JellyfinClient(IHttpClientFactory clients, IOptionsMonitor<MediaOptions> options)
{
    public const string ClientName = "marb-jellyfin";
    public const string Version = "12.4";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public Uri Origin => options.CurrentValue.Origin ??
        throw new MarbException(503, "media_unconfigured", "Media provider is not configured.");

    public async Task VerifyVersionAsync(CancellationToken ct)
    {
        var config = options.CurrentValue;
        await VerifyInstanceAsync(config.Origin ??
            throw new MarbException(503, "media_unconfigured", "Media provider is not configured."),
            config.ExpectedServerId, ct);
    }

    private async Task<Guid> VerifyInstanceAsync(Uri origin, Guid expected, CancellationToken ct)
    {
        if (expected == Guid.Empty)
            throw new MarbException(503, "media_instance_unconfigured", "Media provider identity is not configured.");
        var system = await JsonAsync<JSystem>("System/Info/Public", null, ct, origin: origin);
        if (system.Version is not (Version or "12.4.0"))
            throw new MarbException(503, "media_version_mismatch", "Media provider version is not qualified.");
        if (!Guid.TryParse(system.Id, out var actual) || actual != expected || system.StartupWizardCompleted != true)
            throw new MarbException(503, "media_instance_mismatch", "Media provider identity is not qualified.");
        return actual;
    }

    public async Task<JellyfinAccount> AccountAsync(Principal principal, IMediaCredentialResolver credentials, CancellationToken ct)
    {
        var config = options.CurrentValue;
        if (!config.Enabled || config.Origin is null ||
            !config.Accounts.TryGetValue(principal.UserId.ToString("D"), out var binding) ||
            binding.HouseholdId != principal.HouseholdId || binding.UserId == Guid.Empty ||
            config.Accounts.Values.Count(x => x.UserId == binding.UserId) != 1)
            throw new MarbException(503, "media_account_unavailable", "No scoped media account is provisioned.");
        // Never accept provider secrets from feature configuration. Resolve the
        // private user binding through lane 08, which revalidates the current session.
        var origin = config.Origin!;
        var serverId = await VerifyInstanceAsync(origin, config.ExpectedServerId, ct);
        var credential = await credentials.ResolveAsync(principal, ct);
        if (!Guid.TryParse(credential.AccountReference, out var id) || id != binding.UserId ||
            credential.Secret.Length is < 16 or > 256 || !credential.Secret.All(char.IsAsciiLetterOrDigit))
            throw new MarbException(503, "media_account_unavailable", "No scoped media account is provisioned.");
        var account = new JellyfinAccount(id, credential.Secret, new(binding.Libraries), origin, serverId);
        var user = await JsonAsync<JUser>("Users/Me", account, ct);
        // A global API key has no associated user. Admin credentials are prohibited.
        if (user.Id != account.UserId || user.Policy is null ||
            user.Policy.IsAdministrator || user.Policy.IsDisabled)
            throw new MarbException(403, "media_account_forbidden", "The media account is not permitted.");
        return account;
    }

    public async Task<T> JsonAsync<T>(string path, JellyfinAccount? account, CancellationToken ct,
        object? body = null, Uri? origin = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var response = await SendAsync(path, account, timeout.Token, body, origin: origin);
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
        var bytes = await ReadLimitedAsync(stream, 8 * 1024 * 1024, timeout.Token);
        try { return JsonSerializer.Deserialize<T>(bytes, Json) ??
            throw new JsonException("Empty provider response."); }
        catch (JsonException) { throw new MarbException(502, "media_response_invalid", "Invalid media provider response."); }
    }

    public async Task<HttpResponseMessage> SendAsync(string path, JellyfinAccount? account,
        CancellationToken ct, object? body = null, string? range = null, bool head = false,
        Uri? origin = null)
    {
        origin = account?.Origin ?? origin ?? Origin;
        if (!Uri.TryCreate(origin, path, out var uri) || !SameOrigin(origin, uri) || uri.Fragment.Length != 0)
            throw new MarbException(502, "media_provider_path", "Invalid media provider route.");
        using var client = clients.CreateClient(ClientName);
        using var request = new HttpRequestMessage(head ? HttpMethod.Head :
            body is null ? HttpMethod.Get : HttpMethod.Post, uri);
        if (account is not null)
        {
            // Dedicated least-privilege user token, never a service admin API key.
            request.Headers.TryAddWithoutValidation("Authorization",
                "MediaBrowser Client=\"Marb\", Device=\"Gateway\", DeviceId=\"" +
                account.UserId.ToString("N") + "\", Version=\"0.1\", Token=\"" + account.Token + "\"");
        }
        if (body is not null) request.Content = JsonContent.Create(body);
        if (range is not null) request.Headers.TryAddWithoutValidation("Range", range);
        HttpResponseMessage response;
        try { response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct); }
        catch (HttpRequestException) { throw new MarbException(503, "media_provider_unavailable", "Media provider is unavailable."); }
        if (response.IsSuccessStatusCode || (range is not null && response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable))
            return response;
        var status = response.StatusCode;
        response.Dispose();
        throw status switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
                new MarbException(403, "media_provider_forbidden", "Media provider denied access."),
            HttpStatusCode.NotFound => new MarbException(404, "media_not_found", "Media was not found."),
            _ => new MarbException(502, "media_provider_error", "Media provider could not complete the request.")
        };
    }

    public static bool SameOrigin(Uri a, Uri b) => a.Scheme == b.Scheme &&
        a.IdnHost.Equals(b.IdnHost, StringComparison.OrdinalIgnoreCase) && a.Port == b.Port &&
        b.UserInfo.Length == 0;

    public static async Task<byte[]> ReadLimitedAsync(Stream stream, int max, CancellationToken ct)
    {
        using var output = new MemoryStream();
        var buffer = ArrayPool<byte>.Shared.Rent(32 * 1024);
        try
        {
            int n;
            while ((n = await stream.ReadAsync(buffer.AsMemory(0, 32 * 1024), ct)) != 0)
            {
                if (n > max - output.Length)
                    throw new MarbException(502, "media_response_too_large", "Media provider response exceeded its limit.");
                output.Write(buffer, 0, n);
            }
            return output.ToArray();
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }
}

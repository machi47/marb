using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Marb.Contracts;
using Marb.Modules.Media;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Marb.Media.Tests;

/// Real Jellyfin fixture, actual gateway adapter methods, test-only Marb identity.
/// Not integrated authentication, quota, native player or production qualification.
public sealed class RealJellyfinTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private sealed record Account(Guid UserId, string Token, Dictionary<Guid, ScopeKind> Libraries);
    private sealed record Configuration(string BaseUrl, Guid ServerId, Account A, Account B, string AdminToken,
        string AdminDevice, Guid PrivateAFolder, Guid SharedFolder, string VideoPath, string VideoHash);

    [Fact]
    public async Task RealProviderScopesRangeDownloadSubtitlesResumeAndRevocation()
    {
        var configPath = Environment.GetEnvironmentVariable("MARB_MEDIA_PROVIDER_FIXTURE");
        Assert.SkipUnless(Environment.GetEnvironmentVariable("MARB_MEDIA_TEST_DISPOSABLE") == "1" &&
            !string.IsNullOrEmpty(configPath), "Requires explicit disposable Jellyfin fixture; run provider_fixture.py.");
        var ct = TestContext.Current.CancellationToken;
        var config = JsonSerializer.Deserialize<Configuration>(await File.ReadAllTextAsync(configPath!, ct), Json)
            ?? throw new InvalidOperationException("Fixture config missing.");
        var origin = new Uri(config.BaseUrl);
        Assert.True(origin.IsLoopback && origin.Scheme == "http" && origin.AbsolutePath == "/");
        Assert.NotEqual(Guid.Empty, config.ServerId);
        var bytes = await File.ReadAllBytesAsync(config.VideoPath, ct);
        Assert.Equal(config.VideoHash, Convert.ToHexStringLower(SHA256.HashData(bytes)));
        var household = Guid.NewGuid();
        var pa = new Principal(Guid.NewGuid(), household, Guid.NewGuid(), [], Guid.NewGuid());
        var pb = new Principal(Guid.NewGuid(), household, Guid.NewGuid(), [], Guid.NewGuid());
        var options = new TestOptions(new MediaOptions
        {
            Enabled = true, BaseUrl = config.BaseUrl, ExpectedServerId = config.ServerId,
            Accounts = new() {
                [pa.UserId.ToString("D")] = new() { HouseholdId = household, UserId = config.A.UserId, Libraries = config.A.Libraries },
                [pb.UserId.ToString("D")] = new() { HouseholdId = household, UserId = config.B.UserId, Libraries = config.B.Libraries }
            }
        });
        using var factory = new Factory();
        using var services = new ServiceCollection().BuildServiceProvider();
        var identity = new Identity { Current = pa };
        var gateway = new MediaGateway(new JellyfinClient(factory, options), identity, new Authorizer(),
            new EphemeralDataProtectionProvider(), options, services, new Credentials(pa.UserId, config));
        var aLibraries = await gateway.LibrariesAsync(ct);
        var privateA = Assert.Single(aLibraries.Where(x => x.Name == "Marb Private A"));
        Assert.Contains(aLibraries, x => x.Name == "Marb Shared" && x.Scope == "HouseholdLibrary");
        Assert.DoesNotContain(aLibraries, x => x.Name == "Marb Private B");
        var items = await gateway.ItemsAsync(privateA.Id, null, 50, ct);
        var item = Assert.Single(items.Items);
        var plan = await gateway.PlaybackAsync(item.Id, new PlaybackRequest(), ct);
        Assert.Equal("direct", plan.Mode);
        var http = Request("bytes=0-63", ct);
        await gateway.StreamAsync(http, plan.Url.Split('/').Last());
        Assert.Equal(206, http.Response.StatusCode);
        Assert.Equal(bytes[..64], ((MemoryStream)http.Response.Body).ToArray());

        var download = Request(null, ct);
        await gateway.DownloadAsync(download, item.Id);
        Assert.Equal(config.VideoHash, Convert.ToHexStringLower(SHA256.HashData(((MemoryStream)download.Response.Body).ToArray())));

        var subtitle = Assert.Single(plan.Tracks.Where(t => t.Type == "Subtitle" && t.SubtitleUrl is not null));
        var subtitleHttp = Request(null, ct);
        await gateway.StreamAsync(subtitleHttp, subtitle.SubtitleUrl!.Split('/').Last());
        Assert.Contains("WEBVTT", System.Text.Encoding.UTF8.GetString(((MemoryStream)subtitleHttp.Response.Body).ToArray()));
        Assert.Contains("Synthetic Marb subtitle", System.Text.Encoding.UTF8.GetString(((MemoryStream)subtitleHttp.Response.Body).ToArray()));

        const long position = 5_000_000;
        Assert.Equal(position, await gateway.ProgressAsync(item.Id, new ProgressRequest(position), ct));
        Assert.Equal(position, (await gateway.DetailsAsync(item.Id, ct)).ResumeTicks);
        identity.Current = pb;
        var bLibraries = await gateway.LibrariesAsync(ct);
        Assert.Contains(bLibraries, x => x.Name == "Marb Private B");
        Assert.Contains(bLibraries, x => x.Name == "Marb Shared");
        Assert.DoesNotContain(bLibraries, x => x.Name == "Marb Private A");
        await Assert.ThrowsAsync<MarbException>(() => gateway.DetailsAsync(item.Id, ct));
        await Assert.ThrowsAsync<MarbException>(() => gateway.StreamAsync(Request(null, ct), plan.Url.Split('/').Last()));

        // The fixture owns this provider and user. Remove only synthetic A's
        // private folder permission through Jellyfin's actual admin API.
        using var admin = factory.CreateClient("fixture-admin");
        admin.BaseAddress = origin;
        admin.DefaultRequestHeaders.TryAddWithoutValidation("Authorization",
            "MediaBrowser Client=\"Marb Fixture\", Device=\"Disposable\", DeviceId=\"" +
            config.AdminDevice + "\", Version=\"0.1\", Token=\"" + config.AdminToken + "\"");
        var user = await admin.GetFromJsonAsync<JsonObject>("Users/" + config.A.UserId.ToString("N"), ct);
        var policy = (user?["Policy"] ?? user?["policy"])?.DeepClone().AsObject()
            ?? throw new InvalidOperationException("Fixture policy unavailable.");
        var key = policy.ContainsKey("EnabledFolders") ? "EnabledFolders" : "enabledFolders";
        policy[key] = new JsonArray(JsonValue.Create(config.SharedFolder.ToString("N")));
        using var updated = await admin.PostAsJsonAsync("Users/" + config.A.UserId.ToString("N") + "/Policy", policy, ct);
        Assert.Equal(HttpStatusCode.NoContent, updated.StatusCode);
        identity.Current = pa;
        await Assert.ThrowsAsync<MarbException>(() => gateway.DetailsAsync(item.Id, ct));
        await Assert.ThrowsAsync<MarbException>(() => gateway.StreamAsync(Request(null, ct), plan.Url.Split('/').Last()));
    }

    private static DefaultHttpContext Request(string? range, CancellationToken ct)
    {
        var h = new DefaultHttpContext();
        h.Request.Method = "GET"; h.RequestAborted = ct; h.Response.Body = new MemoryStream();
        if (range is not null) h.Request.Headers.Range = range;
        return h;
    }
    private sealed class Factory : IHttpClientFactory, IDisposable
    {
        private readonly SocketsHttpHandler handler = new() { AllowAutoRedirect = false, UseCookies = false,
            UseProxy = false, AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromSeconds(5) };
        public HttpClient CreateClient(string name) => new(handler, false) { Timeout = TimeSpan.FromSeconds(45) };
        public void Dispose() => handler.Dispose();
    }
    private sealed class TestOptions(MediaOptions value) : IOptionsMonitor<MediaOptions>
    {
        public MediaOptions CurrentValue => value;
        public MediaOptions Get(string? name) => value;
        public IDisposable? OnChange(Action<MediaOptions, string?> listener) => null;
    }
    private sealed class Identity : ICurrentPrincipal
    {
        public required Principal Current { get; set; }
        public ValueTask<Principal?> GetAsync(CancellationToken ct) => ValueTask.FromResult<Principal?>(Current);
    }
    private sealed class Authorizer : IResourceAuthorizer
    {
        public ValueTask<bool> AuthorizeAsync(Principal principal, OwnerScope scope, string operation,
            Guid? resourceId, CancellationToken ct) => ValueTask.FromResult(principal.HouseholdId == scope.HouseholdId &&
                (scope.Kind == ScopeKind.HouseholdLibrary || scope.ScopeId == principal.UserId));
    }
    private sealed class Credentials(Guid userA, Configuration config) : IMediaCredentialResolver
    {
        public bool IsConfigured => true;
        public Task<MediaCredential> ResolveAsync(Principal principal, CancellationToken ct)
        {
            var account = principal.UserId == userA ? config.A : config.B;
            return Task.FromResult(new MediaCredential(account.UserId.ToString("N"), account.Token));
        }
    }
}

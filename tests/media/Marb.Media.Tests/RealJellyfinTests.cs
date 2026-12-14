using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Marb.Contracts;
using Marb.Modules.Authorization;
using Marb.Modules.Media;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Marb.Media.Tests;

/// Real pinned Jellyfin plus actual Marb PostgreSQL, identity, encrypted binding,
/// authorizer and Kestrel HTTPS routes. The test provisions only disposable
/// synthetic users and libraries; no provider-facing development auth adapter.
public sealed class RealJellyfinTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
    };
    private sealed record Account(Guid UserId, string Token, Dictionary<Guid, ScopeKind> Libraries);
    private sealed record Configuration(string BaseUrl, Guid ServerId, Account A, Account B, string AdminToken,
        string AdminDevice, Guid PrivateAFolder, Guid SharedFolder, string VideoPath, string VideoHash,
        string FixtureContainerId, string FixtureNetworkId);

    private static bool IsFixtureAddress(IPAddress address)
    {
        var b = address.GetAddressBytes();
        return address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork &&
            (b[0] == 10 || b[0] == 172 && b[1] is >= 16 and <= 31 || b[0] == 192 && b[1] == 168);
    }

    [Fact]
    public async Task RealProviderScopesRangeDownloadSubtitlesResumeAndRevocation()
    {
        var configPath = Environment.GetEnvironmentVariable("MARB_MEDIA_PROVIDER_FIXTURE");
        Assert.SkipUnless(Environment.GetEnvironmentVariable("MARB_MEDIA_TEST_DISPOSABLE") == "1" &&
            MediaDatabaseFixture.Requested && !string.IsNullOrEmpty(configPath),
            "Requires explicit disposable Jellyfin + PostgreSQL; run provider_fixture.py.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(9));
        var ct = deadline.Token;
        var config = JsonSerializer.Deserialize<Configuration>(await File.ReadAllTextAsync(configPath!, ct), Json)
            ?? throw new InvalidOperationException("Fixture config missing.");
        var origin = new Uri(config.BaseUrl);
        // The owning Python harness verified an unpublished container on its
        // single internal Linux bridge. No public origin or host port fallback.
        Assert.True(origin.Scheme == "http" && origin.Port == 8096 && origin.AbsolutePath == "/" &&
            origin.UserInfo.Length == 0 && origin.Query.Length == 0 && origin.Fragment.Length == 0 &&
            IPAddress.TryParse(origin.Host, out var address) && IsFixtureAddress(address));
        Assert.Matches("^[a-f0-9]{64}$",config.FixtureContainerId);
        Assert.Matches("^[a-f0-9]{64}$",config.FixtureNetworkId);
        Assert.NotEqual(Guid.Empty, config.ServerId);
        var bytes = await File.ReadAllBytesAsync(config.VideoPath, ct);
        Assert.Equal(config.VideoHash, Convert.ToHexStringLower(SHA256.HashData(bytes)));
        await using var fixture = await MediaDatabaseFixture.StartAsync(ct,config.BaseUrl,config.ServerId);
        await fixture.BindAsync(config.A.UserId,config.A.Token,config.A.Libraries,
            config.B.UserId,config.B.Token,config.B.Libraries,ct);
        using var a = fixture.ClientA();
        using var b = fixture.ClientB();
        using var anonymous = fixture.Anonymous();
        using(var denied = await anonymous.GetAsync("/api/v1/media/libraries",ct))
            Assert.Equal(HttpStatusCode.Unauthorized,denied.StatusCode);

        var aLibraries = await a.GetFromJsonAsync<MediaLibrary[]>("/api/v1/media/libraries",Json,ct);
        Assert.NotNull(aLibraries);
        var privateA = Assert.Single(aLibraries.Where(x => x.Name == "Marb Private A"));
        Assert.Contains(aLibraries,x=>x.Name=="Marb Shared"&&x.Scope=="HouseholdLibrary");
        Assert.DoesNotContain(aLibraries,x=>x.Name=="Marb Private B");
        var items = await a.GetFromJsonAsync<Page<MediaItem>>("/api/v1/media/libraries/"+privateA.Id+"/items",Json,ct);
        var item = Assert.Single(items!.Items);
        var itemRoute = "/api/v1/media/items/"+item.Id;
        using var playback = await a.PostAsJsonAsync(itemRoute+"/playback",new PlaybackRequest(Hls:false),Json,ct);
        Assert.Equal(HttpStatusCode.OK,playback.StatusCode);
        var plan = await playback.Content.ReadFromJsonAsync<PlaybackPlan>(Json,ct);
        Assert.NotNull(plan);
        Assert.Equal("direct",plan.Mode);
        Assert.False(plan.Url.Contains(config.A.Token,StringComparison.Ordinal));
        using(var request = new HttpRequestMessage(HttpMethod.Get,plan.Url))
        {
            request.Headers.Range = new RangeHeaderValue(0,63);
            using var response = await a.SendAsync(request,ct);
            Assert.Equal(HttpStatusCode.PartialContent,response.StatusCode);
            Assert.Equal(bytes[..64],await response.Content.ReadAsByteArrayAsync(ct));
            Assert.True(response.Headers.CacheControl?.NoStore==true);
        }
        using(var download = await a.GetAsync(itemRoute+"/download",ct))
        {
            Assert.Equal(HttpStatusCode.OK,download.StatusCode);
            Assert.Equal(config.VideoHash,Convert.ToHexStringLower(SHA256.HashData(await download.Content.ReadAsByteArrayAsync(ct))));
        }
        var subtitle = Assert.Single(plan.Tracks.Where(t=>t.Type=="Subtitle"&&t.SubtitleUrl is not null));
        using(var response = await a.GetAsync(subtitle.SubtitleUrl,ct))
        {
            Assert.Equal(HttpStatusCode.OK,response.StatusCode);
            var content = await response.Content.ReadAsStringAsync(ct);
            Assert.Contains("WEBVTT",content); Assert.Contains("Synthetic Marb subtitle",content);
        }
        const long position = 5_000_000;
        using(var progress = await a.PutAsJsonAsync(plan.ProgressUrl,new ProgressRequest(position),Json,ct))
        {
            Assert.Equal(HttpStatusCode.OK,progress.StatusCode);
            using var result = JsonDocument.Parse(await progress.Content.ReadAsStringAsync(ct));
            Assert.Equal(position,result.RootElement.GetProperty("positionTicks").GetInt64());
        }
        Assert.Equal(position,(await a.GetFromJsonAsync<MediaItem>(itemRoute,Json,ct))!.ResumeTicks);
        var bLibraries = await b.GetFromJsonAsync<MediaLibrary[]>("/api/v1/media/libraries",Json,ct);
        Assert.Contains(bLibraries!,x=>x.Name=="Marb Private B");
        Assert.Contains(bLibraries!,x=>x.Name=="Marb Shared");
        Assert.DoesNotContain(bLibraries!,x=>x.Name=="Marb Private A");
        using(var denied = await b.GetAsync(itemRoute,ct)) Assert.Equal(HttpStatusCode.NotFound,denied.StatusCode);
        using(var denied = await b.GetAsync(plan.Url,ct)) Assert.Equal(HttpStatusCode.NotFound,denied.StatusCode);

        // Actual Marb credential binding revocation also denies a previously
        // authorized user, independently of Jellyfin's library permissions.
        await using(var scope = fixture.App.Services.CreateAsyncScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<ProviderCredentialStore>();
            await store.RevokeAsync(fixture.A,fixture.BScope,"jellyfin",ct);
        }
        using(var denied = await b.GetAsync("/api/v1/media/libraries",ct))
            Assert.Equal(HttpStatusCode.ServiceUnavailable,denied.StatusCode);

        // The fixture owns this provider and user. Remove only synthetic A's
        // private folder permission through Jellyfin's actual admin API.
        using var handler = new SocketsHttpHandler {AllowAutoRedirect=false,UseCookies=false,UseProxy=false,
            AutomaticDecompression=DecompressionMethods.None,ConnectTimeout=TimeSpan.FromSeconds(5)};
        using var admin = new HttpClient(handler,false){BaseAddress=origin,Timeout=TimeSpan.FromSeconds(30)};
        admin.DefaultRequestHeaders.TryAddWithoutValidation("Authorization",
            "MediaBrowser Client=\"Marb Fixture\", Device=\"Disposable\", DeviceId=\"" +
            config.AdminDevice + "\", Version=\"0.1\", Token=\"" + config.AdminToken + "\"");
        var user = await admin.GetFromJsonAsync<JsonObject>("Users/"+config.A.UserId.ToString("N"),ct);
        var policy = (user?["Policy"]??user?["policy"])?.DeepClone().AsObject()
            ??throw new InvalidOperationException("Fixture policy unavailable.");
        var key = policy.ContainsKey("EnabledFolders") ? "EnabledFolders" : "enabledFolders";
        policy[key] = new JsonArray(JsonValue.Create(config.SharedFolder.ToString("N")));
        using(var updated = await admin.PostAsJsonAsync("Users/"+config.A.UserId.ToString("N")+"/Policy",policy,ct))
            Assert.Equal(HttpStatusCode.NoContent,updated.StatusCode);
        using(var denied = await a.GetAsync(itemRoute,ct))
            Assert.True(denied.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden);
        using(var denied = await a.GetAsync(plan.Url,ct))
            Assert.True(denied.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden);
        using(var logout = await a.PostAsync("/api/v1/auth/logout",null,ct))
            Assert.Equal(HttpStatusCode.NoContent,logout.StatusCode);
        using(var denied = await a.GetAsync("/api/v1/media/libraries",ct))
            Assert.Equal(HttpStatusCode.Unauthorized,denied.StatusCode);
    }
}

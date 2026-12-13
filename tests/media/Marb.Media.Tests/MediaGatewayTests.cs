using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Marb.Contracts;
using Marb.Modules.Media;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Marb.Media.Tests;

/// Actual gateway methods against a deterministic test-only Jellyfin HTTP adapter.
/// No real provider/DB qualification is implied by this fixture.
public sealed class MediaGatewayTests
{
    private static readonly Guid Household = Guid.NewGuid(), UserA = Guid.NewGuid(), UserB = Guid.NewGuid();
    private static readonly Guid ProviderA = Guid.NewGuid(), ProviderB = Guid.NewGuid(), Server = Guid.NewGuid();
    private static readonly Guid Library = Guid.NewGuid(), Item = Guid.NewGuid();
    private static readonly Guid Device = Guid.NewGuid(), Session = Guid.NewGuid();
    private const string Token = "synthetic-token-not-for-production";
    private static readonly byte[] Bytes = Enumerable.Range(0, 128).Select(i => (byte)i).ToArray();

    [Fact]
    public async Task GatewayEnforcesScopeProviderIdentityRangeAndRevocation()
    {
        using var fixture = new Fixture();
        var ct = TestContext.Current.CancellationToken;
        var lib = Assert.Single(await fixture.Gateway.LibrariesAsync(ct));
        Assert.DoesNotContain(Library.ToString("N"), lib.Id);
        var item = Assert.Single((await fixture.Gateway.ItemsAsync(lib.Id, null, 50, ct)).Items);
        Assert.DoesNotContain(Item.ToString("N"), item.Id);
        var playback = await fixture.Gateway.PlaybackAsync(item.Id, new PlaybackRequest(), ct);
        Assert.Equal("direct", playback.Mode);
        Assert.DoesNotContain(Token, playback.Url);
        var token = playback.Url.Split('/').Last();
        var http = fixture.Request("bytes=10-19");
        await fixture.Gateway.StreamAsync(http, token);
        Assert.Equal(206, http.Response.StatusCode);
        Assert.Equal(Bytes[10..20], ((MemoryStream)http.Response.Body).ToArray());
        Assert.Equal("bytes 10-19/128", http.Response.Headers.ContentRange.ToString());

        fixture.Identity.Current = new Principal(UserB, Household, Device, [], Guid.NewGuid());
        await Assert.ThrowsAsync<MarbException>(() => fixture.Gateway.DetailsAsync(item.Id, ct));
        fixture.Identity.Current = new Principal(UserA, Household, Device, [], Guid.NewGuid());
        await Assert.ThrowsAsync<MarbException>(() => fixture.Gateway.StreamAsync(fixture.Request(), token));
        fixture.Identity.Current = new Principal(UserA, Household, Device, [], Session);
        fixture.Authorizer.Allowed = false;
        var denied = await Assert.ThrowsAsync<MarbException>(() => fixture.Gateway.StreamAsync(fixture.Request(), token));
        Assert.Equal(403, denied.Status);
        fixture.Authorizer.Allowed = true;
        fixture.Provider.LibraryVisible = false;
        await Assert.ThrowsAsync<MarbException>(() => fixture.Gateway.DetailsAsync(item.Id, ct));
    }

    [Fact]
    public async Task ProviderIdentityMismatchStopsBeforeCredentialTransmission()
    {
        using var fixture = new Fixture();
        fixture.Provider.ServerId = Guid.NewGuid();
        var error = await Assert.ThrowsAsync<MarbException>(() =>
            fixture.Gateway.LibrariesAsync(TestContext.Current.CancellationToken));
        Assert.Equal("media_instance_mismatch", error.Code);
        Assert.Equal(0, fixture.Provider.AuthenticatedRequests);
    }

    [Fact]
    public async Task ResumeAndDownloadUsePrivateProgressAndProviderScopedAccess()
    {
        using var fixture = new Fixture();
        var ct = TestContext.Current.CancellationToken;
        var lib = Assert.Single(await fixture.Gateway.LibrariesAsync(ct));
        var item = Assert.Single((await fixture.Gateway.ItemsAsync(lib.Id, null, 50, ct)).Items);
        Assert.Equal(123456, await fixture.Gateway.ProgressAsync(item.Id, new ProgressRequest(123456), ct));
        Assert.Contains(fixture.Authorizer.Calls, c => c.Operation == "media.progress" && c.Scope.Kind == ScopeKind.PrivateUser);
        var http = fixture.Request();
        await fixture.Gateway.DownloadAsync(http, item.Id);
        Assert.Equal(Bytes, ((MemoryStream)http.Response.Body).ToArray());
        Assert.Equal("attachment; filename=\"video.mp4\"", http.Response.Headers.ContentDisposition.ToString());
    }

    private sealed class Fixture : IDisposable
    {
        private readonly ServiceProvider services;
        public MutableIdentity Identity { get; } = new();
        public MutableAuthorizer Authorizer { get; } = new();
        public ProviderHandler Provider { get; } = new();
        public MediaGateway Gateway { get; }

        public Fixture()
        {
            services = new ServiceCollection().BuildServiceProvider();
            var options = new OptionsMonitor(new MediaOptions {
                Enabled = true, BaseUrl = "https://jellyfin.example/", ExpectedServerId = Server,
                Accounts = new() {
                    [UserA.ToString("D")] = new() { HouseholdId = Household, UserId = ProviderA,
                        Libraries = new() { [Library] = ScopeKind.HouseholdLibrary } },
                    [UserB.ToString("D")] = new() { HouseholdId = Household, UserId = ProviderB,
                        Libraries = new() { [Library] = ScopeKind.HouseholdLibrary } }
                }
            });
            var client = new JellyfinClient(new TestClientFactory(Provider), options);
            Gateway = new(client, Identity, Authorizer, new EphemeralDataProtectionProvider(), options,
                services, new TestCredentials());
        }
        public DefaultHttpContext Request(string? range = null)
        {
            var http = new DefaultHttpContext { RequestServices = services };
            http.Request.Method = "GET";
            if (range is not null) http.Request.Headers.Range = range;
            http.Response.Body = new MemoryStream();
            return http;
        }
        public void Dispose() { services.Dispose(); Provider.Dispose(); }
    }

    private sealed class OptionsMonitor(MediaOptions value) : IOptionsMonitor<MediaOptions>
    {
        public MediaOptions CurrentValue => value;
        public MediaOptions Get(string? name) => value;
        public IDisposable? OnChange(Action<MediaOptions, string?> listener) => null;
    }
    private sealed class TestCredentials : IMediaCredentialResolver
    {
        public bool IsConfigured => true;
        public Task<MediaCredential> ResolveAsync(Principal principal, CancellationToken ct) =>
            Task.FromResult(new MediaCredential((principal.UserId == UserA ? ProviderA : ProviderB).ToString("N"),
                "abcdefghijklmnopqrstuvwxyz0123456789"));
    }
    private sealed class MutableIdentity : ICurrentPrincipal
    {
        public Principal Current { get; set; } = new(UserA, Household, Device, [], Session);
        public ValueTask<Principal?> GetAsync(CancellationToken ct) => ValueTask.FromResult<Principal?>(Current);
    }
    private sealed class MutableAuthorizer : IResourceAuthorizer
    {
        public bool Allowed { get; set; } = true;
        public List<(OwnerScope Scope, string Operation)> Calls { get; } = [];
        public ValueTask<bool> AuthorizeAsync(Principal principal, OwnerScope scope, string operation,
            Guid? resourceId, CancellationToken ct)
        {
            Calls.Add((scope, operation));
            return ValueTask.FromResult(Allowed && principal.HouseholdId == scope.HouseholdId);
        }
    }
    private sealed class TestClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
    private sealed class ProviderHandler : HttpMessageHandler
    {
        public Guid ServerId { get; set; } = Server;
        public bool LibraryVisible { get; set; } = true;
        public int AuthenticatedRequests { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/System/Info/Public")
                return Json(new { Version = "12.4", Id = ServerId.ToString("N"), StartupWizardCompleted = true });
            if (!request.Headers.Contains("Authorization")) return new(HttpStatusCode.Unauthorized);
            AuthenticatedRequests++;
            if (path == "/Users/Me") return Json(new { Id = ProviderA, Policy = new { IsAdministrator = false, IsDisabled = false } });
            if (path == "/UserViews")
                return Json(new { Items = LibraryVisible ? new[] { new { Id = Library, Name = "Shared fixture" } } : [],
                    TotalRecordCount = LibraryVisible ? 1 : 0 });
            if (path.EndsWith("/Ancestors", StringComparison.Ordinal))
                return Json(new[] { new { Id = Library, Name = "Shared fixture" } });
            if (path == "/Items")
                return Json(new { Items = new[] { new { Id = Item, Name = "Fixture", Type = "Movie", RunTimeTicks = 20000000L,
                    UserData = new { PlaybackPositionTicks = 0L } } }, TotalRecordCount = 1 });
            if (path.EndsWith("/PlaybackInfo", StringComparison.Ordinal))
                return Json(new { MediaSources = new[] { new { Id = Item.ToString("N"), Protocol = "File", Container = "mp4",
                    SupportsDirectPlay = true, SupportsTranscoding = false, RequiresOpening = false } } });
            if (path.EndsWith("/UserData", StringComparison.Ordinal))
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                return Json(new { PlaybackPositionTicks = body.RootElement.GetProperty("playbackPositionTicks").GetInt64() });
            }
            if (path.EndsWith("/stream", StringComparison.Ordinal) || path.EndsWith("/Download", StringComparison.Ordinal))
            {
                var range = request.Headers.Range?.Ranges.SingleOrDefault();
                var response = new HttpResponseMessage(range is null ? HttpStatusCode.OK : HttpStatusCode.PartialContent)
                {
                    Content = new ByteArrayContent(range is null ? Bytes : Bytes[(int)range.From!.Value..((int)range.To!.Value+1)])
                };
                response.Content.Headers.ContentType = new MediaTypeHeaderValue("video/mp4");
                response.Headers.AcceptRanges.Add("bytes");
                if (range is not null)
                    response.Content.Headers.ContentRange = new ContentRangeHeaderValue(range.From!.Value, range.To!.Value, Bytes.Length);
                return response;
            }
            return new(HttpStatusCode.NotFound);
        }
        private static HttpResponseMessage Json(object data) => new(HttpStatusCode.OK) { Content = JsonContent.Create(data) };
    }
}

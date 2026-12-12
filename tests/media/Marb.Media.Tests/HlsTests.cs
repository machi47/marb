using Marb.Contracts;
using Marb.Modules.Media;
using Xunit;

namespace Marb.Media.Tests;

public sealed class HlsTests
{
    private static readonly Guid Item = Guid.Parse("6aad1a12-2fa4-4a42-8046-d0a0b2ba0001");
    private static readonly Uri Origin = new("http://jellyfin:8096/");
    private static Uri Master => new(Origin, "/videos/" + Item.ToString("N") + "/master.m3u8");

    [Fact]
    public void RelativeVariantsAndSegmentsAreBoundToSameItem()
    {
        var route = HlsRoutes.Validate(Origin, Master, "main.m3u8?api_key=secret&SegmentLength=6", Item);
        Assert.Contains("main.m3u8", route);
        Assert.Contains("SegmentLength=6", route);
        Assert.DoesNotContain("secret", route);
        Assert.Contains("/hls1/main/0.ts", HlsRoutes.Validate(Origin, Master, "hls1/main/0.ts", Item));
    }

    [Theory]
    [InlineData("https://outside.example/video.m3u8")]
    [InlineData("//outside.example/video.m3u8")]
    [InlineData("/System/Info")]
    [InlineData("/Videos/00000000000000000000000000000001/main.m3u8")]
    [InlineData("main.m3u8?ItemId=00000000000000000000000000000001")]
    [InlineData("main.m3u8?userId=00000000000000000000000000000001")]
    [InlineData("main.m3u8?LiveStreamId=evil")]
    [InlineData("hls1/main/%2e%2e/admin")]
    [InlineData("main.m3u8#fragment")]
    public void ForeignOrOverridingRoutesAreDenied(string value) =>
        Assert.Throws<MarbException>(() => HlsRoutes.Validate(Origin, Master, value, Item));

    [Fact]
    public void PlaylistRewritesUriAttributesAndLines()
    {
        const string playlist = "#EXTM3U\n#EXT-X-MAP:URI=\"hls1/main/init.mp4\"\n#EXTINF:6,\nhls1/main/0.mp4\n";
        var routes = new List<string>();
        var rewritten = HlsRoutes.Rewrite(playlist, uri => {
            routes.Add(HlsRoutes.Validate(Origin, Master, uri, Item));
            return "/api/v1/media/streams/opaque-" + routes.Count;
        });
        Assert.Equal(2, routes.Count);
        Assert.Contains("URI=\"/api/v1/media/streams/opaque-1\"", rewritten);
        Assert.Contains("\n/api/v1/media/streams/opaque-2\n", rewritten);
        Assert.DoesNotContain("hls1/main", rewritten);
    }
    [Theory]
    [InlineData("#EXTM3U\n#EXT-X-KEY:METHOD=AES-128,URI=\"key\"")]
    [InlineData("#EXTM3U\n#EXT-X-MAP:URI=unquoted")]
    [InlineData("<html>error</html>")]
    public void UnsupportedPlaylistsFailClosed(string text) =>
        Assert.Throws<MarbException>(() => HlsRoutes.Rewrite(text, _ => "ignored"));
}

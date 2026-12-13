using System.Net;
using System.Net.Http.Headers;
using Marb.Contracts;
using Marb.Modules.Media;
using Xunit;

namespace Marb.Media.Tests;

public sealed class RangeTests
{
    [Theory]
    [InlineData("bytes=0-15", 0, 15, 100)]
    [InlineData("bytes=95-150", 95, 99, 100)]
    [InlineData("bytes=95-", 95, 99, 100)]
    [InlineData("bytes=-5", 95, 99, 100)]
    [InlineData("bytes=-150", 0, 99, 100)]
    public void ExactRangeAccepted(string range, long first, long last, long length)
    {
        using var response = Partial(first, last, length);
        MediaRange.Validate(MediaRange.Parse(range), response);
    }

    [Theory]
    [InlineData("bytes=0-15,20-30")]
    [InlineData("bytes=15-0")]
    [InlineData("bytes=-0")]
    [InlineData("items=0-5")]
    [InlineData("bytes=-")]
    public void InvalidClientRangeRejected(string range) =>
        Assert.Throws<MarbException>(() => MediaRange.Parse(range));

    [Fact]
    public void UpstreamCannotIgnoreOrShiftRange()
    {
        using var ignored = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[100]) };
        Assert.Throws<MarbException>(() => MediaRange.Validate(MediaRange.Parse("bytes=0-5"), ignored));
        using var shifted = Partial(1, 6, 100);
        Assert.Throws<MarbException>(() => MediaRange.Validate(MediaRange.Parse("bytes=0-5"), shifted));
        using var wrongLength = Partial(0, 5, 100);
        wrongLength.Content.Headers.ContentLength = 5;
        Assert.Throws<MarbException>(() => MediaRange.Validate(MediaRange.Parse("bytes=0-5"), wrongLength));
        using var unsolicited = Partial(0, 5, 100);
        Assert.Throws<MarbException>(() => MediaRange.Validate(null, unsolicited));
    }

    [Fact]
    public void UnsatisfiedRangeRequiresKnownResourceLength()
    {
        using var response = new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable)
            { Content = new ByteArrayContent([]) };
        response.Content.Headers.ContentRange = new ContentRangeHeaderValue(100);
        MediaRange.Validate(MediaRange.Parse("bytes=100-"), response);
        Assert.Throws<MarbException>(() => MediaRange.Validate(MediaRange.Parse("bytes=0-"), response));
        response.Content.Headers.ContentRange = null;
        Assert.Throws<MarbException>(() => MediaRange.Validate(MediaRange.Parse("bytes=100-"), response));
    }

    private static HttpResponseMessage Partial(long first, long last, long length)
    {
        var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
            { Content = new ByteArrayContent(new byte[checked((int)(last - first + 1))]) };
        response.Content.Headers.ContentRange = new ContentRangeHeaderValue(first, last, length);
        return response;
    }
}

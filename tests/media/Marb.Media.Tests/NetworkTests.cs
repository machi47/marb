using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Marb.Contracts;
using Marb.Modules.Imports;
using Xunit;

namespace Marb.Media.Tests;

public sealed class NetworkTests
{
    [Theory]
    [InlineData("127.0.0.1")] [InlineData("0.0.0.0")] [InlineData("10.1.2.3")]
    [InlineData("172.16.0.1")] [InlineData("172.31.255.255")] [InlineData("192.168.1.1")]
    [InlineData("100.64.0.1")] [InlineData("169.254.169.254")] [InlineData("192.0.0.8")]
    [InlineData("192.0.2.1")] [InlineData("198.18.0.1")] [InlineData("198.51.100.1")]
    [InlineData("203.0.113.1")] [InlineData("224.0.0.1")] [InlineData("255.255.255.255")]
    [InlineData("::1")] [InlineData("::")] [InlineData("::ffff:127.0.0.1")]
    [InlineData("fe80::1")] [InlineData("fc00::1")] [InlineData("ff02::1")]
    [InlineData("2001:db8::1")] [InlineData("2002:7f00:1::1")] [InlineData("64:ff9b::7f00:1")]
    public void PrivateAndSpecialAddressesAreDenied(string ip) =>
        Assert.False(PublicNetwork.IsPublic(IPAddress.Parse(ip)));

    [Theory]
    [InlineData("1.1.1.1")] [InlineData("8.8.8.8")] [InlineData("2606:4700:4700::1111")]
    public void PublicAddressesAreAllowed(string ip) => Assert.True(PublicNetwork.IsPublic(IPAddress.Parse(ip)));

    [Theory]
    [InlineData("file:///etc/passwd")] [InlineData("ftp://example.com/media")]
    [InlineData("https://localhost/a")] [InlineData("https://localhost./a")]
    [InlineData("https://127.0.0.1/a")] [InlineData("https://2130706433/a")]
    [InlineData("https://0x7f000001/a")] [InlineData("https://[::ffff:127.0.0.1]/")]
    [InlineData("https://169.254.169.254/latest/meta-data")]
    [InlineData("https://user:password@example.com/a")] [InlineData("https://example.com:8443/a")]
    [InlineData("http://example.com/a")] [InlineData("https://foo.internal/a")]
    [InlineData("https://example.com/a#fragment")] [InlineData("https://example.com\\evil")]
    public void UnsafeUrlsAreDenied(string value) => Assert.Throws<MarbException>(() => PublicNetwork.Parse(value));

    [Fact]
    public void MixedDnsAnswersAreDenied() =>
        Assert.Throws<MarbException>(() => PublicNetwork.CheckAnswers([IPAddress.Parse("8.8.8.8"), IPAddress.Loopback]));

    [Fact]
    public void RelativeRedirectRetainsOriginButDowngradeAndPrivateAreDenied()
    {
        var start = PublicNetwork.Parse("https://example.com/folder/file");
        Assert.Equal("https://example.com/media", PublicNetwork.Redirect(start, new Uri("../media", UriKind.Relative), false).AbsoluteUri);
        Assert.Throws<MarbException>(() => PublicNetwork.Redirect(start, new Uri("http://example.com/media"), true));
        Assert.Throws<MarbException>(() => PublicNetwork.Redirect(start, new Uri("https://192.168.0.1/media"), false));
    }

    [Fact]
    public async Task BoundedDownloadVerifiesHashAndRedirect()
    {
        byte[] media = [0,0,0,24,102,116,121,112,105,115,111,109,0,0,0,0,1,2,3,4];
        var digest = Convert.ToHexStringLower(SHA256.HashData(media));
        using var handler = new SequenceHandler(
            () => new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri("/second", UriKind.Relative) } },
            () => Media(media));
        using var client = new HttpClient(handler);
        var path = TempPath();
        try
        {
            var result = await new BoundedDownload().DownloadAsync(new Uri("https://example.com/first"), path,
                100, digest, false, (_, _) => Task.CompletedTask, TestContext.Current.CancellationToken, client);
            Assert.Equal(media.Length, result.Bytes);
            Assert.Equal(digest, result.Sha256);
            Assert.Equal(".mp4", result.Extension);
            Assert.Equal(media, await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken));
            Assert.Equal(2, handler.Requests.Count);
            Assert.Equal("/second", handler.Requests[1].AbsolutePath);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task RedirectToPrivateIsRejectedBeforeSecondRequest()
    {
        using var handler = new SequenceHandler(() => new HttpResponseMessage(HttpStatusCode.Redirect)
            { Headers = { Location = new Uri("https://127.0.0.1/admin") } });
        using var client = new HttpClient(handler);
        var path = TempPath();
        try
        {
            var e = await Assert.ThrowsAsync<MarbException>(() => new BoundedDownload().DownloadAsync(
                new Uri("https://example.com/file"), path, 100, null, false, (_, _) => Task.CompletedTask,
                TestContext.Current.CancellationToken, client));
            Assert.Equal("import_url_blocked", e.Code);
            Assert.Single(handler.Requests);
            Assert.False(File.Exists(path));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task OverLimitAndWrongHashFail()
    {
        byte[] media = [0,0,0,24,102,116,121,112,105,115,111,109,0,0,0,0,1,2,3,4];
        foreach (var scenario in new[] {(Limit: 16L, Hash: (string?)null, Code: "import_size_limit"),
            (Limit: 100L, Hash: new string('0', 64), Code: "import_hash_mismatch")})
        {
            using var handler = new SequenceHandler(() => Media(media));
            using var client = new HttpClient(handler);
            var path = TempPath();
            try
            {
                var error = await Assert.ThrowsAsync<MarbException>(() => new BoundedDownload().DownloadAsync(
                    new Uri("https://example.com/file"), path, scenario.Limit, scenario.Hash, false,
                    (_, _) => Task.CompletedTask, TestContext.Current.CancellationToken, client));
                Assert.Equal(scenario.Code, error.Code);
            }
            finally { File.Delete(path); }
        }
    }

    [Fact]
    public async Task UnknownLengthCannotExceedBudgetAndCancellationIsCooperative()
    {
        var ct = TestContext.Current.CancellationToken;
        var data = new byte[4096];
        foreach (bool cancel in new[] { false, true })
        {
            using var handler = new SequenceHandler(() => new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new UnknownLengthContent(data) });
            using var client = new HttpClient(handler);
            using var source = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var path = TempPath();
            try
            {
                if (cancel)
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new BoundedDownload().DownloadAsync(
                        new Uri("https://example.com/file"), path, 8192, null, false,
                        (_, token) => { source.Cancel(); token.ThrowIfCancellationRequested(); return Task.CompletedTask; },
                        source.Token, client));
                else
                    Assert.Equal("import_size_limit", (await Assert.ThrowsAsync<MarbException>(() =>
                        new BoundedDownload().DownloadAsync(new Uri("https://example.com/file"), path, 64, null, false,
                            (_, _) => Task.CompletedTask, source.Token, client))).Code);
            }
            finally { File.Delete(path); }
        }
    }

    [Fact]
    public void HtmlAndEmptyInputsAreNotMedia()
    {
        Assert.Throws<MarbException>(() => BoundedDownload.Identify("<html>error</html>"u8));
        Assert.Throws<MarbException>(() => BoundedDownload.Identify([]));
    }

    private static string TempPath() => Path.Combine(Path.GetTempPath(), "marb-media-test-" + Guid.NewGuid().ToString("N"));
    private static HttpResponseMessage Media(byte[] bytes) => new(HttpStatusCode.OK)
        { Content = new ByteArrayContent(bytes) { Headers = { ContentType = new MediaTypeHeaderValue("video/mp4") } } };
    private sealed class SequenceHandler(params Func<HttpResponseMessage>[] responses) : HttpMessageHandler
    {
        private int index;
        public List<Uri> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Requests.Add(request.RequestUri!);
            if (index >= responses.Length) throw new InvalidOperationException("Unexpected request.");
            return Task.FromResult(responses[index++]());
        }
    }
    private sealed class UnknownLengthContent(byte[] data) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            stream.WriteAsync(data).AsTask();
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
        protected override Task<Stream> CreateContentReadStreamAsync() => Task.FromResult<Stream>(new MemoryStream(data));
    }
}

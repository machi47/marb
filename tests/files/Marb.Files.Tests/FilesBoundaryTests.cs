using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Marb.Contracts;
using Marb.Modules.Files;
using Xunit;

public sealed class FilesBoundaryTests
{
    [Theory]
    [InlineData("..")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("x%2fy")]
    [InlineData("NUL.txt")]
    [InlineData("x.")]
    [InlineData("e\u0301")]
    [InlineData(".marb-staging")]
    [InlineData(".marb-trash")]
    [InlineData(".MARB-TRASH")]
    [InlineData(".MARB-SYNC-test")]
    [InlineData("x\u202ey")]
    public void UnsafeNamesRejected(string name)=>Assert.Throws<MarbException>(()=>DrivePath.Name(name));

    [Fact]
    public void PortableNamesAndEncoding()
    {
        Assert.Equal("é.txt",DrivePath.Name("é.txt"));
        Assert.Equal("dir/%C3%A9%20file.txt",DrivePath.Encode("dir/é file.txt"));
        Assert.Equal(DrivePath.CollisionKey("a.txt"),DrivePath.CollisionKey("A.TXT"));
        Assert.Throws<MarbException>(()=>DrivePath.Validate("a//b"));
        Assert.Throws<MarbException>(()=>DrivePath.Name(new string('é',128)));
    }
    [Fact]
    public void RangeResponseMustMatchRequestedBytesAndVersion()
    {
        using var response=new HttpResponseMessage(HttpStatusCode.PartialContent){Content=new ByteArrayContent(new byte[3])};
        var tag=new EntityTagHeaderValue("\"v1\"");response.Headers.ETag=tag;
        response.Content.Headers.ContentRange=new ContentRangeHeaderValue(2,4,10);
        FilesModule.ValidateDownload(response,new RangeHeaderValue(2,4),tag,10);
        Assert.Throws<MarbException>(()=>FilesModule.ValidateDownload(response,new RangeHeaderValue(3,5),tag,10));
        Assert.Throws<MarbException>(()=>FilesModule.ValidateDownload(response,new RangeHeaderValue(2,4),new EntityTagHeaderValue("\"v2\""),10));
        response.Content.Headers.ContentRange=new ContentRangeHeaderValue(7,9,10);
        FilesModule.ValidateDownload(response,new RangeHeaderValue(null,3),tag,10);
        response.Content.Headers.ContentEncoding.Add("gzip");
        Assert.Throws<MarbException>(()=>FilesModule.ValidateDownload(response,new RangeHeaderValue(null,3),tag,10));
    }
    [Fact]
    public async Task ProviderScopeAndMetadata()
    {
        var account=new NextcloudAccount(new Uri("https://fixture.invalid/"),"synthetic","not-a-real-password");
        const string xml="""
        <d:multistatus xmlns:d="DAV:" xmlns:oc="http://owncloud.org/ns">
          <d:response><d:href>/remote.php/dav/files/synthetic/</d:href><d:propstat><d:prop><d:resourcetype><d:collection/></d:resourcetype><oc:fileid>1</oc:fileid><d:getetag>"root"</d:getetag></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response>
          <d:response><d:href>/remote.php/dav/files/synthetic/a.txt</d:href><d:propstat><d:prop><d:resourcetype/><oc:fileid>2</oc:fileid><d:getcontentlength>5</d:getcontentlength><d:getetag>"v1"</d:getetag></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response>
        </d:multistatus>
        """;
        using var client=new HttpClient(new Handler(xml));
        var files=await new NextcloudDav(client).ListAsync(account,"",CancellationToken.None);
        Assert.Single(files);Assert.Equal("a.txt",files[0].Path);Assert.Equal(5L,files[0].Size);
        using var hostile=new HttpClient(new Handler(xml.Replace("/files/synthetic/a.txt","/files/other/a.txt")));
        await Assert.ThrowsAsync<MarbException>(()=>new NextcloudDav(hostile).ListAsync(account,"",CancellationToken.None));
    }
    [Fact]
    public void HistoricalRevisionUsesRawNumericTag()
    {
        using var response=new HttpResponseMessage(HttpStatusCode.OK){Content=new ByteArrayContent(new byte[5])};
        response.Headers.TryAddWithoutValidation("ETag","1234567890");
        VersionService.ValidateVersionDownload(response,null,"1234567890",5);
        Assert.Throws<MarbException>(()=>VersionService.ValidateVersionDownload(response,null,"1234567891",5));
        Assert.Throws<MarbException>(()=>VersionService.ValidateVersionDownload(response,null,"\"1234567890\"",5));
        response.StatusCode=HttpStatusCode.PartialContent;
        response.Content=new ByteArrayContent(new byte[3]);
        response.Content.Headers.ContentRange=new ContentRangeHeaderValue(2,4,5);
        VersionService.ValidateVersionDownload(response,new RangeHeaderValue(2,null),"1234567890",5);
        Assert.Throws<MarbException>(()=>VersionService.ValidateVersionDownload(response,new RangeHeaderValue(1,null),"1234567890",5));
    }
    [Fact]
    public async Task HiddenProviderCollectionsNeverAppearInListing()
    {
        var account=new NextcloudAccount(new Uri("https://fixture.invalid/"),"synthetic","not-a-real-password");
        const string xml="""
        <d:multistatus xmlns:d="DAV:" xmlns:oc="http://owncloud.org/ns">
          <d:response><d:href>/remote.php/dav/files/synthetic/</d:href><d:propstat><d:prop><d:resourcetype><d:collection/></d:resourcetype><oc:fileid>1</oc:fileid></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response>
          <d:response><d:href>/remote.php/dav/files/synthetic/.marb-trash/</d:href><d:propstat><d:prop><d:resourcetype><d:collection/></d:resourcetype><oc:fileid>2</oc:fileid></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response>
          <d:response><d:href>/remote.php/dav/files/synthetic/.marb-staging/</d:href><d:propstat><d:prop><d:resourcetype><d:collection/></d:resourcetype><oc:fileid>3</oc:fileid></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response>
          <d:response><d:href>/remote.php/dav/files/synthetic/visible.txt</d:href><d:propstat><d:prop><d:resourcetype/><oc:fileid>4</oc:fileid><d:getcontentlength>5</d:getcontentlength></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response>
        </d:multistatus>
        """;
        using var client=new HttpClient(new Handler(xml));
        var files=await new NextcloudDav(client).ListAsync(account,"",CancellationToken.None);
        Assert.Equal("visible.txt",Assert.Single(files).Path);
    }
    private sealed class Handler(string xml):HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        {
            Assert.Equal("PROPFIND",request.Method.Method);
            Assert.Equal("fixture.invalid",request.RequestUri!.Host);
            Assert.Equal("Basic",request.Headers.Authorization?.Scheme);
            Assert.Equal("1",request.Headers.GetValues("Depth").Single());
            return Task.FromResult(new HttpResponseMessage((HttpStatusCode)207){Content=new StringContent(xml,Encoding.UTF8,"application/xml")});
        }
    }
}

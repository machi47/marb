using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Marb.Contracts;
using Marb.Modules.Photos;
using Xunit;

public sealed class OriginalReadTests
{
    private static readonly byte[] Bytes=[1,2,3,4,5,6,7,8];
    private static readonly PhotoStart Original=new("a.jpg","image/jpeg",Bytes.Length,
        Convert.ToHexStringLower(SHA256.HashData(Bytes)),DateTimeOffset.UtcNow,DateTimeOffset.UtcNow);

    [Fact]
    public void NormalizesOpenEndedAndSuffixRanges()
    {
        Assert.Equal(new PhotoByteRange(2,7),PhotoMediaRules.Normalize(new RangeHeaderValue(2,null),8)!.Value);
        Assert.Equal(new PhotoByteRange(5,7),PhotoMediaRules.Normalize(new RangeHeaderValue(null,3),8)!.Value);
        Assert.Equal(new PhotoByteRange(0,7),PhotoMediaRules.Normalize(new RangeHeaderValue(null,100),8)!.Value);
        Assert.Null(PhotoMediaRules.Normalize(new RangeHeaderValue(8,null),8));
        using var unsat=PhotoMediaRules.Unsatisfiable(8);
        Assert.Equal(HttpStatusCode.RequestedRangeNotSatisfiable,unsat.StatusCode);
        Assert.Equal("bytes */8",unsat.Content.Headers.ContentRange!.ToString());
    }

    [Fact]
    public async Task ExactRangeAndLengthRequired()
    {
        using var partial=new HttpResponseMessage(HttpStatusCode.PartialContent){Content=new ByteArrayContent(Bytes[2..5])};
        partial.Content.Headers.ContentRange=new ContentRangeHeaderValue(2,4,8);
        PhotoMediaRules.ConfirmOriginal(partial,Original,new(2,4));
        Assert.Equal(PhotoMediaRules.OriginalTag(Original.Sha256),partial.Headers.ETag!.Tag);
        await using var output=new MemoryStream();
        await PhotoMediaRules.CopyAsync(partial.Content,output,3,CancellationToken.None);
        Assert.Equal(Bytes[2..5],output.ToArray());
        partial.Content.Headers.ContentRange=new ContentRangeHeaderValue(2,4,9);
        Assert.Throws<MarbException>(()=>PhotoMediaRules.ConfirmOriginal(partial,Original,new(2,4)));
        using var full=new HttpResponseMessage(HttpStatusCode.OK){Content=new ByteArrayContent(Bytes)};
        Assert.Throws<MarbException>(()=>PhotoMediaRules.ConfirmOriginal(full,Original,new(2,4)));
        PhotoMediaRules.ConfirmOriginal(full,Original,null);
        full.Content.Headers.ContentEncoding.Add("gzip");
        Assert.Throws<MarbException>(()=>PhotoMediaRules.ConfirmOriginal(full,Original,null));
        using var shortContent=new ByteArrayContent([1,2]);
        shortContent.Headers.ContentLength=4;
        await Assert.ThrowsAsync<MarbException>(()=>PhotoMediaRules.CopyAsync(shortContent,Stream.Null,4,CancellationToken.None));
        using var longContent=new ByteArrayContent([1,2,3,4]);
        longContent.Headers.ContentLength=2;
        await Assert.ThrowsAsync<MarbException>(()=>PhotoMediaRules.CopyAsync(longContent,Stream.Null,2,CancellationToken.None));
    }
}

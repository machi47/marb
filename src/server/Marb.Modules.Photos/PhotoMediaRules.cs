using System.Net;
using System.Net.Http.Headers;
using Marb.Contracts;

namespace Marb.Modules.Photos;

internal readonly record struct PhotoByteRange(long Start,long End)
{
    public long Length=>checked(End-Start+1);
    public RangeHeaderValue Header=>new(Start,End);
}

internal static class PhotoMediaRules
{
    public static string OriginalTag(string sha256)=>"\"sha256-"+sha256+"\"";
    public static PhotoByteRange? Normalize(RangeHeaderValue requested,long total)
    {
        if(total<=0||!requested.Unit.Equals("bytes",StringComparison.OrdinalIgnoreCase)||requested.Ranges.Count!=1)
            throw PhotoErrors.Invalid("Only one valid byte range is supported.");
        var item=requested.Ranges.Single();
        if(item.From is long start)
        {
            if(start<0||item.To is long end&&end<start)throw PhotoErrors.Invalid("Invalid byte range.");
            if(start>=total)return null;
            return new(start,Math.Min(item.To??(total-1),total-1));
        }
        if(item.To is not long suffix||suffix<=0)throw PhotoErrors.Invalid("Invalid suffix range.");
        return new(total-Math.Min(total,suffix),total-1);
    }
    public static HttpResponseMessage Unsatisfiable(long total)
    {
        var response=new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable)
        {Content=new ByteArrayContent([])};
        response.Content.Headers.ContentRange=new ContentRangeHeaderValue(total);
        return response;
    }
    public static void ConfirmOriginal(HttpResponseMessage response,PhotoStart source,PhotoByteRange? range)
    {
        var headers=response.Content.Headers;
        var expected=range?.Length??source.Size;
        var mime=headers.ContentType?.MediaType??"application/octet-stream";
        if(headers.ContentEncoding.Any(x=>!x.Equals("identity",StringComparison.OrdinalIgnoreCase))||
           !(mime.Equals(source.MimeType,StringComparison.OrdinalIgnoreCase)||
             mime.Equals("application/octet-stream",StringComparison.OrdinalIgnoreCase))||
           headers.ContentLength is long actual&&actual!=expected)
            throw PhotoErrors.Unavailable("Provider original representation differs from the verified record.");
        if(range is PhotoByteRange selected)
        {
            var cr=headers.ContentRange;
            if(response.StatusCode!=HttpStatusCode.PartialContent||cr is null||
               !cr.Unit.Equals("bytes",StringComparison.OrdinalIgnoreCase)||cr.From!=selected.Start||
               cr.To!=selected.End||cr.Length!=source.Size)
                throw PhotoErrors.Unavailable("Provider returned an inconsistent byte range.");
        }
        else if(response.StatusCode!=HttpStatusCode.OK||headers.ContentRange is not null)
            throw PhotoErrors.Unavailable("Provider did not return a complete original.");
        // This is the immutable catalog representation tag, not a claim that external
        // modifications to the provider were rehashed here. Restore clients still hash all bytes.
        response.Headers.ETag=new EntityTagHeaderValue(OriginalTag(source.Sha256));
        headers.ContentLength=expected;
        response.Headers.AcceptRanges.Clear();
        response.Headers.AcceptRanges.Add("bytes");
    }
    public static async Task CopyAsync(HttpContent content,Stream destination,long limit,CancellationToken ct)
    {
        var expected=content.Headers.ContentLength;
        if(limit<=0||expected is long declared&&(declared<0||declared>limit))
            throw PhotoErrors.Unavailable("Provider media exceeds configured response bounds.");
        await using var input=await content.ReadAsStreamAsync(ct);
        var buffer=new byte[65536];long total=0;
        int count;
        while((count=await input.ReadAsync(buffer,ct))!=0)
        {
            if(count>limit-total||expected.HasValue&&count>expected.Value-total)
                throw PhotoErrors.Unavailable("Provider media exceeds its declared bounds.");
            await destination.WriteAsync(buffer.AsMemory(0,count),ct);total+=count;
        }
        if(expected.HasValue&&expected.Value!=total)
            throw PhotoErrors.Unavailable("Provider media ended before the declared length.");
    }
}

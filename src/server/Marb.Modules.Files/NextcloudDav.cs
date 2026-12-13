using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using Marb.Contracts;

namespace Marb.Modules.Files;

public sealed record NextcloudAccount(Uri BaseUri, string User, string Password)
{
    public override string ToString()=>"[REDACTED Nextcloud account]";
}
public sealed record DavItem(string Path, string ProviderId, bool Directory, long? Size, string? ETag,
    DateTimeOffset? Modified, string? OriginalLocation = null, DateTimeOffset? Deleted = null,
    string? Owner = null, string? MountType = null);

/// <summary>Internal-only adapter. No provider credentials, hrefs or IDs belong in public DTOs.</summary>
public sealed class NextcloudDav(HttpClient http)
{
    public const string Version = "33.0.12";
    private static readonly XNamespace D = "DAV:", O = "http://owncloud.org/ns", N = "http://nextcloud.org/ns";
    private static readonly XName[] Properties = [D+"resourcetype", D+"getcontentlength", D+"getetag",
        D+"getlastmodified", O+"fileid", N+"trashbin-filename", N+"trashbin-original-location", N+"trashbin-deletion-time", O+"owner-id", N+"mount-type"];
    private const int MaxItems = 4096;

    internal static Uri Endpoint(NextcloudAccount a, string relative)
    {
        if (!a.BaseUri.IsAbsoluteUri || a.BaseUri.UserInfo.Length != 0 || a.BaseUri.Query.Length != 0 ||
            a.BaseUri.Fragment.Length != 0 || a.BaseUri.Scheme is not ("https" or "http") ||
            !a.BaseUri.AbsolutePath.EndsWith('/') || a.User.Contains(':'))
            throw new InvalidOperationException("Invalid Nextcloud configuration.");
        return new Uri(a.BaseUri, relative);
    }
    private static string DavRoot(NextcloudAccount a, string collection) =>
        "remote.php/dav/" + collection + "/" + Uri.EscapeDataString(a.User);
    internal static Uri FileUri(NextcloudAccount a, string path) =>
        Endpoint(a, DavRoot(a, "files") + "/" + DrivePath.Encode(DrivePath.Validate(path)));
    private static Uri StageUri(NextcloudAccount a, Guid? id = null) =>
        Endpoint(a, DavRoot(a,"files") + "/" + DrivePath.Stage + (id is null ? "" : "/" + id.Value.ToString("N")));

    private static HttpRequestMessage Request(NextcloudAccount a, string method, Uri uri)
    {
        if (!string.Equals(uri.GetLeftPart(UriPartial.Authority), a.BaseUri.GetLeftPart(UriPartial.Authority),
            StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Provider origin mismatch.");
        var request = new HttpRequestMessage(new HttpMethod(method), uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes(a.User + ":" + a.Password)));
        request.Headers.AcceptEncoding.ParseAdd("identity");
        return request;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        try
        {
            return await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (HttpRequestException)
        {
            throw new MarbException(503, "files_provider_unavailable", "File provider is unavailable.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new MarbException(503, "files_provider_timeout", "File provider timed out.");
        }
    }

    internal static void Ensure(HttpResponseMessage r, params int[] allowed)
    {
        if (allowed.Contains((int)r.StatusCode)) return;
        var status = (int)r.StatusCode;
        throw status switch
        {
            404 => new MarbException(404, "files_not_found", "File or folder not found."),
            409 or 412 or 423 => new MarbException(409, "files_conflict", "File state changed or operation conflicts."),
            413 => new MarbException(413, "files_too_large", "Provider upload limit exceeded."),
            429 or 507 => new MarbException(429, "files_provider_capacity", "Provider capacity or rate limit exceeded."),
            416 => new MarbException(416, "files_range_invalid", "Requested range is unavailable."),
            // Provider credentials are not Marb identity; don't prompt client to reauthenticate on upstream 401.
            _ => new MarbException(503, "files_provider_error", "File provider could not complete the operation.")
        };
    }

    public async Task<bool> IsCompatibleAsync(Uri origin, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, new Uri(origin,"status.php"));
        req.Headers.AcceptEncoding.ParseAdd("identity");
        using var res = await SendAsync(req, ct);
        Ensure(res, 200);
        if (res.Content.Headers.ContentLength is > 65536) return false;
        await using var stream = await res.Content.ReadAsStreamAsync(ct);
        var buffer = new byte[65537];
        var length = await stream.ReadAtLeastAsync(buffer, buffer.Length, false, ct);
        if (length == buffer.Length) return false;
        using var document = JsonDocument.Parse(buffer.AsMemory(0, length));
        return document.RootElement.TryGetProperty("versionstring", out var version) &&
            version.GetString() == Version &&
            document.RootElement.TryGetProperty("installed", out var installed) && installed.ValueKind == JsonValueKind.True &&
            document.RootElement.TryGetProperty("maintenance", out var maintenance) && maintenance.ValueKind == JsonValueKind.False &&
            document.RootElement.TryGetProperty("needsDbUpgrade", out var upgrade) && upgrade.ValueKind == JsonValueKind.False;
    }

    internal static string DecodeHref(NextcloudAccount a, Uri root, string href, bool internalPaths)
    {
        if (!Uri.TryCreate(a.BaseUri, href, out var uri) ||
            !string.Equals(uri.GetLeftPart(UriPartial.Authority), root.GetLeftPart(UriPartial.Authority),
                StringComparison.OrdinalIgnoreCase) || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new MarbException(503, "files_invalid_provider_response", "Provider returned an invalid file reference.");
        var prefix = root.AbsolutePath.TrimEnd('/');
        var actual = uri.AbsolutePath.TrimEnd('/');
        if (actual == prefix) return "";
        if (!actual.StartsWith(prefix + "/", StringComparison.Ordinal))
            throw new MarbException(503, "files_invalid_provider_response", "Provider returned an out-of-scope reference.");
        var segments = actual[(prefix.Length + 1)..].Split('/').Select(Uri.UnescapeDataString).ToArray();
        if (segments.Any(s => s.Contains('/') || s.Contains('\\') || s.Contains('%') || s is "." or ".."))
            throw new MarbException(503, "files_invalid_provider_response", "Provider returned an unsafe reference.");
        if (!internalPaths && !DrivePath.IsInternal(segments[0]))
            foreach (var segment in segments) DrivePath.Name(segment);
        return string.Join("/", segments);
    }

    private async Task<IReadOnlyList<DavItem>> MultiStatusAsync(NextcloudAccount a, HttpRequestMessage request,
        Uri root, bool internalPaths, CancellationToken ct)
    {
        using var response = await SendAsync(request, ct);
        Ensure(response, 207);
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var reader = XmlReader.Create(stream, new XmlReaderSettings {
            Async = true, DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 8 * 1024 * 1024
        });
        XDocument doc;
        try { doc = await XDocument.LoadAsync(reader, LoadOptions.None, ct); }
        catch (XmlException) { throw new MarbException(503, "files_invalid_provider_response", "Invalid DAV response."); }
        if (doc.Root?.Name != D+"multistatus") throw new MarbException(503, "files_invalid_provider_response", "Invalid DAV response.");
        var result = new List<DavItem>();
        foreach (var item in doc.Root.Elements(D+"response"))
        {
            ct.ThrowIfCancellationRequested();
            if (result.Count >= MaxItems) throw new MarbException(413, "files_listing_limit", "Folder or search exceeds the provider response limit.");
            var href = (string?)item.Element(D+"href") ?? throw new MarbException(503, "files_invalid_provider_response", "Missing DAV reference.");
            var props = item.Elements(D+"propstat").Where(p => ((string?)p.Element(D+"status"))?.Split(' ').ElementAtOrDefault(1) == "200")
                .SelectMany(p => p.Element(D+"prop")?.Elements() ?? Enumerable.Empty<XElement>()).ToLookup(p=>p.Name);
            var path = DecodeHref(a, root, href, internalPaths);
            if (!internalPaths && path.Length>0 && DrivePath.IsInternal(path.Split('/')[0])) continue;
            if (!props.Contains(D+"resourcetype")) throw new MarbException(503, "files_invalid_provider_response", "Missing DAV resource type.");
            var id = (string?)props[O+"fileid"].FirstOrDefault() ?? "";
            var etag = (string?)props[D+"getetag"].FirstOrDefault();
            long? size = long.TryParse((string?)props[D+"getcontentlength"].FirstOrDefault(), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null;
            DateTimeOffset? modified = DateTimeOffset.TryParse((string?)props[D+"getlastmodified"].FirstOrDefault(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var m) ? m.ToUniversalTime() : null;
            DateTimeOffset? deleted = long.TryParse((string?)props[N+"trashbin-deletion-time"].FirstOrDefault(), out var epoch) &&
                epoch is >= 0 and <= 253402300799 ? DateTimeOffset.FromUnixTimeSeconds(epoch) : null;
            result.Add(new DavItem(path, id, props[D+"resourcetype"].Any(p=>p.Element(D+"collection") is not null),
                size, etag, modified, (string?)props[N+"trashbin-original-location"].FirstOrDefault(), deleted,
                (string?)props[O+"owner-id"].FirstOrDefault(), (string?)props[N+"mount-type"].FirstOrDefault()));
        }
        return result;
    }

    private async Task<IReadOnlyList<DavItem>> PropfindAsync(NextcloudAccount a, Uri uri, Uri root, int depth,
        bool internalPaths, CancellationToken ct)
    {
        using var request = Request(a, "PROPFIND", uri);
        request.Headers.TryAddWithoutValidation("Depth", depth.ToString(CultureInfo.InvariantCulture));
        request.Content = new StringContent(new XElement(D+"propfind", new XElement(D+"prop", Properties.Select(p=>new XElement(p)))).ToString(),
            Encoding.UTF8,"application/xml");
        return await MultiStatusAsync(a, request, root, internalPaths, ct);
    }
    public async Task<DavItem> StatAsync(NextcloudAccount a, string path, CancellationToken ct)
    {
        var entries = await PropfindAsync(a, FileUri(a,path), FileUri(a,""), 0, false, ct);
        if (entries.Count != 1 || entries[0].Path != path || entries[0].ProviderId.Length == 0)
            throw new MarbException(503,"files_invalid_provider_response","Provider returned inconsistent file metadata.");
        return entries[0];
    }
    public async Task<IReadOnlyList<DavItem>> ListAsync(NextcloudAccount a, string folder, CancellationToken ct)
    {
        var entries = await PropfindAsync(a, FileUri(a,folder), FileUri(a,""), 1, false, ct);
        if (!entries.Any(x=>x.Path == folder && x.Directory))
            throw new MarbException(409,"files_not_directory","Expected a folder.");
        var children = entries.Where(x=>x.Path != folder).ToArray();
        if (children.Any(x=>DrivePath.Parent(x.Path) != folder || x.ProviderId.Length == 0))
            throw new MarbException(503,"files_invalid_provider_response","Provider returned unexpected children.");
        return children;
    }
    public async Task<IReadOnlyList<DavItem>> SearchAsync(NextcloudAccount a, string folder, string term, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(term) || term.Length > 120 || term.Any(char.IsControl) || term.Contains('%') || term.Contains('_'))
            throw new MarbException(400,"files_invalid_search","Invalid search term.");
        using var request = Request(a,"SEARCH",Endpoint(a,"remote.php/dav/"));
        var query = new XElement(D+"searchrequest", new XElement(D+"basicsearch",
            new XElement(D+"select", new XElement(D+"prop", Properties.Take(5).Append(O+"owner-id").Append(D+"displayname").Select(p=>new XElement(p)))),
            new XElement(D+"from", new XElement(D+"scope", new XElement(D+"href","/files/"+Uri.EscapeDataString(a.User)+"/"+DrivePath.Encode(DrivePath.Validate(folder))), new XElement(D+"depth","infinity"))),
            new XElement(D+"where",new XElement(D+"like",new XElement(D+"prop",new XElement(D+"displayname")),new XElement(D+"literal","%"+term+"%"))),
            new XElement(D+"limit", new XElement(D+"nresults", MaxItems))));
        request.Content = new StringContent(query.ToString(),Encoding.UTF8,"application/xml");
        var result = await MultiStatusAsync(a,request,FileUri(a,""),false,ct);
        if (result.Count >= MaxItems || result.Any(x=>x.ProviderId.Length == 0 || (folder.Length>0 && x.Path!=folder && !x.Path.StartsWith(folder+"/",StringComparison.Ordinal))))
            throw new MarbException(413,"files_search_limit","Search exceeds supported bounds or contains invalid references.");
        return result;
    }
    internal static bool IsPersonal(NextcloudAccount a,DavItem item)=>
        string.Equals(item.Owner,a.User,StringComparison.Ordinal)&&item.MountType=="";
    internal async Task<DavItem> FindByIdAsync(NextcloudAccount a,string providerId,CancellationToken ct)
    {
        if(!long.TryParse(providerId,NumberStyles.None,CultureInfo.InvariantCulture,out var number)||number<=0||
           number.ToString(CultureInfo.InvariantCulture)!=providerId)
            throw new MarbException(404,"files_not_found","File not found.");
        using var request=Request(a,"SEARCH",Endpoint(a,"remote.php/dav/"));
        var query=new XElement(D+"searchrequest",new XElement(D+"basicsearch",
            new XElement(D+"select",new XElement(D+"prop",Properties.Take(5).Append(O+"owner-id").Select(p=>new XElement(p)))),
            new XElement(D+"from",new XElement(D+"scope",new XElement(D+"href","/files/"+Uri.EscapeDataString(a.User)+"/"),new XElement(D+"depth","infinity"))),
            new XElement(D+"where",new XElement(D+"eq",new XElement(D+"prop",new XElement(O+"fileid")),new XElement(D+"literal",providerId))),
            new XElement(D+"limit",new XElement(D+"nresults",2))));
        request.Content=new StringContent(query.ToString(),Encoding.UTF8,"application/xml");
        var items=await MultiStatusAsync(a,request,FileUri(a,""),false,ct);
        if(items.Count!=1||items[0].ProviderId!=providerId||items[0].Directory||items[0].Owner!=a.User)
            throw new MarbException(404,"files_not_found","File not found.");
        var item=await StatAsync(a,items[0].Path,ct);
        if(item.ProviderId!=providerId||item.Directory||!IsPersonal(a,item))
            throw new MarbException(404,"files_not_found","File not found.");
        return item;
    }

    private static Uri RecycleUri(NextcloudAccount a,Guid? id=null)=>
        Endpoint(a,DavRoot(a,"files")+"/"+DrivePath.Recycle+(id is null?"":"/"+id.Value.ToString("N")));
    internal async Task EnsureRecycleAsync(NextcloudAccount a,CancellationToken ct)
    {
        try{await SimpleAsync(a,"MKCOL",RecycleUri(a),null,null,ct,201);}
        catch(MarbException)
        {
            var items=await PropfindAsync(a,RecycleUri(a),RecycleUri(a),0,true,ct);
            if(items.Count!=1||!items[0].Directory||!IsPersonal(a,items[0]))throw;
        }
    }
    internal async Task<DavItem?> StatRecycleAsync(NextcloudAccount a,Guid id,CancellationToken ct)
    {
        try
        {
            var items=await PropfindAsync(a,RecycleUri(a,id),RecycleUri(a),0,true,ct);
            if(items.Count!=1||items[0].ProviderId.Length==0||!IsPersonal(a,items[0]))
                throw new MarbException(503,"files_invalid_provider_response","Invalid recycle entry.");
            return items[0];
        }
        catch(MarbException e) when(e.Status==404){return null;}
    }
    internal Task RecycleAsync(NextcloudAccount a,string path,Guid id,EntityTagHeaderValue expected,CancellationToken ct)=>
        SimpleAsync(a,"MOVE",FileUri(a,path),RecycleUri(a,id),expected,ct,201);
    internal Task UnrecycleAsync(NextcloudAccount a,Guid id,string target,EntityTagHeaderValue expected,CancellationToken ct)=>
        SimpleAsync(a,"MOVE",RecycleUri(a,id),FileUri(a,target),expected,ct,201);

    public async Task<HttpResponseMessage> OpenReadAsync(NextcloudAccount a, string path, RangeHeaderValue? range,
        EntityTagHeaderValue? expected, CancellationToken ct)
    {
        using var request = Request(a,"GET",FileUri(a,path));
        request.Headers.Range = range;
        if (expected is not null) request.Headers.IfMatch.Add(expected);
        var result = await SendAsync(request, ct);
        try
        {
            Ensure(result, range is null ? [200] : [206,416]);
            if (range is not null && result.StatusCode == HttpStatusCode.PartialContent &&
                (result.Content.Headers.ContentRange?.From is null || result.Content.Headers.ContentRange?.To is null))
                throw new MarbException(503,"files_invalid_range","Provider did not return a valid byte range.");
            return result;
        }
        catch { result.Dispose(); throw; }
    }
    private async Task SimpleAsync(NextcloudAccount a,string method,Uri source,Uri? destination,
        EntityTagHeaderValue? expected,CancellationToken ct, params int[] allowed)
    {
        using var request = Request(a,method,source);
        if (destination is not null)
        {
            request.Headers.TryAddWithoutValidation("Destination",destination.AbsoluteUri);
            request.Headers.TryAddWithoutValidation("Overwrite","F");
        }
        if (expected is not null) request.Headers.IfMatch.Add(expected);
        using var response = await SendAsync(request,ct);
        Ensure(response,allowed);
    }
    public Task MkdirAsync(NextcloudAccount a,string path,CancellationToken ct) =>
        SimpleAsync(a,"MKCOL",FileUri(a,path),null,null,ct,201);
    public Task MoveAsync(NextcloudAccount a,string source,string destination,EntityTagHeaderValue? expected,CancellationToken ct) =>
        SimpleAsync(a,"MOVE",FileUri(a,source),FileUri(a,destination),expected,ct,201);
    internal Task CopyAsync(NextcloudAccount a,string source,string destination,EntityTagHeaderValue expected,CancellationToken ct) =>
        SimpleAsync(a,"COPY",FileUri(a,source),FileUri(a,destination),expected,ct,201);
    internal Task TrashAsync(NextcloudAccount a,string source,EntityTagHeaderValue expected,CancellationToken ct) =>
        SimpleAsync(a,"DELETE",FileUri(a,source),null,expected,ct,204);
    internal async Task EnsureStageAsync(NextcloudAccount a,CancellationToken ct)
    {
        try { await SimpleAsync(a,"MKCOL",StageUri(a),null,null,ct,201); }
        catch (MarbException)
        {
            var existing = await PropfindAsync(a,StageUri(a),StageUri(a),0,true,ct);
            if (existing.Count!=1 || !existing[0].Directory || !IsPersonal(a,existing[0])) throw;
        }
    }
    internal async Task PutStageAsync(NextcloudAccount a,Guid id,Stream content,long length,CancellationToken ct)
    {
        using var request=Request(a,"PUT",StageUri(a,id));
        request.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Any);
        request.Content=new StreamContent(content,128*1024);
        request.Content.Headers.ContentLength=length;
        request.Content.Headers.ContentType=new MediaTypeHeaderValue("application/octet-stream");
        using var response=await SendAsync(request,ct);
        Ensure(response,201);
    }
    internal async Task<DavItem?> StatStageAsync(NextcloudAccount a,Guid id,CancellationToken ct)
    {
        try
        {
            var items=await PropfindAsync(a,StageUri(a,id),StageUri(a),0,true,ct);
            return items.Count==1 && items[0].ProviderId.Length>0 && !items[0].Directory && IsPersonal(a,items[0]) ? items[0] :
                throw new MarbException(503,"files_invalid_provider_response","Invalid staged file.");
        }
        catch(MarbException e) when(e.Status==404){return null;}
    }
    internal async Task<HttpResponseMessage> ReadStageAsync(NextcloudAccount a,Guid id,EntityTagHeaderValue expected,CancellationToken ct)
    {
        using var request=Request(a,"GET",StageUri(a,id));
        request.Headers.IfMatch.Add(expected);
        var response=await SendAsync(request,ct);
        try{Ensure(response,200);return response;}catch{response.Dispose();throw;}
    }
    internal Task PublishStageAsync(NextcloudAccount a,Guid id,string target,EntityTagHeaderValue expected,CancellationToken ct) =>
        SimpleAsync(a,"MOVE",StageUri(a,id),FileUri(a,target),expected,ct,201);
    // Tagged Nextcloud 33.0.12 Storage.php supports this header. It is never
    // forwarded from an incoming request, and can only address our UUID stage.
    internal async Task DeleteStageAsync(NextcloudAccount a,Guid id,EntityTagHeaderValue expected,CancellationToken ct)
    {
        using var request=Request(a,"DELETE",StageUri(a,id));
        request.Headers.IfMatch.Add(expected);
        request.Headers.TryAddWithoutValidation("X-NC-Skip-Trashbin","true");
        using var response=await SendAsync(request,ct);
        Ensure(response,204,404);
        if(await StatStageAsync(a,id,ct) is not null)
            throw new MarbException(503,"files_stage_cleanup","Staged bytes still exist.");
    }

    // Provider-only primitives; quota/restore and common share policy must be integrated before exposing mutations.
    internal Task<IReadOnlyList<DavItem>> ListTrashAsync(NextcloudAccount a,CancellationToken ct)
    {
        var root=Endpoint(a,DavRoot(a,"trashbin")+"/trash");
        return PropfindAsync(a,root,root,1,true,ct);
    }
    internal Task RestoreTrashAsync(NextcloudAccount a,string trashName,CancellationToken ct) =>
        SimpleAsync(a,"MOVE",Endpoint(a,DavRoot(a,"trashbin")+"/trash/"+Uri.EscapeDataString(DrivePath.Name(trashName))),
            Endpoint(a,DavRoot(a,"trashbin")+"/restore"),null,ct,201,204);
    internal async Task<HttpResponseMessage> ReadVersionAsync(NextcloudAccount a,string providerId,string revision,
        RangeHeaderValue? range,CancellationToken ct)
    {
        var root=VersionUri(a,providerId,revision);
        using var request=Request(a,"GET",root);
        request.Headers.Range=range;
        // VersionFile::getETag returns raw revision digits; Sabre compares
        // the If-Match header literally. VersionUri has validated digits only.
        request.Headers.TryAddWithoutValidation("If-Match",revision);
        var result=await SendAsync(request,ct);
        try{Ensure(result,range is null?[200]:[206,416]);return result;}
        catch{result.Dispose();throw;}
    }
    private static Uri VersionUri(NextcloudAccount a,string providerId,string? revision=null)
    {
        if(!long.TryParse(providerId,NumberStyles.None,CultureInfo.InvariantCulture,out var number)||number<=0||
           number.ToString(CultureInfo.InvariantCulture)!=providerId)
            throw new MarbException(503,"files_invalid_provider_response","Invalid provider file ID.");
        if(revision is not null&&(!long.TryParse(revision,NumberStyles.None,CultureInfo.InvariantCulture,out var rev)||rev<0||
            rev.ToString(CultureInfo.InvariantCulture)!=revision))
            throw new MarbException(400,"files_invalid_revision","Invalid provider revision.");
        return Endpoint(a,DavRoot(a,"versions")+"/versions/"+providerId+(revision is null?"":"/"+revision));
    }
    internal Task<IReadOnlyList<DavItem>> ListVersionsAsync(NextcloudAccount a,string providerId,CancellationToken ct)
    {
        var root=VersionUri(a,providerId);
        return PropfindAsync(a,root,root,1,true,ct);
    }
}

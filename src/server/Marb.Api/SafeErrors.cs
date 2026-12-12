using Marb.Contracts;
using Npgsql;

public sealed class SafeErrors(RequestDelegate next, ILogger<SafeErrors> logger)
{
    public async Task InvokeAsync(HttpContext context)
    {
        context.TraceIdentifier=Guid.NewGuid().ToString("N");
        context.Response.Headers["X-Correlation-Id"]=context.TraceIdentifier;
        context.Response.Headers.CacheControl="no-store";
        try { await next(context); }
        catch(OperationCanceledException) when(context.RequestAborted.IsCancellationRequested)
        { context.Abort(); }
        catch(Exception ex)
        {
            if(context.Response.HasStarted) { context.Abort(); return; }
            var (status,code,detail)=ex switch
            {
                MarbException e => (e.Status,e.Code,e.Message),
                BadHttpRequestException e => (e.StatusCode,"invalid_request","Invalid request."),
                NpgsqlException or TimeoutException => (503,"persistence_unavailable","Core persistence is unavailable."),
                _ => (500,"internal_error","An internal error occurred.")
            };
            if(status>=500)
                logger.LogError("Request failed {CorrelationId} {Status} ({ErrorType})",
                    context.TraceIdentifier,status,ex.GetType().Name);
            else
                logger.LogInformation("Request rejected {CorrelationId} {Status}",context.TraceIdentifier,status);
            context.Response.Clear();
            context.Response.Headers["X-Correlation-Id"]=context.TraceIdentifier;
            context.Response.Headers.CacheControl="no-store";
            await WriteAsync(context,status,code,detail);
        }
    }
    public static Task WriteAsync(HttpContext context,int status,string code,string detail)
    {
        context.Response.StatusCode=status;
        if(status==401) context.Response.Headers.WWWAuthenticate="Bearer";
        return context.Response.WriteAsJsonAsync(new Problem("urn:marb:problem:"+code,
            status>=500?"Service error":"Request rejected",status,code,context.TraceIdentifier,detail),
            options:null,contentType:"application/problem+json",cancellationToken:context.RequestAborted);
    }
}

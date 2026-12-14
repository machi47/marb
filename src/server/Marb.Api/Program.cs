using System.Net;
using Marb.Contracts;
using Marb.Core;
using Marb.Persistence;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Authorization;
using Microsoft.OpenApi;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

if(args.Length>0 && args[0] is "db-migrate" or "db-grants")
    return await CoreDatabaseOperator.RunAsync(args);
try
{
    var app = Program.Build(args);
    await app.RunAsync();
    return 0;
}
catch(Exception ex) when(WindowsGatewayService.Requested(args))
{
    // Service start failure must not print credentials, paths or certificate material.
    Console.Error.WriteLine("Marb gateway service startup failed ("+ex.GetType().Name+").");
    return 1;
}

public partial class Program
{
    // Lane 12 adds explicit project references and module constructors here after review.
    // No reflection-based assembly loading or arbitrary service configuration.
    public static WebApplication Build(string[] args, IReadOnlyList<IMarbModule>? modules = null,
        Action<WebApplicationBuilder>? configure = null)
    {
        var windowsService=WindowsGatewayService.Select(args,modules is not null || configure is not null);
        var builder=windowsService is null?WebApplication.CreateBuilder(args):windowsService.CreateBuilder();
        builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
        builder.Logging.AddFilter("Microsoft.AspNetCore.HttpLogging", LogLevel.None);
        builder.Logging.AddFilter("System.Net.Http.HttpClient", LogLevel.None);
        builder.Logging.AddFilter("Microsoft.AspNetCore.Routing", LogLevel.Warning);
        builder.Logging.AddJsonConsole();
        builder.Services.Configure<RouteHandlerOptions>(o => o.ThrowOnBadRequest = true);
        builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(30));
        builder.WebHost.ConfigureKestrel(o =>
        {
            o.AddServerHeader = false;
            o.Limits.MaxRequestBodySize = 1024L * 1024;
        });
        configure?.Invoke(builder);
        if(windowsService is null) WindowsGatewayService.RejectAmbient(builder.Configuration);
        var databaseMode=DatabaseRuntimeMode.Read(builder.Configuration);
        var connection=DatabaseConfiguration.ReadRuntime(builder.Configuration);
        builder.Services.AddSingleton(databaseMode);
        builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connection));
        builder.Services.AddSingleton<CoreRuntime>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<CoreRuntime>());
        builder.Services.AddSingleton<IJobExecutionGate,GatewayJobExecutionGate>();
        builder.Services.AddSingleton<PostgresJobQueue>();
        builder.Services.AddSingleton<IJobQueue>(sp => sp.GetRequiredService<PostgresJobQueue>());
        builder.Services.AddSingleton<IJobRequestLookup>(sp => sp.GetRequiredService<PostgresJobQueue>());
        builder.Services.AddSingleton<PostgresAssetCatalog>();
        builder.Services.AddSingleton<IAssetCatalog>(sp=>sp.GetRequiredService<PostgresAssetCatalog>());
        builder.Services.AddSingleton<IProviderAssetResolver>(sp=>sp.GetRequiredService<PostgresAssetCatalog>());
        builder.Services.AddSingleton<IIdempotencyStore,PostgresIdempotencyStore>();
        builder.Services.AddSingleton<IOutbox, PostgresOutbox>();
        builder.Services.AddSingleton(MigrationRunner.CoreMigration());
        builder.Services.AddSingleton(MigrationRunner.IdempotencyMigration());
        builder.Services.AddHostedService<JobDispatcher>();
        builder.Services.AddScoped<CapabilityService>();
        builder.Services.AddOpenApi("v1",options=>
        {
            options.AddDocumentTransformer((document,context,ct)=>
            {
                document.Components ??= new OpenApiComponents();
                document.Components.SecuritySchemes ??= new Dictionary<string,IOpenApiSecurityScheme>();
                document.Components.SecuritySchemes["MarbBearer"]=new OpenApiSecurityScheme
                {
                    Type=SecuritySchemeType.Http,Scheme="bearer",BearerFormat="opaque",
                    Description="Marb session access token issued by the identity module."
                };
                return Task.CompletedTask;
            });
            options.AddOperationTransformer((operation,context,ct)=>
            {
                var metadata=context.Description.ActionDescriptor.EndpointMetadata;
                if(metadata.OfType<MarbApiRouteMetadata>().Any() && !metadata.OfType<IAllowAnonymous>().Any())
                {
                    operation.Security ??= [];
                    operation.Security.Add(new OpenApiSecurityRequirement
                    {
                        [new OpenApiSecuritySchemeReference("MarbBearer",context.Document)]=[]
                    });
                }
                return Task.CompletedTask;
            });
        });
        builder.Services.AddHttpContextAccessor();

        var registered = modules ?? BuiltInModules.Create(builder.Configuration);
        HostBindings? hostBindings=null;
        WebApplication app;
        try
        {
            // The default executable uses the actual host-owned bindings. Explicit module lists
            // are test or embedding seams; the caller then owns all host configuration.
            if(modules is null) hostBindings=HostBindings.Configure(builder,registered,windowsService);
            builder.Services.RegisterMarbModules(builder.Configuration, registered);
            RuntimePrivilegeComposition.Register(builder.Services,registered);
            app=builder.Build();
        }
        catch { hostBindings?.Dispose(); throw; }
        if(hostBindings is not null) app.Lifetime.ApplicationStopped.Register(hostBindings.Dispose);
        app.UseMiddleware<SafeErrors>();
        // A trusted HTTPS origin is mandatory. Only loopback development HTTP is allowed.
        // No forwarded-header trust is inferred; production deployment must terminate TLS here
        // or explicitly configure a verified proxy before this check.
        app.Use(async (ctx, next) =>
        {
            var ip = ctx.Connection.RemoteIpAddress;
            if (ctx.Request.Path.StartsWithSegments("/openapi") &&
                (ip is null || !IPAddress.IsLoopback(ip)))
                throw new MarbException(404,"not_found","Resource not found.");
            if (!ctx.Request.IsHttps && !(app.Environment.IsDevelopment() &&
                ip is not null && IPAddress.IsLoopback(ip)))
                throw new MarbException(400,"https_required","HTTPS is required.");
            await next(ctx);
        });
        app.UseRouting();
        app.Use(async (ctx,next)=>
        {
            if(ctx.GetEndpoint()?.Metadata.GetMetadata<MarbApiRouteMetadata>() is not null)
            {
                if(!await ctx.RequestServices.GetRequiredService<CoreRuntime>().ProbeAsync(ctx.RequestAborted))
                    throw new MarbException(503,"core_not_ready","Core persistence is not ready.");
                await ModuleComposition.CheckIdentityAsync(ctx);
            }
            var limit=ctx.GetEndpoint()?.Metadata.GetMetadata<MarbRequestBodyLimit>()?.Bytes;
            if(limit.HasValue)
            {
                var feature=ctx.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
                if(feature is null || feature.IsReadOnly)
                    throw new MarbException(503,"body_limit_unavailable","Endpoint body limit is unavailable.");
                feature.MaxRequestBodySize=limit.Value;
                if(ctx.Request.ContentLength>limit.Value)
                    throw new MarbException(413,"request_too_large","Request exceeds endpoint size limit.");
            }
            await next(ctx);
        });
        app.UseStatusCodePages(async status =>
        {
            var ctx = status.HttpContext;
            await SafeErrors.WriteAsync(ctx,ctx.Response.StatusCode,
                ctx.Response.StatusCode switch { 404 => "not_found", 405 => "method_not_allowed",
                    401 => "unauthenticated", 403 => "forbidden", 429 => "rate_limited", _ => "request_failed" },
                "The request could not be completed.");
        });
        app.MapGet("/health/live", () => TypedResults.Ok(new HealthResponse("live")));
        app.MapGet("/health/ready", async (CoreRuntime runtime, CancellationToken ct) =>
            await runtime.ProbeAsync(ct)
                ? Results.Ok(new HealthResponse("ready"))
                : Results.Json(new HealthResponse("not_ready"),statusCode:503))
            .Produces<HealthResponse>(200).Produces<HealthResponse>(503);
        if (app.Environment.IsDevelopment())
            app.MapOpenApi(); // development only; additionally limited to loopback below
        var api = app.MapMarbApi();
        api.AddEndpointFilter(async (context,next) =>
        {
            if (!context.HttpContext.RequestServices.GetRequiredService<CoreRuntime>().Ready)
                throw new MarbException(503,"core_not_ready","Core persistence is not ready.");
            return await next(context);
        });
        CoreRoutes.Map(api);
        foreach (var module in registered) module.MapEndpoints(api);
        return app;
    }
}

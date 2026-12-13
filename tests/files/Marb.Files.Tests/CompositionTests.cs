using Marb.Core;
using Marb.Modules.Files;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Marb.Files.Tests;

public sealed class CompositionTests
{
    [Fact]
    public void MigrationRegistrationDoesNotInventLocatorKeyRing()
    {
        var services=new ServiceCollection();
        new FilesModule().RegisterServices(services,new ConfigurationBuilder().Build());
        Assert.DoesNotContain(services,d=>d.ServiceType==typeof(IDataProtectionProvider));
    }

    [Fact]
    public async Task OnlyBinaryChunkRouteOverridesCoreRequestLimit()
    {
        var builder=WebApplication.CreateBuilder(new WebApplicationOptions{EnvironmentName="Production"});
        // Synthetic key provider is confined to this metadata test. Production
        // composition supplies the separate certificate-protected locator ring.
        builder.Services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        var module=new FilesModule();
        module.RegisterServices(builder.Services,builder.Configuration);
        await using var app=builder.Build();
        var route=app.MapGroup("/api/v1");
        module.MapEndpoints(route);
        var endpoints=((IEndpointRouteBuilder)app).DataSources.SelectMany(x=>x.Endpoints).OfType<RouteEndpoint>().ToArray();
        var upload=Assert.Single(endpoints.Where(x=>x.RoutePattern.RawText=="/api/v1/files/uploads/{id:guid}" &&
            x.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.Contains("PUT")==true));
        Assert.Equal((long)FilesConfiguration.ChunkBytes,upload.Metadata.GetMetadata<MarbRequestBodyLimit>()?.Bytes);
        Assert.Single(endpoints.Where(x=>x.Metadata.GetMetadata<MarbRequestBodyLimit>() is not null));
    }
}

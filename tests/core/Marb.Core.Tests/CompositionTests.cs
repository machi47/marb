using Marb.Core;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Marb.Core.Tests;

public sealed class CompositionTests
{
    private static IConfiguration Config(params (string Key,string Value)[] entries)=>
        new ConfigurationBuilder().AddInMemoryCollection(entries.ToDictionary(e=>e.Key,e=>(string?)e.Value)).Build();

    [Fact]
    public void Runtime_only_mode_refuses_missing_uuid_and_migration_credentials()
    {
        Assert.Throws<InvalidOperationException>(()=>DatabaseRuntimeMode.Read(Config(("Marb:Database:RuntimeOnly","true"))));
        var id=Guid.NewGuid().ToString("D");
        Assert.Throws<InvalidOperationException>(()=>DatabaseRuntimeMode.Read(Config(
            ("Marb:Database:RuntimeOnly","true"),("Marb:Database:ExpectedServerId",id),("ConnectionStrings:MarbMigrations","synthetic"))));
        Assert.Throws<InvalidOperationException>(()=>DatabaseRuntimeMode.Read(Config(
            ("Marb:Database:RuntimeOnly","true"),("Marb:Database:ExpectedServerId",id),("Marb:Database:MigrationConnectionFile","/synthetic"))));
        var valid=DatabaseRuntimeMode.Read(Config(("Marb:Database:RuntimeOnly","true"),("Marb:Database:ExpectedServerId",id)));
        Assert.True(valid.RuntimeOnly);Assert.Equal(Guid.Parse(id),valid.ExpectedServerId);
    }

    [Fact]
    public void Protected_connection_file_rejects_ambiguity_and_public_permissions()
    {
        var directory=Directory.CreateTempSubdirectory("marb-core-fixture-");
        try
        {
            if(!OperatingSystem.IsWindows()) File.SetUnixFileMode(directory.FullName,
                UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
            var path=Path.Combine(directory.FullName,"connection.txt");
            File.WriteAllText(path,"Host=127.0.0.1;Database=synthetic;Username=synthetic\n");
            if(!OperatingSystem.IsWindows()) File.SetUnixFileMode(path,UnixFileMode.UserRead|UnixFileMode.UserWrite);
            var config=Config(("Marb:Database:RuntimeConnectionFile",path));
            Assert.Equal("Host=127.0.0.1;Database=synthetic;Username=synthetic",DatabaseConfiguration.ReadRuntime(config));
            Assert.Throws<InvalidOperationException>(()=>DatabaseConfiguration.ReadRuntime(Config(
                ("Marb:Database:RuntimeConnectionFile",path),("ConnectionStrings:Marb","synthetic"))));
            if(!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(path,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.OtherRead);
                Assert.Throws<InvalidOperationException>(()=>DatabaseConfiguration.ReadRuntime(config));
            }
        }
        finally { directory.Delete(recursive:true); }
    }

    [Fact]
    public void Unknown_module_setting_fails_closed() =>
        Assert.Throws<InvalidOperationException>(()=>BuiltInModules.Create(Config(("Marb:Modules:typo","true"))));

    [Fact]
    public void Compiled_modules_can_be_disabled_without_disabling_security()
    {
        var all=BuiltInModules.Create(Config());
        var disabled=BuiltInModules.Create(Config(
            ("Marb:Modules:photos","false"),("Marb:Modules:files","false"),
            ("Marb:Modules:media","false"),("Marb:Modules:imports","false"),
            ("Marb:Modules:compression","false"),("Marb:Modules:networking","false"),
            ("Marb:Modules:protection","false"),("Marb:Modules:host","false")));
        Assert.Equal(all.Where(m=>m.Id is "identity" or "authorization" or "quotas").Select(m=>m.Id),
            disabled.Select(m=>m.Id));
        Assert.Equal(all.Count,all.Select(m=>m.Id).Distinct(StringComparer.Ordinal).Count());
        Assert.DoesNotContain(all,m=>m.Id is "files" or "media");
        Assert.DoesNotContain(all,m=>m.Id=="host");
    }

    [Theory]
    [InlineData("files")]
    [InlineData("media")]
    public void Explicit_locator_module_without_key_rings_is_rejected(string id) =>
        Assert.Throws<InvalidOperationException>(()=>BuiltInModules.Create(Config(("Marb:Modules:"+id,"true"))));

    [Fact]
    public void Partial_protected_key_configuration_never_falls_back()
    {
        var config=Config(("Marb:Security:ProviderKeyRingPath","/not-created"));
        var error=Assert.Throws<InvalidOperationException>(()=>Program.Build(
            ["--environment","Development"],configure:b=>
            {
                b.Configuration.AddConfiguration(config);
                b.Configuration["ConnectionStrings:Marb"]="Host=127.0.0.1;Database=marb_core_test_config;Username=synthetic";
            }));
        Assert.Contains("key ring",error.Message,StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Ingress_with_disabled_networking_is_not_silently_ignored()
    {
        var config=Config(("Marb:Modules:networking","false"),("Marb:Ingress:Origin","https://127.0.0.1:8443"));
        var error=Assert.Throws<InvalidOperationException>(()=>Program.Build(
            ["--environment","Development"],configure:b=>
            {
                b.Configuration.AddConfiguration(config);
                b.Configuration["ConnectionStrings:Marb"]="Host=127.0.0.1;Database=marb_core_test_config;Username=synthetic";
            }));
        Assert.Contains("networking module",error.Message,StringComparison.OrdinalIgnoreCase);
    }
    [Fact]
    public void Shared_operator_keyring_is_not_silently_used_as_gateway_locator_ring()
    {
        var config=Config(("Marb:Security:KeyRing:Enabled","true"));
        var error=Assert.Throws<InvalidOperationException>(()=>Program.Build(
            ["--environment","Development"],configure:b=>
            {
                b.Configuration.AddConfiguration(config);
                b.Configuration["ConnectionStrings:Marb"]="Host=127.0.0.1;Database=marb_core_test_config;Username=synthetic";
            }));
        Assert.Contains("separate protected",error.Message,StringComparison.OrdinalIgnoreCase);
    }
}

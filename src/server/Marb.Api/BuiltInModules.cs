using Marb.Core;

public static class BuiltInModules
{
    // Compile-time references only; no assembly scanning or runtime plugin execution.
    // A requested but absent feature is a deployment error, not a fake success.
    public static IReadOnlyList<IMarbModule> Create(IConfiguration? configuration = null)
    {
        configuration ??= new ConfigurationBuilder().Build();
        var result=new List<IMarbModule>();
        var configurable=new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {"photos","files","media","imports","compression","networking","protection","host"};
        if(configuration.GetSection("Marb:Modules").GetChildren().Any(c=>!configurable.Contains(c.Key)))
            throw new InvalidOperationException("Unknown Marb module configuration.");
        var protectedKeys=HostBindings.HasKeyConfiguration(configuration);
        void Add(string id,Func<IMarbModule>? factory,bool defaultEnabled=true,bool needsKeys=false)
        {
            var setting=configuration.GetValue<bool?>("Marb:Modules:"+id);
            if(setting==false) return;
            if(factory is null)
            {
                if(setting==true) throw new InvalidOperationException("Requested Marb module is not compiled: "+id);
                return;
            }
            if(needsKeys && !protectedKeys)
            {
                if(setting==true) throw new InvalidOperationException("Module requires protected persistent key rings: "+id);
                return;
            }
            if(setting??defaultEnabled) result.Add(factory());
        }
#if MARB_SECURITY_MODULES
        result.Add(new Marb.Modules.Identity.IdentityModule());
        result.Add(new Marb.Modules.Authorization.AuthorizationModule());
        result.Add(new Marb.Modules.Quotas.QuotaModule());
#endif
#if MARB_PHOTOS_MODULE
        Add("photos",()=>new Marb.Modules.Photos.PhotosModule());
#else
        Add("photos",null);
#endif
#if MARB_FILES_MODULE
        Add("files",()=>new Marb.Modules.Files.FilesModule(),needsKeys:true);
#else
        Add("files",null,needsKeys:true);
#endif
#if MARB_MEDIA_MODULE
        Add("media",()=>new Marb.Modules.Media.MediaModule(),needsKeys:true);
#else
        Add("media",null,needsKeys:true);
#endif
#if MARB_IMPORTS_MODULE
        Add("imports",()=>new Marb.Modules.Imports.ImportModule());
#else
        Add("imports",null);
#endif
#if MARB_COMPRESSION_MODULE
        Add("compression",()=>new Marb.Modules.Compression.CompressionModule());
#else
        Add("compression",null);
#endif
#if MARB_NETWORKING_MODULE
        Add("networking",()=>new Marb.Modules.Networking.Gateway.NetworkingModule());
#else
        Add("networking",null);
#endif
#if MARB_PROTECTION_MODULE
        Add("protection",()=>new Marb.Modules.Backup.ProtectionModule());
#else
        Add("protection",null);
#endif
#if MARB_HOST_MODULE
        Add("host",()=>new HostGatewayModule(),defaultEnabled:configuration.GetValue<bool>("Marb:Host:WindowsPipeEnabled"));
#else
        Add("host",null,defaultEnabled:configuration.GetValue<bool>("Marb:Host:WindowsPipeEnabled"));
#endif
        return result;
    }
}

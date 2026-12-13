/// Host-protected secret files are preferred in deployment. Inline connection
/// strings remain a development/test compatibility seam, never command-line secrets.
public static class DatabaseConfiguration
{
    public static string ReadRuntime(IConfiguration config)=>
        Read(config,"Marb","RuntimeConnectionFile")??
            throw new InvalidOperationException("Runtime database connection is required.");
    public static string? ReadMigration(IConfiguration config)=>Read(config,"MarbMigrations","MigrationConnectionFile");
    public static bool HasMigration(IConfiguration config)=>
        !string.IsNullOrWhiteSpace(config.GetConnectionString("MarbMigrations")) ||
        !string.IsNullOrWhiteSpace(config["Marb:Database:MigrationConnectionFile"]);
    private static string? Read(IConfiguration config,string name,string fileKey)
    {
        var inline=config.GetConnectionString(name);
        var path=config["Marb:Database:"+fileKey];
        if(!string.IsNullOrWhiteSpace(inline) && !string.IsNullOrWhiteSpace(path))
            throw new InvalidOperationException("Ambiguous database connection configuration.");
        if(!string.IsNullOrWhiteSpace(path)) return HostBindings.ReadSecretFile(path,16384);
        return string.IsNullOrWhiteSpace(inline)?null:inline;
    }
}

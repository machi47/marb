public sealed record DatabaseRuntimeMode(bool RuntimeOnly,Guid? ExpectedServerId)
{
    public static DatabaseRuntimeMode Read(IConfiguration config)
    {
        var runtime=config.GetValue<bool>("Marb:Database:RuntimeOnly");
        Guid? expected=null;
        if(config["Marb:Database:ExpectedServerId"] is string raw)
        {
            if(!Guid.TryParseExact(raw,"D",out var id)||id==Guid.Empty)
                throw new InvalidOperationException("Invalid expected Marb server identity.");
            expected=id;
        }
        if(runtime && (!expected.HasValue || !string.IsNullOrWhiteSpace(config.GetConnectionString("MarbMigrations"))))
            throw new InvalidOperationException("Runtime-only gateway requires expected server identity and no migration connection.");
        return new(runtime,expected);
    }
}

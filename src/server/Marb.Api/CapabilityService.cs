using System.Text.RegularExpressions;
using Marb.Contracts;
using Marb.Core;

public sealed partial class CapabilityService(IEnumerable<IProviderHealth> providers,
    ICurrentPrincipal principal, IResourceAuthorizer authorizer, IEnumerable<IQuotaReservations> quotas)
{
    private static readonly string[] OptionalIds =
        ["photos","files","media","imports","compression","backups","replication","host","networking"];
    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._:-]{0,127}$",RegexOptions.CultureInvariant)]
    private static partial Regex SafeToken();
    public async Task<IReadOnlyList<Capability>> GetAsync(CancellationToken ct)
    {
        var result=new Dictionary<string,Capability>(StringComparer.Ordinal);
        foreach(var id in OptionalIds) result[id]=new(id,CapabilityState.Unavailable,"module_not_registered",null);
        result["core"]=new("core",CapabilityState.Available,null,"0.1");
        result["identity"]=new("identity",principal is UnavailablePrincipal || authorizer is DenyResourceAuthorizer
            ? CapabilityState.Unavailable : CapabilityState.Degraded,
            principal is UnavailablePrincipal || authorizer is DenyResourceAuthorizer
                ? "identity_not_registered" : "health_probe_required",null);
        result["quotas"]=new("quotas",quotas.Any()?CapabilityState.Degraded:CapabilityState.Unavailable,
            quotas.Any()?"health_probe_required":"quota_adapter_missing",null);
        using var budget=CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(3));
        var seen=new HashSet<string>(StringComparer.Ordinal);
        foreach(var provider in providers.Take(32))
        {
            var id=provider.CapabilityId;
            if (id is null || !SafeToken().IsMatch(id) || id=="core") continue;
            if (!seen.Add(id)) { result[id]=new(id,CapabilityState.Unavailable,"duplicate_health_provider",null); continue; }
            if (budget.IsCancellationRequested)
            { ct.ThrowIfCancellationRequested(); result[id]=new(id,CapabilityState.Unavailable,"health_budget_exhausted",null); continue; }
            try
            {
                var capability=await provider.CheckAsync(budget.Token).AsTask().WaitAsync(budget.Token);
                result[id]=capability.Id==id && Enum.IsDefined(capability.State)
                    ? new(id,capability.State,
                        capability.Reason is { } reason && SafeToken().IsMatch(reason)?reason:null,
                        capability.Version is { } version && SafeToken().IsMatch(version)?version:null)
                    : new(id,CapabilityState.Unavailable,"invalid_health_response",null);
            }
            catch(Exception) when(!ct.IsCancellationRequested)
            { result[id]=new(id,CapabilityState.Unavailable,"health_probe_failed",null); }
        }
        // A health reporter cannot override a missing security enforcement adapter.
        if(principal is UnavailablePrincipal || authorizer is DenyResourceAuthorizer)
            result["identity"]=new("identity",CapabilityState.Unavailable,"identity_not_registered",null);
        if(!quotas.Any()) result["quotas"]=new("quotas",CapabilityState.Unavailable,"quota_adapter_missing",null);
        return result.Values.OrderBy(c=>c.Id,StringComparer.Ordinal).ToArray();
    }
}

using Microsoft.Extensions.Configuration;
using Marb.Persistence;
using Xunit;

namespace Marb.Core.Tests;

public sealed class WindowsServiceCompositionTests
{
    [Theory]
    [InlineData("--Marb:Host:WindowsServiceEnabled=true")]
    [InlineData("--Marb:Host:WindowsServiceEnabled=false")]
    [InlineData("--Marb:Host:WindowsConfigurationPath=unapproved")]
    [InlineData("--Marb:Ingress:WindowsBindingPath=unapproved")]
    public void Service_flags_cannot_be_used_in_an_alternate_composition(string arg)
    {
        Assert.Throws<InvalidOperationException>(()=>Program.Build([arg],[],_=>{}));
    }
    [Theory]
    [InlineData("Marb:Host:WindowsServiceEnabled")]
    [InlineData("Marb:Host:WindowsConfigurationPath")]
    [InlineData("Marb:Ingress:WindowsBindingPath")]
    public void Service_configuration_cannot_be_selected_by_ambient_sources(string key)
    {
        Assert.Throws<InvalidOperationException>(()=>Program.Build(["--environment","Development"],[],
            b=>b.Configuration[key]="true"));
    }
    [Fact]
    public void Service_startup_refuses_extra_arguments_or_unapproved_descriptor()
    {
        Assert.Throws<InvalidOperationException>(()=>Program.Build([
            "--Marb:Host:WindowsServiceEnabled=true","--Marb:Host:WindowsConfigurationPath=unapproved",
            "--urls=http://127.0.0.1:9999"]));
    }
    [Fact]
    public void Runtime_privilege_participants_are_explicit_and_deterministic()
    {
        RuntimePrivilegeParticipant Entry(string id)=>new(id,(_,_,_,_)=>Task.CompletedTask,
            (_,_,_)=>Task.CompletedTask);
        Assert.Equal(new[]{"core","identity","compression"},RuntimePrivilegeParticipant.Order(
            [Entry("compression"),Entry("identity"),Entry("core")]).Select(e=>e.Id));
        Assert.Throws<InvalidOperationException>(()=>RuntimePrivilegeParticipant.Order([Entry("same"),Entry("same")]));
    }
}

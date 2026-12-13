using Marb.Modules.Files;
using Xunit;

namespace Marb.Files.Tests;

public sealed class UploadRecoveryPolicyTests
{
    private static readonly Guid Original=Guid.Parse("10000000-0000-4000-8000-000000000001");
    private static readonly Guid Temporary=Guid.Parse("10000000-0000-4000-8000-000000000002");

    [Fact]
    public void NeverRequestedReservationsAndStageCanBeCancelled()
    {
        Assert.True(UploadRecoveryPolicy.CanCancel("starting",null,null,false,false,false,null,null));
        Assert.True(UploadRecoveryPolicy.CanCancel("starting",Original,null,true,false,false,null,null));
        Assert.True(UploadRecoveryPolicy.CanCancel("receiving",Original,Temporary,true,true,false,null,null));
    }

    [Fact]
    public void MissingReservationReceiptIsAmbiguous()
    {
        Assert.False(UploadRecoveryPolicy.CanCancel("starting",null,null,true,false,false,null,null));
        Assert.False(UploadRecoveryPolicy.CanCancel("starting",Original,null,true,true,false,null,null));
        Assert.False(UploadRecoveryPolicy.CanCancel("starting",null,null,null,null,null,null,null));
    }

    [Fact]
    public void ProviderIntentRequiresVerifiedIdentity()
    {
        Assert.False(UploadRecoveryPolicy.CanCancel("receiving",Original,Temporary,true,true,true,null,null));
        Assert.False(UploadRecoveryPolicy.CanCancel("receiving",Original,Temporary,true,true,null,null,null));
        Assert.False(UploadRecoveryPolicy.CanCancel("staged",Original,Temporary,true,true,true,"5",null));
        Assert.True(UploadRecoveryPolicy.CanCancel("staged",Original,Temporary,true,true,true,"5","\"v1\""));
        Assert.True(UploadRecoveryPolicy.CanCancel("cancelling",Original,Temporary,true,true,true,"5","\"v1\""));
    }

    [Theory]
    [InlineData("charging")]
    [InlineData("charged")]
    [InlineData("published")]
    [InlineData("catalogued")]
    [InlineData("complete")]
    [InlineData("cancelled")]
    public void ChargedOrTerminalPhasesCannotRelease(string phase)=>
        Assert.False(UploadRecoveryPolicy.CanCancel(phase,Original,Temporary,true,true,true,"5","\"v1\""));
}

using Marb.Modules.Imports;
using Marb.Contracts;
using Xunit;

namespace Marb.Media.Tests;

public sealed class ProbeSandboxTests
{
    [Fact]
    public void SandboxConfigurationFailsClosed()
    {
        Assert.False(ImportProbeSandbox.IsConfigured(new ImportOptions()));
        Assert.False(new ImportOptions { Enabled = true, Root = Path.GetTempPath() }.Ready);
    }

    [Fact]
    public void ProbeOnlyReceivesGeneratedInputMountAndFixedArgumentList()
    {
        var root = Directory.CreateTempSubdirectory("marb-probe-test-");
        try
        {
            var path = Path.Combine(root.FullName, "payload.tmp");
            File.WriteAllBytes(path, [1,2,3]);
            var options = new ImportOptions { FfprobePath = "/usr/bin/ffprobe",
                BubblewrapPath = "/usr/bin/bwrap", PrlimitPath = "/usr/bin/prlimit" };
            var psi = ImportProbeSandbox.Build(options, path);
            Assert.False(psi.UseShellExecute);
            Assert.Equal(options.PrlimitPath, psi.FileName);
            Assert.Contains("--unshare-all", psi.ArgumentList);
            Assert.Contains("--unshare-user", psi.ArgumentList);
            Assert.Contains("--disable-userns", psi.ArgumentList);
            Assert.Contains("--die-with-parent", psi.ArgumentList);
            Assert.Contains("--clearenv", psi.ArgumentList);
            Assert.Contains("--as=2147483648:2147483648", psi.ArgumentList);
            Assert.Contains(path, psi.ArgumentList);
            Assert.Equal("/work/input", psi.ArgumentList.Last());
            Assert.DoesNotContain("--share-net", psi.ArgumentList);
            Assert.DoesNotContain("/home", psi.ArgumentList);
            Assert.DoesNotContain("/mnt", psi.ArgumentList);
            Assert.DoesNotContain("/etc", psi.ArgumentList);
            Assert.Single(psi.Environment);
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task MissingSandboxNeverInvokesParser()
    {
        var e = await Assert.ThrowsAsync<MarbException>(() =>
            ImportProbeSandbox.VerifyBinariesAsync(new ImportOptions(), TestContext.Current.CancellationToken));
        Assert.Equal("import_sandbox_unavailable", e.Code);
    }
}

using Marb.Host.Shared;
using Marb.Host.Windows;
using System.Diagnostics;
using System.Text.Json;
using Xunit;

public sealed class HostTests
{
    [Fact]
    public void ProfileTransitions()
    {
        var clock = new FakeTime();
        var policy = new ProfileEvaluator(clock, TimeSpan.FromSeconds(60));
        Assert.Equal(ProfileMode.Gaming, policy.Evaluate(ProfileMode.Auto, false, false, true).Effective);
        Assert.Equal(ProfileMode.Balanced, policy.Evaluate(ProfileMode.Auto, false, true, true).Effective);
        Assert.Equal(ProfileMode.Gaming, policy.Evaluate(ProfileMode.Auto, true, true, true).Effective);
        clock.Advance(TimeSpan.FromSeconds(59));
        Assert.Equal(ProfileMode.Gaming, policy.Evaluate(ProfileMode.Auto, false, true, true).Effective);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(ProfileMode.Balanced, policy.Evaluate(ProfileMode.Auto, false, true, true).Effective);
    }

    [Fact]
    public void EssentialWorkAndLowDisk()
    {
        var policy = new ProfileEvaluator(new FakeTime(), TimeSpan.FromSeconds(60));
        var gaming = policy.Evaluate(ProfileMode.Gaming, false, true, true);
        Assert.True(gaming.Allows(WorkloadKind.DirectPlay));
        Assert.True(gaming.Allows(WorkloadKind.EssentialUpload));
        Assert.False(gaming.Allows(WorkloadKind.Transcode));
        Assert.False(gaming.Allows(WorkloadKind.GpuBackground));
        var low = policy.Evaluate(ProfileMode.Balanced, false, true, false);
        Assert.False(low.Allows(WorkloadKind.EssentialUpload));
        Assert.True(low.Allows(WorkloadKind.DirectPlay));
    }

    [Fact]
    public async Task PermitsCapacityAndFreshness()
    {
        var clock = new FakeTime();
        var current = new ProfileEvaluator(clock, TimeSpan.FromSeconds(60)).Evaluate(ProfileMode.Balanced, false, true, true);
        var gate = new WorkloadGate(_ => ValueTask.FromResult(current), clock, TimeSpan.FromSeconds(15));
        var a = await gate.TryAcquireAsync(WorkloadKind.CpuBackground, TestContext.Current.CancellationToken);
        var b = await gate.TryAcquireAsync(WorkloadKind.DiskBackground, TestContext.Current.CancellationToken);
        Assert.NotNull(a); Assert.NotNull(b);
        Assert.Null(await gate.TryAcquireAsync(WorkloadKind.GpuBackground, TestContext.Current.CancellationToken));
        await a!.DisposeAsync(); await a.DisposeAsync();
        var c = await gate.TryAcquireAsync(WorkloadKind.GpuBackground, TestContext.Current.CancellationToken);
        Assert.NotNull(c);
        await b!.DisposeAsync(); await c!.DisposeAsync();
        clock.Advance(TimeSpan.FromSeconds(16));
        Assert.Null(await gate.TryAcquireAsync(WorkloadKind.CpuBackground, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task FrameRoundTrip()
    {
        using var stream = new MemoryStream();
        var request = new HostRequest(1, "setProfile", ProfileMode.Gaming);
        await PipeFrames.WriteAsync(stream, request, TestContext.Current.CancellationToken);
        stream.Position = 0;
        Assert.Equal(request, await PipeFrames.ReadAsync<HostRequest>(stream, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task RejectMalformedFrames()
    {
        foreach (byte[] data in new byte[][] { [0,0,0,0], [1,128,0,0], [3,0,0,0,123] })
        {
            using var stream = new MemoryStream(data);
            var error = await Record.ExceptionAsync(async () => { await PipeFrames.ReadAsync<HostRequest>(stream, TestContext.Current.CancellationToken); });
            Assert.True(error is InvalidDataException or EndOfStreamException or JsonException);
        }
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<HostRequest>("""{"version":1,"operation":"setProfile","mode":99}""", HostWire.Json));
    }

    [Fact]
    public void CommandLineQuoting()
    {
        Assert.Equal("\"\"", WindowsBackgroundRunner.QuoteArgument(""));
        Assert.Equal("\"a b\"", WindowsBackgroundRunner.QuoteArgument("a b"));
        Assert.Equal("\"a\\\"b\"", WindowsBackgroundRunner.QuoteArgument("a\"b"));
        Assert.Equal("\"x\\\\\"", WindowsBackgroundRunner.QuoteArgument("x\\"));
        Assert.Throws<ArgumentException>(() => WindowsBackgroundRunner.QuoteArgument("x\0y"));
    }

    [Fact]
    public async Task NativeJobExitAndPolicyStop()
    {
        // Fixed non-shell executable and synthetic arguments; CRT quoting is not cmd.exe syntax.
        var exe = Path.Combine(Environment.SystemDirectory, "where.exe");
        var runner = new WindowsBackgroundRunner();
        var result = await runner.RunAsync(exe, ["/q", "cmd.exe"], Environment.SystemDirectory,
            20, 256L * 1024 * 1024, TimeSpan.FromSeconds(10), _ => ValueTask.FromResult(true), TestContext.Current.CancellationToken);
        Assert.Equal(BackgroundRunState.Completed, result.State);
        Assert.Equal(0U, result.ExitCode);
        result = await runner.RunAsync(exe, ["/q", "cmd.exe"], Environment.SystemDirectory,
            20, 256L * 1024 * 1024, TimeSpan.FromSeconds(10), _ => ValueTask.FromResult(false), TestContext.Current.CancellationToken);
        Assert.Equal(BackgroundRunState.Deferred, result.State);
    }

    [Fact]
    public async Task RunningJobStopsWhenPolicyRevoked()
    {
        // Only local loopback, a fixed bounded fixture; no network destination is user-controlled.
        int checks = 0;
        var exe = Path.Combine(Environment.SystemDirectory, "ping.exe");
        var result = await new WindowsBackgroundRunner().RunAsync(exe, ["-n", "30", "127.0.0.1"],
            Environment.SystemDirectory, 20, 256L * 1024 * 1024, TimeSpan.FromSeconds(10),
            _ => ValueTask.FromResult(Interlocked.Increment(ref checks) < 3), TestContext.Current.CancellationToken);
        Assert.Equal(BackgroundRunState.PolicyStopped, result.State);
        Assert.Null(result.ExitCode);
    }

    [Fact]
    public async Task PowerShellScriptsParse()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "engineering", "lanes.json"))) root = root.Parent;
        Assert.NotNull(root);
        var path = Path.Combine(root!.FullName, "tests", "windows", "Test-MarbInstaller.ps1");
        var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
        { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", path }) psi.ArgumentList.Add(arg);
        using var process = Process.Start(psi)!;
        var stdout = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        var stderr = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(60));
        try { await process.WaitForExitAsync(cts.Token); }
        finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        Assert.True(process.ExitCode == 0, await stdout + "\n" + await stderr);
    }

    [Fact]
    public async Task CoreAdapterFailsClosedAndUsesExistingPermit()
    {
        var clock = new FakeTime();
        var host = new FakeHost(clock);
        Marb.Contracts.IWorkloadPolicy contract = new CoreWorkloadPolicy(host, clock,
            new Dictionary<string, WorkloadKind>(StringComparer.Ordinal)
            {
                ["compression"] = WorkloadKind.CpuBackground,
                ["direct-play"] = WorkloadKind.DirectPlay,
                ["essential-upload"] = WorkloadKind.EssentialUpload
            });
        var policy = Assert.IsType<CoreWorkloadPolicy>(contract);
        var ct = TestContext.Current.CancellationToken;
        Assert.Null(await contract.TryAcquireAsync("unregistered", int.MaxValue, ct));
        var lease = await contract.TryAcquireAsync("compression", 0, ct);
        Assert.NotNull(lease);
        Assert.True(await policy.MayContinueAsync("compression", ct));
        host.Mode = ProfileMode.Gaming;
        Assert.False(await policy.MayContinueAsync("compression", ct));
        Assert.Null(await contract.TryAcquireAsync("compression", int.MaxValue, ct));
        Assert.NotNull(await contract.TryAcquireAsync("essential-upload", 0, ct));
        host.Unavailable = true;
        Assert.Null(await contract.TryAcquireAsync("essential-upload", 0, ct));
        Assert.NotNull(await contract.TryAcquireAsync("direct-play", 0, ct));
        await lease!.DisposeAsync();
    }

    private sealed class FakeHost(FakeTime clock) : IHostPlatform
    {
        public ProfileMode Mode { get; set; } = ProfileMode.Balanced;
        public bool Unavailable { get; set; }
        public ValueTask<HostSnapshot> GetStatusAsync(CancellationToken ct)
        {
            if (Unavailable) throw new IOException("synthetic");
            var policy = new ProfileEvaluator(clock, TimeSpan.Zero).Evaluate(Mode, false, true, true);
            return ValueTask.FromResult(new HostSnapshot(clock.GetUtcNow(), true, true,
                new DiskStatus(true, 100, 100, false), policy, []));
        }
        public ValueTask<HostSnapshot> SetProfileAsync(ProfileMode mode, CancellationToken ct) => throw new NotSupportedException();
        public ValueTask RequestRecoveryAsync(CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class FakeTime : TimeProvider
    {
        private long ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => ticks;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(ticks);
        public void Advance(TimeSpan value) => ticks += value.Ticks;
    }
}

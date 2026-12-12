using Marb.Host.Shared;
using System.Text.Json;

static void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}
var clock = new FakeTime();
var policy = new ProfileEvaluator(clock, TimeSpan.FromSeconds(60));
Check(policy.Evaluate(ProfileMode.Auto, false, false, true).Effective == ProfileMode.Gaming, "unknown detection must gate");
Check(policy.Evaluate(ProfileMode.Auto, false, true, true).Effective == ProfileMode.Balanced, "idle");
Check(policy.Evaluate(ProfileMode.Auto, true, true, true).Effective == ProfileMode.Gaming, "game enters immediately");
clock.Advance(TimeSpan.FromSeconds(59));
Check(policy.Evaluate(ProfileMode.Auto, false, true, true).Effective == ProfileMode.Gaming, "hysteresis");
clock.Advance(TimeSpan.FromSeconds(1));
Check(policy.Evaluate(ProfileMode.Auto, false, true, true).Effective == ProfileMode.Balanced, "clear hysteresis");
var gaming = policy.Evaluate(ProfileMode.Gaming, false, true, true);
Check(gaming.Allows(WorkloadKind.DirectPlay) && gaming.Allows(WorkloadKind.EssentialUpload), "essential workloads");
Check(!gaming.Allows(WorkloadKind.Transcode) && !gaming.Allows(WorkloadKind.GpuBackground), "gaming gates");
var low = policy.Evaluate(ProfileMode.Balanced, false, true, false);
Check(!low.Allows(WorkloadKind.EssentialUpload) && low.Allows(WorkloadKind.DirectPlay), "low disk");
var current = policy.Evaluate(ProfileMode.Balanced, false, true, true);
var gate = new WorkloadGate(_ => ValueTask.FromResult(current), clock, TimeSpan.FromSeconds(15));
var a = await gate.TryAcquireAsync(WorkloadKind.CpuBackground, default);
var b = await gate.TryAcquireAsync(WorkloadKind.DiskBackground, default);
Check(a is not null && b is not null && await gate.TryAcquireAsync(WorkloadKind.GpuBackground, default) is null, "capacity");
await a!.DisposeAsync(); await a.DisposeAsync();
var c = await gate.TryAcquireAsync(WorkloadKind.GpuBackground, default);
Check(c is not null, "idempotent lease release");
await b!.DisposeAsync(); await c!.DisposeAsync();
clock.Advance(TimeSpan.FromSeconds(16));
Check(await gate.TryAcquireAsync(WorkloadKind.CpuBackground, default) is null, "stale snapshot");
using var frame = new MemoryStream();
var request = new HostRequest(1, "setProfile", ProfileMode.Gaming);
await PipeFrames.WriteAsync(frame, request, default);
frame.Position = 0;
Check(await PipeFrames.ReadAsync<HostRequest>(frame, default) == request, "wire round trip");
foreach (byte[] data in new byte[][] { [0,0,0,0], [1,128,0,0], [3,0,0,0,123] })
{
    try { await PipeFrames.ReadAsync<HostRequest>(new MemoryStream(data), default); throw new Exception("malformed accepted"); }
    catch (Exception e) when (e is InvalidDataException or EndOfStreamException or JsonException) { }
}
try { JsonSerializer.Deserialize<HostRequest>("""{"version":1,"operation":"setProfile","mode":99}""", HostWire.Json); throw new Exception("numeric enum accepted"); }
catch (JsonException) { }
Console.WriteLine("Host policy and protocol checks passed.");
sealed class FakeTime : TimeProvider
{
    private long ticks;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => ticks;
    public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(ticks);
    public void Advance(TimeSpan value) => ticks += value.Ticks;
}

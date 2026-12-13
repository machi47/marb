using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Marb.Workers.Media;
using Xunit;

namespace Marb.Compression.Engine.Tests;

/// Real installed native executable tests. Pins are calculated from the fixture
/// runner's actual binaries, NOT production supply-chain attestation. No user data,
/// no network and no production registration of the development process runner.
public sealed class NativeCodecTests : IDisposable
{
    private readonly string root=Directory.CreateTempSubdirectory("marb-native-test-").FullName;
    private readonly ProcessingLimits limits=new(MaxInputBytes:8*1024*1024,
        MaxOutputBytes:8*1024*1024,TimeoutSeconds:90);
    private CancellationToken Ct=>TestContext.Current.CancellationToken;
    private static string? Find(string env,string name)
    {
        string? explicitPath=Environment.GetEnvironmentVariable(env);
        if(!string.IsNullOrEmpty(explicitPath))
            return Path.IsPathFullyQualified(explicitPath)&&File.Exists(explicitPath)?explicitPath:null;
        string file=OperatingSystem.IsWindows()?name+".exe":name;
        foreach(var folder in (Environment.GetEnvironmentVariable("PATH")??"").Split(Path.PathSeparator))
        {
            if(!Path.IsPathFullyQualified(folder))continue;
            string candidate=Path.Combine(folder,file);
            if(File.Exists(candidate))return Path.GetFullPath(candidate);
        }
        return null;
    }
    private static string? Ffmpeg=>Find("MARB_TEST_FFMPEG","ffmpeg");
    private static string? Ffprobe=>Find("MARB_TEST_FFPROBE","ffprobe");
    private static string? Prlimit=>OperatingSystem.IsLinux()?Find("MARB_TEST_PRLIMIT","prlimit"):null;
    public static bool NativeAvailable=>Ffmpeg is not null&&Ffprobe is not null;
    public static bool SeekableAvailable=>NativeAvailable&&Prlimit is not null;
    private string Workspace()=>Directory.CreateDirectory(Path.Combine(root,Guid.NewGuid().ToString("N"))).FullName;

    private async Task<PinnedExecutable> PinAsync(string path,string name)
    {
        var runner=new LocalDevelopmentProcessRunner();
        using var output=new MemoryStream();
        await runner.RunAsync(new(path,["-version"],root,65536,TimeSpan.FromSeconds(10)),output,Ct);
        var line=Encoding.UTF8.GetString(output.ToArray()).Split('\n')[0];
        string prefix=name+" version ";
        Assert.StartsWith(prefix,line);
        string version=line[prefix.Length..].Split(' ',StringSplitOptions.RemoveEmptyEntries)[0].Trim();
        return new(path,await BoundedIo.HashFileAsync(path,Ct),version);
    }
    private async Task<(NativeCodec Codec,NativeToolchain Pins)> CodecAsync(bool seekable)
    {
        var pins=new NativeToolchain(await PinAsync(Ffmpeg!,"ffmpeg"),await PinAsync(Ffprobe!,"ffprobe"));
        INativeProcessRunner runner=seekable?new TestSeekableRunner(Prlimit!):new LocalDevelopmentProcessRunner();
        return (new NativeCodec(new VerifiedTools(runner,pins,limits),limits),pins);
    }
    private static OriginalInfo Info(byte[] bytes,SourceFormat format)=>new(bytes.LongLength,
        Convert.ToHexStringLower(SHA256.HashData(bytes)),format,new DateTimeOffset(2020,1,1,0,0,0,TimeSpan.Zero));

    [Fact(Skip="Installed FFmpeg/FFprobe required; skip is not native qualification.",SkipUnless=nameof(NativeAvailable))]
    public async Task RealPpmConversionVerifiesDecodedPixelsAndOutputCap()
    {
        var (codec,_)=await CodecAsync(false);
        const int w=127,h=95;
        var raw=new byte[w*h*3];
        for(int y=0;y<h;y++)for(int x=0;x<w;x++)
        {
            int i=(y*w+x)*3;raw[i]=(byte)x;raw[i+1]=(byte)y;raw[i+2]=(byte)(x+y);
        }
        byte[] bytes=Encoding.ASCII.GetBytes($"P6\n{w} {h}\n255\n").Concat(raw).ToArray();
        await using var input=new MemoryStream(bytes,false);
        var artifact=await new CompressionEngine(limits,codec).PrepareAsync(input,Info(bytes,SourceFormat.Ppm),
            new(CompressionMode.PixelLossless,1024*1024),Workspace(),Ct);
        Assert.True(artifact.Receipt.ExactPixelsVerified);
        Assert.False(artifact.Receipt.ExactByteRestorationVerified);
        Assert.Equal("ffmpeg-png",artifact.Receipt.Codec);
        Assert.True(artifact.Receipt.OutputBytes<bytes.Length);
        Assert.Equal(artifact.Receipt.OutputSha256,await BoundedIo.HashFileAsync(artifact.Path,Ct));
        await using var tooSmall=new MemoryStream(bytes,false);
        string work=Workspace();
        var error=await Assert.ThrowsAsync<CompressionFailure>(()=>new CompressionEngine(limits,codec)
            .PrepareAsync(tooSmall,Info(bytes,SourceFormat.Ppm),new(CompressionMode.PixelLossless,32),work,Ct));
        Assert.Equal("byte_limit_exceeded",error.Code);
        string partial=Path.Combine(work,"derivative.png");
        Assert.True(!File.Exists(partial)||new FileInfo(partial).Length<=32);
    }

    [Fact(Skip="Installed FFmpeg/FFprobe required; skip is not native qualification.",SkipUnless=nameof(NativeAvailable))]
    public async Task RealPngRepackVerifiesAlphaAndColorMetadata()
    {
        var (codec,_)=await CodecAsync(false);
        byte[] bytes=PngRepackTests.Fixture();
        await using var input=new MemoryStream(bytes,false);
        var result=await new CompressionEngine(limits,codec).PrepareAsync(input,Info(bytes,SourceFormat.Png),
            new(CompressionMode.PixelLossless,1024*1024),Workspace(),Ct);
        Assert.True(result.Receipt.ExactPixelsVerified);
        Assert.Equal("png-zlib-repack",result.Receipt.Codec);
        Assert.True(result.Receipt.OutputBytes<bytes.Length/4);
    }

    private async Task<byte[]> FixtureAsync(bool audio,bool vfr)
    {
        string input=Path.Combine(root,Guid.NewGuid().ToString("N")+".mp4");
        var args=new List<string>{"-nostdin","-v","error","-xerror","-filter_threads","2",
            "-f","lavfi","-i","testsrc2=size=320x240:rate=30:duration=3"};
        if(audio)args.AddRange(["-f","lavfi","-i","sine=frequency=440:sample_rate=48000:duration=3"]);
        if(vfr)args.AddRange(["-vf",@"select=not(eq(mod(n\,5)\,1))","-fps_mode","vfr"]);
        args.AddRange(["-c:v","libx264","-threads","2","-pix_fmt","yuv420p","-bf","0","-crf","12"]);
        if(audio)args.AddRange(["-c:a","aac"]);
        args.AddRange(["-color_range","tv","-colorspace","bt709","-color_trc","bt709","-color_primaries","bt709",
            "-metadata","title=Marb synthetic","-metadata","creation_time=2020-01-01T00:00:00Z","-f","mp4","-n",input]);
        await new LocalDevelopmentProcessRunner().RunAsync(new(Ffmpeg!,args,root,65536,TimeSpan.FromSeconds(30)),Stream.Null,Ct);
        Assert.InRange(new FileInfo(input).Length,1,limits.MaxInputBytes);
        return await File.ReadAllBytesAsync(input,Ct);
    }

    [Fact(Skip="Installed FFmpeg/FFprobe required; skip is not native qualification.",SkipUnless=nameof(NativeAvailable))]
    public async Task RealVfrVideoTranscodeAndCorruptionRejection()
    {
        var (codec,_)=await CodecAsync(false);
        byte[] bytes=await FixtureAsync(audio:false,vfr:true);
        await using var input=new MemoryStream(bytes,false);
        var artifact=await new CompressionEngine(limits,codec).PrepareAsync(input,Info(bytes,SourceFormat.Mp4),
            new(CompressionMode.VideoQuality,1024*1024,Crf:23),Workspace(),Ct);
        Assert.Equal("libx264",artifact.Receipt.Codec);
        Assert.True(artifact.Receipt.OutputBytes<bytes.Length);
        Assert.Equal(artifact.Receipt.OutputSha256,await BoundedIo.HashFileAsync(artifact.Path,Ct));
        byte[] invalid=[0,0,0,24,102,116,121,112,105,115,111,109,0,0,0,0,0,0,0,0,0,0,0,0];
        await using var broken=new MemoryStream(invalid,false);
        string work=Workspace();
        await Assert.ThrowsAsync<CompressionFailure>(()=>new CompressionEngine(limits,codec)
            .PrepareAsync(broken,Info(invalid,SourceFormat.Mp4),new(CompressionMode.VideoQuality,1024*1024,Crf:23),work,Ct));
        Assert.False(File.Exists(Path.Combine(work,"derivative.mp4")));
    }

    [Fact(Skip="Linux FFmpeg/FFprobe/prlimit required; skip is not seekable qualification.",SkipUnless=nameof(SeekableAvailable))]
    public async Task RealSeekableAacPreservationAndKernelFileCap()
    {
        var (codec,_)=await CodecAsync(true);
        byte[] bytes=await FixtureAsync(audio:true,vfr:false);
        await using var input=new MemoryStream(bytes,false);
        var result=await new CompressionEngine(limits,codec).PrepareAsync(input,Info(bytes,SourceFormat.Mp4),
            new(CompressionMode.VideoQuality,1024*1024,Crf:23),Workspace(),Ct);
        // NativeCodec already checks actual copied AAC packet hashes, timestamps and
        // duration; successful return is contingent on those checks.
        Assert.Equal("libx264",result.Receipt.Codec);
        Assert.True(result.Receipt.OutputBytes<bytes.Length);
        string work=Workspace();
        await using var small=new MemoryStream(bytes,false);
        await Assert.ThrowsAsync<CompressionFailure>(()=>new CompressionEngine(limits,codec)
            .PrepareAsync(small,Info(bytes,SourceFormat.Mp4),new(CompressionMode.VideoQuality,1024,Crf:23),work,Ct));
        string partial=Path.Combine(work,"derivative.mp4");
        Assert.True(!File.Exists(partial)||new FileInfo(partial).Length<=1024);
    }

    [Fact(Skip="Installed FFmpeg required; skip is not native qualification.",SkipUnless=nameof(NativeAvailable))]
    public async Task RealProcessCancellationAndDigestMismatch()
    {
        var (_,pins)=await CodecAsync(false);
        var runner=new LocalDevelopmentProcessRunner();
        using var cancel=CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cancel.CancelAfter(TimeSpan.FromMilliseconds(250));
        // Infinite real-time synthetic producer; cancellation must terminate the process
        // and observe the pumps. No actual system media/input path.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>runner.RunAsync(new(Ffmpeg!,
            ["-nostdin","-v","error","-re","-f","lavfi","-i","color=c=black:s=128x128:r=24",
             "-f","null","pipe:1"],root,65536,TimeSpan.FromSeconds(15)),Stream.Null,cancel.Token));
        var bad=pins.Ffmpeg! with{Sha256=new string('0',64)};
        var tools=new VerifiedTools(runner,pins,limits);
        var error=await Assert.ThrowsAsync<CompressionFailure>(()=>tools.VerifyAsync(bad,root,false,Ct));
        Assert.Equal("native_digest_mismatch",error.Code);
    }

    // Synthetic Linux test only. RLIMIT_FSIZE is a real per-file OS cap but this
    // runner is NOT a production security sandbox or a workspace/quota fence.
    private sealed class TestSeekableRunner(string prlimit):ISeekableNativeProcessRunner
    {
        private readonly LocalDevelopmentProcessRunner local=new();
        public Task RunAsync(ProcessInvocation invocation,Stream stdout,CancellationToken ct)=>
            local.RunAsync(invocation,stdout,ct);
        public Task RunFileAsync(ProcessInvocation invocation,string outputPath,long maxFileBytes,CancellationToken ct)
        {
            string limit=maxFileBytes.ToString(CultureInfo.InvariantCulture);
            IReadOnlyList<string> args=["--fsize="+limit+":"+limit,"--",invocation.Executable,..invocation.Arguments];
            return local.RunAsync(invocation with{Executable=prlimit,Arguments=args},Stream.Null,ct);
        }
    }

    public void Dispose()=>Directory.Delete(root,true);
}

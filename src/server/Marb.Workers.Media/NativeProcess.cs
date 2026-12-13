using System.Diagnostics;
using System.Text;

namespace Marb.Workers.Media;

public sealed record PinnedExecutable(string Path, string Sha256, string Version);
public sealed record NativeToolchain(PinnedExecutable? Ffmpeg = null,
    PinnedExecutable? Ffprobe = null, PinnedExecutable? Vips = null,
    string? VaapiDevice = null);

public sealed record ProcessInvocation(string Executable, IReadOnlyList<string> Arguments,
    string Workspace, long StdoutLimit, TimeSpan Timeout);

/// Production host must implement an isolated runner (restricted identity, no network,
/// confined filesystem, hard memory/CPU/process limits). The development runner does not
/// provide this isolation and must not be registered in the production gateway.
public interface INativeProcessRunner
{
    Task RunAsync(ProcessInvocation invocation, Stream stdout, CancellationToken ct);
}

/// Optional host runner for standard seekable MP4. Hard file-size and aggregate workspace
/// quotas MUST be enforced by the OS, not by polling or FFmpeg's approximate -fs switch.
/// The output path is private, absent, inside the invocation workspace; stdout remains bounded.
public interface ISeekableNativeProcessRunner : INativeProcessRunner
{
    Task RunFileAsync(ProcessInvocation invocation, string outputPath, long maxFileBytes, CancellationToken ct);
}

public sealed class LocalDevelopmentProcessRunner : INativeProcessRunner
{
    public async Task RunAsync(ProcessInvocation call, Stream stdout, CancellationToken ct)
    {
        if (!Path.IsPathFullyQualified(call.Executable) || !Directory.Exists(call.Workspace) ||
            call.StdoutLimit < 0 || call.Timeout <= TimeSpan.Zero)
            throw new CompressionFailure("invalid_native_invocation");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(call.Timeout);
        var token = timeout.Token;
        var start = new ProcessStartInfo(call.Executable)
        {
            UseShellExecute = false, RedirectStandardOutput = true,
            RedirectStandardError = true, RedirectStandardInput = true,
            CreateNoWindow = true, WorkingDirectory = call.Workspace
        };
        foreach (var a in call.Arguments) start.ArgumentList.Add(a);
        foreach (var k in new[] { "TMP", "TEMP", "TMPDIR" }) start.Environment[k] = call.Workspace;
        start.Environment["LC_ALL"] = "C";
        start.Environment["AV_LOG_FORCE_NOCOLOR"] = "1";
        using var process = new Process { StartInfo = start };
        try
        {
            if (!process.Start()) throw new CompressionFailure("native_unavailable");
        }
        catch (System.ComponentModel.Win32Exception) { throw new CompressionFailure("native_unavailable"); }
        var all = new List<Task>();
        try
        {
            process.StandardInput.Close();
            all.Add(BoundedIo.CopyAsync(process.StandardOutput.BaseStream, stdout, call.StdoutLimit, token));
            all.Add(BoundedIo.CopyAsync(process.StandardError.BaseStream, Stream.Null, 1024 * 1024, token));
            all.Add(process.WaitForExitAsync(token));
            var pending = new List<Task>(all);
            // Observe a failed pump immediately instead of waiting for the child to
            // finish writing into a full pipe. Both pumps are drained concurrently.
            while (pending.Count > 0)
            {
                Task done = await Task.WhenAny(pending).WaitAsync(token);
                pending.Remove(done);
                await done;
            }
            if (process.ExitCode != 0) throw new CompressionFailure("native_failed");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new CompressionFailure("native_timeout");
        }
        finally
        {
            timeout.Cancel();
            bool uncertain = false;
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { if (!process.HasExited) uncertain = true; }
                catch (System.ComponentModel.Win32Exception) { uncertain = true; }
                try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
                catch (TimeoutException) { uncertain = true; }
            }
            // Await every pump before disposing the process or returning control of the
            // caller's output stream. A failed/cancelled pump is already observed here.
            // If a child inherited a pipe and survived, classify cleanup as uncertain.
            try { await Task.WhenAll(all).WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (Exception) when (all.All(t => t.IsCompleted)) { }
            catch (TimeoutException) { uncertain = true; }
            if (uncertain || !process.HasExited || all.Any(t => !t.IsCompleted))
                throw new CompressionFailure("native_cleanup_failed");
        }
    }
}

public sealed class VerifiedTools(INativeProcessRunner runner, NativeToolchain config, ProcessingLimits limits)
{
    public NativeToolchain Config => config;
    public bool SupportsSeekableOutput => runner is ISeekableNativeProcessRunner;

    public async Task RunFileAsync(PinnedExecutable? tool, IReadOnlyList<string> args, string workspace,
        string output, long cap, CancellationToken ct)
    {
        if (tool is null || runner is not ISeekableNativeProcessRunner seekable)
            throw new CompressionFailure("seekable_output_required");
        if (cap <= 0 || cap > limits.MaxOutputBytes ||
            Path.GetDirectoryName(Path.GetFullPath(output)) != Path.GetFullPath(workspace) ||
            File.Exists(output) || Directory.Exists(output))
            throw new CompressionFailure("invalid_native_invocation");
        await seekable.RunFileAsync(new(tool.Path, args, workspace, 64 * 1024,
            TimeSpan.FromSeconds(limits.TimeoutSeconds)), output, cap, ct);
        var file = new FileInfo(output);
        if (!file.Exists || file.Length <= 0 || file.Length > cap ||
            (file.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new CompressionFailure("byte_limit_exceeded");
        await using var flush = new FileStream(output, FileMode.Open, FileAccess.Write, FileShare.None);
        flush.Flush(true);
    }

    public async Task VerifyAsync(PinnedExecutable? tool, string workspace, bool vips, CancellationToken ct)
    {
        if (tool is null || !Path.IsPathFullyQualified(tool.Path) ||
            !File.Exists(tool.Path) || !BoundedIo.IsSha256(tool.Sha256) ||
            string.IsNullOrWhiteSpace(tool.Version))
            throw new CompressionFailure("native_unavailable");
        if (!BoundedIo.SameHash(await BoundedIo.HashFileAsync(tool.Path, ct), tool.Sha256))
            throw new CompressionFailure("native_digest_mismatch");
        string version = await TextAsync(tool, [vips ? "--version" : "-version"], workspace, 64 * 1024, ct);
        string first = version.Split('\n')[0].Trim();
        string prefix = vips ? "vips-" : "ff" + (tool == config.Ffprobe ? "probe" : "mpeg") + " version ";
        if (!first.StartsWith(prefix + tool.Version, StringComparison.Ordinal) ||
            (first.Length > prefix.Length + tool.Version.Length &&
             first[prefix.Length + tool.Version.Length] is not ('-' or ' ' or '+')))
            throw new CompressionFailure("native_version_mismatch");
    }

    public async Task<string> TextAsync(PinnedExecutable? tool, IReadOnlyList<string> args, string workspace,
        int limit, CancellationToken ct)
    {
        using var output = new MemoryStream();
        await RunAsync(tool, args, workspace, output, limit, ct);
        return Encoding.UTF8.GetString(output.GetBuffer(), 0, (int)output.Length);
    }

    public Task RunAsync(PinnedExecutable? tool, IReadOnlyList<string> args, string workspace,
        Stream output, long cap, CancellationToken ct)
    {
        if (tool is null) throw new CompressionFailure("native_unavailable");
        return runner.RunAsync(new(tool.Path, args, workspace, cap,
            TimeSpan.FromSeconds(limits.TimeoutSeconds)), output, ct);
    }
}

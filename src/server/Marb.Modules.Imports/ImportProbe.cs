using System.Diagnostics;
using System.Text.Json;
using Marb.Contracts;

namespace Marb.Modules.Imports;

/// Bounded structural validation through a host-pinned FFprobe. This is not
/// a full decode, malware scan or DRM bypass. The host must sandbox the binary.
public sealed class ImportProbe
{
    public async Task<string> ValidateAsync(ImportOptions options, string path, long bytes,
        string extension, CancellationToken ct)
    {
        if (!options.Ready || !Path.IsPathFullyQualified(path))
            throw new MarbException(503, "import_probe_unavailable", "Import media validation is unavailable.");
        await ImportProbeSandbox.VerifyBinariesAsync(options, ct);
        // Restrict container demuxers and external protocols; no shell/URL/commands
        // from the user. Run in a host sandbox with read access only to staging.
        var expected = extension switch {
            ".mp4" => "mov", ".mkv" => "matroska", ".mp3" => "mp3",
            ".flac" => "flac", ".wav" => "wav", ".ogg" => "ogg",
            _ => throw Invalid()
        };
        var psi = ImportProbeSandbox.Build(options, path);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        using var process = Start(psi);
        process.StandardInput.Close();
        using var registration = deadline.Token.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        });
        try
        {
            var stdout = ReadBoundedAsync(process.StandardOutput, 64 * 1024, deadline.Token);
            var stderr = ReadBoundedAsync(process.StandardError, 32 * 1024, deadline.Token);
            // A reader limit breach cancels the process immediately, avoiding a
            // deadlock with a child blocked on its pipe.
            _ = stdout.ContinueWith(_ => deadline.Cancel(), CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            _ = stderr.ContinueWith(_ => deadline.Cancel(), CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            await Task.WhenAll(stdout, stderr, process.WaitForExitAsync(deadline.Token));
            var diagnostic = await stderr;
            if (diagnostic.StartsWith("bwrap:", StringComparison.OrdinalIgnoreCase) ||
                diagnostic.StartsWith("prlimit:", StringComparison.OrdinalIgnoreCase))
                throw ImportProbeSandbox.Unavailable();
            if (process.ExitCode != 0 || !string.IsNullOrWhiteSpace(diagnostic)) throw Invalid();
            using var doc = JsonDocument.Parse(await stdout);
            var root = doc.RootElement;
            var format = root.GetProperty("format");
            if (!(format.GetProperty("format_name").GetString() ?? "").Split(',').Contains(expected) ||
                !long.TryParse(format.GetProperty("size").GetString(), out var reported) || reported != bytes)
                throw Invalid();
            bool video = false, audio = false;
            var streams = root.GetProperty("streams");
            if (streams.GetArrayLength() is < 1 or > 128) throw Invalid();
            foreach (var stream in streams.EnumerateArray())
            {
                var type = stream.GetProperty("codec_type").GetString();
                var codec = stream.GetProperty("codec_name").GetString();
                if (string.IsNullOrWhiteSpace(codec) || codec == "unknown") throw Invalid();
                if (type == "video") video = true;
                if (type == "audio") audio = true;
            }
            return video ? "video" : audio ? "audio" : throw Invalid();
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException)
        { throw Invalid(); }
        finally
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        }
    }
    private static Process Start(ProcessStartInfo psi)
    {
        try { return Process.Start(psi) ?? throw ImportProbeSandbox.Unavailable(); }
        catch (System.ComponentModel.Win32Exception) { throw ImportProbeSandbox.Unavailable(); }
    }
    private static async Task<string> ReadBoundedAsync(StreamReader reader, int limit, CancellationToken ct)
    {
        var buffer = new char[4096];
        var output = new System.Text.StringBuilder();
        int n;
        while ((n = await reader.ReadAsync(buffer.AsMemory(), ct)) != 0)
        {
            if (n > limit - output.Length) throw Invalid();
            output.Append(buffer, 0, n);
        }
        return output.ToString();
    }
    private static MarbException Invalid() =>
        new(415, "import_invalid_media", "The downloaded media failed structural validation.");
}

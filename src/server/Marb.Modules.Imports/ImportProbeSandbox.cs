using System.Diagnostics;
using System.Security.Cryptography;
using Marb.Contracts;

namespace Marb.Modules.Imports;

/// Linux/WSL only. Run the untrusted parser inside a fresh mount, user, network,
/// IPC, PID and UTS namespace. No host home/config/data roots or credentials.
/// The exact binary hashes are supplied by the host's verified installation.
internal static class ImportProbeSandbox
{
    public static bool IsConfigured(ImportOptions options) =>
        OperatingSystem.IsLinux() && Valid(options.FfprobePath, options.FfprobeSha256) &&
        Valid(options.BubblewrapPath, options.BubblewrapSha256) &&
        Valid(options.PrlimitPath, options.PrlimitSha256);

    private static bool Valid(string? path, string? sha) =>
        path is not null && Path.IsPathFullyQualified(path) && File.Exists(path) &&
        sha is { Length: 64 } && sha.All(Uri.IsHexDigit);

    public static async Task VerifyBinariesAsync(ImportOptions o, CancellationToken ct)
    {
        if (!IsConfigured(o)) throw Unavailable();
        foreach (var (path, expected) in new[] {
            (o.FfprobePath, o.FfprobeSha256), (o.BubblewrapPath, o.BubblewrapSha256),
            (o.PrlimitPath, o.PrlimitSha256) })
        {
            // Operator-managed immutable installation; a hash check is not a
            // defense against a compromised privileged local host.
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.Read, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (stream.Length is < 1 or > 256L * 1024 * 1024) throw Unavailable();
            var digest = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct));
            if (!digest.Equals(expected, StringComparison.OrdinalIgnoreCase))
                throw new MarbException(503, "import_probe_unverified", "An import sandbox binary did not match its configured hash.");
        }
    }

    public static ProcessStartInfo Build(ImportOptions o, string input)
    {
        if (!Path.IsPathFullyQualified(input) || !File.Exists(input)) throw Unavailable();
        ImportState.RejectLink(input);
        var psi = new ProcessStartInfo(o.PrlimitPath)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            RedirectStandardInput = true, WorkingDirectory = "/"
        };
        // Strip all environment variables from the wrapper as well as the parser.
        psi.Environment.Clear();
        psi.Environment["PATH"] = "/usr/bin:/bin";
        foreach (var arg in new[] {
            "--as=2147483648:2147483648", "--cpu=25:25", "--fsize=16777216:16777216",
            "--nofile=128:128", "--core=0:0", "--", o.BubblewrapPath,
            "--unshare-all", "--unshare-user", "--disable-userns", "--die-with-parent",
            "--new-session", "--cap-drop", "ALL", "--clearenv", "--setenv", "HOME", "/tmp",
            "--setenv", "LANG", "C", "--dir", "/app", "--dir", "/work",
            "--ro-bind", o.FfprobePath, "/app/ffprobe",
            "--ro-bind-try", "/usr/lib", "/usr/lib",
            "--ro-bind-try", "/usr/lib64", "/usr/lib64",
            "--ro-bind-try", "/lib", "/lib", "--ro-bind-try", "/lib64", "/lib64",
            "--ro-bind-try", "/etc/ld.so.cache", "/etc/ld.so.cache",
            "--proc", "/proc", "--dev", "/dev", "--size", "16777216", "--tmpfs", "/tmp",
            "--ro-bind", input, "/work/input", "--chdir", "/work", "--",
            "/app/ffprobe", "-v", "error", "-protocol_whitelist", "file,pipe",
            "-format_whitelist", "mov,matroska,webm,mp3,flac,wav,ogg",
            "-probesize", "8388608", "-analyzeduration", "10000000",
            "-show_entries", "format=format_name,size:stream=codec_type,codec_name",
            "-of", "json", "-i", "/work/input" })
            psi.ArgumentList.Add(arg);
        return psi;
    }

    public static MarbException Unavailable() =>
        new(503, "import_sandbox_unavailable", "The isolated import validator is unavailable.");
}

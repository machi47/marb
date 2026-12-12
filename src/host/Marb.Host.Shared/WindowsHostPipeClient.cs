using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace Marb.Host.Shared;

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public sealed class WindowsHostPipeClient : IHostPlatform
{
    public async Task<HostReply> SendAsync(HostRequest request, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        using var pipe = new NamedPipeClientStream(".", HostWire.PipeName,
            PipeAccessRights.ReadData | PipeAccessRights.WriteData | PipeAccessRights.ReadAttributes |
            PipeAccessRights.ReadPermissions | PipeAccessRights.Synchronize,
            PipeOptions.Asynchronous, TokenImpersonationLevel.Identification, HandleInheritability.None);
        await pipe.ConnectAsync(deadline.Token).ConfigureAwait(false);
        // Never send privileged operations to an untrusted process squatting on the pipe.
        if (!NativeMethods.GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint pid) ||
            pid != NativeMethods.GetRunningServicePid(HostWire.WindowsServiceName))
            throw new UnauthorizedAccessException("IPC endpoint is not the registered host service.");
        await PipeFrames.WriteAsync(pipe, request, deadline.Token).ConfigureAwait(false);
        var reply = await PipeFrames.ReadAsync<HostReply>(pipe, deadline.Token).ConfigureAwait(false);
        if (reply.Version != HostWire.Version || !reply.Ok)
            throw new InvalidOperationException("Host rejected the request.");
        return reply;
    }
    public async ValueTask<HostSnapshot> GetStatusAsync(CancellationToken ct) =>
        (await SendAsync(new(1, "status"), ct)).Status ?? throw new InvalidDataException("Missing status.");
    public async ValueTask<HostSnapshot> SetProfileAsync(ProfileMode mode, CancellationToken ct) =>
        (await SendAsync(new(1, "setProfile", mode), ct)).Status ?? throw new InvalidDataException("Missing status.");
    public async ValueTask RequestRecoveryAsync(CancellationToken ct) =>
        _ = await SendAsync(new(1, "recover"), ct);

    private static class NativeMethods
    {
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint serverProcessId);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr OpenSCManager(string? machine, string? database, uint access);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr OpenService(IntPtr manager, string service, uint access);
        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool QueryServiceStatusEx(IntPtr service, int level, out ServiceStatus status, int size, out int needed);
        [DllImport("advapi32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseServiceHandle(IntPtr handle);
        [StructLayout(LayoutKind.Sequential)]
        private struct ServiceStatus
        {
            public uint Type, State, Controls, Win32Exit, ServiceExit, Checkpoint, WaitHint, ProcessId, Flags;
        }
        internal static uint GetRunningServicePid(string name)
        {
            var manager = OpenSCManager(null, null, 1);
            if (manager == IntPtr.Zero) throw new UnauthorizedAccessException("SCM inaccessible.");
            try
            {
                var service = OpenService(manager, name, 4); // SERVICE_QUERY_STATUS
                if (service == IntPtr.Zero) throw new UnauthorizedAccessException("Host service inaccessible.");
                try
                {
                    if (!QueryServiceStatusEx(service, 0, out var state, Marshal.SizeOf<ServiceStatus>(), out _) ||
                        state.State != 4 || state.ProcessId == 0)
                        throw new IOException("Host service is not running.");
                    return state.ProcessId;
                }
                finally { CloseServiceHandle(service); }
            }
            finally { CloseServiceHandle(manager); }
        }
    }
}

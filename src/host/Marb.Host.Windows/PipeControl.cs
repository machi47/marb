using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using Marb.Host.Shared;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;

namespace Marb.Host.Windows;

public sealed class PipeControl(HostConfiguration config, IHostPlatform host, ILogger<PipeControl> log) : BackgroundService
{
    private static PipeSecurity BuildSecurity(string? gatewaySid)
    {
        var security = new PipeSecurity();
        security.SetAccessRuleProtection(true, false);
        foreach (var type in new[] { WellKnownSidType.NetworkSid, WellKnownSidType.AnonymousSid })
            security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(type, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        foreach (var type in new[] { WellKnownSidType.LocalSystemSid, WellKnownSidType.BuiltinAdministratorsSid })
            security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(type, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        if (gatewaySid is not null)
            security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(gatewaySid),
                PipeAccessRights.ReadData | PipeAccessRights.WriteData | PipeAccessRights.ReadAttributes |
                PipeAccessRights.ReadPermissions | PipeAccessRights.Synchronize, AccessControlType.Allow));
        return security;
    }
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Keep the original server instance alive between clients, preventing a name-squatting gap.
        // Only one connection at a time, with a hard request deadline.
        using var pipe = NamedPipeServerStreamAcl.Create(HostWire.PipeName, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 4096, 4096, BuildSecurity(config.GatewaySid));
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await pipe.WaitForConnectionAsync(stoppingToken).ConfigureAwait(false);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                deadline.CancelAfter(TimeSpan.FromSeconds(8));
                var ct = deadline.Token;
                var request = await PipeFrames.ReadAsync<HostRequest>(pipe, ct).ConfigureAwait(false);
                HostReply reply;
                if (request.Version != HostWire.Version)
                    reply = new(HostWire.Version, false, "unsupported_version", null);
                else
                    reply = request.Operation switch
                    {
                        "status" when request.Mode is null => new(1, true, null, await host.GetStatusAsync(ct)),
                        "setProfile" when request.Mode is ProfileMode mode && Enum.IsDefined(mode) =>
                            new(1, true, null, await host.SetProfileAsync(mode, ct)),
                        "recover" when request.Mode is null => await RecoverAsync(ct),
                        _ => new(1, false, "invalid_operation", null)
                    };
                await PipeFrames.WriteAsync(pipe, reply, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) when (ex is IOException or JsonException or OperationCanceledException or UnauthorizedAccessException)
            { log.LogWarning("Local IPC request failed: {ErrorType}", ex.GetType().Name); }
            finally { if (pipe.IsConnected) pipe.Disconnect(); }
        }
    }
    private async Task<HostReply> RecoverAsync(CancellationToken ct)
    {
        await host.RequestRecoveryAsync(ct);
        return new(1, true, null, null); // Accepted for reconciliation, not completed.
    }
}

public sealed class HostPipeClient : IHostPlatform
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
            pid != NativeMethods.GetRunningServicePid(HostConfiguration.ServiceName))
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

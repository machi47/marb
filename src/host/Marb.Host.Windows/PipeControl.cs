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
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 4096, 4096, BuildSecurity(config.GatewaySid));
        while (!stoppingToken.IsCancellationRequested)
        {
            bool accepted = false;
            try
            {
                await pipe.WaitForConnectionAsync(stoppingToken).ConfigureAwait(false);
                accepted = true;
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
                // DisconnectNamedPipe discards unread bytes. The existing v1 client
                // closes its connection after reading the complete reply. Wait for
                // EOF (or one invalid extra byte) within the same bounded deadline.
                // No wire change and no unbounded synchronous WaitForPipeDrain.
                try
                {
                    var extra = new byte[1];
                    if (await pipe.ReadAsync(extra.AsMemory(), ct).ConfigureAwait(false) != 0)
                        log.LogDebug("Unexpected bytes after completed IPC request.");
                }
                catch (IOException) { /* peer closed after receiving the reply */ }
                catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
                { log.LogDebug("IPC peer did not close before its deadline."); }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) when (ex is IOException or JsonException or OperationCanceledException or UnauthorizedAccessException)
            { log.LogWarning("Local IPC request failed: {ErrorType}", ex.GetType().Name); }
            finally
            {
                // IsConnected can be false after a peer closes or a broken pipe.
                // A server that accepted a connection must still disconnect it
                // before WaitForConnection can reuse the same protected handle.
                if (accepted) pipe.Disconnect();
            }
        }
    }
    private async Task<HostReply> RecoverAsync(CancellationToken ct)
    {
        await host.RequestRecoveryAsync(ct);
        return new(1, true, null, null); // Accepted for reconciliation, not completed.
    }
}

// Compatibility facade for the original Windows-host-specific client.
// Generic gateway code can reference the shared net10.0 assembly directly.
public sealed class HostPipeClient : IHostPlatform
{
    private readonly WindowsHostPipeClient client = new();
    public Task<HostReply> SendAsync(HostRequest request, CancellationToken ct) => client.SendAsync(request, ct);
    public ValueTask<HostSnapshot> GetStatusAsync(CancellationToken ct) => client.GetStatusAsync(ct);
    public ValueTask<HostSnapshot> SetProfileAsync(ProfileMode mode, CancellationToken ct) => client.SetProfileAsync(mode, ct);
    public ValueTask RequestRecoveryAsync(CancellationToken ct) => client.RequestRecoveryAsync(ct);
}

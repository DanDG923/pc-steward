using System.IO.Pipes;
using System.Security.Principal;
using PCSteward.Provider.Chocolatey.Native;

namespace PCSteward.Execution;

/// <summary>
/// FR-CE-05, TM-03/04/13; ADR-037: the connected part of the elevated settings fix session, after the entry point has parsed
/// the session line and checked Windows and elevation. It connects with <c>TokenImpersonationLevel.Identification</c> within
/// 30 s (22), applies the protocol-2 peer checks through a held peer handle: server PID equal to the desktop PID, fixed desktop
/// path beside the helper, same session, same SID, trusted same signer (23), then runs <see cref="CeSettingsFixSession"/>. Exit
/// codes follow protocol 2: 0 written, 24 no response, 26 a failed write.
/// </summary>
internal static class CeSettingsFixHelperBootstrap
{
    private static readonly TimeSpan ConnectionTimeout = TimeSpan.FromSeconds(30);

    internal static async Task<int> RunAsync(int desktopProcessId, string pipeName, string nonce, ReviewedHelperHost? host,
        IChocolateyHelperQualificationPort port, ICeSettingsMachine machine, TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(port);
        ArgumentNullException.ThrowIfNull(machine);
        ArgumentNullException.ThrowIfNull(clock);
        if (host is null || !OperatingSystem.IsWindows()) return ReviewedHelperBootstrap.LayoutUnavailable;
        try
        {
            using NamedPipeClientStream pipe = new(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
            using (CancellationTokenSource connection = new(ConnectionTimeout))
            {
                try { await pipe.ConnectAsync(connection.Token).ConfigureAwait(false); }
                catch (Exception exception) when (exception is IOException or OperationCanceledException or UnauthorizedAccessException or TimeoutException)
                {
                    return ReviewedHelperBootstrap.ConnectionFailed;
                }
            }
            using IChocolateyPeer? peer = OpenVerifiedPeer(pipe, desktopProcessId, host, port);
            if (peer is null) return ReviewedHelperBootstrap.PeerNotVerified;
            CeSettingsFixSessionResult result = await CeSettingsFixSession.RunAsync(pipe, nonce, machine, clock, CancellationToken.None).ConfigureAwait(false);
            return result.Exit switch
            {
                CeSettingsFixSessionExit.ResponseWritten => 0,
                CeSettingsFixSessionExit.NoResponse => ReviewedHelperBootstrap.NoResponse,
                _ => ReviewedHelperBootstrap.ResponseWriteFailed,
            };
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return ReviewedHelperBootstrap.ResponseWriteFailed;
        }
    }

    /// <summary>The protocol-2 peer checks (server PID, held handle, handle-based identity and signer). Null on any refusal.</summary>
    private static IChocolateyPeer? OpenVerifiedPeer(NamedPipeClientStream pipe, int desktopProcessId, ReviewedHelperHost host, IChocolateyHelperQualificationPort port)
    {
        IChocolateyPeer? peer = null;
        try
        {
            if (!RestrictedNamedPipe.TryGetServerProcessId(pipe, out int serverProcessId) || serverProcessId != desktopProcessId) return null;
            peer = port.OpenPeer(serverProcessId);
            if (peer is not null &&
                WindowsPeerIdentityVerifier.VerifyPeer(peer, serverProcessId, host.ExpectedDesktopPath, host.HelperPath, host.Session, host.UserSid, out _))
                return peer;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Refused below.
        }
        try { peer?.Dispose(); }
        catch (Exception exception) when (exception is not OutOfMemoryException) { }
        return null;
    }
}

/// <summary>
/// ADR-037: the ElevatedHelper composition root of the settings fix session. It constructs only the native qualification port
/// (for the held peer handle), the Windows settings machine and the system clock. A refused parse, a non-Windows host or a
/// non-elevated process exits with code 20 before any connection.
/// </summary>
public static partial class ElevatedHelperEntryPoint
{
    internal static bool SelectsCeSettingsFix(string[] arguments) => CeSettingsFixProtocol.SelectsSession(arguments);

    private static Task<int> RunCeSettingsFixAsync(string[] arguments)
    {
        if (!OperatingSystem.IsWindows() ||
            !CeSettingsFixProtocol.TryParseSession(arguments, out int desktopProcessId, out string pipeName, out string nonce) || !IsElevated())
            return Task.FromResult(20);
        return CeSettingsFixHelperBootstrap.RunAsync(desktopProcessId, pipeName, nonce, ReviewedHelperHost.TryResolve(), new NativeChocolateyHelperQualification(),
            new WindowsCeSettingsMachine(), TimeProvider.System);
    }
}

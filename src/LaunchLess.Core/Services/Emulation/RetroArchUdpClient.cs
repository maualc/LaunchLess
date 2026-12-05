using System.Net;
using System.Net.Sockets;
using System.Text;

namespace LaunchLess.Desktop.Services.Emulation;

public enum RetroArchUdpCommand
{
    PauseToggle,
    Reset,
    SaveState,
    LoadState,
    StateSlotPlus,
    StateSlotMinus,
    DiskEjectToggle,
    DiskNext,
    DiskPrev,
    Screenshot
}

public sealed record RetroArchUdpResult(bool Sent, bool BlockedByHardcore, string Message);

/// <summary>
/// Localhost-only (127.0.0.1) UDP command client for RetroArch network commands.
/// Automatically blocks SaveState/LoadState when RetroAchievements Hardcore mode is active.
/// </summary>
public sealed class RetroArchUdpClient(int port = 55355)
{
    private readonly int _port = Math.Clamp(port, 1024, 65535);

    public static string ToProtocolToken(RetroArchUdpCommand command) => command switch
    {
        RetroArchUdpCommand.PauseToggle => "PAUSE_TOGGLE",
        RetroArchUdpCommand.Reset => "RESET",
        RetroArchUdpCommand.SaveState => "SAVE_STATE",
        RetroArchUdpCommand.LoadState => "LOAD_STATE",
        RetroArchUdpCommand.StateSlotPlus => "STATE_SLOT_PLUS",
        RetroArchUdpCommand.StateSlotMinus => "STATE_SLOT_MINUS",
        RetroArchUdpCommand.DiskEjectToggle => "DISK_EJECT_TOGGLE",
        RetroArchUdpCommand.DiskNext => "DISK_NEXT",
        RetroArchUdpCommand.DiskPrev => "DISK_PREV",
        RetroArchUdpCommand.Screenshot => "SCREENSHOT",
        _ => throw new ArgumentOutOfRangeException(nameof(command))
    };

    public static bool IsBlockedInHardcore(RetroArchUdpCommand command) =>
        command is RetroArchUdpCommand.SaveState or RetroArchUdpCommand.LoadState;

    public async Task<RetroArchUdpResult> SendCommandAsync(
        RetroArchUdpCommand command,
        bool isHardcoreMode,
        CancellationToken ct = default)
    {
        if (isHardcoreMode && IsBlockedInHardcore(command))
        {
            return new RetroArchUdpResult(
                Sent: false,
                BlockedByHardcore: true,
                Message: "Bloqueado en modo Hardcore de RetroAchievements para proteger tus logros.");
        }

        var token = ToProtocolToken(command);
        var payload = Encoding.ASCII.GetBytes(token + "\n");
        try
        {
            using var udp = new UdpClient();
            var endpoint = new IPEndPoint(IPAddress.Loopback, _port);
            await udp.SendAsync(payload, endpoint, ct).ConfigureAwait(false);
            return new RetroArchUdpResult(Sent: true, BlockedByHardcore: false, Message: $"Comando enviado a RetroArch ({token}).");
        }
        catch (Exception ex) when (ex is SocketException or IOException or ObjectDisposedException)
        {
            AppDiagnosticsLog.Warning("RetroArchUdpClient", $"Failed sending UDP command '{token}' to localhost:{_port}", ex);
            return new RetroArchUdpResult(Sent: false, BlockedByHardcore: false, Message: "No se pudo comunicar con RetroArch en localhost.");
        }
    }
}

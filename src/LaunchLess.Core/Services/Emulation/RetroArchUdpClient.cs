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
    Screenshot,
    MenuToggle
}

public sealed record RetroArchUdpResult(bool Sent, bool BlockedByHardcore, string Message)
{
    public bool Confirmed { get; init; }
}

public enum RetroArchHardcoreMode
{
    Unknown,
    Disabled,
    Enabled
}

public sealed record RetroArchHardcoreGuardResult(bool Blocked, bool RequiresWarning, string? Reason);

public sealed record RetroArchSessionStatus(bool IsPaused, string SystemId, string ContentName, string ContentFingerprint);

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
        RetroArchUdpCommand.MenuToggle => "MENU_TOGGLE",
        _ => throw new ArgumentOutOfRangeException(nameof(command))
    };

    public static bool IsBlockedInHardcore(RetroArchUdpCommand command) =>
        command is RetroArchUdpCommand.SaveState or RetroArchUdpCommand.LoadState;

    /// <summary>Reads the engine's configured RetroAchievements Hardcore mode from a RetroArch <c>.cfg</c> file.</summary>
    public static RetroArchHardcoreMode ReadHardcoreModeFromConfig(string? cfgPath)
    {
        if (string.IsNullOrWhiteSpace(cfgPath) || !File.Exists(cfgPath))
            return RetroArchHardcoreMode.Unknown;
        try
        {
            var lines = File.ReadAllLines(cfgPath);
            if (lines.Any(line => line.TrimStart().StartsWith("#include", StringComparison.OrdinalIgnoreCase)))
                return RetroArchHardcoreMode.Unknown;
            var enabled = EmulatorConfigSyncService.ReadRetroArchCfgValue(lines, "cheevos_enable");
            if (string.Equals(enabled, "false", StringComparison.OrdinalIgnoreCase))
                return RetroArchHardcoreMode.Disabled;
            if (!string.Equals(enabled, "true", StringComparison.OrdinalIgnoreCase))
                return RetroArchHardcoreMode.Unknown;
            var hardcore = EmulatorConfigSyncService.ReadRetroArchCfgValue(lines, "cheevos_hardcore_mode_enable");
            if (string.Equals(hardcore, "true", StringComparison.OrdinalIgnoreCase))
                return RetroArchHardcoreMode.Enabled;
            if (string.Equals(hardcore, "false", StringComparison.OrdinalIgnoreCase))
                return RetroArchHardcoreMode.Disabled;
            return RetroArchHardcoreMode.Unknown;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return RetroArchHardcoreMode.Unknown;
        }
    }

    public static RetroArchHardcoreGuardResult EvaluateHardcoreRestriction(RetroArchUdpCommand command, RetroArchHardcoreMode mode)
    {
        if (!IsBlockedInHardcore(command))
            return new(false, false, null);
        return mode switch
        {
            RetroArchHardcoreMode.Enabled => new(true, false,
                "RetroAchievements Hardcore está activo en RetroArch: los estados rápidos están bloqueados para proteger tus logros."),
            RetroArchHardcoreMode.Unknown => new(false, true,
                "No se pudo confirmar si RetroAchievements Hardcore está activo. Usar estados podría desactivar Hardcore en esta sesión."),
            _ => new(false, false, null)
        };
    }

    public async Task<RetroArchUdpResult> RevertSessionShaderAsync(string? previousPresetPath, string contentPath, Func<bool> ownsEndpoint,
        CancellationToken ct = default)
    {
        if (!ownsEndpoint()) return new(false, false, "El puerto de RetroArch no pertenece a esta partida.");
        using var udp = NewSessionClient();
        if (await QueryStatusAsync(udp, contentPath, ct).ConfigureAwait(false) is null || !ownsEndpoint())
            return new(false, false, "No se pudo identificar la partida activa en RetroArch.");
        var payload = !string.IsNullOrWhiteSpace(previousPresetPath) && File.Exists(previousPresetPath)
            ? $"SET_SHADER {previousPresetPath}\n"
            : "SET_SHADER \"\"\n";
        try
        {
            await udp.SendAsync(Encoding.UTF8.GetBytes(payload), ct).ConfigureAwait(false);
            return new(true, false, "Shader restaurado en la sesión actual.");
        }
        catch (SocketException) { return new(false, false, "No se pudo restaurar el shader en RetroArch."); }
    }

    public async Task<RetroArchSessionStatus?> ReadSessionStatusAsync(string contentPath, Func<bool> ownsEndpoint,
        CancellationToken ct = default)
    {
        if (!ownsEndpoint()) return null;
        using var udp = NewSessionClient();
        return await QueryStatusAsync(udp, contentPath, ct).ConfigureAwait(false);
    }

    public async Task<RetroArchUdpResult> SendSessionCommandAsync(RetroArchUdpCommand command, string contentPath,
        Func<bool> ownsEndpoint, CancellationToken ct = default, RetroArchHardcoreMode hardcoreMode = RetroArchHardcoreMode.Unknown)
    {
        if (IsBlockedInHardcore(command))
        {
            if (hardcoreMode == RetroArchHardcoreMode.Enabled)
                return new(false, true, "RetroAchievements Hardcore está activo: los estados rápidos están bloqueados para proteger tus logros.");
            if (hardcoreMode != RetroArchHardcoreMode.Disabled)
                return new(false, false, "Abre Menú rápido en RetroArch para gestionar los estados según el modo activo.");
        }
        else if (command is RetroArchUdpCommand.StateSlotMinus or RetroArchUdpCommand.StateSlotPlus && hardcoreMode != RetroArchHardcoreMode.Disabled)
        {
            return new(false, hardcoreMode == RetroArchHardcoreMode.Enabled, "Abre Menú rápido en RetroArch para gestionar los slots según el modo activo.");
        }
        if (!ownsEndpoint()) return new(false, false, "El puerto de RetroArch no pertenece a esta partida.");
        if (command is RetroArchUdpCommand.DiskEjectToggle or RetroArchUdpCommand.DiskNext or RetroArchUdpCommand.DiskPrev
            && !Path.GetExtension(contentPath).Equals(".m3u", StringComparison.OrdinalIgnoreCase))
            return new(false, false, "Abre Control de disco en el Menú rápido del emulador.");

        using var udp = NewSessionClient();
        var before = await QueryStatusAsync(udp, contentPath, ct).ConfigureAwait(false);
        if (before is null || !ownsEndpoint())
            return new(false, false, "No se pudo identificar la partida activa en RetroArch.");

        var token = ToProtocolToken(command);
        try
        {
            await udp.SendAsync(Encoding.ASCII.GetBytes(token + "\n"), ct).ConfigureAwait(false);
        }
        catch (SocketException)
        {
            return new(false, false, "No se pudo enviar la acción a RetroArch.");
        }
        if (command == RetroArchUdpCommand.PauseToggle)
        {
            // Only status queries may be repeated. Repeating the action could undo it.
            for (var attempt = 0; attempt < 3 && ownsEndpoint(); attempt++)
            {
                var after = await QueryStatusAsync(udp, contentPath, ct).ConfigureAwait(false);
                if (after is null || after.ContentFingerprint != before.ContentFingerprint || after.SystemId != before.SystemId)
                    break;
                if (after.IsPaused != before.IsPaused && ownsEndpoint())
                    return new(true, false, after.IsPaused ? "Pausa confirmada." : "Reanudación confirmada.") { Confirmed = true };
                await Task.Delay(TimeSpan.FromMilliseconds(50), ct).ConfigureAwait(false);
            }
        }
        return new(true, false, "Acción enviada a RetroArch. Resultado sin confirmar.");
    }

    public async Task<RetroArchUdpResult> ApplySessionShaderAsync(string presetPath, string contentPath, Func<bool> ownsEndpoint,
        CancellationToken ct = default)
    {
        if (!Path.IsPathFullyQualified(presetPath) || presetPath.IndexOfAny(['\r', '\n', '\0']) >= 0 || !File.Exists(presetPath))
            return new(false, false, "El preset local ya no está disponible.");
        if (!ownsEndpoint()) return new(false, false, "El puerto de RetroArch no pertenece a esta partida.");
        using var udp = NewSessionClient();
        if (await QueryStatusAsync(udp, contentPath, ct).ConfigureAwait(false) is null || !ownsEndpoint())
            return new(false, false, "No se pudo identificar la partida activa en RetroArch.");
        try
        {
            await udp.SendAsync(Encoding.UTF8.GetBytes($"SET_SHADER {presetPath}\n"), ct).ConfigureAwait(false);
            return new(true, false, "Preset enviado. Comprueba el resultado en Menú rápido → Shaders. Puedes guardar o restaurar el preset allí.");
        }
        catch (SocketException) { return new(false, false, "No se pudo enviar el preset a RetroArch."); }
    }

    private UdpClient NewSessionClient()
    {
        var client = new UdpClient(AddressFamily.InterNetwork);
        client.Connect(IPAddress.Loopback, _port);
        return client;
    }

    private static async Task<RetroArchSessionStatus?> QueryStatusAsync(UdpClient udp, string contentPath, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMilliseconds(450));
        try
        {
            await udp.SendAsync("GET_STATUS\n"u8.ToArray(), timeout.Token).ConfigureAwait(false);
            var packet = await udp.ReceiveAsync(timeout.Token).ConfigureAwait(false);
            var status = ParseSessionStatus(Encoding.UTF8.GetString(packet.Buffer));
            if (status is null) return null;
            return string.Equals(status.ContentName, Path.GetFileName(contentPath), StringComparison.OrdinalIgnoreCase)
                || string.Equals(status.ContentName, Path.GetFileNameWithoutExtension(contentPath), StringComparison.OrdinalIgnoreCase)
                ? status : null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        catch (SocketException) { return null; }
    }

    public static RetroArchSessionStatus? ParseSessionStatus(string reply)
    {
        const string prefix = "GET_STATUS ";
        reply = reply.Trim();
        if (!reply.StartsWith(prefix, StringComparison.Ordinal)) return null;
        var modeEnd = reply.IndexOf(' ', prefix.Length);
        if (modeEnd < 0) return null;
        var mode = reply[prefix.Length..modeEnd];
        if (mode is not ("PAUSED" or "PLAYING")) return null;
        var systemEnd = reply.IndexOf(',', modeEnd + 1);
        var fingerprintStart = reply.LastIndexOf(",crc32=", StringComparison.Ordinal);
        var contentEnd = fingerprintStart < 0 ? reply.Length : fingerprintStart;
        if (systemEnd <= modeEnd + 1 || contentEnd <= systemEnd + 1) return null;
        return new(mode == "PAUSED", reply[(modeEnd + 1)..systemEnd], reply[(systemEnd + 1)..contentEnd],
            fingerprintStart < 0 ? "" : reply[(fingerprintStart + ",crc32=".Length)..]);
    }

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

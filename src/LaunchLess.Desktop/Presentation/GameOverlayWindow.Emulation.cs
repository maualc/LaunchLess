using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Emulation;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Emulation;
using System.Windows;
using System.Windows.Controls;

namespace LaunchLess.Desktop.Presentation;

internal sealed record GameOverlayEmulationContext(
    string SystemKey,
    string SystemDisplayName,
    string RomPath,
    bool IsRetroArch,
    string? ManualPdfPath,
    RetroArchOverlaySession? RetroArch);

internal partial class GameOverlayWindow
{
    private const double EmulationWidth = 420;
    private const double EmulationHeight = 460;

    private GameOverlayEmulationContext? _emulationContext;
    private int _retroArchPort;
    private bool _retroArchBusy;
    private uint _overlayManualPage;
    private uint _overlayManualPageCount;

    private void InitializeEmulationOverlayPanel(GameOverlayEmulationContext? context)
    {
        _emulationContext = context;
        if (context is null)
        {
            EmulationCategory.Visibility = Visibility.Collapsed;
            EmulationPanel.Visibility = Visibility.Collapsed;
            return;
        }

        EmulationCategory.Visibility = Visibility.Visible;
        EmulationSystemBadgeText.Text = $"{context.SystemDisplayName} · {Path.GetFileName(context.RomPath)}";

        // RetroArch UDP controls
        OverlayRetroArchControlsGroup.Visibility = context.IsRetroArch ? Visibility.Visible : Visibility.Collapsed;
        OverlayRetroArchActions.IsEnabled = false;
        if (context.IsRetroArch)
            _ = AppDiagnosticsLog.RunSafelyAsync(InitializeRetroArchAsync, "OverlayRetroArch",
                msg => OverlayEmulationStatusText.Text = msg, _lifetime.Token);

        // Classic controller map
        var map = ConsoleControllerMapCatalog.GetForSystem(context.SystemKey);
        OverlayControllerMapList.ItemsSource = map.Bindings.Select(b => new
        {
            Classic = b.ClassicButton,
            Target = _playStationController ? b.PlayStationLabel : b.XboxLabel,
            Keyboard = b.KeyboardLabel
        }).ToArray();

        // Local PDF manual
        if (!string.IsNullOrWhiteSpace(context.ManualPdfPath) && File.Exists(context.ManualPdfPath))
        {
            OverlayManualGroup.Visibility = Visibility.Visible;
            _overlayManualPage = 0;
            _ = AppDiagnosticsLog.RunSafelyAsync(LoadOverlayManualAsync, "OverlayManual", msg => OverlayEmulationStatusText.Text = msg);
        }
        else
        {
            OverlayManualGroup.Visibility = Visibility.Collapsed;
        }
    }

    private async Task InitializeRetroArchAsync()
    {
        if (_emulationContext?.RetroArch is not { } session) return;
        _retroArchPort = await Task.Run(session.ReadCommandPort, _lifetime.Token);
        if (_retroArchPort == 0)
        {
            OverlayEmulationStatusText.Text = LocalizationService.Translate("Para usar acciones rápidas, habilita los comandos de red en la configuración de RetroArch que usa este perfil.");
            return;
        }
        var status = await session.ReadStatusAsync(_retroArchPort, _lifetime.Token);
        if (status is null)
        {
            OverlayEmulationStatusText.Text = LocalizationService.Translate("RetroArch no confirmó qué partida está activa.");
            return;
        }
        OverlayRetroArchActions.IsEnabled = true;
        OverlayRetroArchDiscActions.Visibility = session.HasDiscPlaylist ? Visibility.Visible : Visibility.Collapsed;
        EmulationSystemBadgeText.Text += $" · {status.SystemId}";
        var shaders = await Task.Run(session.DiscoverShaders, _lifetime.Token);
        if (shaders.Count == 0) return;
        OverlayShadersGroup.Visibility = Visibility.Visible;
        OverlayShaderCombo.ItemsSource = shaders;
        OverlayShaderCombo.SelectedIndex = 0;
    }

    private async Task LoadOverlayManualAsync()
    {
        if (_emulationContext?.ManualPdfPath is not { } path || !File.Exists(path)) return;
        _overlayManualPageCount = await RomManualViewerWindow.GetPdfPageCountAsync(path);
        if (_overlayManualPageCount == 0)
        {
            OverlayManualPageText.Text = "No se pudo leer el PDF.";
            return;
        }
        await RenderOverlayManualPageAsync();
    }

    private async Task RenderOverlayManualPageAsync()
    {
        if (_emulationContext?.ManualPdfPath is not { } path || _overlayManualPageCount == 0) return;
        var img = await RomManualViewerWindow.RenderPdfPageFromFileAsync(path, _overlayManualPage, 380);
        if (img is not null) OverlayManualPreviewImage.Source = img;
        OverlayManualPageText.Text = $"Página {_overlayManualPage + 1} / {_overlayManualPageCount}";
        OverlayManualPrevBtn.IsEnabled = _overlayManualPage > 0;
        OverlayManualNextBtn.IsEnabled = _overlayManualPage + 1 < _overlayManualPageCount;
    }

    private void OverlayManualPrev_Click(object sender, RoutedEventArgs e)
    {
        if (_overlayManualPage > 0)
        {
            _overlayManualPage--;
            _ = AppDiagnosticsLog.RunSafelyAsync(RenderOverlayManualPageAsync, "OverlayManual", msg => OverlayEmulationStatusText.Text = msg);
        }
    }

    private void OverlayManualNext_Click(object sender, RoutedEventArgs e)
    {
        if (_overlayManualPage + 1 < _overlayManualPageCount)
        {
            _overlayManualPage++;
            _ = AppDiagnosticsLog.RunSafelyAsync(RenderOverlayManualPageAsync, "OverlayManual", msg => OverlayEmulationStatusText.Text = msg);
        }
    }

    private void OverlayRetroArchCommand_Click(object sender, RoutedEventArgs e)
    {
        if (_emulationContext?.RetroArch is not { } session || _retroArchPort == 0 || sender is not Button { Tag: string cmdName }) return;
        if (!Enum.TryParse<RetroArchUdpCommand>(cmdName, ignoreCase: true, out var command)) return;

        RunRetroArchAction(() => session.SendAsync(_retroArchPort, command, _lifetime.Token),
            returnToGame: command == RetroArchUdpCommand.MenuToggle);
    }

    private void OverlayApplyShader_Click(object sender, RoutedEventArgs e)
    {
        if (_emulationContext?.RetroArch is not { } session || _retroArchPort == 0
            || OverlayShaderCombo.SelectedItem is not RetroArchShaderPreset shader) return;
        RunRetroArchAction(() => session.ApplyShaderAsync(_retroArchPort, shader, _lifetime.Token));
    }

    private void RunRetroArchAction(Func<Task<RetroArchUdpResult>> execute, bool returnToGame = false)
    {
        if (_retroArchBusy) return;
        _retroArchBusy = true;
        _ = AppDiagnosticsLog.RunSafelyAsync(async () =>
        {
            try
            {
                var result = await execute();
                OverlayEmulationStatusText.Text = LocalizationService.Translate(result.Message);
                if (returnToGame && result.Sent) _returnToGame();
            }
            finally { _retroArchBusy = false; }
        }, "OverlayRetroArch", msg => OverlayEmulationStatusText.Text = msg, _lifetime.Token);
    }
}

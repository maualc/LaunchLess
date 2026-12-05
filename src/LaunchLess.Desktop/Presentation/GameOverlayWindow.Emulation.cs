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
    string EmulatorExecutablePath,
    bool IsRetroArch,
    bool IsRetroAchievementsHardcore,
    string? ManualPdfPath,
    IReadOnlyList<RetroArchShaderPreset> InstalledShaders);

internal partial class GameOverlayWindow
{
    private const double EmulationWidth = 420;
    private const double EmulationHeight = 460;

    private GameOverlayEmulationContext? _emulationContext;
    private readonly RetroArchUdpClient _retroArchUdp = new();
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
        EmulationSystemBadgeText.Text = $"{context.SystemDisplayName} · " + (context.IsRetroAchievementsHardcore
            ? "RetroAchievements Hardcore (save states bloqueados)"
            : "Emulación local");

        // RetroArch UDP controls
        OverlayRetroArchControlsGroup.Visibility = context.IsRetroArch ? Visibility.Visible : Visibility.Collapsed;
        OverlayRaSaveStateBtn.IsEnabled = !context.IsRetroAchievementsHardcore;
        OverlayRaLoadStateBtn.IsEnabled = !context.IsRetroAchievementsHardcore;

        // Classic controller map
        var map = ConsoleControllerMapCatalog.GetForSystem(context.SystemKey);
        OverlayControllerMapList.ItemsSource = map.Bindings.Select(b => new
        {
            Classic = b.ClassicButton,
            Target = _playStationController ? b.PlayStationLabel : b.XboxLabel,
            Keyboard = b.KeyboardLabel
        }).ToArray();

        // RetroArch local shaders (already installed inside user's RetroArch)
        if (context.IsRetroArch && context.InstalledShaders.Count > 0)
        {
            OverlayShadersGroup.Visibility = Visibility.Visible;
            OverlayShaderCombo.ItemsSource = context.InstalledShaders;
            OverlayShaderCombo.SelectedIndex = 0;
        }
        else
        {
            OverlayShadersGroup.Visibility = Visibility.Collapsed;
        }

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
        if (_emulationContext is null || sender is not Button { Tag: string cmdName }) return;
        if (!Enum.TryParse<RetroArchUdpCommand>(cmdName, ignoreCase: true, out var command)) return;

        _ = AppDiagnosticsLog.RunSafelyAsync(async () =>
        {
            var result = await _retroArchUdp.SendCommandAsync(command, _emulationContext.IsRetroAchievementsHardcore, _lifetime.Token);
            OverlayEmulationStatusText.Text = result.Message;
        }, "OverlayRetroArchUdp", msg => OverlayEmulationStatusText.Text = msg, _lifetime.Token);
    }

    private void OverlayApplyShader_Click(object sender, RoutedEventArgs e)
    {
        if (_emulationContext is null || OverlayShaderCombo.SelectedItem is not RetroArchShaderPreset shader) return;
        _ = AppDiagnosticsLog.RunSafelyAsync(async () =>
        {
            var romStem = Path.GetFileNameWithoutExtension(_emulationContext.RomPath);
            var cfg = await RetroArchShaderCatalogService.WriteGameOverrideAsync(
                _emulationContext.EmulatorExecutablePath,
                _emulationContext.SystemKey,
                romStem,
                shaderPresetPath: shader.FullPath,
                ct: _lifetime.Token);
            OverlayEmulationStatusText.Text = $"Shader '{shader.DisplayName}' guardado en override ({Path.GetFileName(cfg)}).";
        }, "OverlayShaderApply", msg => OverlayEmulationStatusText.Text = msg, _lifetime.Token);
    }
}

using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Emulation;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Emulation;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace LaunchLess.Desktop.Presentation;

internal sealed record GameOverlayEmulationContext(
    string SystemKey,
    string SystemDisplayName,
    string RomPath,
    bool IsRetroArch,
    string? ManualPdfPath,
    RetroArchOverlaySession? RetroArch,
    Func<CancellationToken, Task<RomGameExtras?>>? LoadRomExtrasAsync = null,
    string? GameTitle = null);

internal partial class GameOverlayWindow
{
    private const double EmulationWidth = 440;
    private const double EmulationHeight = 520;

    private GameOverlayEmulationContext? _emulationContext;
    private int _retroArchPort;
    private bool _retroArchBusy;
    private RetroArchHardcoreMode _retroArchHardcoreMode = RetroArchHardcoreMode.Unknown;
    private string? _initialShaderOverridePath;
    private string? _shaderOverrideFingerprint;
    private string? _resolvedManualPdfPath;
    private uint _overlayManualPage;
    private uint _overlayManualPageCount;
    private double _overlayManualZoom = 1.0;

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
        EmulationSystemBadgeText.Text = $"{context.SystemDisplayName} · {System.IO.Path.GetFileName(context.RomPath)}";

        // RetroArch UDP controls
        OverlayRetroArchControlsGroup.Visibility = context.IsRetroArch ? Visibility.Visible : Visibility.Collapsed;
        OverlayRetroArchActions.IsEnabled = false;
        OverlayRetroArchStateActions.IsEnabled = false;
        if (context.IsRetroArch)
            _ = AppDiagnosticsLog.RunSafelyAsync(InitializeRetroArchAsync, "OverlayRetroArch",
                msg => OverlayEmulationStatusText.Text = msg, _lifetime.Token);

        // Live RetroAchievements progress card
        _ = AppDiagnosticsLog.RunSafelyAsync(RefreshOverlayRaProgressAsync, "OverlayRaProgress",
            _ => { }, _lifetime.Token);

        // Classic controller map (visual silhouette + full binding table)
        RenderVisualControllerDiagram(context.SystemKey);

        // Local PDF manual (priority: RomGameExtras.ManualPdfPath -> auto-discovered sibling)
        _resolvedManualPdfPath = context.ManualPdfPath;
        _ = AppDiagnosticsLog.RunSafelyAsync(ResolveAndLoadOverlayManualAsync, "OverlayManual",
            msg => OverlayEmulationStatusText.Text = msg, _lifetime.Token);
    }

    private void RenderVisualControllerDiagram(string systemKey)
    {
        var map = ConsoleControllerMapCatalog.GetForSystem(systemKey);
        OverlayControllerMapList.ItemsSource = map.Bindings.Select(b => new
        {
            Classic = b.ClassicButton,
            Target = _playStationController ? b.PlayStationLabel : b.XboxLabel,
            Keyboard = b.KeyboardLabel
        }).ToArray();

        OverlayVisualGamepadGrid.Children.Clear();
        OverlayVisualGamepadGrid.ColumnDefinitions.Clear();
        OverlayVisualGamepadGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        OverlayVisualGamepadGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.15, GridUnitType.Star) });
        OverlayVisualGamepadGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var leftSide = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var centerSilhouette = new Viewbox { MaxHeight = 76, Margin = new Thickness(4, 0, 4, 0) };
        var silhouetteCanvas = new Canvas { Width = 140, Height = 82 };
        // Clean neutral geometric controller silhouette (zero brand trademarks)
        var bodyPath = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse("M 28,22 H 112 C 126,22 134,36 130,56 C 127,70 116,76 106,70 L 94,58 H 46 L 34,70 C 24,76 13,70 10,56 C 6,36 14,22 28,22 Z"),
            StrokeThickness = 2,
            Fill = new SolidColorBrush(Color.FromArgb(40, 128, 160, 220))
        };
        bodyPath.SetResourceReference(Shape.StrokeProperty, "AccentBrush");
        silhouetteCanvas.Children.Add(bodyPath);
        // D-pad cross
        var dpad = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse("M 34,34 H 42 V 40 H 48 V 48 H 42 V 54 H 34 V 48 H 28 V 40 H 34 Z"),
            Fill = new SolidColorBrush(Color.FromArgb(160, 220, 230, 250))
        };
        silhouetteCanvas.Children.Add(dpad);
        // 4 face dots
        foreach (var (cx, cy) in new[] { (102, 34), (110, 42), (102, 50), (94, 42) })
        {
            var dot = new Ellipse { Width = 7, Height = 7 };
            dot.SetResourceReference(Shape.FillProperty, "AccentBrush");
            Canvas.SetLeft(dot, cx);
            Canvas.SetTop(dot, cy);
            silhouetteCanvas.Children.Add(dot);
        }
        centerSilhouette.Child = silhouetteCanvas;

        var rightSide = new StackPanel { VerticalAlignment = VerticalAlignment.Center };

        var firstLeft = map.Bindings.Take(3);
        foreach (var b in firstLeft)
        {
            leftSide.Children.Add(new TextBlock
            {
                Text = $"{b.ClassicButton} → {(_playStationController ? b.PlayStationLabel : b.XboxLabel)}",
                FontSize = 10.5,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 1, 0, 1)
            });
        }
        var firstRight = map.Bindings.Skip(3).Take(3);
        foreach (var b in firstRight)
        {
            rightSide.Children.Add(new TextBlock
            {
                Text = $"{b.ClassicButton} → {(_playStationController ? b.PlayStationLabel : b.XboxLabel)}",
                FontSize = 10.5,
                HorizontalAlignment = HorizontalAlignment.Right,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 1, 0, 1)
            });
        }

        Grid.SetColumn(leftSide, 0);
        Grid.SetColumn(centerSilhouette, 1);
        Grid.SetColumn(rightSide, 2);
        OverlayVisualGamepadGrid.Children.Add(leftSide);
        OverlayVisualGamepadGrid.Children.Add(centerSilhouette);
        OverlayVisualGamepadGrid.Children.Add(rightSide);
    }

    private async Task RefreshOverlayRaProgressAsync()
    {
        if (_launch.GameCopyId <= 0) return;
        try
        {
            var view = await _loadAchievements(_launch.GameCopyId, _lifetime.Token);
            if (view is null || view.Achievements.Count == 0)
            {
                OverlayRaProgressCard.Visibility = Visibility.Collapsed;
                return;
            }
            var total = view.Achievements.Count;
            var unlocked = view.Achievements.Count(a => a.IsUnlocked);
            var remaining = Math.Max(0, total - unlocked);
            var pct = total > 0 ? Math.Round(unlocked * 100.0 / total, 1) : 0;
            var nextLocked = view.Achievements.FirstOrDefault(a => !a.IsUnlocked);

            OverlayRaProgressCard.Visibility = Visibility.Visible;
            OverlayRaProgressSummaryText.Text = LocalizationService.Format(
                "{0}/{1} logros ({2}%) · Faltan {3} · Modo: {4}",
                unlocked, total, pct, remaining,
                _retroArchHardcoreMode == RetroArchHardcoreMode.Enabled ? "Hardcore" : "Softcore");
            OverlayRaProgressBar.Value = pct;
            OverlayRaNextHintText.Text = nextLocked is not null
                ? LocalizationService.Format("Siguiente pendiente: {0} — {1}", nextLocked.Name, nextLocked.Description)
                : LocalizationService.Translate("¡Conjunto completado al 100%!");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppDiagnosticsLog.Warning("OverlayRaProgress", "Could not read RA progress.", ex);
        }
    }

    private void OverlayRefreshRaProgress_Click(object sender, RoutedEventArgs e)
    {
        _ = AppDiagnosticsLog.RunSafelyAsync(RefreshOverlayRaProgressAsync, "OverlayRaProgress",
            msg => OverlayEmulationStatusText.Text = msg, _lifetime.Token);
    }

    private async Task ResolveAndLoadOverlayManualAsync()
    {
        if (_emulationContext is null) return;
        if (_emulationContext.LoadRomExtrasAsync is not null)
        {
            try
            {
                var extras = await _emulationContext.LoadRomExtrasAsync(_lifetime.Token);
                if (!string.IsNullOrWhiteSpace(extras?.ManualPdfPath) && File.Exists(extras.ManualPdfPath))
                    _resolvedManualPdfPath = extras.ManualPdfPath;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                AppDiagnosticsLog.Warning("OverlayManual", "Could not read RomGameExtras for manual.", ex);
            }
        }

        if (!string.IsNullOrWhiteSpace(_resolvedManualPdfPath) && File.Exists(_resolvedManualPdfPath))
        {
            OverlayManualGroup.Visibility = Visibility.Visible;
            _overlayManualPage = 0;
            _overlayManualZoom = 1.0;
            await LoadOverlayManualAsync();
        }
        else
        {
            OverlayManualGroup.Visibility = Visibility.Collapsed;
        }
    }

    private async Task InitializeRetroArchAsync()
    {
        if (_emulationContext?.RetroArch is not { } session) return;
        _retroArchHardcoreMode = await Task.Run(session.ReadHardcoreMode, _lifetime.Token);
        OverlayHardcoreBadgeText.Visibility = Visibility.Visible;
        OverlayHardcoreBadgeText.Text = _retroArchHardcoreMode switch
        {
            RetroArchHardcoreMode.Enabled => LocalizationService.Translate("RetroAchievements (motor): Hardcore activo · los estados rápidos están bloqueados."),
            RetroArchHardcoreMode.Disabled => LocalizationService.Translate("RetroAchievements (motor): Softcore / desactivado · estados rápidos habilitados."),
            _ => LocalizationService.Translate("RetroAchievements (motor): modo sin confirmar · estados rápidos deshabilitados por seguridad.")
        };

        var existingOverride = await Task.Run(session.ReadActiveShaderOverride, _lifetime.Token);
        _initialShaderOverridePath = existingOverride?.ShaderPresetPath;
        _shaderOverrideFingerprint = existingOverride?.FileFingerprint;

        // Discover bezels (CC0 bundled + local RetroArch overlays)
        var bezels = await Task.Run(session.DiscoverBezels, _lifetime.Token);
        if (bezels.Count > 0)
        {
            OverlayBezelsGroup.Visibility = Visibility.Visible;
            OverlayBezelCombo.ItemsSource = bezels;
            OverlayBezelCombo.SelectedIndex = 0;
            var hasCore = session.CoreFolderName is not null;
            OverlaySaveBezelGameBtn.IsEnabled = hasCore;
            OverlaySaveBezelSystemBtn.IsEnabled = hasCore;
        }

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
        OverlayRetroArchStateActions.IsEnabled = _retroArchHardcoreMode == RetroArchHardcoreMode.Disabled;
        OverlayStateGuardNote.Text = _retroArchHardcoreMode == RetroArchHardcoreMode.Disabled
            ? LocalizationService.Translate("Modo Softcore confirmado: puedes guardar/cargar estados y cambiar de slot desde el overlay.")
            : LocalizationService.Translate("Estados rápidos bloqueados: RetroAchievements Hardcore activo o sin confirmar.");
        OverlayRetroArchDiscActions.Visibility = session.HasDiscPlaylist ? Visibility.Visible : Visibility.Collapsed;
        EmulationSystemBadgeText.Text += $" · {status.SystemId}";
        var shaders = await Task.Run(session.DiscoverShaders, _lifetime.Token);
        if (shaders.Count == 0) return;
        OverlayShadersGroup.Visibility = Visibility.Visible;
        OverlayShaderCombo.ItemsSource = shaders;
        OverlayShaderCombo.SelectedIndex = 0;
        var coreReady = session.CoreFolderName is not null;
        OverlaySaveShaderBtn.IsEnabled = coreReady;
        OverlaySaveSystemShaderBtn.IsEnabled = coreReady;
    }

    private async Task LoadOverlayManualAsync()
    {
        if (string.IsNullOrWhiteSpace(_resolvedManualPdfPath) || !File.Exists(_resolvedManualPdfPath)) return;
        _overlayManualPageCount = await RomManualViewerWindow.GetPdfPageCountAsync(_resolvedManualPdfPath);
        if (_overlayManualPageCount == 0)
        {
            OverlayManualPageText.Text = "No se pudo leer el PDF.";
            return;
        }
        await RenderOverlayManualPageAsync();
    }

    private async Task RenderOverlayManualPageAsync()
    {
        if (string.IsNullOrWhiteSpace(_resolvedManualPdfPath) || _overlayManualPageCount == 0) return;
        var width = (uint)Math.Clamp(Math.Round(380 * _overlayManualZoom), 260, 1200);
        var img = await RomManualViewerWindow.RenderPdfPageFromFileAsync(_resolvedManualPdfPath, _overlayManualPage, width);
        if (img is not null)
        {
            OverlayManualPreviewImage.Source = img;
            OverlayManualPreviewImage.Width = width;
        }
        OverlayManualPageText.Text = $"{_overlayManualPage + 1}/{_overlayManualPageCount} · {(int)Math.Round(_overlayManualZoom * 100)}%";
        OverlayManualPrevBtn.IsEnabled = _overlayManualPage > 0;
        OverlayManualNextBtn.IsEnabled = _overlayManualPage + 1 < _overlayManualPageCount;
    }

    internal void HandleEmulationPanelControllerAction(ControllerAction action)
    {
        switch (action)
        {
            case ControllerAction.Down:
                EmulationPanelScroll.ScrollToVerticalOffset(EmulationPanelScroll.VerticalOffset + 56);
                break;
            case ControllerAction.Up:
                EmulationPanelScroll.ScrollToVerticalOffset(Math.Max(0, EmulationPanelScroll.VerticalOffset - 56));
                break;
            case ControllerAction.LeftTrigger:
                if (_overlayManualPage > 0)
                {
                    _overlayManualPage--;
                    _ = AppDiagnosticsLog.RunSafelyAsync(RenderOverlayManualPageAsync, "OverlayManual", msg => OverlayEmulationStatusText.Text = msg);
                }
                break;
            case ControllerAction.RightTrigger:
                if (_overlayManualPage + 1 < _overlayManualPageCount)
                {
                    _overlayManualPage++;
                    _ = AppDiagnosticsLog.RunSafelyAsync(RenderOverlayManualPageAsync, "OverlayManual", msg => OverlayEmulationStatusText.Text = msg);
                }
                break;
            case ControllerAction.Previous:
                _overlayManualZoom = Math.Max(0.8, _overlayManualZoom - 0.25);
                _ = AppDiagnosticsLog.RunSafelyAsync(RenderOverlayManualPageAsync, "OverlayManual", msg => OverlayEmulationStatusText.Text = msg);
                break;
            case ControllerAction.Next:
                _overlayManualZoom = Math.Min(2.4, _overlayManualZoom + 0.25);
                _ = AppDiagnosticsLog.RunSafelyAsync(RenderOverlayManualPageAsync, "OverlayManual", msg => OverlayEmulationStatusText.Text = msg);
                break;
        }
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

    private void OverlayManualZoomOut_Click(object sender, RoutedEventArgs e)
    {
        _overlayManualZoom = Math.Max(0.8, _overlayManualZoom - 0.25);
        _ = AppDiagnosticsLog.RunSafelyAsync(RenderOverlayManualPageAsync, "OverlayManual", msg => OverlayEmulationStatusText.Text = msg);
    }

    private void OverlayManualZoomIn_Click(object sender, RoutedEventArgs e)
    {
        _overlayManualZoom = Math.Min(2.4, _overlayManualZoom + 0.25);
        _ = AppDiagnosticsLog.RunSafelyAsync(RenderOverlayManualPageAsync, "OverlayManual", msg => OverlayEmulationStatusText.Text = msg);
    }

    private void OverlayRetroArchCommand_Click(object sender, RoutedEventArgs e)
    {
        if (_emulationContext?.RetroArch is not { } session || _retroArchPort == 0 || sender is not Button { Tag: string cmdName }) return;
        if (!Enum.TryParse<RetroArchUdpCommand>(cmdName, ignoreCase: true, out var command)) return;

        RunRetroArchAction(() => session.SendAsync(_retroArchPort, command, _lifetime.Token, _retroArchHardcoreMode),
            returnToGame: command == RetroArchUdpCommand.MenuToggle);
    }

    private void OverlayApplyShader_Click(object sender, RoutedEventArgs e)
    {
        if (_emulationContext?.RetroArch is not { } session || _retroArchPort == 0
            || OverlayShaderCombo.SelectedItem is not RetroArchShaderPreset shader) return;
        RunRetroArchAction(() => session.ApplyShaderAsync(_retroArchPort, shader, _lifetime.Token));
    }

    private void OverlaySaveShaderOverride_Click(object sender, RoutedEventArgs e)
    {
        if (_retroArchBusy || _emulationContext?.RetroArch is not { } session
            || OverlayShaderCombo.SelectedItem is not RetroArchShaderPreset shader) return;
        _retroArchBusy = true;
        _ = AppDiagnosticsLog.RunSafelyAsync(async () =>
        {
            try
            {
                var written = await session.SaveReversibleShaderOverrideAsync(shader, _shaderOverrideFingerprint, _lifetime.Token);
                var updated = await Task.Run(session.ReadActiveShaderOverride, _lifetime.Token);
                _shaderOverrideFingerprint = updated?.FileFingerprint;
                OverlayEmulationStatusText.Text = written is not null
                    ? LocalizationService.Translate("Override reversible guardado para este core y juego (se aplicará también en el próximo arranque).")
                    : LocalizationService.Translate("No se pudo identificar el core activo para guardar el override.");
            }
            finally { _retroArchBusy = false; }
        }, "OverlayRetroArch", msg => OverlayEmulationStatusText.Text = msg, _lifetime.Token);
    }

    private void OverlaySaveSystemShaderOverride_Click(object sender, RoutedEventArgs e)
    {
        if (_retroArchBusy || _emulationContext?.RetroArch is not { } session
            || OverlayShaderCombo.SelectedItem is not RetroArchShaderPreset shader) return;
        _retroArchBusy = true;
        _ = AppDiagnosticsLog.RunSafelyAsync(async () =>
        {
            try
            {
                var written = await session.SaveSystemShaderOverrideAsync(shader, _lifetime.Token);
                OverlayEmulationStatusText.Text = written is not null
                    ? LocalizationService.Format("Override reversible guardado para todo el sistema/core ({0}).", session.CoreFolderName ?? "")
                    : LocalizationService.Translate("No se pudo identificar el core activo para guardar el override del sistema.");
            }
            finally { _retroArchBusy = false; }
        }, "OverlayRetroArch", msg => OverlayEmulationStatusText.Text = msg, _lifetime.Token);
    }

    private void OverlaySaveBezelGame_Click(object sender, RoutedEventArgs e) => SaveSelectedBezel(perSystem: false);
    private void OverlaySaveBezelSystem_Click(object sender, RoutedEventArgs e) => SaveSelectedBezel(perSystem: true);

    private void SaveSelectedBezel(bool perSystem)
    {
        if (_retroArchBusy || _emulationContext?.RetroArch is not { } session
            || OverlayBezelCombo.SelectedItem is not RetroArchBezelOption bezel) return;
        _retroArchBusy = true;
        _ = AppDiagnosticsLog.RunSafelyAsync(async () =>
        {
            try
            {
                var written = await session.SaveBezelOverrideAsync(bezel, perSystem, _lifetime.Token);
                OverlayEmulationStatusText.Text = written is not null
                    ? LocalizationService.Format("Bezel «{0}» guardado para {1} (reversible).", bezel.DisplayName, perSystem ? "todo el sistema" : "este juego")
                    : LocalizationService.Translate("No se pudo guardar el override de bezel para este core.");
            }
            finally { _retroArchBusy = false; }
        }, "OverlayRetroArch", msg => OverlayEmulationStatusText.Text = msg, _lifetime.Token);
    }

    private void OverlayRevertShader_Click(object sender, RoutedEventArgs e)
    {
        if (_retroArchBusy || _emulationContext?.RetroArch is not { } session) return;
        _retroArchBusy = true;
        _ = AppDiagnosticsLog.RunSafelyAsync(async () =>
        {
            try
            {
                var fileReverted = await session.RevertSavedShaderOverrideAsync(_shaderOverrideFingerprint, _lifetime.Token);
                var sysReverted = await session.RevertSystemShaderOverrideAsync(_lifetime.Token);
                var updated = await Task.Run(session.ReadActiveShaderOverride, _lifetime.Token);
                _shaderOverrideFingerprint = updated?.FileFingerprint;
                if (_retroArchPort > 0)
                {
                    var live = await session.RevertShaderAsync(_retroArchPort, _initialShaderOverridePath, _lifetime.Token);
                    OverlayEmulationStatusText.Text = fileReverted || sysReverted
                        ? LocalizationService.Translate("Shader revertido en partida y override restaurado.")
                        : LocalizationService.Translate(live.Message);
                }
                else
                {
                    OverlayEmulationStatusText.Text = fileReverted || sysReverted
                        ? LocalizationService.Translate("Override de shader restaurado para el próximo arranque.")
                        : LocalizationService.Translate("No había ningún override de shader pendiente de revertir.");
                }
            }
            finally { _retroArchBusy = false; }
        }, "OverlayRetroArch", msg => OverlayEmulationStatusText.Text = msg, _lifetime.Token);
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

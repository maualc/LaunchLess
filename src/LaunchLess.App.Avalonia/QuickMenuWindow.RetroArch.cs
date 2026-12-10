using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using LaunchLess.Desktop.Services.Emulation;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

internal sealed partial class QuickMenuWindow
{
    private LinuxRetroArchOverlaySession? _retroArchSession;
    private int _retroArchPort;
    private bool _retroArchBusy;
    private RetroArchHardcoreMode _retroArchHardcoreMode = RetroArchHardcoreMode.Unknown;
    private string? _initialRetroArchShaderPath;
    private string? _retroArchOverrideFingerprint;
    private IReadOnlyList<RetroArchShaderPreset> _retroArchShaders = [];
    private IReadOnlyList<RetroArchBezelOption> _retroArchBezels = [];
    private string? _retroArchManualPdfPath;

    private void InitializeRetroArchOverlay(LinuxGameSession game)
    {
        _retroArchSession = game.TryCreateRetroArchOverlaySession();
        if (_retroArchSession is null) return;

        Find<StackPanel>("RetroArchOverlayPanel").IsVisible = true;
        Find<WrapPanel>("RetroArchActionsPanel").IsEnabled = false;
        _ = LoadRetroArchOverlayAsync();
    }

    private async Task LoadRetroArchOverlayAsync()
    {
        if (_retroArchSession is not { } session) return;
        try
        {
            var ct = _closing.Token;
            var hardcore = await Task.Run(session.ReadHardcoreMode, ct);
            var existing = await Task.Run(session.ReadActiveShaderOverride, ct);
            _initialRetroArchShaderPath = existing?.ShaderPresetPath;
            _retroArchOverrideFingerprint = existing?.FileFingerprint;

            var hardcoreLabel = hardcore switch
            {
                RetroArchHardcoreMode.Enabled => "RetroAchievements (engine): Hardcore active · quick states are blocked.",
                RetroArchHardcoreMode.Disabled => "RetroAchievements (engine): Softcore / disabled.",
                _ => "RetroAchievements (engine): mode unconfirmed · check RetroArch Quick Menu before loading states."
            };

            var port = await Task.Run(session.ReadCommandPort, ct);
            var shaders = await Task.Run(session.DiscoverShaders, ct);
            var bezels = await Task.Run(session.DiscoverBezels, ct);
            RetroArchSessionStatus? status = port > 0 ? await session.ReadStatusAsync(port, ct) : null;
            var guessedSys = EmulationSystemCatalog.GuessSystemForFile(session.ContentName)?.Key ?? "snes";
            var map = ConsoleControllerMapCatalog.GetForSystem(guessedSys);
            var mapSummary = "Controls: " + string.Join(" · ", map.Bindings.Take(6).Select(b => $"{b.ClassicButton}→{b.XboxLabel}"));
            var manualPdf = RomManualService.FindLocalManualPdf(session.ContentPath, session.RomStem);

            Dispatcher.UIThread.Post(() =>
            {
                if (_closed) return;
                _retroArchHardcoreMode = hardcore;
                _retroArchManualPdfPath = manualPdf;
                Find<Button>("RetroArchManualButton").IsVisible = !string.IsNullOrWhiteSpace(manualPdf) && File.Exists(manualPdf);
                Find<TextBlock>("RetroArchHardcoreText").Text = hardcoreLabel;
                var mapText = Find<TextBlock>("RetroArchControllerMapText");
                mapText.Text = mapSummary;
                mapText.IsVisible = true;
                _retroArchPort = port;
                if (port == 0)
                {
                    Find<TextBlock>("RetroArchStatusText").Text = "Enable RetroArch network commands (network_cmd_enable = true) in retroarch.cfg to send live overlay actions.";
                }
                else if (status is null)
                {
                    Find<TextBlock>("RetroArchStatusText").Text = "RetroArch did not confirm the active game on the localhost UDP socket.";
                }
                else
                {
                    Find<WrapPanel>("RetroArchActionsPanel").IsEnabled = true;
                    Find<WrapPanel>("RetroArchStateActionsPanel").IsEnabled = hardcore == RetroArchHardcoreMode.Disabled;
                    Find<Button>("RetroArchDiscEjectButton").IsVisible = session.HasDiscPlaylist;
                    Find<Button>("RetroArchDiscNextButton").IsVisible = session.HasDiscPlaylist;
                    Find<TextBlock>("RetroArchStatusText").Text = $"Connected to RetroArch ({status.SystemId}) · {session.ContentName}";
                }

                if (shaders.Count > 0)
                {
                    _retroArchShaders = shaders;
                    var combo = Find<ComboBox>("RetroArchShaderBox");
                    combo.ItemsSource = shaders.Select(s => $"{s.DisplayName} ({s.Category})").ToArray();
                    combo.SelectedIndex = 0;
                    Find<StackPanel>("RetroArchShaderPanel").IsVisible = true;
                    Find<Button>("RetroArchSaveShaderButton").IsEnabled = session.CoreFolderName is not null;
                    Find<Button>("RetroArchSaveSystemShaderButton").IsEnabled = session.CoreFolderName is not null;
                    Find<Button>("RetroArchApplyShaderButton").IsEnabled = status is not null;
                }

                if (bezels.Count > 0)
                {
                    _retroArchBezels = bezels;
                    var bezelBox = Find<ComboBox>("RetroArchBezelBox");
                    bezelBox.ItemsSource = bezels.Select(b => $"{b.DisplayName} ({b.SourceLabel})").ToArray();
                    bezelBox.SelectedIndex = 0;
                    Find<StackPanel>("RetroArchBezelPanel").IsVisible = true;
                    Find<Button>("RetroArchSaveBezelGameButton").IsEnabled = session.CoreFolderName is not null;
                    Find<Button>("RetroArchSaveBezelSystemButton").IsEnabled = session.CoreFolderName is not null;
                }
            });
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (!_closed) Find<TextBlock>("RetroArchStatusText").Text = error.Message;
            });
        }
    }

    private async void RetroArchCommandClicked(object? sender, RoutedEventArgs e)
    {
        if (_retroArchBusy || _retroArchSession is not { } session || _retroArchPort == 0
            || sender is not Button { Tag: string cmdName }
            || !Enum.TryParse<RetroArchUdpCommand>(cmdName, ignoreCase: true, out var command))
            return;

        _retroArchBusy = true;
        try
        {
            var result = await session.SendAsync(_retroArchPort, command, _closing.Token, _retroArchHardcoreMode);
            if (!_closed) Find<TextBlock>("RetroArchStatusText").Text = result.Message;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            if (!_closed) Find<TextBlock>("RetroArchStatusText").Text = error.Message;
        }
        finally { _retroArchBusy = false; }
    }

    private async void RetroArchApplyShaderClicked(object? sender, RoutedEventArgs e)
    {
        if (_retroArchBusy || _retroArchSession is not { } session || _retroArchPort == 0) return;
        var idx = Find<ComboBox>("RetroArchShaderBox").SelectedIndex;
        if (idx < 0 || idx >= _retroArchShaders.Count) return;

        _retroArchBusy = true;
        try
        {
            var result = await session.ApplyShaderAsync(_retroArchPort, _retroArchShaders[idx], _closing.Token);
            if (!_closed) Find<TextBlock>("RetroArchStatusText").Text = result.Message;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            if (!_closed) Find<TextBlock>("RetroArchStatusText").Text = error.Message;
        }
        finally { _retroArchBusy = false; }
    }

    private async void RetroArchSaveShaderClicked(object? sender, RoutedEventArgs e)
    {
        if (_retroArchBusy || _retroArchSession is not { } session) return;
        var idx = Find<ComboBox>("RetroArchShaderBox").SelectedIndex;
        if (idx < 0 || idx >= _retroArchShaders.Count) return;

        _retroArchBusy = true;
        try
        {
            var written = await session.SaveReversibleShaderOverrideAsync(_retroArchShaders[idx], _retroArchOverrideFingerprint, _closing.Token);
            var updated = await Task.Run(session.ReadActiveShaderOverride, _closing.Token);
            _retroArchOverrideFingerprint = updated?.FileFingerprint;
            if (!_closed)
            {
                Find<TextBlock>("RetroArchStatusText").Text = written is not null
                    ? "Saved reversible shader override for this core and game."
                    : "Could not identify the active core to save a per-game override.";
            }
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            if (!_closed) Find<TextBlock>("RetroArchStatusText").Text = error.Message;
        }
        finally { _retroArchBusy = false; }
    }

    private async void RetroArchSaveSystemShaderClicked(object? sender, RoutedEventArgs e)
    {
        if (_retroArchBusy || _retroArchSession is not { } session) return;
        var idx = Find<ComboBox>("RetroArchShaderBox").SelectedIndex;
        if (idx < 0 || idx >= _retroArchShaders.Count) return;

        _retroArchBusy = true;
        try
        {
            var written = await session.SaveSystemShaderOverrideAsync(_retroArchShaders[idx], _closing.Token);
            if (!_closed)
                Find<TextBlock>("RetroArchStatusText").Text = written is not null
                    ? $"Saved reversible system/core shader override ({session.CoreFolderName})."
                    : "Could not identify the active core to save a system override.";
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            if (!_closed) Find<TextBlock>("RetroArchStatusText").Text = error.Message;
        }
        finally { _retroArchBusy = false; }
    }

    private void RetroArchSaveBezelGameClicked(object? sender, RoutedEventArgs e) => _ = SaveRetroArchBezelAsync(perSystem: false);
    private void RetroArchSaveBezelSystemClicked(object? sender, RoutedEventArgs e) => _ = SaveRetroArchBezelAsync(perSystem: true);

    private async Task SaveRetroArchBezelAsync(bool perSystem)
    {
        if (_retroArchBusy || _retroArchSession is not { } session) return;
        var idx = Find<ComboBox>("RetroArchBezelBox").SelectedIndex;
        if (idx < 0 || idx >= _retroArchBezels.Count) return;

        _retroArchBusy = true;
        try
        {
            var bezel = _retroArchBezels[idx];
            var written = await session.SaveBezelOverrideAsync(bezel, perSystem, _closing.Token);
            if (!_closed)
                Find<TextBlock>("RetroArchStatusText").Text = written is not null
                    ? $"Saved bezel «{bezel.DisplayName}» for {(perSystem ? "system" : "game")}."
                    : "Could not identify the active core to save a bezel override.";
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            if (!_closed) Find<TextBlock>("RetroArchStatusText").Text = error.Message;
        }
        finally { _retroArchBusy = false; }
    }

    private void RetroArchOpenManualClicked(object? sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_retroArchManualPdfPath) || !File.Exists(_retroArchManualPdfPath)) return;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                OperatingSystem.IsLinux() ? "xdg-open" : _retroArchManualPdfPath)
            {
                Arguments = OperatingSystem.IsLinux() ? _retroArchManualPdfPath : "",
                UseShellExecute = !OperatingSystem.IsLinux()
            })?.Dispose();
            Find<TextBlock>("RetroArchStatusText").Text = $"Opened manual: {Path.GetFileName(_retroArchManualPdfPath)}";
        }
        catch (Exception error)
        {
            Find<TextBlock>("RetroArchStatusText").Text = error.Message;
        }
    }

    private async void RetroArchRevertShaderClicked(object? sender, RoutedEventArgs e)
    {
        if (_retroArchBusy || _retroArchSession is not { } session) return;
        _retroArchBusy = true;
        try
        {
            var gameReverted = false;
            var systemReverted = false;
            string? gameError = null;
            string? systemError = null;

            try
            {
                gameReverted = await session.RevertSavedShaderOverrideAsync(_retroArchOverrideFingerprint, _closing.Token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                gameError = ex.Message;
            }

            try
            {
                systemReverted = await session.RevertSystemShaderOverrideAsync(_closing.Token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                systemError = ex.Message;
            }

            var updated = await Task.Run(session.ReadActiveShaderOverride, _closing.Token);
            _retroArchOverrideFingerprint = updated?.FileFingerprint;

            string? liveMessage = null;
            if (_retroArchPort > 0)
            {
                var live = await session.RevertShaderAsync(_retroArchPort, _initialRetroArchShaderPath, _closing.Token);
                liveMessage = live.Message;
            }

            if (_closed) return;

            var revertedParts = new List<string>(3);
            if (gameReverted) revertedParts.Add("per-game override");
            if (systemReverted) revertedParts.Add("system/core override");
            if (!string.IsNullOrWhiteSpace(liveMessage)) revertedParts.Add("live session");

            if (revertedParts.Count > 0)
            {
                var summary = $"Reverted shaders: {string.Join(" + ", revertedParts)}.";
                if (gameError is not null || systemError is not null)
                    summary += $" ({string.Join("; ", new[] { gameError, systemError }.Where(x => x is not null))})";
                Find<TextBlock>("RetroArchStatusText").Text = summary;
            }
            else if (gameError is not null || systemError is not null)
            {
                Find<TextBlock>("RetroArchStatusText").Text = $"Shader revert warning: {gameError ?? systemError}";
            }
            else
            {
                Find<TextBlock>("RetroArchStatusText").Text = "No saved per-game or system shader overrides to revert.";
            }
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            if (!_closed) Find<TextBlock>("RetroArchStatusText").Text = error.Message;
        }
        finally { _retroArchBusy = false; }
    }
}

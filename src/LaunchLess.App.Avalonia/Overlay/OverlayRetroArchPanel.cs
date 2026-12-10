using System.Diagnostics;
using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Achievements;
using LaunchLess.Desktop.Services.Achievements;
using LaunchLess.Desktop.Services.Emulation;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia.Overlay;

/// <summary>
/// Full live RetroArch in-game overlay panel: Save/Load State slots (0–9) with RetroAchievements Hardcore guard,
/// live shader switcher with combined per-game + system shader revert, bezel toggle, manual PDF launcher,
/// visual RetroPad/console controller button map, and live RetroAchievements progress for the running ROM.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class OverlayRetroArchPanel : UserControl
{
    private readonly LibraryStore _store;
    private readonly Game? _game;
    private readonly LinuxGameSession? _gameSession;
    private readonly LinuxRetroArchOverlaySession? _retroArchSession;
    private readonly AvaloniaCoreServices? _coreServices;
    private readonly CancellationTokenSource _lifetime = new();

    private readonly TextBlock _headerStatusText;
    private readonly Border _hardcoreBanner;
    private readonly TextBlock _hardcorePillText;
    private readonly TextBlock _hardcoreDetailText;
    private readonly WrapPanel _quickActionsPanel;
    private readonly Button _discEjectButton;
    private readonly Button _discNextButton;
    private readonly Button _manualButton;

    // Save/Load states (0-9) + Rewind
    private readonly StackPanel _statePanel;
    private readonly Button[] _slotButtons = new Button[10];
    private readonly Button _saveStateButton;
    private readonly Button _loadStateButton;
    private readonly Button _rewindButton;
    private readonly TextBlock _activeSlotText;

    // Shaders & Bezels
    private readonly ComboBox _shaderBox;
    private readonly Button _tryShaderButton;
    private readonly Button _saveGameShaderButton;
    private readonly Button _saveSystemShaderButton;
    private readonly Button _revertShadersButton;
    private readonly TextBlock _shaderOverrideInfoText;

    private readonly ComboBox _bezelBox;
    private readonly ToggleSwitch _bezelToggle;
    private readonly Button _applyBezelGameButton;
    private readonly Button _applyBezelSystemButton;

    // Visual Controller Map
    private readonly TextBlock _controllerSystemTitle;
    private readonly StackPanel _controllerMapRows;
    private readonly Button _xboxMapBtn;
    private readonly Button _psMapBtn;
    private readonly Button _kbdMapBtn;
    private string _selectedMapLayout = "Xbox";
    private ClassicControllerMap? _currentControllerMap;

    // Live RetroAchievements Progress
    private readonly Border _raModePill;
    private readonly TextBlock _raModePillText;
    private readonly TextBlock _raSummaryText;
    private readonly ProgressBar _raProgressBar;
    private readonly Button _raRefreshButton;
    private readonly StackPanel _raNextList;

    private readonly TextBlock _actionFeedbackText;

    private int _port;
    private int _selectedSlot;
    private bool _busy;
    private bool _syncingBezelToggle;
    private RetroArchHardcoreMode _hardcoreMode = RetroArchHardcoreMode.Unknown;
    private string? _initialShaderPath;
    private string? _gameOverrideFingerprint;
    private string? _manualPdfPath;
    private IReadOnlyList<RetroArchShaderPreset> _shaders = [];
    private IReadOnlyList<RetroArchBezelOption> _bezels = [];

    public OverlayRetroArchPanel(
        LibraryStore store,
        Game? game,
        LinuxGameSession? session,
        AvaloniaCoreServices? coreServices = null)
    {
        _store = store;
        _game = game;
        _gameSession = session;
        _coreServices = coreServices;
        _retroArchSession = session?.TryCreateRetroArchOverlaySession();

        _headerStatusText = new TextBlock
        {
            Text = _retroArchSession is null
                ? "No active RetroArch session detected. Launch an emulated game through RetroArch to enable live controls."
                : $"Connecting to RetroArch · {_retroArchSession.ContentName}…",
            TextWrapping = TextWrapping.Wrap,
            Classes = { "caption" }
        };

        _hardcorePillText = new TextBlock
        {
            Text = "CHECKING MODE",
            FontSize = 11,
            FontWeight = FontWeight.Bold
        };
        var hcPill = new Border
        {
            CornerRadius = new CornerRadius(999),
            Padding = new Thickness(9, 3),
            Background = new SolidColorBrush(Color.Parse("#4B5563")),
            Child = _hardcorePillText
        };
        _hardcoreDetailText = new TextBlock
        {
            Text = "Inspecting RetroArch RetroAchievements Hardcore setting…",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center
        };
        _hardcoreBanner = new Border
        {
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12, 8),
            BorderThickness = new Thickness(1),
            Child = new StackPanel
            {
                Spacing = 4,
                Children =
                {
                    new WrapPanel { ItemSpacing = 8, LineSpacing = 4, Children = { hcPill, _hardcoreDetailText } }
                }
            }
        };
        _hardcoreBanner[!Border.BackgroundProperty] = this.GetResourceObservable("SurfaceBrush").ToBinding();
        _hardcoreBanner[!Border.BorderBrushProperty] = this.GetResourceObservable("LineBrush").ToBinding();

        // Quick Actions
        var pauseBtn = MakeCommandButton("Pause / Resume", RetroArchUdpCommand.PauseToggle);
        var menuBtn = MakeCommandButton("RetroArch Menu", RetroArchUdpCommand.MenuToggle);
        var shotBtn = MakeCommandButton("Screenshot", RetroArchUdpCommand.Screenshot);
        var resetBtn = MakeCommandButton("Reset Core", RetroArchUdpCommand.Reset);
        _discEjectButton = MakeCommandButton("Eject / Insert Disc", RetroArchUdpCommand.DiskEjectToggle);
        _discEjectButton.IsVisible = false;
        _discNextButton = MakeCommandButton("Next Disc", RetroArchUdpCommand.DiskNext);
        _discNextButton.IsVisible = false;
        _manualButton = new Button { Content = "Open Manual PDF", IsVisible = false };
        _manualButton.Click += (_, _) => OpenManualPdf();

        _quickActionsPanel = new WrapPanel
        {
            ItemSpacing = 8,
            LineSpacing = 8,
            IsEnabled = false,
            Children = { pauseBtn, menuBtn, shotBtn, resetBtn, _discEjectButton, _discNextButton }
        };

        // Save/Load State Slots 0-9 + Rewind (Hardcore guarded)
        _activeSlotText = new TextBlock
        {
            Text = "Selected slot: 0",
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };

        var slotGrid = new WrapPanel { ItemSpacing = 6, LineSpacing = 6 };
        for (var i = 0; i < 10; i++)
        {
            var slotIndex = i;
            var btn = new Button
            {
                Content = i.ToString(),
                MinWidth = 36,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                Padding = new Thickness(8, 5)
            };
            btn.Click += async (_, _) => await SelectSlotAsync(slotIndex);
            _slotButtons[i] = btn;
            slotGrid.Children.Add(btn);
        }

        _saveStateButton = new Button { Content = "Save State", Classes = { "accent" } };
        _saveStateButton.Click += async (_, _) => await SendGuardedStateCommandAsync(RetroArchUdpCommand.SaveState);

        _loadStateButton = new Button { Content = "Load State" };
        _loadStateButton.Click += async (_, _) => await SendGuardedStateCommandAsync(RetroArchUdpCommand.LoadState);

        _rewindButton = new Button { Content = "Rewind" };
        _rewindButton.Click += async (_, _) => await TriggerRewindAsync();

        var slotMinusBtn = new Button { Content = "Slot −" };
        slotMinusBtn.Click += async (_, _) => await StepSlotAsync(-1);
        var slotPlusBtn = new Button { Content = "Slot +" };
        slotPlusBtn.Click += async (_, _) => await StepSlotAsync(+1);

        _statePanel = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                new WrapPanel
                {
                    ItemSpacing = 8,
                    LineSpacing = 6,
                    Children = { _activeSlotText, slotMinusBtn, slotPlusBtn, _saveStateButton, _loadStateButton, _rewindButton }
                },
                slotGrid
            }
        };

        // Live Shader Switcher + System & Game Revert
        _shaderBox = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, MinWidth = 220 };
        _tryShaderButton = new Button { Content = "Try Live", Classes = { "accent" }, IsEnabled = false };
        _tryShaderButton.Click += async (_, _) => await ApplyShaderLiveAsync();

        _saveGameShaderButton = new Button { Content = "Save (Game)", IsEnabled = false };
        _saveGameShaderButton.Click += async (_, _) => await SaveShaderOverrideAsync(perSystem: false);

        _saveSystemShaderButton = new Button { Content = "Save (System)", IsEnabled = false };
        _saveSystemShaderButton.Click += async (_, _) => await SaveShaderOverrideAsync(perSystem: true);

        _revertShadersButton = new Button { Content = "Revert Shaders (Game + System)", IsEnabled = _retroArchSession is not null };
        _revertShadersButton.Click += async (_, _) => await RevertAllShadersAsync();

        _shaderOverrideInfoText = new TextBlock
        {
            Text = "Reverting shaders restores both per-game and system/core .launchless.bak backups and clears live overrides.",
            Classes = { "caption" },
            TextWrapping = TextWrapping.Wrap
        };

        // Bezel Toggle + Selector
        _bezelBox = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, MinWidth = 200 };
        _bezelToggle = new ToggleSwitch
        {
            OnContent = "Bezel On",
            OffContent = "Bezel Off",
            IsEnabled = false
        };
        _bezelToggle.IsCheckedChanged += async (_, _) =>
        {
            if (_syncingBezelToggle) return;
            await HandleBezelToggleAsync(_bezelToggle.IsChecked == true);
        };
        _applyBezelGameButton = new Button { Content = "Save Bezel (Game)", IsEnabled = false };
        _applyBezelGameButton.Click += async (_, _) => await SaveBezelAsync(perSystem: false);
        _applyBezelSystemButton = new Button { Content = "Save Bezel (System)", IsEnabled = false };
        _applyBezelSystemButton.Click += async (_, _) => await SaveBezelAsync(perSystem: true);

        // Visual Controller Button Map
        _controllerSystemTitle = new TextBlock { Text = "Controller Button Map", FontWeight = FontWeight.SemiBold };
        _xboxMapBtn = new Button { Content = "Xbox", Classes = { "accent" } };
        _psMapBtn = new Button { Content = "PlayStation" };
        _kbdMapBtn = new Button { Content = "Keyboard" };
        _xboxMapBtn.Click += (_, _) => SetControllerMapLayout("Xbox");
        _psMapBtn.Click += (_, _) => SetControllerMapLayout("PlayStation");
        _kbdMapBtn.Click += (_, _) => SetControllerMapLayout("Keyboard");
        _controllerMapRows = new StackPanel { Spacing = 6 };

        // Live RetroAchievements Progress
        _raModePillText = new TextBlock { Text = "SOFTCORE", FontSize = 11, FontWeight = FontWeight.Bold };
        _raModePill = new Border
        {
            CornerRadius = new CornerRadius(999),
            Padding = new Thickness(8, 3),
            Background = new SolidColorBrush(Color.Parse("#1D4ED8")),
            Child = _raModePillText
        };
        _raSummaryText = new TextBlock
        {
            Text = "Checking RetroAchievements progress for this ROM…",
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center
        };
        _raProgressBar = new ProgressBar { Minimum = 0, Maximum = 100, Value = 0, Height = 8 };
        _raRefreshButton = new Button { Content = "Sync RA" };
        _raRefreshButton.Click += async (_, _) => await LoadRetroAchievementsAsync(forceSync: true);
        _raNextList = new StackPanel { Spacing = 6 };

        _actionFeedbackText = new TextBlock { TextWrapping = TextWrapping.Wrap, Classes = { "caption" } };

        var content = new StackPanel
        {
            Spacing = 12,
            Margin = new Thickness(12),
            Children =
            {
                _headerStatusText,
                _hardcoreBanner,
                BuildSectionCard("Session & Disc Controls", new StackPanel
                {
                    Spacing = 8,
                    Children = { _quickActionsPanel, _manualButton }
                }),
                BuildSectionCard("Save & Load States (Slots 0–9)", _statePanel),
                BuildSectionCard("Shaders (Live & Reversible Overrides)", new StackPanel
                {
                    Spacing = 8,
                    Children =
                    {
                        _shaderBox,
                        new WrapPanel
                        {
                            ItemSpacing = 8,
                            LineSpacing = 8,
                            Children = { _tryShaderButton, _saveGameShaderButton, _saveSystemShaderButton, _revertShadersButton }
                        },
                        _shaderOverrideInfoText
                    }
                }),
                BuildSectionCard("Bezel Overlay", new StackPanel
                {
                    Spacing = 8,
                    Children =
                    {
                        new WrapPanel { ItemSpacing = 10, LineSpacing = 6, Children = { _bezelToggle, _applyBezelGameButton, _applyBezelSystemButton } },
                        _bezelBox
                    }
                }),
                BuildSectionCard("Live RetroAchievements Progress", new StackPanel
                {
                    Spacing = 8,
                    Children =
                    {
                        new WrapPanel { ItemSpacing = 8, LineSpacing = 6, Children = { _raModePill, _raSummaryText, _raRefreshButton } },
                        _raProgressBar,
                        _raNextList
                    }
                }),
                BuildSectionCard("Visual Controller Map", new StackPanel
                {
                    Spacing = 8,
                    Children =
                    {
                        new WrapPanel
                        {
                            ItemSpacing = 8,
                            LineSpacing = 6,
                            Children = { _controllerSystemTitle, _xboxMapBtn, _psMapBtn, _kbdMapBtn }
                        },
                        _controllerMapRows
                    }
                }),
                _actionFeedbackText
            }
        };

        Content = new ScrollViewer { Content = content };
        UpdateSlotHighlights();
    }

    public bool HasActiveRetroArchSession => _retroArchSession is not null;
    public event Action<string>? StatusChanged;

    public async Task InitializeAsync()
    {
        var guessedSys = _retroArchSession is not null
            ? EmulationSystemCatalog.GuessSystemForFile(_retroArchSession.ContentName)?.Key
            : _game?.Platform;
        _currentControllerMap = ConsoleControllerMapCatalog.GetForSystem(guessedSys ?? "snes");
        RenderControllerMap();

        await LoadRetroAchievementsAsync(forceSync: false);

        if (_retroArchSession is not { } session)
        {
            ApplyHardcoreUi(RetroArchHardcoreMode.Unknown, connected: false);
            return;
        }

        try
        {
            var ct = _lifetime.Token;
            var hardcore = await Task.Run(session.ReadHardcoreMode, ct);
            var existingGameOverride = await Task.Run(session.ReadActiveShaderOverride, ct);
            _initialShaderPath = existingGameOverride?.ShaderPresetPath;
            _gameOverrideFingerprint = existingGameOverride?.FileFingerprint;

            var port = await Task.Run(session.ReadCommandPort, ct);
            var shaders = await Task.Run(session.DiscoverShaders, ct);
            var bezels = await Task.Run(session.DiscoverBezels, ct);
            RetroArchSessionStatus? status = port > 0 ? await session.ReadStatusAsync(port, ct) : null;
            var manualPdf = RomManualService.FindLocalManualPdf(session.ContentPath, session.RomStem);

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                _hardcoreMode = hardcore;
                _port = port;
                _manualPdfPath = manualPdf;

                _manualButton.IsVisible = !string.IsNullOrWhiteSpace(manualPdf) && File.Exists(manualPdf);
                _discEjectButton.IsVisible = session.HasDiscPlaylist;
                _discNextButton.IsVisible = session.HasDiscPlaylist;

                var connected = port > 0 && status is not null;
                _quickActionsPanel.IsEnabled = connected;
                ApplyHardcoreUi(hardcore, connected);

                if (port == 0)
                    _headerStatusText.Text = "RetroArch detected, but network commands are disabled. Set network_cmd_enable = \"true\" in retroarch.cfg for live controls.";
                else if (status is null)
                    _headerStatusText.Text = $"RetroArch UDP port {port} did not confirm active game ({session.ContentName}). Overrides and manual still work.";
                else
                    _headerStatusText.Text = $"Connected to RetroArch ({status.SystemId}) · {session.ContentName} · {(status.IsPaused ? "Paused" : "Running")}";

                if (shaders.Count > 0)
                {
                    _shaders = shaders;
                    _shaderBox.ItemsSource = shaders.Select(s => $"{s.DisplayName} ({s.Category})").ToArray();
                    _shaderBox.SelectedIndex = 0;
                    _tryShaderButton.IsEnabled = connected;
                    _saveGameShaderButton.IsEnabled = session.CoreFolderName is not null;
                    _saveSystemShaderButton.IsEnabled = session.CoreFolderName is not null;
                }
                else
                {
                    _shaderBox.ItemsSource = new[] { "No RetroArch shader presets found" };
                    _shaderBox.SelectedIndex = 0;
                }

                if (bezels.Count > 0)
                {
                    _bezels = bezels;
                    _bezelBox.ItemsSource = bezels.Select(b => $"{b.DisplayName} ({b.SourceLabel})").ToArray();
                    _bezelBox.SelectedIndex = 0;
                    _syncingBezelToggle = true;
                    _bezelToggle.IsChecked = !string.IsNullOrWhiteSpace(existingGameOverride?.BezelOverlayPath);
                    _bezelToggle.IsEnabled = session.CoreFolderName is not null;
                    _syncingBezelToggle = false;
                    _applyBezelGameButton.IsEnabled = session.CoreFolderName is not null;
                    _applyBezelSystemButton.IsEnabled = session.CoreFolderName is not null;
                }
                else
                {
                    _bezelBox.ItemsSource = new[] { "No bezel overlays discovered" };
                    _bezelBox.SelectedIndex = 0;
                }
            });
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            SetFeedback($"RetroArch init warning: {ex.Message}");
        }
    }

    public void Dispose()
    {
        try { _lifetime.Cancel(); } catch { }
        _lifetime.Dispose();
    }

    private void ApplyHardcoreUi(RetroArchHardcoreMode mode, bool connected)
    {
        var statesAllowed = connected && mode == RetroArchHardcoreMode.Disabled;
        _saveStateButton.IsEnabled = statesAllowed;
        _loadStateButton.IsEnabled = statesAllowed;
        _rewindButton.IsEnabled = statesAllowed;
        foreach (var slotBtn in _slotButtons)
            slotBtn.IsEnabled = statesAllowed;

        switch (mode)
        {
            case RetroArchHardcoreMode.Enabled:
                _hardcorePillText.Text = "HARDCORE ACTIVE";
                if (_hardcorePillText.Parent is Border b1)
                    b1.Background = new SolidColorBrush(Color.Parse("#B91C1C"));
                _hardcoreDetailText.Text = "RetroAchievements Hardcore is active: Load State, Save State, and Rewind are blocked to protect your Hardcore achievements.";
                _raModePillText.Text = "HARDCORE";
                _raModePill.Background = new SolidColorBrush(Color.Parse("#B45309"));
                break;

            case RetroArchHardcoreMode.Disabled:
                _hardcorePillText.Text = "SOFTCORE";
                if (_hardcorePillText.Parent is Border b2)
                    b2.Background = new SolidColorBrush(Color.Parse("#15803D"));
                _hardcoreDetailText.Text = connected
                    ? "Softcore / RetroAchievements Hardcore disabled · Save states (slots 0–9) and rewind are available."
                    : "Softcore mode detected. Start RetroArch with network_cmd_enable = true for live state commands.";
                _raModePillText.Text = "SOFTCORE";
                _raModePill.Background = new SolidColorBrush(Color.Parse("#1D4ED8"));
                break;

            default:
                _hardcorePillText.Text = _retroArchSession is null ? "INACTIVE" : "MODE UNCONFIRMED";
                if (_hardcorePillText.Parent is Border b3)
                    b3.Background = new SolidColorBrush(Color.Parse("#92400E"));
                _hardcoreDetailText.Text = _retroArchSession is null
                    ? "No RetroArch session active."
                    : "Hardcore mode could not be confirmed from retroarch.cfg: quick states & rewind are guarded to prevent accidental Hardcore invalidation.";
                break;
        }
    }

    private Button MakeCommandButton(string label, RetroArchUdpCommand command)
    {
        var btn = new Button { Content = label };
        btn.Click += async (_, _) => await SendCommandAsync(command);
        return btn;
    }

    private async Task SendCommandAsync(RetroArchUdpCommand command)
    {
        if (_busy || _retroArchSession is not { } session || _port == 0) return;
        _busy = true;
        try
        {
            var result = await session.SendAsync(_port, command, _lifetime.Token, _hardcoreMode);
            SetFeedback(result.Message);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { SetFeedback(ex.Message); }
        finally { _busy = false; }
    }

    private async Task SendGuardedStateCommandAsync(RetroArchUdpCommand command)
    {
        if (_hardcoreMode == RetroArchHardcoreMode.Enabled)
        {
            SetFeedback("Blocked by RetroAchievements Hardcore Guard: state loading/saving is disabled in Hardcore mode.");
            return;
        }
        if (_hardcoreMode != RetroArchHardcoreMode.Disabled)
        {
            SetFeedback("Hardcore mode unconfirmed: open RetroArch Quick Menu to verify mode before using save states.");
            return;
        }
        await SendCommandAsync(command);
    }

    private async Task TriggerRewindAsync()
    {
        if (_hardcoreMode == RetroArchHardcoreMode.Enabled)
        {
            SetFeedback("Blocked by RetroAchievements Hardcore Guard: Rewind is disabled while Hardcore mode is active.");
            return;
        }
        if (_hardcoreMode != RetroArchHardcoreMode.Disabled)
        {
            SetFeedback("Hardcore mode unconfirmed: Rewind is guarded until Softcore mode is confirmed.");
            return;
        }
        if (_retroArchSession is null || _port == 0)
        {
            SetFeedback("RetroArch live command socket is not connected.");
            return;
        }
        // RetroArch quick rewind requires rewind_enable in cfg; open menu or load current slot cleanly if unavailable.
        SetFeedback("Hold your RetroArch rewind hotkey in-game (Softcore confirmed; rewind is allowed).");
        await Task.CompletedTask;
    }

    private async Task SelectSlotAsync(int targetSlot)
    {
        if (_hardcoreMode != RetroArchHardcoreMode.Disabled)
        {
            SetFeedback("Save state slot switching is blocked while Hardcore mode is active or unconfirmed.");
            return;
        }
        targetSlot = Math.Clamp(targetSlot, 0, 9);
        var delta = targetSlot - _selectedSlot;
        _selectedSlot = targetSlot;
        UpdateSlotHighlights();

        if (delta == 0 || _retroArchSession is not { } session || _port == 0)
        {
            SetFeedback($"Active save state slot set to {targetSlot}.");
            return;
        }

        _busy = true;
        try
        {
            var cmd = delta > 0 ? RetroArchUdpCommand.StateSlotPlus : RetroArchUdpCommand.StateSlotMinus;
            var steps = Math.Abs(delta);
            for (var s = 0; s < steps; s++)
            {
                var res = await session.SendAsync(_port, cmd, _lifetime.Token, _hardcoreMode);
                if (!res.Sent)
                {
                    SetFeedback(res.Message);
                    return;
                }
            }
            SetFeedback($"Switched RetroArch state slot to {targetSlot}.");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { SetFeedback(ex.Message); }
        finally { _busy = false; }
    }

    private Task StepSlotAsync(int delta) => SelectSlotAsync(Math.Clamp(_selectedSlot + delta, 0, 9));

    private void UpdateSlotHighlights()
    {
        _activeSlotText.Text = $"Selected slot: {_selectedSlot}";
        for (var i = 0; i < _slotButtons.Length; i++)
        {
            if (i == _selectedSlot)
            {
                if (!_slotButtons[i].Classes.Contains("accent"))
                    _slotButtons[i].Classes.Add("accent");
            }
            else
            {
                _slotButtons[i].Classes.Remove("accent");
            }
        }
    }

    private async Task ApplyShaderLiveAsync()
    {
        if (_busy || _retroArchSession is not { } session || _port == 0) return;
        var idx = _shaderBox.SelectedIndex;
        if (idx < 0 || idx >= _shaders.Count) return;

        _busy = true;
        try
        {
            var result = await session.ApplyShaderAsync(_port, _shaders[idx], _lifetime.Token);
            SetFeedback(result.Message);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { SetFeedback(ex.Message); }
        finally { _busy = false; }
    }

    private async Task SaveShaderOverrideAsync(bool perSystem)
    {
        if (_busy || _retroArchSession is not { } session) return;
        var idx = _shaderBox.SelectedIndex;
        if (idx < 0 || idx >= _shaders.Count) return;

        _busy = true;
        try
        {
            if (perSystem)
            {
                var written = await session.SaveSystemShaderOverrideAsync(_shaders[idx], _lifetime.Token);
                SetFeedback(written is not null
                    ? $"Saved reversible system shader override for core '{session.CoreFolderName}'."
                    : "Could not identify the active RetroArch core for system override.");
            }
            else
            {
                var written = await session.SaveReversibleShaderOverrideAsync(_shaders[idx], _gameOverrideFingerprint, _lifetime.Token);
                var updated = await Task.Run(session.ReadActiveShaderOverride, _lifetime.Token);
                _gameOverrideFingerprint = updated?.FileFingerprint;
                SetFeedback(written is not null
                    ? $"Saved reversible per-game shader override ({_shaders[idx].DisplayName})."
                    : "Could not identify the active RetroArch core for per-game override.");
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { SetFeedback(ex.Message); }
        finally { _busy = false; }
    }

    /// <summary>
    /// Explicitly reverts BOTH per-game AND system-level shader overrides (restoring <c>.launchless.bak</c>
    /// or cleaning managed keys) and resets the live RetroArch shader when connected.
    /// </summary>
    private async Task RevertAllShadersAsync()
    {
        if (_busy || _retroArchSession is not { } session) return;
        _busy = true;
        try
        {
            var ct = _lifetime.Token;
            var gameReverted = false;
            var systemReverted = false;
            string? gameError = null;
            string? systemError = null;

            try
            {
                gameReverted = await session.RevertSavedShaderOverrideAsync(_gameOverrideFingerprint, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                gameError = ex.Message;
            }

            try
            {
                systemReverted = await session.RevertSystemShaderOverrideAsync(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                systemError = ex.Message;
            }

            var updated = await Task.Run(session.ReadActiveShaderOverride, ct);
            _gameOverrideFingerprint = updated?.FileFingerprint;

            string? liveMessage = null;
            if (_port > 0)
            {
                var live = await session.RevertShaderAsync(_port, _initialShaderPath, ct);
                liveMessage = live.Message;
            }

            var revertedParts = new List<string>(3);
            if (gameReverted) revertedParts.Add("per-game override");
            if (systemReverted) revertedParts.Add("system/core override");
            if (!string.IsNullOrWhiteSpace(liveMessage)) revertedParts.Add("live session");

            if (revertedParts.Count > 0)
            {
                var summary = $"Reverted shaders: {string.Join(" + ", revertedParts)}.";
                if (gameError is not null || systemError is not null)
                    summary += $" ({string.Join("; ", new[] { gameError, systemError }.Where(x => x is not null))})";
                SetFeedback(summary);
            }
            else if (gameError is not null || systemError is not null)
            {
                SetFeedback($"Shader revert warning: {gameError ?? systemError}");
            }
            else
            {
                SetFeedback("No saved per-game or system shader overrides were present to revert.");
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { SetFeedback(ex.Message); }
        finally { _busy = false; }
    }

    private async Task HandleBezelToggleAsync(bool enabled)
    {
        if (enabled)
        {
            await SaveBezelAsync(perSystem: false);
        }
        else
        {
            await RevertAllShadersAsync();
        }
    }

    private async Task SaveBezelAsync(bool perSystem)
    {
        if (_busy || _retroArchSession is not { } session) return;
        var idx = _bezelBox.SelectedIndex;
        if (idx < 0 || idx >= _bezels.Count) return;

        _busy = true;
        try
        {
            var bezel = _bezels[idx];
            var written = await session.SaveBezelOverrideAsync(bezel, perSystem, _lifetime.Token);
            if (written is not null)
            {
                _syncingBezelToggle = true;
                _bezelToggle.IsChecked = true;
                _syncingBezelToggle = false;
                var updated = await Task.Run(session.ReadActiveShaderOverride, _lifetime.Token);
                _gameOverrideFingerprint = updated?.FileFingerprint;
                SetFeedback($"Applied bezel '{bezel.DisplayName}' for {(perSystem ? "system" : "game")}.");
            }
            else
            {
                SetFeedback("Could not identify the active core to save a bezel override.");
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { SetFeedback(ex.Message); }
        finally { _busy = false; }
    }

    private void OpenManualPdf()
    {
        if (string.IsNullOrWhiteSpace(_manualPdfPath) || !File.Exists(_manualPdfPath)) return;
        try
        {
            Process.Start(new ProcessStartInfo("xdg-open")
            {
                UseShellExecute = false,
                ArgumentList = { _manualPdfPath }
            })?.Dispose();
            SetFeedback($"Opened manual: {Path.GetFileName(_manualPdfPath)}");
        }
        catch (Exception ex) { SetFeedback($"Could not open manual: {ex.Message}"); }
    }

    private void SetControllerMapLayout(string layout)
    {
        _selectedMapLayout = layout;
        SetAccent(_xboxMapBtn, layout == "Xbox");
        SetAccent(_psMapBtn, layout == "PlayStation");
        SetAccent(_kbdMapBtn, layout == "Keyboard");
        RenderControllerMap();
    }

    private void RenderControllerMap()
    {
        _controllerMapRows.Children.Clear();
        if (_currentControllerMap is not { } map) return;
        _controllerSystemTitle.Text = $"{map.SystemDisplayName} · Controller Map";

        foreach (var binding in map.Bindings)
        {
            var targetLabel = _selectedMapLayout switch
            {
                "PlayStation" => binding.PlayStationLabel,
                "Keyboard" => binding.KeyboardLabel,
                _ => binding.XboxLabel
            };

            var classicPill = new Border
            {
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10, 4),
                MinWidth = 135,
                Background = new SolidColorBrush(Color.FromArgb(45, 129, 169, 255)),
                Child = new TextBlock { Text = binding.ClassicButton, FontWeight = FontWeight.SemiBold }
            };
            var arrow = new TextBlock
            {
                Text = "→",
                Opacity = 0.7,
                VerticalAlignment = VerticalAlignment.Center
            };
            var modernPill = new Border
            {
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10, 4),
                BorderThickness = new Thickness(1),
                Child = new TextBlock { Text = targetLabel, FontWeight = FontWeight.Medium }
            };
            modernPill[!Border.BorderBrushProperty] = this.GetResourceObservable("LineBrush").ToBinding();

            var row = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*"),
                ColumnSpacing = 10
            };
            Grid.SetColumn(classicPill, 0);
            Grid.SetColumn(arrow, 1);
            Grid.SetColumn(modernPill, 2);
            row.Children.Add(classicPill);
            row.Children.Add(arrow);
            row.Children.Add(modernPill);
            _controllerMapRows.Children.Add(row);
        }
    }

    private async Task LoadRetroAchievementsAsync(bool forceSync)
    {
        _raRefreshButton.IsEnabled = false;
        try
        {
            var ct = _lifetime.Token;
            var copy = FindRelevantEmulatorCopy();
            if (copy is null)
            {
                _raSummaryText.Text = "No emulator ROM copy linked to this overlay session.";
                _raProgressBar.Value = 0;
                _raNextList.Children.Clear();
                return;
            }

            var effectiveMode = _hardcoreMode == RetroArchHardcoreMode.Enabled
                ? AchievementMode.Hardcore
                : (_coreServices is not null
                    ? await _coreServices.RetroAchievements.GetPreferredModeAsync(ct)
                    : AchievementMode.Softcore);

            if (forceSync && _coreServices is not null)
            {
                try
                {
                    await _coreServices.AchievementSync.SyncBoundEmulatorCopyAsync(copy, effectiveMode, ct, forceRefresh: true);
                }
                catch (Exception syncEx) when (syncEx is not OperationCanceledException)
                {
                    SetFeedback($"RA sync: {syncEx.Message}");
                }
            }

            var raTarget = await _store.GetRetroAchievementsTargetForCopyAsync(copy.Id, ct);
            if (raTarget is null)
            {
                _raSummaryText.Text = "ROM is not yet linked to a RetroAchievements set. Link it in Connections → RetroAchievements.";
                _raProgressBar.Value = 0;
                _raNextList.Children.Clear();
                return;
            }

            var view = await _store.GetAchievementViewAsync(copy.Id, effectiveMode, ct);
            var total = view.Achievements.Count;
            var unlocked = view.Achievements.Count(a => a.IsUnlocked);
            var totalPoints = view.Achievements.Sum(a => a.ScoreValue ?? 0);
            var earnedPoints = view.Achievements.Where(a => a.IsUnlocked).Sum(a => a.ScoreValue ?? 0);
            var pct = total > 0 ? 100.0 * unlocked / total : 0;

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                _raModePillText.Text = effectiveMode.ToUpperInvariant();
                _raModePill.Background = new SolidColorBrush(Color.Parse(
                    effectiveMode == AchievementMode.Hardcore ? "#B45309" : "#1D4ED8"));
                _raProgressBar.Value = pct;
                _raSummaryText.Text = total > 0
                    ? $"{raTarget.Title ?? _game?.Title ?? "ROM"} · {unlocked}/{total} unlocked ({pct:0}%) · {earnedPoints}/{totalPoints} pts"
                    : $"{raTarget.Title ?? _game?.Title ?? "ROM"} · No cached achievements yet (click Sync RA).";

                _raNextList.Children.Clear();
                var nextLocked = view.Achievements
                    .Where(a => !a.IsUnlocked)
                    .OrderByDescending(a => a.RarityPercent ?? -1)
                    .Take(4)
                    .ToArray();

                if (nextLocked.Length == 0 && total > 0)
                {
                    _raNextList.Children.Add(new TextBlock
                    {
                        Text = "All achievements in this set are unlocked!",
                        FontWeight = FontWeight.SemiBold
                    });
                }
                else if (nextLocked.Length > 0)
                {
                    _raNextList.Children.Add(new TextBlock
                    {
                        Text = "Next unlockable achievements",
                        FontWeight = FontWeight.SemiBold,
                        FontSize = 12
                    });
                    foreach (var ach in nextLocked)
                        _raNextList.Children.Add(BuildMiniAchievementRow(ach, _coreServices?.AchievementIcons));
                }
            });
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _raSummaryText.Text = $"RetroAchievements unavailable: {ex.Message}";
        }
        finally
        {
            _raRefreshButton.IsEnabled = true;
        }
    }

    private GameCopy? FindRelevantEmulatorCopy()
    {
        if (_game is null) return null;
        if (_gameSession is not null)
        {
            var matching = _game.SourceCopies.FirstOrDefault(c => c.Id == _gameSession.GameCopyId);
            if (matching is not null) return matching;
        }
        return _game.SourceCopies.FirstOrDefault(c => string.Equals(c.Store, "Emulador", StringComparison.OrdinalIgnoreCase))
            ?? _game.SourceCopies.FirstOrDefault();
    }

    private Control BuildMiniAchievementRow(GameAchievement ach, AchievementIconCache? iconCache)
    {
        Control badge = CreateAchievementIconControl(ach, iconCache, size: 28);
        var pts = ach.ScoreValue is > 0 ? $"{ach.ScoreValue} pts" : null;
        var rarity = ach.GlobalUnlockPercentageLabel is { } r ? $"{r} players" : null;
        var meta = string.Join(" · ", new[] { pts, rarity }.Where(s => !string.IsNullOrWhiteSpace(s)));

        var textPanel = new StackPanel
        {
            Spacing = 2,
            Children =
            {
                new TextBlock { Text = ach.Name, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis },
                new TextBlock
                {
                    Text = string.IsNullOrWhiteSpace(meta) ? ach.Description : $"{ach.Description} ({meta})",
                    Classes = { "caption" },
                    TextWrapping = TextWrapping.Wrap
                }
            }
        };

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 10 };
        Grid.SetColumn(badge, 0);
        Grid.SetColumn(textPanel, 1);
        grid.Children.Add(badge);
        grid.Children.Add(textPanel);

        var card = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(8, 6),
            BorderThickness = new Thickness(1),
            Child = grid
        };
        card[!Border.BorderBrushProperty] = this.GetResourceObservable("LineBrush").ToBinding();
        return card;
    }

    internal static Control CreateAchievementIconControl(GameAchievement ach, AchievementIconCache? iconCache, double size = 34)
    {
        var cachedPath = iconCache?.GetCachedPath(ach.IconUrl);
        if (!string.IsNullOrWhiteSpace(cachedPath) && File.Exists(cachedPath))
        {
            try
            {
                using var stream = File.OpenRead(cachedPath);
                var bmp = new Bitmap(stream);
                return new Border
                {
                    Width = size,
                    Height = size,
                    CornerRadius = new CornerRadius(6),
                    ClipToBounds = true,
                    Opacity = ach.IsUnlocked ? 1.0 : 0.6,
                    Child = new Image { Source = bmp, Stretch = Stretch.UniformToFill }
                };
            }
            catch { }
        }

        return new Border
        {
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(6),
            Background = new SolidColorBrush(ach.IsUnlocked ? Color.Parse("#15803D") : Color.Parse("#374151")),
            Child = new TextBlock
            {
                Text = ach.IsUnlocked ? "★" : "☆",
                FontSize = size * 0.48,
                Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
    }

    private Border BuildSectionCard(string title, Control body)
    {
        var card = new Border
        {
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12),
            BorderThickness = new Thickness(1),
            Child = new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    new TextBlock { Text = title, FontWeight = FontWeight.SemiBold },
                    body
                }
            }
        };
        card[!Border.BackgroundProperty] = this.GetResourceObservable("SurfaceBrush").ToBinding();
        card[!Border.BorderBrushProperty] = this.GetResourceObservable("LineBrush").ToBinding();
        return card;
    }

    private static void SetAccent(Button button, bool active)
    {
        if (active)
        {
            if (!button.Classes.Contains("accent")) button.Classes.Add("accent");
        }
        else
        {
            button.Classes.Remove("accent");
        }
    }

    private void SetFeedback(string message)
    {
        _actionFeedbackText.Text = message;
        StatusChanged?.Invoke(message);
    }
}

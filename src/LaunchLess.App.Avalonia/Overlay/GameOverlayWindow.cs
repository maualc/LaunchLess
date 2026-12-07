using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using LaunchLess.Core.Platform;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia.Overlay;

/// <summary>
/// Dedicated Linux in-game overlay window with floating/pinnable panel dock & compact Pinned HUD bar:
/// Multi-Game Quick Resume with Anti-Cheat Guard, PipeWire/PulseAudio per-game audio mixer,
/// interactive checklist notes, per-achievement list with icons/rarity/pinned tracker,
/// stopwatch & break reminder alarm, unified Friends & embedded Steam Chat (CEF OSR),
/// integrated Overlay Browser (PCGamingWiki/HLTB/Steam Guides + virtual pointer + OSK),
/// full live RetroArch controls with system+game shader revert, hwmon telemetry, and configurable hotkey.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class GameOverlayWindow : Window
{
    private const double ExpandedWidth = 860;
    private const double ExpandedHeight = 680;
    private const double CompactHudHeight = 132;

    private readonly LibraryStore _store;
    private readonly LinuxQuickControls _controls;
    private readonly LinuxGameSession? _session;
    private readonly Game? _game;
    private readonly AvaloniaCoreServices? _coreServices;
    private readonly LinuxPerformanceTelemetry _telemetry = new();
    private readonly LinuxGameOverlayHost _overlayHost = new();
    private readonly DispatcherTimer _tickTimer = new() { Interval = TimeSpan.FromSeconds(1) };

    // Top bar & Pinned HUD widgets
    private readonly TextBlock _hotkeyBadgeText;
    private readonly Button _compactModeBtn;
    private readonly Border _pinnedHudBar;
    private readonly Border _hudTelemetryPill;
    private readonly TextBlock _hudTelemetryText;
    private readonly Border _hudTimerPill;
    private readonly TextBlock _hudTimerText;
    private readonly Border _hudAchievementsPill;
    private readonly TextBlock _hudAchievementsText;
    private readonly Border _hudNotePill;
    private readonly TextBlock _hudNoteText;
    private readonly Border _hudAntiCheatPill;
    private readonly TextBlock _hudAntiCheatText;

    // Session tab controls
    private readonly TextBlock _timerText;
    private readonly TextBlock _perfText;
    private readonly TextBlock _envText;
    private readonly TextBlock _statusText;
    private readonly Button _pauseButton;
    private readonly ToggleSwitch _pinTelemetryToggle;
    private readonly ToggleSwitch _pinNoteToggle;
    private readonly StackPanel _streamsPanel;
    private readonly TextBox _notesBox;
    private readonly TabControl _tabs;
    private readonly Button[] _gamepadButtons;

    // Modular overlay panels
    private readonly OverlayQuickResumePanel _quickResumePanel;
    private readonly OverlayHotkeyPicker _hotkeyPicker;
    private readonly OverlayAchievementsPanel _achievementsPanel;
    private readonly OverlayTimerPanel _timerPanel;
    private readonly OverlayFriendsPanel _friendsPanel;
    private readonly OverlayBrowserPanel _browserPanel;
    private readonly OverlayRetroArchPanel _retroArchPanel;

    private string _activeHotkey = OverlayHotkeyConfig.DefaultHotkey;
    private bool _compactHudMode;
    private bool _retroArchInitialized;
    private bool _friendsInitialized;
    private IReadOnlyList<GameAchievement> _pinnedAchievements = [];

    public GameOverlayWindow(
        LibraryStore store,
        LinuxQuickControls controls,
        Game? game = null,
        LinuxGameSession? session = null,
        AvaloniaCoreServices? coreServices = null)
    {
        _store = store;
        _controls = controls;
        _game = game;
        _session = session;
        _coreServices = coreServices;

        Title = game is null ? "LaunchLess Game Overlay" : $"Game Overlay · {game.Title}";
        Width = ExpandedWidth;
        Height = ExpandedHeight;
        MinWidth = 560;
        MinHeight = 110;
        Topmost = true;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        AvaloniaAppearanceService.ApplyToWindow(this);
        this[!BackgroundProperty] = this.GetResourceObservable("CanvasBrush").ToBinding();
        this[!ForegroundProperty] = this.GetResourceObservable("TextBrush").ToBinding();

        var env = _overlayHost.DetectEnvironment();
        _envText = new TextBlock { Text = $"{env.SessionKind} · {env.Summary}", Classes = { "caption" }, TextWrapping = TextWrapping.Wrap };
        _timerText = new TextBlock { Text = "Session: 00:00:00", FontSize = 18, FontWeight = FontWeight.SemiBold };
        _perfText = new TextBlock { Text = "CPU · GPU · RAM", Classes = { "caption" } };
        _statusText = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.88, FontSize = 12 };

        // Top Header + Compact Pinned HUD Mode
        _hotkeyBadgeText = new TextBlock
        {
            Text = _activeHotkey,
            FontSize = 11.5,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        var hotkeyBadge = new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 3),
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
            Child = _hotkeyBadgeText
        };
        hotkeyBadge[!Border.BackgroundProperty] = this.GetResourceObservable("SurfaceBrush").ToBinding();
        hotkeyBadge[!Border.BorderBrushProperty] = this.GetResourceObservable("LineBrush").ToBinding();

        _compactModeBtn = new Button { Content = "Compact Pinned HUD", Padding = new Thickness(10, 5) };
        _compactModeBtn.Click += (_, _) => ToggleCompactHudMode();

        var closeBtn = new Button { Content = "Return to game", IsCancel = true };
        closeBtn.Click += (_, _) => Close();

        // Pinned HUD Bar pills
        (_hudTelemetryPill, _hudTelemetryText) = CreateHudPill("Telemetry: reading…", "#1E293B");
        (_hudTimerPill, _hudTimerText) = CreateHudPill("SW 00:00:00", "#1E3A5F");
        _hudTimerPill.IsVisible = false;
        (_hudAchievementsPill, _hudAchievementsText) = CreateHudPill("Next: —", "#14532D");
        _hudAchievementsPill.IsVisible = false;
        (_hudNotePill, _hudNoteText) = CreateHudPill("Note: —", "#3B2F4A");
        _hudNotePill.IsVisible = false;
        (_hudAntiCheatPill, _hudAntiCheatText) = CreateHudPill("Anti-Cheat Protected", "#991B1B");
        _hudAntiCheatPill.IsVisible = false;

        _pinnedHudBar = new Border
        {
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(10, 7),
            BorderThickness = new Thickness(1),
            Child = new WrapPanel
            {
                ItemSpacing = 8,
                LineSpacing = 6,
                Children = { _hudTelemetryPill, _hudTimerPill, _hudAchievementsPill, _hudNotePill, _hudAntiCheatPill }
            }
        };
        _pinnedHudBar[!Border.BackgroundProperty] = this.GetResourceObservable("SurfaceBrush").ToBinding();
        _pinnedHudBar[!Border.BorderBrushProperty] = this.GetResourceObservable("LineBrush").ToBinding();

        // Primary Session actions
        var antiCheatBlocked = CheckSessionAntiCheatSafe(session, out var antiCheatName);
        _pauseButton = new Button
        {
            Content = antiCheatBlocked
                ? $"Pause Blocked ({antiCheatName})"
                : session?.IsPaused == true ? "Resume game" : "Pause game (Quick Resume)",
            Classes = { "accent" },
            IsEnabled = session is not null && (session.IsPaused || (session.CanPause && !antiCheatBlocked))
        };
        _pauseButton.Click += async (_, _) => await TogglePauseAsync();

        var screenshotBtn = new Button { Content = "Quick screenshot" };
        screenshotBtn.Click += async (_, _) => await CaptureQuickScreenshotAsync();

        var forceQuitBtn = new Button { Content = "Force quit game safely", IsEnabled = session is not null };
        forceQuitBtn[!ForegroundProperty] = this.GetResourceObservable("ErrorBrush").ToBinding();
        forceQuitBtn.Click += async (_, _) => await ForceQuitAsync();

        _pinTelemetryToggle = new ToggleSwitch
        {
            OnContent = "Telemetry HUD Pinned",
            OffContent = "Pin Telemetry HUD",
            IsChecked = true
        };
        _pinTelemetryToggle.IsCheckedChanged += (_, _) => UpdatePinnedHudVisibility();

        // Multi-Game Quick Resume Panel
        _quickResumePanel = new OverlayQuickResumePanel(
            this,
            _store,
            _session,
            _coreServices?.Platform.SessionRegistry,
            _game);
        _quickResumePanel.StatusChanged += msg => _statusText.Text = msg;
        _quickResumePanel.SessionStateChanged += UpdateSessionPauseButton;

        // Configurable Overlay Hotkey Picker
        _hotkeyPicker = new OverlayHotkeyPicker(_store);
        _hotkeyPicker.HotkeyChanged += hk =>
        {
            _activeHotkey = hk;
            _hotkeyBadgeText.Text = hk;
        };
        _hotkeyPicker.StatusChanged += msg => _statusText.Text = msg;

        // Tab 0: Session, Multi-Game Quick Resume, PipeWire Audio Mixer & Hotkey
        _streamsPanel = new StackPanel { Spacing = 8 };
        var refreshStreamsBtn = new Button { Content = "Refresh game audio streams" };
        refreshStreamsBtn.Click += async (_, _) => await RefreshAudioStreamsAsync();

        var sessionTab = new TabItem
        {
            Header = "Session & Audio",
            Content = new ScrollViewer
            {
                Content = new StackPanel
                {
                    Spacing = 12,
                    Margin = new Thickness(12),
                    Children =
                    {
                        new WrapPanel
                        {
                            ItemSpacing = 12,
                            LineSpacing = 6,
                            Children = { _timerText, _pinTelemetryToggle }
                        },
                        _perfText,
                        _envText,
                        new WrapPanel { ItemSpacing = 8, LineSpacing = 8, Children = { _pauseButton, screenshotBtn, forceQuitBtn } },
                        BuildCard("Multi-Game Quick Resume & Anti-Cheat Filter", _quickResumePanel),
                        BuildCard("Per-game PipeWire / PulseAudio Mixer", new StackPanel
                        {
                            Spacing = 8,
                            Children = { refreshStreamsBtn, _streamsPanel }
                        }),
                        BuildCard("Overlay Shortcut Hotkey", _hotkeyPicker)
                    }
                }
            }
        };

        // Tab 1: Notes & Checklists
        _notesBox = new TextBox
        {
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 260,
            MaxLength = GameNote.MaximumLength,
            PlaceholderText = "Jot down puzzle hints, builds, or checklists (- [ ] item)…"
        };
        _notesBox.TextChanged += (_, _) => UpdatePinnedNoteHud();

        var addCheckBtn = new Button { Content = "+ Checklist item" };
        addCheckBtn.Click += (_, _) =>
        {
            var prefix = string.IsNullOrEmpty(_notesBox.Text) || _notesBox.Text.EndsWith('\n') ? "- [ ] " : "\n- [ ] ";
            _notesBox.Text = (_notesBox.Text ?? "") + prefix;
            _notesBox.CaretIndex = _notesBox.Text.Length;
            _notesBox.Focus();
        };
        var toggleCheckBtn = new Button { Content = "Toggle [x]" };
        toggleCheckBtn.Click += (_, _) => ToggleCurrentChecklistLine();
        var saveNotesBtn = new Button { Content = "Save notes", Classes = { "accent" }, IsEnabled = game is not null };
        saveNotesBtn.Click += async (_, _) => await SaveNotesAsync();

        _pinNoteToggle = new ToggleSwitch { OnContent = "Note Pinned", OffContent = "Pin Note" };
        _pinNoteToggle.IsCheckedChanged += (_, _) => UpdatePinnedNoteHud();

        var notesTab = new TabItem
        {
            Header = "Notes & Checklists",
            Content = new StackPanel
            {
                Spacing = 10,
                Margin = new Thickness(12),
                Children =
                {
                    new WrapPanel { ItemSpacing = 8, LineSpacing = 8, Children = { addCheckBtn, toggleCheckBtn, saveNotesBtn, _pinNoteToggle } },
                    _notesBox
                }
            }
        };

        // Tab 2: Individual Achievements + Pin Next Tracker
        _achievementsPanel = new OverlayAchievementsPanel(_store, _game, _session, _coreServices);
        _achievementsPanel.StatusChanged += msg => _statusText.Text = msg;
        _achievementsPanel.PinnedAchievementsChanged += pinned =>
        {
            _pinnedAchievements = pinned;
            UpdatePinnedAchievementsHud();
        };
        var achievementsTab = new TabItem
        {
            Header = "Achievements",
            Content = _achievementsPanel
        };

        // Tab 3: Timer, Stopwatch & Break Reminder Alarm
        _timerPanel = new OverlayTimerPanel();
        _timerPanel.StatusChanged += msg => _statusText.Text = msg;
        _timerPanel.PinStateChanged += _ => UpdatePinnedHudVisibility();
        var timerTab = new TabItem
        {
            Header = "Timer & Alarm",
            Content = _timerPanel
        };

        // Tab 4: Friends & Embedded Steam Chat
        _friendsPanel = new OverlayFriendsPanel(_store, _coreServices);
        _friendsPanel.StatusChanged += msg => _statusText.Text = msg;
        var friendsTab = new TabItem
        {
            Header = "Friends & Chat",
            Content = _friendsPanel
        };

        // Tab 5: Integrated Overlay Browser (CEF OSR)
        _browserPanel = new OverlayBrowserPanel(_game, _coreServices);
        var browserTab = new TabItem
        {
            Header = "Browser",
            Content = _browserPanel
        };

        // Tab 6: Live RetroArch Controls, System+Game Shader Revert & RetroAchievements
        _retroArchPanel = new OverlayRetroArchPanel(_store, _game, _session, _coreServices);
        _retroArchPanel.StatusChanged += msg => _statusText.Text = msg;
        var retroArchTab = new TabItem
        {
            Header = _retroArchPanel.HasActiveRetroArchSession ? "RetroArch ●" : "RetroArch",
            Content = _retroArchPanel
        };

        var tabItems = new List<TabItem>
        {
            sessionTab,
            notesTab,
            achievementsTab,
            timerTab,
            friendsTab,
            browserTab,
            retroArchTab
        };

        _tabs = new TabControl { ItemsSource = tabItems };
        _tabs.SelectionChanged += (_, _) => OnSelectedTabChanged();

        _gamepadButtons = [_pauseButton, screenshotBtn, forceQuitBtn, refreshStreamsBtn, saveNotesBtn, _compactModeBtn, closeBtn];

        var headerGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto,Auto"),
            ColumnSpacing = 8
        };
        var titleBlock = new TextBlock { Text = Title, Classes = { "h2" }, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        Grid.SetColumn(titleBlock, 0);
        Grid.SetColumn(hotkeyBadge, 1);
        Grid.SetColumn(_compactModeBtn, 2);
        Grid.SetColumn(closeBtn, 3);
        headerGrid.Children.Add(titleBlock);
        headerGrid.Children.Add(hotkeyBadge);
        headerGrid.Children.Add(_compactModeBtn);
        headerGrid.Children.Add(closeBtn);

        var root = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto"),
            RowSpacing = 8,
            Margin = new Thickness(14)
        };
        Grid.SetRow(headerGrid, 0);
        Grid.SetRow(_pinnedHudBar, 1);
        Grid.SetRow(_tabs, 2);
        Grid.SetRow(_statusText, 3);

        root.Children.Add(headerGrid);
        root.Children.Add(_pinnedHudBar);
        root.Children.Add(_tabs);
        root.Children.Add(_statusText);
        Content = root;

        _tickTimer.Tick += (_, _) => RefreshLiveStats();
        KeyDown += OnOverlayKeyDown;
    }

    protected override async void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        var env = _overlayHost.DetectEnvironment();
        if (TryGetPlatformHandle()?.Handle is { } handle && handle != 0)
        {
            if (env.SessionKind == "Gamescope")
                _ = LinuxGameOverlayHost.TryApplyGamescopeOverlayHint(handle, enabled: true);
            else if (env.SessionKind == "X11")
                _ = LinuxGameOverlayHost.TryApplyX11TopmostHint(handle, topmost: true);
        }
        if (env.SessionKind == "Wayland-wlroots")
            _ = _overlayHost.TryApplyWlrootsOverlayRuleAsync(Title ?? "LaunchLess Game Overlay");

        RefreshLiveStats();
        _tickTimer.Start();

        await _hotkeyPicker.LoadAsync();
        _activeHotkey = _hotkeyPicker.CurrentHotkey;
        _hotkeyBadgeText.Text = _activeHotkey;

        await _quickResumePanel.RefreshAsync();
        await RefreshAudioStreamsAsync();
        await LoadNotesAndAchievementsAsync();

        if (_retroArchPanel.HasActiveRetroArchSession && !_retroArchInitialized)
        {
            _retroArchInitialized = true;
            _ = _retroArchPanel.InitializeAsync();
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _tickTimer.Stop();
        _quickResumePanel.Detach();
        _retroArchPanel.Dispose();
        _ = _friendsPanel.DisposeAsync();
        _ = _browserPanel.DisposeAsync();

        if (TryGetPlatformHandle()?.Handle is { } handle && handle != 0)
        {
            _ = LinuxGameOverlayHost.TryApplyGamescopeOverlayHint(handle, enabled: false);
            _ = LinuxGameOverlayHost.TryApplyX11TopmostHint(handle, topmost: false);
        }
        base.OnClosed(e);
    }

    public int ActiveTabIndex => _tabs.SelectedIndex;
    public string ActiveHotkey => _activeHotkey;
    public bool IsCompactHudMode => _compactHudMode;

    public void HandleGamepad(GamepadNavigationAction action)
    {
        // Route gamepad into integrated browser when virtual pointer or OSK is active
        if (_tabs.SelectedIndex == 5 && (_browserPanel.IsOskOpen || _browserPanel.IsVirtualPointerActive))
        {
            if (_browserPanel.HandleGamepad(action))
                return;
        }

        var tabCount = Math.Max(1, _tabs.ItemCount);
        switch (action)
        {
            case GamepadNavigationAction.Back or GamepadNavigationAction.Overlay:
                Close();
                return;
            case GamepadNavigationAction.NextTab:
                _tabs.SelectedIndex = (_tabs.SelectedIndex + 1) % tabCount;
                return;
            case GamepadNavigationAction.PrevTab:
                _tabs.SelectedIndex = (_tabs.SelectedIndex + tabCount - 1) % tabCount;
                return;
            case GamepadNavigationAction.Up or GamepadNavigationAction.Left:
            case GamepadNavigationAction.Down or GamepadNavigationAction.Right:
                var enabled = _gamepadButtons.Where(b => b.IsEnabled && b.IsEffectivelyVisible).ToArray();
                if (enabled.Length == 0) return;
                var idx = Array.FindIndex(enabled, b => b.IsFocused);
                var delta = action is GamepadNavigationAction.Up or GamepadNavigationAction.Left ? -1 : 1;
                enabled[Math.Clamp((idx < 0 ? 0 : idx) + delta, 0, enabled.Length - 1)].Focus();
                return;
            case GamepadNavigationAction.Play:
                var focused = _gamepadButtons.FirstOrDefault(b => b.IsFocused && b.IsEnabled);
                focused?.RaiseEvent(new global::Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                return;
        }
    }

    private void OnOverlayKeyDown(object? sender, KeyEventArgs e)
    {
        if (_hotkeyPicker.IsCapturing) return;
        if (FocusManager?.GetFocusedElement() is TextBox) return;
        if (OverlayHotkeyConfig.Matches(e, _activeHotkey))
        {
            e.Handled = true;
            Close();
        }
    }

    private void OnSelectedTabChanged()
    {
        switch (_tabs.SelectedIndex)
        {
            case 4 when !_friendsInitialized:
                _friendsInitialized = true;
                _ = _friendsPanel.InitializeAsync();
                break;
            case 6 when !_retroArchInitialized:
                _retroArchInitialized = true;
                _ = _retroArchPanel.InitializeAsync();
                break;
        }
    }

    private void ToggleCompactHudMode()
    {
        _compactHudMode = !_compactHudMode;
        _tabs.IsVisible = !_compactHudMode;
        _statusText.IsVisible = !_compactHudMode;
        _compactModeBtn.Content = _compactHudMode ? "Expand Panel Dock" : "Compact Pinned HUD";
        Height = _compactHudMode ? CompactHudHeight : ExpandedHeight;
        UpdatePinnedHudVisibility();
    }

    private void UpdatePinnedHudVisibility()
    {
        _hudTelemetryPill.IsVisible = _pinTelemetryToggle.IsChecked == true;
        _hudTimerPill.IsVisible = _timerPanel.IsPinned;
        _hudAchievementsPill.IsVisible = _pinnedAchievements.Count > 0;
        _hudNotePill.IsVisible = _pinNoteToggle.IsChecked == true;
        _pinnedHudBar.IsVisible = _compactHudMode
            || _hudTelemetryPill.IsVisible
            || _hudTimerPill.IsVisible
            || _hudAchievementsPill.IsVisible
            || _hudNotePill.IsVisible
            || _hudAntiCheatPill.IsVisible;
    }

    private void UpdatePinnedAchievementsHud()
    {
        if (_pinnedAchievements.Count == 0)
        {
            _hudAchievementsPill.IsVisible = false;
        }
        else
        {
            var preview = string.Join(" · ", _pinnedAchievements.Take(2).Select(a => a.Name));
            if (_pinnedAchievements.Count > 2) preview += $" (+{_pinnedAchievements.Count - 2})";
            _hudAchievementsText.Text = $"Next: {preview}";
            _hudAchievementsPill.IsVisible = true;
        }
        UpdatePinnedHudVisibility();
    }

    private void UpdatePinnedNoteHud()
    {
        if (_pinNoteToggle.IsChecked != true)
        {
            _hudNotePill.IsVisible = false;
            UpdatePinnedHudVisibility();
            return;
        }
        var firstLine = (_notesBox.Text ?? "")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault(l => l.StartsWith("- [ ]", StringComparison.Ordinal))
            ?? (_notesBox.Text ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault()
            ?? "Empty note";
        if (firstLine.Length > 48) firstLine = firstLine[..48] + "…";
        _hudNoteText.Text = $"Note: {firstLine}";
        _hudNotePill.IsVisible = true;
        UpdatePinnedHudVisibility();
    }

    private async Task CaptureQuickScreenshotAsync()
    {
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Screenshots");
            Directory.CreateDirectory(dir);
            var safeTitle = string.Concat((_game?.Title ?? "game").Where(c => char.IsLetterOrDigit(c) || c is '-' or '_'));
            if (string.IsNullOrWhiteSpace(safeTitle)) safeTitle = "game";
            var output = Path.Combine(dir, $"launchless-{safeTitle}-{DateTime.Now:yyyyMMdd-HHmmss}.png");
            var launcher = new LinuxGameLauncher();
            string? tool = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"))
                ? launcher.LocateExecutable("grim")
                : launcher.LocateExecutable("scrot") ?? launcher.LocateExecutable("grim");
            if (tool is null)
            {
                _statusText.Text = "Install 'grim' (Wayland) or 'scrot' (X11) for quick overlay screenshots.";
                return;
            }
            var start = new System.Diagnostics.ProcessStartInfo(tool) { UseShellExecute = false };
            start.ArgumentList.Add(output);
            using var proc = System.Diagnostics.Process.Start(start);
            if (proc is not null) await proc.WaitForExitAsync();
            _statusText.Text = File.Exists(output) ? $"Screenshot saved: {Path.GetFileName(output)}" : "Screenshot command did not produce an image.";
        }
        catch (Exception ex) { _statusText.Text = $"Screenshot failed: {ex.Message}"; }
    }

    private void RefreshLiveStats()
    {
        if (_session is not null)
        {
            var elapsed = _session.ElapsedPlayed;
            _timerText.Text = $"Session: {(int)elapsed.TotalHours:00}:{elapsed.Minutes:00}:{elapsed.Seconds:00}{(_session.IsPaused ? " (PAUSED)" : "")}";
        }

        _timerPanel.Tick();
        if (_timerPanel.IsPinned)
            _hudTimerText.Text = _timerPanel.GetCompactHudText();

        var perf = _telemetry.Read();
        var parts = new List<string>();
        if (perf.CpuPercent is { } cpu) parts.Add($"CPU {cpu:0}%");
        if (perf.CpuTempC is { } ct) parts.Add($"{ct:0}°C");
        if (perf.GpuPercent is { } gpu) parts.Add($"GPU {gpu:0}%");
        if (perf.GpuTempC is { } gt) parts.Add($"{gt:0}°C");
        if (perf.UsedMemoryGiB is { } used && perf.TotalMemoryGiB is { } total) parts.Add($"RAM {used:0.1}/{total:0.1} GiB");
        var perfSummary = parts.Count == 0 ? "Telemetry unavailable" : string.Join(" · ", parts);
        _perfText.Text = perfSummary;
        _hudTelemetryText.Text = perfSummary;

        var acBlocked = CheckSessionAntiCheatSafe(_session, out var acName);
        _hudAntiCheatPill.IsVisible = acBlocked;
        if (acBlocked)
            _hudAntiCheatText.Text = $"Anti-Cheat Protected ({acName})";
        UpdateSessionPauseButton();
        UpdatePinnedHudVisibility();
    }

    private void UpdateSessionPauseButton()
    {
        if (_session is null)
        {
            _pauseButton.IsEnabled = false;
            return;
        }
        string? acName = null;
        var acBlocked = !_session.IsPaused && CheckSessionAntiCheatSafe(_session, out acName);
        _pauseButton.IsEnabled = _session.IsPaused || (_session.CanPause && !acBlocked);
        _pauseButton.Content = acBlocked
            ? $"Pause Blocked ({acName})"
            : _session.IsPaused ? "Resume game" : "Pause game (Quick Resume)";
    }

    private static bool CheckSessionAntiCheatSafe(LinuxGameSession? session, out string? antiCheatName)
    {
        antiCheatName = null;
        if (session is null) return false;
        try { return session.IsQuickResumeBlockedByAntiCheat(out antiCheatName); }
        catch { return false; }
    }

    private async Task TogglePauseAsync()
    {
        if (_session is null) return;
        if (!_session.IsPaused && CheckSessionAntiCheatSafe(_session, out var acName))
        {
            _statusText.Text = $"Suspension blocked while anti-cheat ({acName}) is running to prevent account bans.";
            UpdateSessionPauseButton();
            return;
        }
        try
        {
            var target = !_session.IsPaused;
            await _session.SetPausedAsync(target);
            UpdateSessionPauseButton();
            _quickResumePanel.RenderSessions();
            _statusText.Text = _session.IsPaused ? "Game paused in RAM." : "Game resumed.";
        }
        catch (Exception ex) { _statusText.Text = ex.Message; }
    }

    private async Task ForceQuitAsync()
    {
        if (_session is null) return;
        if (!await ConfirmDialog.ShowAsync(this, "Force quit game", "Send SIGTERM to the running game session (escalating to SIGKILL if unresponsive)? Unsaved progress will be lost.", "Force quit", "Cancel", isDestructive: true))
            return;
        _statusText.Text = "Terminating game session…";
        await _session.ForceQuitAsync();
        _statusText.Text = "Game session terminated.";
        Close();
    }

    private async Task RefreshAudioStreamsAsync()
    {
        _streamsPanel.Children.Clear();
        var pids = _session?.GetTrackedProcessIds() ?? [];
        var streams = await _controls.ListProcessStreamsAsync(pids);
        if (streams.Count == 0)
        {
            _streamsPanel.Children.Add(new TextBlock { Text = "No active game PipeWire / PulseAudio streams detected.", Classes = { "caption" } });
            return;
        }
        foreach (var stream in streams)
        {
            var slider = new Slider { Minimum = 0, Maximum = 100, Value = Math.Clamp(stream.VolumePercent, 0, 100), Width = 180 };
            var applyBtn = new Button { Content = "Set" };
            applyBtn.Click += async (_, _) =>
            {
                await _controls.SetStreamVolumeAsync(stream.StreamId, (int)Math.Round(slider.Value));
                _statusText.Text = $"Set {stream.ApplicationName} volume to {Math.Round(slider.Value)}%.";
            };
            var muteBtn = new Button { Content = stream.IsMuted ? "Unmute" : "Mute" };
            var muted = stream.IsMuted;
            muteBtn.Click += async (_, _) =>
            {
                muted = !muted;
                await _controls.SetStreamMuteAsync(stream.StreamId, muted);
                muteBtn.Content = muted ? "Unmute" : "Mute";
            };
            _streamsPanel.Children.Add(new WrapPanel
            {
                ItemSpacing = 8,
                LineSpacing = 6,
                Children = { new TextBlock { Text = $"{stream.ApplicationName} (PID {stream.ProcessId})", VerticalAlignment = VerticalAlignment.Center }, slider, applyBtn, muteBtn }
            });
        }
    }

    private async Task LoadNotesAndAchievementsAsync()
    {
        if (_game is not null)
        {
            var note = await _store.GetGameNoteAsync(_game.Id);
            _notesBox.Text = note.Content;
            UpdatePinnedNoteHud();
        }
        await _achievementsPanel.RefreshAsync(syncFromProvider: false);
    }

    private async Task SaveNotesAsync()
    {
        if (_game is null) return;
        await _store.SaveGameNoteAsync(_game.Id, _notesBox.Text ?? "");
        _statusText.Text = "Game notes saved.";
    }

    private void ToggleCurrentChecklistLine()
    {
        var text = _notesBox.Text ?? "";
        var caret = Math.Clamp(_notesBox.CaretIndex, 0, text.Length);
        var start = text.LastIndexOf('\n', Math.Max(0, caret - 1)) + 1;
        var line = text[start..];
        if (line.StartsWith("- [ ]", StringComparison.Ordinal))
            _notesBox.Text = text[..(start + 3)] + "x" + text[(start + 4)..];
        else if (line.StartsWith("- [x]", StringComparison.OrdinalIgnoreCase))
            _notesBox.Text = text[..(start + 3)] + " " + text[(start + 4)..];
    }

    private (Border Pill, TextBlock Label) CreateHudPill(string initialText, string bgHex)
    {
        var label = new TextBlock
        {
            Text = initialText,
            FontSize = 11.5,
            FontWeight = FontWeight.Medium,
            Foreground = Brushes.White
        };
        var pill = new Border
        {
            CornerRadius = new CornerRadius(999),
            Padding = new Thickness(10, 4),
            Background = new SolidColorBrush(Color.Parse(bgHex)),
            Child = label
        };
        return (pill, label);
    }

    private Border BuildCard(string title, Control body)
    {
        var card = new Border
        {
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12),
            BorderThickness = new Thickness(1),
            Child = new StackPanel
            {
                Spacing = 8,
                Children = { new TextBlock { Text = title, FontWeight = FontWeight.SemiBold }, body }
            }
        };
        card[!Border.BackgroundProperty] = this.GetResourceObservable("SurfaceBrush").ToBinding();
        card[!Border.BorderBrushProperty] = this.GetResourceObservable("LineBrush").ToBinding();
        return card;
    }
}

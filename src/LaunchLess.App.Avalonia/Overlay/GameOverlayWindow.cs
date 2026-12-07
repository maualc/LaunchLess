using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using LaunchLess.Core.Platform;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia.Overlay;

/// <summary>
/// Dedicated Linux in-game overlay window: Quick Resume (cgroup.freeze / SIGSTOP), per-game PipeWire audio mixer,
/// interactive checklist notes, achievements progress, live session timer, hwmon telemetry, device quick controls,
/// and safe force-quit (SIGTERM -> SIGKILL).
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class GameOverlayWindow : Window
{
    private readonly LibraryStore _store;
    private readonly LinuxQuickControls _controls;
    private readonly LinuxGameSession? _session;
    private readonly Game? _game;
    private readonly LinuxPerformanceTelemetry _telemetry = new();
    private readonly LinuxGameOverlayHost _overlayHost = new();
    private readonly DispatcherTimer _tickTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly TextBlock _timerText;
    private readonly TextBlock _perfText;
    private readonly TextBlock _envText;
    private readonly TextBlock _statusText;
    private readonly Button _pauseButton;
    private readonly StackPanel _streamsPanel;
    private readonly TextBox _notesBox;
    private readonly ListBox _achievementsList;

    public GameOverlayWindow(LibraryStore store, LinuxQuickControls controls, Game? game = null, LinuxGameSession? session = null)
    {
        _store = store;
        _controls = controls;
        _game = game;
        _session = session;

        Title = game is null ? "LaunchLess Game Overlay" : $"Game Overlay · {game.Title}";
        Width = 680;
        Height = 620;
        Topmost = true;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        this[!BackgroundProperty] = this.GetResourceObservable("CanvasBrush").ToBinding();
        this[!ForegroundProperty] = this.GetResourceObservable("TextBrush").ToBinding();

        var env = _overlayHost.DetectEnvironment();
        _envText = new TextBlock { Text = $"{env.SessionKind} · {env.Summary}", Classes = { "caption" }, TextWrapping = TextWrapping.Wrap };
        _timerText = new TextBlock { Text = "Session: 00:00:00", FontSize = 18, FontWeight = FontWeight.SemiBold };
        _perfText = new TextBlock { Text = "CPU · GPU · RAM", Classes = { "caption" } };
        _statusText = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.85 };

        _pauseButton = new Button
        {
            Content = session?.IsPaused == true ? "Resume game" : "Pause game (Quick Resume)",
            Classes = { "accent" },
            IsEnabled = session?.CanPause == true
        };
        _pauseButton.Click += async (_, _) => await TogglePauseAsync();

        var forceQuitBtn = new Button { Content = "Force quit game safely", IsEnabled = session is not null };
        forceQuitBtn[!ForegroundProperty] = this.GetResourceObservable("ErrorBrush").ToBinding();
        forceQuitBtn.Click += async (_, _) => await ForceQuitAsync();

        var closeBtn = new Button { Content = "Return to game", IsCancel = true };
        closeBtn.Click += (_, _) => Close();

        // Tab 1: Session & Per-Game PipeWire Audio Mixer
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
                        _timerText,
                        _perfText,
                        _envText,
                        new WrapPanel { ItemSpacing = 8, LineSpacing = 8, Children = { _pauseButton, forceQuitBtn } },
                        new TextBlock { Text = "Per-game PipeWire audio mixer", FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 8, 0, 0) },
                        refreshStreamsBtn,
                        _streamsPanel
                    }
                }
            }
        };

        // Tab 2: Notes & Checklists
        _notesBox = new TextBox
        {
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 240,
            MaxLength = GameNote.MaximumLength,
            PlaceholderText = "Jot down puzzle hints, builds, or checklists (- [ ] item)…"
        };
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

        var notesTab = new TabItem
        {
            Header = "Notes & Checklists",
            Content = new StackPanel
            {
                Spacing = 10,
                Margin = new Thickness(12),
                Children =
                {
                    new WrapPanel { ItemSpacing = 8, LineSpacing = 8, Children = { addCheckBtn, toggleCheckBtn, saveNotesBtn } },
                    _notesBox
                }
            }
        };

        // Tab 3: Achievements
        _achievementsList = new ListBox { MinHeight = 260 };
        var achievementsTab = new TabItem
        {
            Header = "Achievements",
            Content = new StackPanel
            {
                Spacing = 10,
                Margin = new Thickness(12),
                Children =
                {
                    new TextBlock { Text = "Game achievements & progress", FontWeight = FontWeight.SemiBold },
                    _achievementsList
                }
            }
        };

        var tabs = new TabControl { ItemsSource = new[] { sessionTab, notesTab, achievementsTab } };
        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto,Auto"), RowSpacing = 10, Margin = new Thickness(16) };
        Grid.SetRow(new TextBlock { Text = Title, Classes = { "h2" } }, 0);
        var titleBlock = new TextBlock { Text = Title, Classes = { "h2" } };
        Grid.SetRow(titleBlock, 0);
        Grid.SetRow(tabs, 1);
        Grid.SetRow(_statusText, 2);
        Grid.SetRow(closeBtn, 3);
        closeBtn.HorizontalAlignment = HorizontalAlignment.Right;
        root.Children.Add(titleBlock);
        root.Children.Add(tabs);
        root.Children.Add(_statusText);
        root.Children.Add(closeBtn);
        Content = root;

        _tickTimer.Tick += (_, _) => RefreshLiveStats();
    }

    protected override async void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        if (TryGetPlatformHandle()?.Handle is { } handle && handle != 0)
            _ = LinuxGameOverlayHost.TryApplyGamescopeOverlayHint(handle, enabled: true);

        RefreshLiveStats();
        _tickTimer.Start();
        await RefreshAudioStreamsAsync();
        await LoadNotesAndAchievementsAsync();
    }

    protected override void OnClosed(EventArgs e)
    {
        _tickTimer.Stop();
        if (TryGetPlatformHandle()?.Handle is { } handle && handle != 0)
            _ = LinuxGameOverlayHost.TryApplyGamescopeOverlayHint(handle, enabled: false);
        base.OnClosed(e);
    }

    public void HandleGamepad(GamepadNavigationAction action)
    {
        if (action is GamepadNavigationAction.Back or GamepadNavigationAction.Overlay)
            Close();
    }

    private void RefreshLiveStats()
    {
        if (_session is not null)
        {
            var elapsed = _session.ElapsedPlayed;
            _timerText.Text = $"Session: {(int)elapsed.TotalHours:00}:{elapsed.Minutes:00}:{elapsed.Seconds:00}{(_session.IsPaused ? " (PAUSED)" : "")}";
        }
        var perf = _telemetry.Read();
        var parts = new List<string>();
        if (perf.CpuPercent is { } cpu) parts.Add($"CPU {cpu:0}%");
        if (perf.CpuTempC is { } ct) parts.Add($"{ct:0}°C");
        if (perf.GpuPercent is { } gpu) parts.Add($"GPU {gpu:0}%");
        if (perf.GpuTempC is { } gt) parts.Add($"{gt:0}°C");
        if (perf.UsedMemoryGiB is { } used && perf.TotalMemoryGiB is { } total) parts.Add($"RAM {used:0.1}/{total:0.1} GiB");
        _perfText.Text = parts.Count == 0 ? "Telemetry unavailable" : string.Join(" · ", parts);
    }

    private async Task TogglePauseAsync()
    {
        if (_session is null) return;
        try
        {
            var target = !_session.IsPaused;
            await _session.SetPausedAsync(target);
            _pauseButton.Content = _session.IsPaused ? "Resume game" : "Pause game (Quick Resume)";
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
            _streamsPanel.Children.Add(new TextBlock { Text = "No active game PipeWire audio streams detected.", Classes = { "caption" } });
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
        if (_game is null) return;
        var note = await _store.GetGameNoteAsync(_game.Id);
        _notesBox.Text = note.Content;

        var summaries = await _store.GetAchievementCardSummariesAsync();
        if (summaries.TryGetValue(_game.Id, out var summary) && summary.Total > 0)
            _achievementsList.ItemsSource = new[] { $"{_game.Title}: {summary.Unlocked}/{summary.Total} unlocked ({summary.Percent:0}%)" };
        else
            _achievementsList.ItemsSource = new[] { "No synced achievements recorded for this game yet." };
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
}

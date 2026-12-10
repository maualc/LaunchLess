using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Achievements;
using LaunchLess.Desktop.Models.Friends;
using LaunchLess.Desktop.Services.Friends;
using Microsoft.Data.Sqlite;

namespace LaunchLess.Desktop.Presentation;

internal enum OverlayPanelFocusState { None, Selected, Active }

internal enum GameOverlayPresentationMode { Desktop, Controller }

internal enum OverlayFocusScope { Rail, PanelSelect, PanelContent, CloseConfirm }

internal static class OverlayPanelFocus
{
    public static readonly DependencyProperty StateProperty = DependencyProperty.RegisterAttached(
        "State", typeof(OverlayPanelFocusState), typeof(OverlayPanelFocus),
        new FrameworkPropertyMetadata(OverlayPanelFocusState.None));

    public static OverlayPanelFocusState GetState(DependencyObject element) =>
        (OverlayPanelFocusState)element.GetValue(StateProperty);

    public static void SetState(DependencyObject element, OverlayPanelFocusState value) =>
        element.SetValue(StateProperty, value);
}

internal sealed class GameOverlayLayout
{
    internal HashSet<string> OpenPanels { get; } = [nameof(GameOverlayWindow.OverviewPanel)];
    internal HashSet<string> MinimizedPanels { get; } = [];
    internal Dictionary<string, Point> PanelPositions { get; } = [];
    internal Dictionary<string, Size> PanelSizes { get; } = [];
    internal GameOverlayTimerState Timer { get; } = new();
}

internal partial class GameOverlayWindow : Window
{
    private const double OverviewHeight = 200;
    private const double AchievementsWidth = 340;
    private const double AchievementsHeight = 332;
    private const double NotesWidth = 340;
    private const double NotesHeight = 332;
    private const double TimerHeight = 304;
    private const double FriendsWidth = 285;
    private const double FriendsHeight = 450;
    private const double SteamChatWidth = 700;
    private const double SteamChatHeight = 480;
    private const double BrowserWidth = 800;
    private const double BrowserHeight = 570;
    private const double AudioWidth = 380;
    private const double AudioHeight = 255;
    private sealed record PanelControls(HeaderedContentControl Panel, ToggleButton Toggle, double Width, double Height, bool AlignRight = false);

    private readonly GameLaunchSnapshot _launch;
    private readonly GameOverlayLayout _layout;
    private readonly Func<long, CancellationToken, Task<AchievementCopyView>> _loadAchievements;
    private readonly Func<DesktopBrowserView> _createBrowser;
    private readonly Func<GameOverlaySteamChatView> _createSteamChat;
    private readonly Action _returnToGame;
    private readonly Action? _onTimerCompleted;
    private readonly IGameOverlayAudioMixer _audioMixer;
    private readonly Func<CancellationToken, Task<GameCloseResult>>? _requestNormalClose;
    private readonly Func<GameCloseResult>? _forceClose;
    private readonly Func<long, CancellationToken, Task<GameNote>>? _loadNote;
    private readonly Func<long, string, CancellationToken, Task<GameNote>>? _saveNote;
    private readonly Func<bool, Task<QuickResumeAttempt>>? _quickResumeAction;
    private readonly Func<DateTimeOffset, TimeSpan>? _sessionElapsed;
    private readonly Func<GamepadPowerInfo>? _readGamepadPower;
    private readonly Func<bool>? _readHudEnabled;
    private readonly Action? _toggleHud;
    private bool _confirmQuickPause, _quickPauseInProgress;
    private readonly DispatcherTimer _notesSaveTimer = new() { Interval = TimeSpan.FromMilliseconds(750) };
    private bool _notesLoaded;
    private bool _syncingNotes;
    private bool _notesDirty;
    private readonly PanelControls[] _panels;
    private readonly CollectionViewSource _friendsView;
    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly CancellationTokenSource _lifetime = new();
    private readonly CultureInfo _culture = CultureInfo.GetCultureInfo(LocalizationService.CurrentCode);
    private readonly System.Windows.Shapes.Path _minimizeArrowIcon;
    private readonly System.Windows.Shapes.Path _restoreArrowIcon;
    private Int32Rect _bounds;
    private HeaderedContentControl? _frontPanel;
    private DesktopBrowserView? _browser;
    private GameOverlaySteamChatView? _steamChat;
    private int _panelZIndex;
    private bool _achievementsRequested;
    private bool _focusedOnFirstActivation;
    private bool _syncingCategories;
    private bool _syncingTimerUi;

    internal GameOverlayPresentationMode PresentationMode { get; }
    internal string LaunchId => _launch.LaunchId;
    internal nint GameHandle => _launch.Process!.WindowHandle;
    internal int GameProcessId => _launch.Process?.ProcessId ?? 0;
    internal nint Handle => new WindowInteropHelper(this).Handle;
    internal bool ShowsFriends => FriendsPanel.IsVisible;
    internal event Action? FriendsVisibilityChanged;

    internal GameOverlayWindow(GameLaunchSnapshot launch, Game? game, GameOverlayShortcut shortcut,
        GameOverlayLayout layout, FriendsService friends, Func<long, CancellationToken, Task<AchievementCopyView>> loadAchievements,
        Func<DesktopBrowserView> createBrowser, Func<GameOverlaySteamChatView> createSteamChat, Action returnToGame,
        Action? onTimerCompleted = null, GameOverlayPresentationMode presentationMode = GameOverlayPresentationMode.Desktop,
        bool playStationController = false, IGameOverlayAudioMixer? audioMixer = null,
        Func<CancellationToken, Task<GameCloseResult>>? requestNormalClose = null,
        Func<GameCloseResult>? forceClose = null,
        Func<long, CancellationToken, Task<GameNote>>? loadNote = null,
        Func<long, string, CancellationToken, Task<GameNote>>? saveNote = null,
        Func<bool, Task<QuickResumeAttempt>>? quickResumeAction = null,
        Func<DateTimeOffset, TimeSpan>? sessionElapsed = null, bool isPaused = false,
        Func<GamepadPowerInfo>? readGamepadPower = null,
        Func<bool>? readHudEnabled = null,
        Action? toggleHud = null,
        GameOverlayEmulationContext? emulationContext = null)
    {
        _launch = launch;
        _layout = layout;
        _loadAchievements = loadAchievements;
        _createBrowser = createBrowser;
        _createSteamChat = createSteamChat;
        _returnToGame = returnToGame;
        _onTimerCompleted = onTimerCompleted;
        PresentationMode = presentationMode;
        _playStationController = playStationController;
        _audioMixer = audioMixer ?? new WindowsGameOverlayAudioMixer();
        _requestNormalClose = requestNormalClose;
        _forceClose = forceClose;
        _loadNote = loadNote;
        _saveNote = saveNote;
        _quickResumeAction = quickResumeAction;
        _sessionElapsed = sessionElapsed;
        _readGamepadPower = readGamepadPower;
        _readHudEnabled = readHudEnabled;
        _toggleHud = toggleHud;
        InitializeComponent();
        RefreshPerformanceHudButton();
        if (quickResumeAction is not null)
        {
            QuickResumeOverlayButton.Visibility = Visibility.Visible;
            QuickResumeOverlayButton.Content = LocalizationService.TranslateKey(isPaused ? "QuickResumeAction" : "QuickResumePauseAction");
        }

        var panels = new List<PanelControls>
        {
            new(OverviewPanel, OverviewCategory, 300, OverviewHeight),
            new(AchievementsPanel, AchievementsCategory, AchievementsWidth, AchievementsHeight),
            new(TimerPanel, TimerCategory, 300, TimerHeight),
            new(FriendsPanel, FriendsCategory, FriendsWidth, FriendsHeight, AlignRight: true),
            new(SteamChatPanel, SteamChatCategory, SteamChatWidth, SteamChatHeight, AlignRight: true),
            new(BrowserPanel, BrowserCategory, BrowserWidth, BrowserHeight),
            new(AudioPanel, AudioCategory, AudioWidth, AudioHeight),
            new(NotesPanel, NotesCategory, NotesWidth, NotesHeight)
        };
        if (emulationContext is not null)
            panels.Add(new(EmulationPanel, EmulationCategory, EmulationWidth, EmulationHeight));
        _panels = panels.ToArray();
        OverviewCategory.Content = CreateIcon("Actividad", 20);
        AchievementsCategory.Content = CreateIcon("Logros", 20);
        NotesCategory.Content = CreateIcon("Checklist", 20);
        EmulationCategory.Content = CreateIcon("Mando", 20);
        InitializeEmulationOverlayPanel(emulationContext);
        TimerCategory.Content = CreateIcon("Temporizador", 20);
        FriendsCategory.Content = CreateIcon("Amigos", 20);
        SteamChatCategory.Content = CreateIcon("SteamChat", 20);
        BrowserCategory.Content = CreateIcon("Navegador", 20);
        AudioCategory.Content = CreateIcon("Sound", 20);
        _minimizeArrowIcon = CreateIcon("MinimizarVentanas", 20);
        _restoreArrowIcon = CreateIcon("RestaurarVentanas", 20);
        MinimizeCategory.Content = _minimizeArrowIcon;
        CloseGameCategory.Content = CreateIcon("Power", 20);
        AudioGameIcon.Content = CreateIcon("Mando", 16);
        AudioSystemIcon.Content = CreateIcon("Desktop", 16);
        AudioGameTitleText.Text = string.IsNullOrWhiteSpace(launch.GameTitle)
            ? LocalizationService.TranslateKey("GameOverlayAudioGame")
            : launch.GameTitle;
        TimerPreset5Button.Content = LocalizationService.FormatKey("GameOverlayTimerPresetMinutes", 5);
        TimerPreset15Button.Content = LocalizationService.FormatKey("GameOverlayTimerPresetMinutes", 15);
        TimerPreset30Button.Content = LocalizationService.FormatKey("GameOverlayTimerPresetMinutes", 30);
        TimerPreset60Button.Content = LocalizationService.FormatKey("GameOverlayTimerPresetHours", 1);

        FriendsPanel.DataContext = friends;
        _friendsView = new CollectionViewSource { IsLiveGroupingRequested = true };
        _friendsView.GroupDescriptions.Add(new PropertyGroupDescription(nameof(FriendEntry.Availability), new FriendGroupLabelConverter()));
        if (friends is not null)
        {
            _friendsView.Source = friends.Friends;
            FriendsList.ItemsSource = _friendsView.View;
        }
        FriendsPanel.IsVisibleChanged += (_, _) => FriendsVisibilityChanged?.Invoke();
        NotesPanel.IsVisibleChanged += NotesPanel_IsVisibleChanged;
        SteamChatPanel.IsVisibleChanged += SteamChatPanel_IsVisibleChanged;
        BrowserPanel.IsVisibleChanged += BrowserPanel_IsVisibleChanged;
        AudioPanel.IsVisibleChanged += AudioPanel_IsVisibleChanged;
        _notesSaveTimer.Tick += async (_, _) =>
        {
            _notesSaveTimer.Stop();
            await FlushOverlayNotesAsync();
        };
        _syncingCategories = true;
        try
        {
            foreach (var panel in _panels)
            {
                var available = !ReferenceEquals(panel.Panel, NotesPanel) || _saveNote is not null;
                if (!available)
                {
                    panel.Toggle.Visibility = Visibility.Collapsed;
                    panel.Toggle.IsChecked = false;
                    panel.Panel.Visibility = Visibility.Collapsed;
                    continue;
                }
                var open = _layout.OpenPanels.Contains(panel.Panel.Name);
                panel.Toggle.IsChecked = open;
                panel.Panel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            }
        }
        finally { _syncingCategories = false; }
        UpdateMinimizeButtonState();
        SyncTimerControlsFromState();

        GameTitleText.Text = launch.GameTitle;
        var copy = game?.SourceCopies.FirstOrDefault(copy => copy.Id == launch.GameCopyId);
        SetStoreMark(copy?.Store);
        PlaytimePanel.Visibility = game is null ? Visibility.Collapsed : Visibility.Visible;
        PlaytimeText.Text = game?.PlaytimeLabel ?? "";
        ShortcutText.Text = shortcut.DisplayText;
        InitializeControllerPresentation();
        UpdateClock();
        _clock.Tick += (_, _) => UpdateClock();
        _clock.Start();
        Activated += (_, _) =>
        {
            if (_focusedOnFirstActivation) return;
            _focusedOnFirstActivation = true;
            if (PresentationMode == GameOverlayPresentationMode.Desktop) ReturnButton.Focus();
            else Focus();
        };
        Loaded += (_, _) =>
        {
            if (!IsActive) return;
            if (PresentationMode == GameOverlayPresentationMode.Desktop) ReturnButton.Focus();
            else Focus();
        };
        Closed += (_, _) =>
        {
            _clock.Stop();
            _notesSaveTimer.Stop();
            if (_notesDirty && _saveNote is not null)
            {
                try { _saveNote(_launch.GameId, OverlayNotesInput.Text, CancellationToken.None).GetAwaiter().GetResult(); }
                catch (Exception diagnosticError) { LaunchLess.Desktop.Services.AppDiagnosticsLog.Warning("GameOverlayWindow", "GameOverlayWindow suppressed exception", diagnosticError); }
            }
            _lifetime.Cancel();
            _lifetime.Dispose();
            HideVirtualKeyboard();
            NotesPanel.IsVisibleChanged -= NotesPanel_IsVisibleChanged;
            SteamChatPanel.IsVisibleChanged -= SteamChatPanel_IsVisibleChanged;
            if (_steamChat is not null) DetachSteamChatKeyboardHooks(_steamChat);
            _steamChat?.Dispose();
            SteamChatPanel.Content = null;
            BrowserPanel.IsVisibleChanged -= BrowserPanel_IsVisibleChanged;
            if (_browser is not null) DetachBrowserKeyboardHooks(_browser);
            _browser?.Dispose();
            BrowserPanel.Content = null;
            AudioPanel.IsVisibleChanged -= AudioPanel_IsVisibleChanged;
            FriendsList.ItemsSource = null;
            _friendsView.Source = null;
        };
    }

    private void NotesPanel_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true)
        {
            _ = LoadOverlayNotesAsync();
        }
        else
        {
            _notesSaveTimer.Stop();
            _ = FlushOverlayNotesAsync();
        }
    }

    private async Task LoadOverlayNotesAsync()
    {
        if (_notesLoaded || _loadNote is null) return;
        _notesLoaded = true;
        try
        {
            var note = await _loadNote(_launch.GameId, _lifetime.Token);
            if (_lifetime.IsCancellationRequested) return;
            _syncingNotes = true;
            try
            {
                OverlayNotesInput.Text = note.Content;
                _notesDirty = false;
                OverlayNotesStatusText.Text = string.Empty;
            }
            finally { _syncingNotes = false; }
        }
        catch (OperationCanceledException) { }
        catch { _notesLoaded = false; }
    }

    private void OverlayNotesInput_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_syncingNotes || _saveNote is null) return;
        _notesDirty = true;
        OverlayNotesStatusText.Text = LocalizationService.TranslateKey("GameNotesSaving");
        _notesSaveTimer.Stop();
        _notesSaveTimer.Start();
    }

    private async void OverlayNotesInput_LostFocus(object sender, RoutedEventArgs e)
    {
        _notesSaveTimer.Stop();
        await AppDiagnosticsLog.RunSafelyAsync(FlushOverlayNotesAsync, "GameOverlay");
    }

    private void OverlayNotesAddCheckbox_Click(object sender, RoutedEventArgs e)
    {
        var prefix = OverlayNotesInput.Text.Length > 0 && !OverlayNotesInput.Text.EndsWith('\n') ? "\n[ ] " : "[ ] ";
        var caret = OverlayNotesInput.CaretIndex;
        OverlayNotesInput.Text = OverlayNotesInput.Text.Insert(caret, prefix);
        OverlayNotesInput.CaretIndex = caret + prefix.Length;
        OverlayNotesInput.Focus();
    }

    private async Task FlushOverlayNotesAsync()
    {
        if (!_notesDirty || _saveNote is null) return;
        var text = OverlayNotesInput.Text;
        _notesDirty = false;
        try
        {
            await _saveNote(_launch.GameId, text, _lifetime.Token);
            if (!_lifetime.IsCancellationRequested)
                OverlayNotesStatusText.Text = LocalizationService.TranslateKey("GameNotesSaved");
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (!_lifetime.IsCancellationRequested)
                OverlayNotesStatusText.Text = LocalizationService.Translate(error.Message);
        }
    }

    private void SteamChatPanel_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true)
        {
            if (_steamChat is null)
            {
                _steamChat = _createSteamChat();
                AttachSteamChatKeyboardHooks(_steamChat);
                SteamChatPanel.Content = _steamChat;
            }
            _ = _steamChat.OnNavigatedToAsync(_lifetime.Token);
        }
        else
        {
            HideVirtualKeyboardForPanel(SteamChatPanel);
            _steamChat?.OnNavigatedFrom();
        }
    }

    private void BrowserPanel_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true)
        {
            if (_browser is null)
            {
                _browser = _createBrowser();
                AttachBrowserKeyboardHooks(_browser);
                BrowserPanel.Content = _browser;
            }
            _ = _browser.OnNavigatedToAsync(_lifetime.Token);
        }
        else
        {
            HideVirtualKeyboardForPanel(BrowserPanel);
            _browser?.OnNavigatedFrom();
        }
    }

    private void SetStoreMark(string? store)
    {
        if (string.IsNullOrWhiteSpace(store)) return;
        if (store.Equals("Amazon", StringComparison.OrdinalIgnoreCase)
            || store.Equals("Amazon Games", StringComparison.OrdinalIgnoreCase))
        {
            StoreMark.Content = new Image
            {
                Source = new BitmapImage(new Uri("pack://application:,,,/LaunchLess;component/Assets/Connections/amazon-games.png")),
                Height = 17, MaxWidth = 60, Stretch = Stretch.Uniform
            };
        }
        else
        {
            StoreMark.Content = StoreLogos.Create(store, 17, (Brush)FindResource("TextBrush"))
                ?? CreateIcon(store switch
                {
                    "Equipo" or "Local" or "Manual" => "Desktop",
                    "Emulador" => "Mando",
                    _ => "Tiendas"
                }, 17);
        }
        AutomationProperties.SetName(StoreMark, LocalizationService.Translate(store));
        StoreMark.Visibility = Visibility.Visible;
    }

    private static System.Windows.Shapes.Path CreateIcon(string name, double size)
    {
        var icon = ControllerIcons.Create(name, size);
        icon.SetResourceReference(Shape.StrokeProperty, "TextBrush");
        return icon;
    }

    private void Category_Toggled(object sender, RoutedEventArgs e)
    {
        if (_syncingCategories) return;
        var controls = _panels.First(panel => ReferenceEquals(panel.Toggle, sender));
        SetPanelOpen(controls, controls.Toggle.IsChecked == true);
    }

    private void MinimizeCategory_Click(object sender, RoutedEventArgs e)
    {
        if (_layout.OpenPanels.Count > 0)
        {
            HideVirtualKeyboard();
            _layout.MinimizedPanels.Clear();
            foreach (var controls in _panels)
            {
                if (_layout.OpenPanels.Contains(controls.Panel.Name))
                    _layout.MinimizedPanels.Add(controls.Panel.Name);
            }

            _syncingCategories = true;
            try
            {
                foreach (var controls in _panels)
                {
                    _layout.OpenPanels.Remove(controls.Panel.Name);
                    controls.Toggle.IsChecked = false;
                    controls.Panel.Visibility = Visibility.Collapsed;
                }
            }
            finally { _syncingCategories = false; }
        }
        else if (_layout.MinimizedPanels.Count > 0)
        {
            var restore = _layout.MinimizedPanels.ToArray();
            _layout.MinimizedPanels.Clear();
            _syncingCategories = true;
            try
            {
                foreach (var controls in _panels)
                {
                    if (!restore.Contains(controls.Panel.Name, StringComparer.Ordinal)) continue;
                    _layout.OpenPanels.Add(controls.Panel.Name);
                    controls.Toggle.IsChecked = true;
                    controls.Panel.Visibility = Visibility.Visible;
                    BringPanelForward(controls.Panel);
                    if (ReferenceEquals(controls.Panel, AchievementsPanel)) _ = LoadAchievementsAsync();
                }
            }
            finally { _syncingCategories = false; }
        }

        UpdateMinimizeButtonState();
    }

    private void UpdateMinimizeButtonState()
    {
        var minimized = _layout.OpenPanels.Count == 0 && _layout.MinimizedPanels.Count > 0;
        MinimizeCategory.IsChecked = minimized;
        MinimizeCategory.Content = minimized ? _restoreArrowIcon : _minimizeArrowIcon;
        var label = LocalizationService.TranslateKey(minimized ? "GameOverlayRestoreWindows" : "GameOverlayMinimizeWindows");
        AutomationProperties.SetName(MinimizeCategory, label);
        if (MinimizeCategory.IsMouseOver) CategoryHint.Text = label;
        SyncControllerRailStates();
    }

    private void PanelClose_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).TemplatedParent is not HeaderedContentControl panel) return;
        var controls = _panels.First(item => ReferenceEquals(item.Panel, panel));
        controls.Toggle.IsChecked = false;
        if (PresentationMode == GameOverlayPresentationMode.Desktop)
            controls.Toggle.Focus();
    }

    private void SetPanelOpen(PanelControls controls, bool open)
    {
        if (open)
        {
            _layout.MinimizedPanels.Clear();
            _layout.OpenPanels.Add(controls.Panel.Name);
        }
        else
        {
            _layout.OpenPanels.Remove(controls.Panel.Name);
            HideVirtualKeyboardForPanel(controls.Panel);
        }

        controls.Panel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        if (open)
        {
            BringPanelForward(controls.Panel);
            if (ReferenceEquals(controls.Panel, AchievementsPanel)) _ = LoadAchievementsAsync();
            if (ReferenceEquals(controls.Panel, NotesPanel)) _ = LoadOverlayNotesAsync();
            if (ReferenceEquals(controls.Panel, TimerPanel)) UpdateTimerDisplay(DateTimeOffset.UtcNow);
            if (ReferenceEquals(controls.Panel, AudioPanel)) RefreshAudioMixer();
        }
        else EnsureControllerSelectionValid();
        UpdateMinimizeButtonState();
    }

    private void PanelArea_SizeChanged(object sender, SizeChangedEventArgs e) =>
        LayoutPanels(e.NewSize.Width, e.NewSize.Height);

    private void LayoutPanels(double width, double height)
    {
        if (width <= 0 || height <= 0) return;
        const double panelGap = 12;
        var widthLimit = Math.Max(0, (width - panelGap) / 2);
        var rowGap = Math.Min(panelGap, height / 3);
        var overviewHeight = Math.Min(OverviewHeight, (height - rowGap) / 2);
        var achievementsTop = overviewHeight + rowGap;
        var achievementsAvailable = Math.Max(0, height - achievementsTop);
        var achievementsHeight = achievementsAvailable >= 320
            ? Math.Min(AchievementsHeight, Math.Max(160, achievementsAvailable - rowGap - Math.Min(TimerHeight, achievementsAvailable / 2)))
            : Math.Min(AchievementsHeight, achievementsAvailable);
        var timerTop = achievementsTop + achievementsHeight + rowGap;
        var timerAvailable = Math.Max(0, height - timerTop);
        var rightColumnTop = PresentationMode == GameOverlayPresentationMode.Controller
            ? Math.Min(126, Math.Max(0, height * 0.16))
            : 0;
        var rightAvailable = Math.Max(0, height - rightColumnTop);
        var friendsHeight = Math.Min(FriendsHeight, Math.Max(0, (rightAvailable - rowGap) / 2));
        var steamChatTop = rightColumnTop + friendsHeight + rowGap;
        var leftColumn = Math.Min(AchievementsWidth, widthLimit);
        var rightColumn = Math.Min(FriendsWidth, widthLimit);
        var steamChatWidth = Math.Min(SteamChatWidth, widthLimit);
        var centerWidth = width - leftColumn - rightColumn - 2 * panelGap;
        var browserLane = width - leftColumn - steamChatWidth - 2 * panelGap;
        foreach (var controls in _panels)
        {
            var panel = controls.Panel;
            double topInset;
            panel.Width = Math.Min(controls.Width, widthLimit);
            var defaultLeft = controls.AlignRight ? width - panel.Width : 0;
            if (ReferenceEquals(panel, OverviewPanel))
            {
                topInset = 0;
                panel.Height = overviewHeight;
            }
            else if (ReferenceEquals(panel, AchievementsPanel))
            {
                topInset = achievementsTop;
                panel.Height = achievementsHeight;
            }
            else if (ReferenceEquals(panel, NotesPanel))
            {
                topInset = rightColumnTop;
                panel.Height = Math.Min(controls.Height, Math.Max(180, height - rightColumnTop));
                defaultLeft = Math.Max(0, Math.Min(width - panel.Width, leftColumn + panelGap));
            }
            else if (ReferenceEquals(panel, TimerPanel))
            {
                if (timerAvailable >= 140)
                {
                    topInset = timerTop;
                    panel.Height = Math.Min(controls.Height, timerAvailable);
                }
                else
                {
                    panel.Height = Math.Min(controls.Height, Math.Max(0, height - achievementsTop));
                    topInset = Math.Max(0, height - panel.Height);
                }
            }
            else if (ReferenceEquals(panel, FriendsPanel))
            {
                topInset = rightColumnTop;
                panel.Height = friendsHeight;
            }
            else if (ReferenceEquals(panel, SteamChatPanel))
            {
                topInset = steamChatTop;
                panel.Height = Math.Min(controls.Height, Math.Max(0, height - steamChatTop));
            }
            else if (ReferenceEquals(panel, AudioPanel))
            {
                var fitsBesideChat = browserLane >= 360;
                var fitsCenter = fitsBesideChat || centerWidth >= 340;
                var laneWidth = fitsBesideChat ? browserLane : centerWidth;
                var availableWidth = fitsCenter ? laneWidth : Math.Max(0, width - 2 * panelGap);
                panel.Width = Math.Min(controls.Width, availableWidth);
                var browserBottom = Math.Min(BrowserHeight, height) + rowGap;
                var belowBrowser = Math.Max(0, height - browserBottom);
                if (fitsCenter && belowBrowser >= 200)
                {
                    topInset = browserBottom;
                    panel.Height = Math.Min(controls.Height, belowBrowser);
                }
                else
                {
                    panel.Height = Math.Min(controls.Height, Math.Max(0, height));
                    topInset = Math.Max(0, height - panel.Height);
                }
                defaultLeft = fitsCenter
                    ? leftColumn + panelGap + (laneWidth - panel.Width) / 2
                    : (width - panel.Width) / 2;
            }
            else
            {
                var fitsBesideChat = browserLane >= 520;
                var fitsCenter = fitsBesideChat || centerWidth >= 390;
                var laneWidth = fitsBesideChat ? browserLane : centerWidth;
                var availableWidth = fitsCenter ? laneWidth : Math.Max(0, width - 2 * panelGap);
                topInset = fitsCenter ? 0 : Math.Min(38, Math.Max(0, height - 175));
                panel.Width = Math.Min(controls.Width, availableWidth);
                panel.Height = Math.Min(controls.Height, height - topInset);
                defaultLeft = fitsCenter
                    ? leftColumn + panelGap + (laneWidth - panel.Width) / 2
                    : (width - panel.Width) / 2;
            }
            if (_layout.PanelSizes.TryGetValue(panel.Name, out var customSize))
            {
                panel.Width = Math.Clamp(customSize.Width, MinPanelWidth, Math.Max(MinPanelWidth, width));
                panel.Height = Math.Clamp(customSize.Height, MinPanelHeight, Math.Max(MinPanelHeight, height));
            }
            var maxX = Math.Max(0, width - panel.Width);
            var maxY = Math.Max(0, height - panel.Height);
            if (_layout.PanelPositions.TryGetValue(panel.Name, out var position))
            {
                Canvas.SetLeft(panel, position.X * maxX);
                Canvas.SetTop(panel, position.Y * maxY);
            }
            else
            {
                Canvas.SetLeft(panel, Math.Clamp(defaultLeft, 0, maxX));
                Canvas.SetTop(panel, Math.Clamp(topInset, 0, maxY));
            }
        }
        UpdateVirtualKeyboardLayout();
    }

    private void Panel_PreviewMouseDown(object sender, MouseButtonEventArgs e) => BringPanelForward((HeaderedContentControl)sender);

    private void Panel_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) => BringPanelForward((HeaderedContentControl)sender);

    private void BringPanelForward(HeaderedContentControl panel)
    {
        if (ReferenceEquals(_frontPanel, panel)) return;
        _frontPanel = panel;
        Panel.SetZIndex(panel, ++_panelZIndex);
    }

    private const double MinPanelWidth = 240;
    private const double MinPanelHeight = 160;

    private void Panel_DragDelta(object sender, DragDeltaEventArgs e)
    {
        if (((FrameworkElement)sender).TemplatedParent is not HeaderedContentControl panel) return;
        var maxX = Math.Max(0, PanelArea.ActualWidth - panel.Width);
        var maxY = Math.Max(0, PanelArea.ActualHeight - panel.Height);
        var x = Math.Clamp(Canvas.GetLeft(panel) + e.HorizontalChange, 0, maxX);
        var y = Math.Clamp(Canvas.GetTop(panel) + e.VerticalChange, 0, maxY);
        Canvas.SetLeft(panel, x);
        Canvas.SetTop(panel, y);
        _layout.PanelPositions[panel.Name] = new Point(maxX == 0 ? 0 : x / maxX, maxY == 0 ? 0 : y / maxY);
    }

    private void Panel_ResizeDelta(object sender, DragDeltaEventArgs e)
    {
        if (sender is not FrameworkElement { TemplatedParent: HeaderedContentControl panel, Tag: string edge }) return;
        BringPanelForward(panel);
        var areaW = PanelArea.ActualWidth;
        var areaH = PanelArea.ActualHeight;
        if (areaW <= 0 || areaH <= 0) return;

        var left = Canvas.GetLeft(panel);
        if (double.IsNaN(left)) left = 0;
        var top = Canvas.GetTop(panel);
        if (double.IsNaN(top)) top = 0;
        var curW = double.IsNaN(panel.Width) || panel.Width <= 0 ? panel.ActualWidth : panel.Width;
        var curH = double.IsNaN(panel.Height) || panel.Height <= 0 ? panel.ActualHeight : panel.Height;

        var newLeft = left;
        var newW = curW;
        var newH = curH;

        if (edge.Contains('E'))
        {
            var maxW = Math.Max(MinPanelWidth, areaW - left);
            newW = Math.Clamp(curW + e.HorizontalChange, MinPanelWidth, maxW);
        }
        else if (edge.Contains('W'))
        {
            var right = left + curW;
            var candidateLeft = Math.Clamp(left + e.HorizontalChange, 0, Math.Max(0, right - MinPanelWidth));
            newLeft = candidateLeft;
            newW = Math.Clamp(right - candidateLeft, MinPanelWidth, areaW);
        }

        if (edge.Contains('S'))
        {
            var maxH = Math.Max(MinPanelHeight, areaH - top);
            newH = Math.Clamp(curH + e.VerticalChange, MinPanelHeight, maxH);
        }

        panel.Width = newW;
        panel.Height = newH;
        Canvas.SetLeft(panel, newLeft);
        Canvas.SetTop(panel, top);

        _layout.PanelSizes[panel.Name] = new Size(newW, newH);
        var maxX = Math.Max(0, areaW - newW);
        var maxY = Math.Max(0, areaH - newH);
        _layout.PanelPositions[panel.Name] = new Point(maxX == 0 ? 0 : newLeft / maxX, maxY == 0 ? 0 : top / maxY);
    }

    internal void ResizePanelBy(HeaderedContentControl panel, double deltaWidth, double deltaHeight)
    {
        var areaW = PanelArea.ActualWidth;
        var areaH = PanelArea.ActualHeight;
        if (areaW <= 0 || areaH <= 0) return;

        var left = Canvas.GetLeft(panel);
        if (double.IsNaN(left)) left = 0;
        var top = Canvas.GetTop(panel);
        if (double.IsNaN(top)) top = 0;
        var curW = double.IsNaN(panel.Width) || panel.Width <= 0 ? panel.ActualWidth : panel.Width;
        var curH = double.IsNaN(panel.Height) || panel.Height <= 0 ? panel.ActualHeight : panel.Height;

        var newW = Math.Clamp(curW + deltaWidth, MinPanelWidth, Math.Max(MinPanelWidth, areaW));
        var newH = Math.Clamp(curH + deltaHeight, MinPanelHeight, Math.Max(MinPanelHeight, areaH));
        var newLeft = Math.Clamp(left, 0, Math.Max(0, areaW - newW));
        var newTop = Math.Clamp(top, 0, Math.Max(0, areaH - newH));

        panel.Width = newW;
        panel.Height = newH;
        Canvas.SetLeft(panel, newLeft);
        Canvas.SetTop(panel, newTop);

        _layout.PanelSizes[panel.Name] = new Size(newW, newH);
        var maxX = Math.Max(0, areaW - newW);
        var maxY = Math.Max(0, areaH - newH);
        _layout.PanelPositions[panel.Name] = new Point(maxX == 0 ? 0 : newLeft / maxX, maxY == 0 ? 0 : newTop / maxY);
    }

    internal void ResetPanelSize(HeaderedContentControl panel)
    {
        if (_layout.PanelSizes.Remove(panel.Name))
            LayoutPanels(PanelArea.ActualWidth, PanelArea.ActualHeight);
    }

    private void Category_MouseEnter(object sender, MouseEventArgs e)
    {
        var button = (ToggleButton)sender;
        CategoryHint.Text = AutomationProperties.GetName(button);
        CategoryHintOffset.X = button.TranslatePoint(new Point(button.ActualWidth / 2, 0), CategoryDock).X - CategoryDock.ActualWidth / 2;
        AnimateCategoryHint(true);
    }

    private void Category_MouseLeave(object sender, MouseEventArgs e) => AnimateCategoryHint(false);

    private void AnimateCategoryHint(bool show)
    {
        var duration = TimeSpan.FromMilliseconds(SystemParameters.ClientAreaAnimation ? 145 : 0);
        var ease = new QuadraticEase { EasingMode = EasingMode.EaseOut };
        CategoryHint.BeginAnimation(OpacityProperty, new DoubleAnimation(show ? 1 : 0, duration) { EasingFunction = ease });
        CategoryHintOffset.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(show ? 5 : CategoryHintOffset.Y, show ? 0 : 5, duration) { EasingFunction = ease });
    }

    internal bool FitToGame(bool force = false)
    {
        if (!IsWindowVisible(GameHandle) || IsIconic(GameHandle) || !GetClientRect(GameHandle, out var client)) return false;
        var origin = default(NativePoint);
        if (client.Right <= 0 || client.Bottom <= 0 || !ClientToScreen(GameHandle, ref origin)) return false;
        var bounds = new Int32Rect(origin.X, origin.Y, client.Right, client.Bottom);
        if (!force && _bounds == bounds) return true;
        const uint noZOrderOrActivation = 0x0014;
        if (!SetWindowPos(new WindowInteropHelper(this).EnsureHandle(), 0, bounds.X, bounds.Y,
                bounds.Width, bounds.Height, noZOrderOrActivation)) return false;
        _bounds = bounds;
        return true;
    }

    internal void RaiseWithoutActivation()
    {
        const uint noMoveSizeOrActivation = 0x0013;
        _ = SetWindowPos(Handle, new nint(-1), 0, 0, 0, 0, noMoveSizeOrActivation);
    }

    private void UpdateClock()
    {
        var now = DateTimeOffset.Now;
        var time = now.ToString("t", _culture);
        var date = now.ToString("D", _culture);
        ClockText.Text = time;
        DateText.Text = date;
        var elapsed = _sessionElapsed?.Invoke(now) ?? now - (_launch.ObservedAtUtc ?? _launch.UpdatedAtUtc);
        if (elapsed < TimeSpan.Zero) elapsed = TimeSpan.Zero;
        var session = FormattableString.Invariant($"{(long)elapsed.TotalHours:00}:{elapsed.Minutes:00}:{elapsed.Seconds:00}");
        SessionText.Text = session;
        if (PresentationMode == GameOverlayPresentationMode.Controller)
        {
            ControllerClockText.Text = time;
            ControllerDateText.Text = date;
            ControllerSessionText.Text = session;
        }
        var utcNow = now.ToUniversalTime();
        RefreshOverlayBatteryLine();
        if (_layout.Timer.Advance(utcNow)) _onTimerCompleted?.Invoke();
        UpdateTimerDisplay(utcNow);
        if (AudioPanel.IsVisible && ++_audioRefreshTick >= 4)
        {
            _audioRefreshTick = 0;
            RefreshAudioMixer();
        }
    }

    private void RefreshOverlayBatteryLine()
    {
        var parts = new List<string>(2);
        var pad = _readGamepadPower?.Invoke() ?? GamepadPowerInfo.Unknown;
        if (!string.IsNullOrWhiteSpace(pad.OverlayLabel))
            parts.Add($"🎮 {pad.OverlayLabel}");
        var pc = WindowsDeviceQuickControls.ReadBattery();
        if (pc.HasBattery && !string.IsNullOrWhiteSpace(pc.ShortLabel))
            parts.Add($"🔋 {pc.ShortLabel}");
        if (parts.Count == 0)
        {
            OverlayBatteryText.Visibility = Visibility.Collapsed;
            ControllerOverlayBatteryText.Visibility = Visibility.Collapsed;
            return;
        }
        var label = string.Join("  ·  ", parts);
        OverlayBatteryText.Text = label;
        OverlayBatteryText.Visibility = Visibility.Visible;
        ControllerOverlayBatteryText.Text = label;
        ControllerOverlayBatteryText.Visibility = Visibility.Visible;
    }

    private void RefreshPerformanceHudButton()
    {
        if (_toggleHud is null || _readHudEnabled is null)
        {
            PerformanceHudOverlayButton.Visibility = Visibility.Collapsed;
            return;
        }
        var enabled = _readHudEnabled();
        PerformanceHudOverlayButton.Content = $"{LocalizationService.TranslateKey("PerformanceHudSectionTitle")}: {LocalizationService.TranslateKey(enabled ? "QuickToggleOn" : "QuickToggleOff")}";
        PerformanceHudOverlayButton.Visibility = Visibility.Visible;
    }

    private void PerformanceHudOverlay_Click(object sender, RoutedEventArgs e)
    {
        _toggleHud?.Invoke();
        RefreshPerformanceHudButton();
    }

    internal void RefreshTimerUi() => UpdateTimerDisplay(DateTimeOffset.UtcNow);

    private void SyncTimerControlsFromState()
    {
        _syncingTimerUi = true;
        try
        {
            TimerCountdownMode.IsChecked = _layout.Timer.Mode == GameOverlayTimerMode.Countdown;
            TimerStopwatchMode.IsChecked = _layout.Timer.Mode == GameOverlayTimerMode.Stopwatch;
            SyncTimerInputsFromDuration(_layout.Timer.CountdownDuration);
        }
        finally { _syncingTimerUi = false; }
        UpdateTimerDisplay(DateTimeOffset.UtcNow);
    }

    private void SyncTimerInputsFromDuration(TimeSpan duration)
    {
        var totalHours = Math.Min(99, (int)duration.TotalHours);
        TimerHoursInput.Text = FormattableString.Invariant($"{totalHours:00}");
        TimerMinutesInput.Text = FormattableString.Invariant($"{duration.Minutes:00}");
        TimerSecondsInput.Text = FormattableString.Invariant($"{duration.Seconds:00}");
    }

    private void UpdateTimerDisplay(DateTimeOffset utcNow)
    {
        var isCountdown = _layout.Timer.Mode == GameOverlayTimerMode.Countdown;
        TimerCountdownConfig.Visibility = isCountdown ? Visibility.Visible : Visibility.Collapsed;
        if (isCountdown)
        {
            var remaining = _layout.Timer.GetCountdownRemaining(utcNow);
            TimerDisplayText.Text = GameOverlayTimerState.FormatCountdown(remaining);
            var running = _layout.Timer.IsCountdownRunning;
            TimerHoursInput.IsEnabled = !running;
            TimerMinutesInput.IsEnabled = !running;
            TimerSecondsInput.IsEnabled = !running;
            TimerStartPauseButton.Content = LocalizationService.TranslateKey(running ? "GameOverlayTimerPause" : "GameOverlayTimerStart");
            TimerStartPauseButton.IsEnabled = running || _layout.Timer.CountdownDuration > TimeSpan.Zero;
            if (_layout.Timer.IsCountdownCompleted)
            {
                TimerStatusText.Text = LocalizationService.TranslateKey("GameOverlayTimerFinished");
                TimerStatusText.Visibility = Visibility.Visible;
            }
            else
            {
                TimerStatusText.Text = "";
                TimerStatusText.Visibility = Visibility.Collapsed;
            }
        }
        else
        {
            TimerDisplayText.Text = GameOverlayTimerState.FormatElapsed(_layout.Timer.GetStopwatchElapsed(utcNow));
            var running = _layout.Timer.IsStopwatchRunning;
            TimerStartPauseButton.Content = LocalizationService.TranslateKey(running ? "GameOverlayTimerPause" : "GameOverlayTimerStart");
            TimerStartPauseButton.IsEnabled = true;
            TimerStatusText.Text = "";
            TimerStatusText.Visibility = Visibility.Collapsed;
        }
    }

    private void TimerMode_Checked(object sender, RoutedEventArgs e)
    {
        if (_syncingTimerUi) return;
        _layout.Timer.Mode = ReferenceEquals(sender, TimerStopwatchMode)
            ? GameOverlayTimerMode.Stopwatch
            : GameOverlayTimerMode.Countdown;
        UpdateTimerDisplay(DateTimeOffset.UtcNow);
    }

    private void TimerPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string raw } || !int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
            return;
        _layout.Timer.Mode = GameOverlayTimerMode.Countdown;
        _layout.Timer.SetCountdownDuration(TimeSpan.FromSeconds(seconds));
        SyncTimerControlsFromState();
    }

    private void TimerStartPause_Click(object sender, RoutedEventArgs e)
    {
        var utcNow = DateTimeOffset.UtcNow;
        if (_layout.Timer.Mode == GameOverlayTimerMode.Countdown)
            _layout.Timer.ToggleCountdown(utcNow);
        else
            _layout.Timer.ToggleStopwatch(utcNow);
        UpdateTimerDisplay(utcNow);
    }

    private void TimerReset_Click(object sender, RoutedEventArgs e)
    {
        if (_layout.Timer.Mode == GameOverlayTimerMode.Countdown)
            _layout.Timer.ResetCountdown();
        else
            _layout.Timer.ResetStopwatch();
        UpdateTimerDisplay(DateTimeOffset.UtcNow);
    }

    private void TimerInput_PreviewTextInput(object sender, TextCompositionEventArgs e) =>
        e.Handled = e.Text.Any(ch => ch is < '0' or > '9');

    private void TimerInput_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_syncingTimerUi || _layout.Timer.IsCountdownRunning) return;
        var hours = ParseTimerField(TimerHoursInput.Text, 99);
        var minutes = ParseTimerField(TimerMinutesInput.Text, 59);
        var seconds = ParseTimerField(TimerSecondsInput.Text, 59);
        _layout.Timer.SetCountdownDuration(new TimeSpan(hours, minutes, seconds));
        UpdateTimerDisplay(DateTimeOffset.UtcNow);
    }

    private void TimerInput_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_syncingTimerUi || _layout.Timer.IsCountdownRunning) return;
        _syncingTimerUi = true;
        try { SyncTimerInputsFromDuration(_layout.Timer.CountdownDuration); }
        finally { _syncingTimerUi = false; }
    }

    private static int ParseTimerField(string text, int max)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0;
        var digits = new string(text.Where(ch => ch is >= '0' and <= '9').ToArray());
        return int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var value)
            ? Math.Clamp(value, 0, max)
            : 0;
    }

    private async Task LoadAchievementsAsync()
    {
        if (_achievementsRequested || _lifetime.IsCancellationRequested) return;
        _achievementsRequested = true;
        var token = _lifetime.Token;
        AchievementsStatus.Text = LocalizationService.TranslateKey("GameOverlayAchievementsLoading");
        try
        {
            var view = await Task.Run(() => _loadAchievements(_launch.GameCopyId, token), token);
            if (token.IsCancellationRequested) return;
            var achievements = view.Achievements;
            if (achievements.Count == 0)
            {
                AchievementsStatus.Text = LocalizationService.TranslateKey("GameOverlayAchievementsEmpty");
                return;
            }
            AchievementsStatus.Text = LocalizationService.FormatKey("GameOverlayAchievementsCount",
                achievements.Count(achievement => achievement.IsUnlocked), achievements.Count);
            AchievementsList.ItemsSource = achievements;
            AchievementsList.Visibility = Visibility.Visible;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is SqliteException or InvalidOperationException or IOException)
        {
            if (!token.IsCancellationRequested)
            {
                AchievementsStatus.Text = LocalizationService.TranslateKey("GameOverlayAchievementsError");
                _achievementsRequested = false;
            }
        }
    }

    private void Return_Click(object sender, RoutedEventArgs e) => _returnToGame();

    private void Overlay_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            if (CloseGameConfirmOverlay.Visibility == Visibility.Visible)
            {
                DismissCloseGameConfirmation();
                return;
            }
            if (IsVirtualKeyboardVisible)
            {
                HideVirtualKeyboard();
                return;
            }
            if (PresentationMode == GameOverlayPresentationMode.Controller)
            {
                HandleControllerAction(ControllerAction.Back);
                return;
            }
            _ = Dispatcher.InvokeAsync(() =>
            {
                if (!_lifetime.IsCancellationRequested) _returnToGame();
            });
            return;
        }

        if (IsVirtualKeyboardVisible && HandleVirtualKeyboardPhysicalKey(e)) return;

        if (PresentationMode != GameOverlayPresentationMode.Controller) return;
        if (Keyboard.FocusedElement is TextBoxBase or Microsoft.Web.WebView2.Wpf.WebView2CompositionControl) return;

        ControllerAction? mapped = e.Key switch
        {
            Key.Up => ControllerAction.Up,
            Key.Down => ControllerAction.Down,
            Key.Left => ControllerAction.Left,
            Key.Right => ControllerAction.Right,
            Key.Enter or Key.Space => ControllerAction.Confirm,
            Key.Back => ControllerAction.Back,
            _ => null
        };
        if (mapped is not { } action) return;
        e.Handled = true;
        HandleControllerAction(action);
    }

    private sealed class FriendGroupLabelConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
            LocalizationService.TranslateKey(value switch
            {
                FriendAvailability.Playing => "FriendsSectionPlaying",
                FriendAvailability.Online or FriendAvailability.Away or FriendAvailability.Busy => "FriendsSectionOnline",
                _ => "FriendsSectionOffline"
            });

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(nint window);

    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint window);

    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(nint window, out NativeRect rectangle);

    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ClientToScreen(nint window, ref NativePoint point);

    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(nint window, nint insertAfter, int x, int y, int width, int height, uint flags);
}

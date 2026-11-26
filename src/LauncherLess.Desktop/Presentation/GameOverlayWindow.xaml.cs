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
using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Models.Achievements;
using LauncherLess.Desktop.Models.Friends;
using LauncherLess.Desktop.Services.Friends;
using Microsoft.Data.Sqlite;

namespace LauncherLess.Desktop.Presentation;

internal sealed class GameOverlayLayout
{
    internal HashSet<string> OpenPanels { get; } = [nameof(GameOverlayWindow.OverviewPanel)];
    internal Dictionary<string, Point> PanelPositions { get; } = [];
}

internal partial class GameOverlayWindow : Window
{
    private const double OverviewHeight = 200;
    private const double AchievementsWidth = 340;
    private const double FriendsWidth = 285;
    private sealed record PanelControls(HeaderedContentControl Panel, ToggleButton Toggle, double Width, double Height, bool AlignRight = false);

    private readonly GameLaunchSnapshot _launch;
    private readonly GameOverlayLayout _layout;
    private readonly Func<long, CancellationToken, Task<AchievementCopyView>> _loadAchievements;
    private readonly Func<DesktopBrowserView> _createBrowser;
    private readonly Action _returnToGame;
    private readonly PanelControls[] _panels;
    private readonly CollectionViewSource _friendsView;
    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly CancellationTokenSource _lifetime = new();
    private readonly CultureInfo _culture = CultureInfo.GetCultureInfo(LocalizationService.CurrentCode);
    private Int32Rect _bounds;
    private HeaderedContentControl? _frontPanel;
    private DesktopBrowserView? _browser;
    private int _panelZIndex;
    private bool _achievementsRequested;
    private bool _focusedOnFirstActivation;

    internal string LaunchId => _launch.LaunchId;
    internal nint GameHandle => _launch.Process!.WindowHandle;
    internal nint Handle => new WindowInteropHelper(this).Handle;
    internal bool ShowsFriends => FriendsPanel.IsVisible;
    internal event Action? FriendsVisibilityChanged;

    internal GameOverlayWindow(GameLaunchSnapshot launch, Game? game, GameOverlayShortcut shortcut,
        GameOverlayLayout layout, FriendsService friends, Func<long, CancellationToken, Task<AchievementCopyView>> loadAchievements,
        Func<DesktopBrowserView> createBrowser, Action returnToGame)
    {
        _launch = launch;
        _layout = layout;
        _loadAchievements = loadAchievements;
        _createBrowser = createBrowser;
        _returnToGame = returnToGame;
        InitializeComponent();

        _panels =
        [
            new(OverviewPanel, OverviewCategory, 300, OverviewHeight),
            new(AchievementsPanel, AchievementsCategory, AchievementsWidth, 332),
            new(FriendsPanel, FriendsCategory, FriendsWidth, 450, AlignRight: true),
            new(BrowserPanel, BrowserCategory, 740, 520)
        ];
        OverviewCategory.Content = CreateIcon("Actividad", 20);
        AchievementsCategory.Content = CreateIcon("Logros", 20);
        FriendsCategory.Content = CreateIcon("Amigos", 20);
        BrowserCategory.Content = CreateIcon("Navegador", 20);
        FriendsPanel.DataContext = friends;
        _friendsView = new CollectionViewSource { IsLiveGroupingRequested = true };
        _friendsView.GroupDescriptions.Add(new PropertyGroupDescription(nameof(FriendEntry.Availability), new FriendGroupLabelConverter()));
        _friendsView.Source = friends.Friends;
        FriendsList.ItemsSource = _friendsView.View;
        FriendsPanel.IsVisibleChanged += (_, _) => FriendsVisibilityChanged?.Invoke();
        BrowserPanel.IsVisibleChanged += BrowserPanel_IsVisibleChanged;
        foreach (var panel in _panels)
        {
            var open = _layout.OpenPanels.Contains(panel.Panel.Name);
            panel.Toggle.IsChecked = open;
            panel.Panel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        }

        GameTitleText.Text = launch.GameTitle;
        var copy = game?.SourceCopies.FirstOrDefault(copy => copy.Id == launch.GameCopyId);
        SetStoreMark(copy?.Store);
        PlaytimePanel.Visibility = game is null ? Visibility.Collapsed : Visibility.Visible;
        PlaytimeText.Text = game?.PlaytimeLabel ?? "";
        ShortcutText.Text = shortcut.DisplayText;
        UpdateClock();
        _clock.Tick += (_, _) => UpdateClock();
        _clock.Start();
        Activated += (_, _) =>
        {
            if (_focusedOnFirstActivation) return;
            _focusedOnFirstActivation = true;
            ReturnButton.Focus();
        };
        Loaded += (_, _) =>
        {
            if (IsActive) ReturnButton.Focus();
        };
        Closed += (_, _) =>
        {
            _clock.Stop();
            _lifetime.Cancel();
            _lifetime.Dispose();
            BrowserPanel.IsVisibleChanged -= BrowserPanel_IsVisibleChanged;
            _browser?.Dispose();
            BrowserPanel.Content = null;
            FriendsList.ItemsSource = null;
            _friendsView.Source = null;
        };
    }

    private void BrowserPanel_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true)
        {
            if (_browser is null)
            {
                _browser = _createBrowser();
                BrowserPanel.Content = _browser;
            }
            _ = _browser.OnNavigatedToAsync(_lifetime.Token);
        }
        else _browser?.OnNavigatedFrom();
    }

    private void SetStoreMark(string? store)
    {
        if (string.IsNullOrWhiteSpace(store)) return;
        if (store.Equals("Amazon", StringComparison.OrdinalIgnoreCase)
            || store.Equals("Amazon Games", StringComparison.OrdinalIgnoreCase))
        {
            StoreMark.Content = new Image
            {
                Source = new BitmapImage(new Uri("pack://application:,,,/LauncherLess;component/Assets/Connections/amazon-games.png")),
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
        var controls = _panels.First(panel => ReferenceEquals(panel.Toggle, sender));
        SetPanelOpen(controls, controls.Toggle.IsChecked == true);
    }

    private void PanelClose_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).TemplatedParent is not HeaderedContentControl panel) return;
        var controls = _panels.First(item => ReferenceEquals(item.Panel, panel));
        controls.Toggle.IsChecked = false;
        controls.Toggle.Focus();
    }

    private void SetPanelOpen(PanelControls controls, bool open)
    {
        if (open) _layout.OpenPanels.Add(controls.Panel.Name);
        else _layout.OpenPanels.Remove(controls.Panel.Name);
        controls.Panel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        if (open)
        {
            BringPanelForward(controls.Panel);
            if (ReferenceEquals(controls.Panel, AchievementsPanel)) _ = LoadAchievementsAsync();
        }
    }

    private void PanelArea_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var width = e.NewSize.Width;
        var height = e.NewSize.Height;
        const double panelGap = 12;
        var widthLimit = Math.Max(0, (width - panelGap) / 2);
        var rowGap = Math.Min(panelGap, height / 3);
        var overviewHeight = Math.Min(OverviewHeight, (height - rowGap) / 2);
        var leftColumn = Math.Min(AchievementsWidth, widthLimit);
        var rightColumn = Math.Min(FriendsWidth, widthLimit);
        var centerWidth = width - leftColumn - rightColumn - 2 * panelGap;
        foreach (var controls in _panels)
        {
            var panel = controls.Panel;
            var topInset = ReferenceEquals(panel, AchievementsPanel) ? overviewHeight + rowGap : 0;
            var heightLimit = ReferenceEquals(panel, OverviewPanel) ? overviewHeight : height - topInset;
            panel.Width = Math.Min(controls.Width, widthLimit);
            panel.Height = Math.Min(controls.Height, heightLimit);
            var defaultLeft = controls.AlignRight ? width - panel.Width : 0;
            if (ReferenceEquals(panel, BrowserPanel))
            {
                var fitsCenter = centerWidth >= 390;
                var availableWidth = fitsCenter ? centerWidth : Math.Max(0, width - 2 * panelGap);
                topInset = fitsCenter ? 0 : Math.Min(38, Math.Max(0, height - 175));
                panel.Width = Math.Min(controls.Width, availableWidth);
                panel.Height = Math.Min(controls.Height, height - topInset);
                defaultLeft = fitsCenter
                    ? leftColumn + panelGap + (centerWidth - panel.Width) / 2
                    : (width - panel.Width) / 2;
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
                Canvas.SetLeft(panel, defaultLeft);
                Canvas.SetTop(panel, topInset);
            }
        }
    }

    private void Panel_PreviewMouseDown(object sender, MouseButtonEventArgs e) => BringPanelForward((HeaderedContentControl)sender);

    private void Panel_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) => BringPanelForward((HeaderedContentControl)sender);

    private void BringPanelForward(HeaderedContentControl panel)
    {
        if (ReferenceEquals(_frontPanel, panel)) return;
        _frontPanel = panel;
        Panel.SetZIndex(panel, ++_panelZIndex);
    }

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
        ClockText.Text = now.ToString("t", _culture);
        DateText.Text = now.ToString("D", _culture);
        var elapsed = now - (_launch.ObservedAtUtc ?? _launch.UpdatedAtUtc);
        if (elapsed < TimeSpan.Zero) elapsed = TimeSpan.Zero;
        SessionText.Text = FormattableString.Invariant($"{(long)elapsed.TotalHours:00}:{elapsed.Minutes:00}:{elapsed.Seconds:00}");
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
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (!_lifetime.IsCancellationRequested) _returnToGame();
        });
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

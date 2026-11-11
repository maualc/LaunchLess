using System.Runtime.InteropServices;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Interop;
using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Presentation;
using LauncherLess.Desktop.Services;

namespace LauncherLess.Desktop;

public partial class MainWindow
{
    private const int GameReturnHotKeyId = 0x4C4C;
    private const int WmHotKey = 0x0312;
    private const uint ModAlt = 0x0001;
    private const uint ModControl = 0x0002;
    private const uint ModShift = 0x0004;
    private const uint VkL = 0x4C;
    private HwndSource? _gameReturnHotKeySource;
    private bool _gameReturnHotKeyRegistered;
    private GameLaunchStatusWindow? _gameLaunchStatusWindow;
    private string? _dismissedLaunchId;
    private bool _keepGameLaunchStatusVisible;
    private bool _minimizedForGameLaunch;

    private void InitializeGameLaunchPresentation()
    {
        _viewModel.GameLauncher.LaunchChanged += MainGameLaunchChanged;
        InitializeGameReturnShortcut();
        Closed += (_, _) =>
        {
            _viewModel.GameLauncher.LaunchChanged -= MainGameLaunchChanged;
            CloseGameLaunchStatusWindow();
            if (_gameReturnHotKeyRegistered && _gameReturnHotKeySource is { } source)
                UnregisterHotKey(source.Handle, GameReturnHotKeyId);
            _gameReturnHotKeyRegistered = false;
            _gameReturnHotKeySource?.RemoveHook(GameReturnHotKeyWindowProc);
            _gameReturnHotKeySource = null;
        };
    }

    private void InitializeGameReturnShortcut()
    {
        if (_gameReturnHotKeySource is not null) return;
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == 0) return;
        _gameReturnHotKeySource = HwndSource.FromHwnd(handle);
        _gameReturnHotKeySource?.AddHook(GameReturnHotKeyWindowProc);
        _gameReturnHotKeyRegistered = RegisterHotKey(handle, GameReturnHotKeyId,
            ModControl | ModAlt | ModShift, VkL);
    }

    private void MainGameLaunchChanged(GameLaunchSnapshot snapshot)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(() => MainGameLaunchChanged(snapshot)));
            return;
        }
        if (_controllerWindow is not null) return;

        if ((snapshot.State is GameLaunchState.WindowAvailable or GameLaunchState.Running)
            && snapshot.Process is { WindowHandle: not 0 }
            && !_keepGameLaunchStatusVisible)
        {
            if (!IsVisible || WindowState == WindowState.Minimized) return;
            if (_viewModel.GameLauncher.TryFocusActiveGame(out var focusMessage))
            {
                CloseGameLaunchStatusWindow();
                _dismissedLaunchId = null;
                _minimizedForGameLaunch = true;
                WindowState = WindowState.Minimized;
            }
            else
            {
                ShowGameLaunchStatus(snapshot);
                _gameLaunchStatusWindow?.ShowFocusRecovery(focusMessage);
            }
            return;
        }
        if (snapshot.State is GameLaunchState.Ended or GameLaunchState.Interrupted)
        {
            CloseGameLaunchStatusWindow();
            _dismissedLaunchId = null;
            if (_minimizedForGameLaunch && WindowState == WindowState.Minimized)
            {
                Show();
                WindowState = WindowState.Normal;
                Activate();
            }
            _minimizedForGameLaunch = false;
            return;
        }
        if (_keepGameLaunchStatusVisible)
        {
            ShowGameLaunchStatus(snapshot);
            return;
        }
        if (_dismissedLaunchId == snapshot.LaunchId) return;
        ShowGameLaunchStatus(snapshot);
    }

    private void ShowActiveGameStatus(GameLaunchSnapshot snapshot)
    {
        if (_controllerWindow is not null) return;
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        _dismissedLaunchId = null;
        ShowGameLaunchStatus(snapshot);
        _keepGameLaunchStatusVisible = true;
    }

    private void ShowGameLaunchStatus(GameLaunchSnapshot snapshot)
    {
        if (_gameLaunchStatusWindow is null || _gameLaunchStatusWindow.LaunchId != snapshot.LaunchId)
        {
            CloseGameLaunchStatusWindow();
            _dismissedLaunchId = null;
            var launchId = snapshot.LaunchId;
            _gameLaunchStatusWindow = new GameLaunchStatusWindow(this, snapshot);
            _gameLaunchStatusWindow.DismissedByUser += (_, _) =>
            {
                _keepGameLaunchStatusVisible = false;
                if (_gameLaunchStatusWindow?.LaunchId == launchId)
                {
                    _dismissedLaunchId = launchId;
                    _gameLaunchStatusWindow = null;
                }
            };
            _gameLaunchStatusWindow.Show();
        }
        else _gameLaunchStatusWindow.Update(snapshot);
    }

    private void CloseGameLaunchStatusWindow()
    {
        _keepGameLaunchStatusVisible = false;
        if (_gameLaunchStatusWindow is null) return;
        var window = _gameLaunchStatusWindow;
        _gameLaunchStatusWindow = null;
        window.CloseWithoutDismissal();
    }

    private IntPtr GameReturnHotKeyWindowProc(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message != WmHotKey || wParam.ToInt32() != GameReturnHotKeyId) return IntPtr.Zero;
        handled = true;
        ActivatePresentation();
        return IntPtr.Zero;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint virtualKey);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(IntPtr window, int id);

    private sealed class GameLaunchStatusWindow : Window
    {
        private readonly MainWindow _owner;
        private readonly FileImageConverter _images = new();
        private readonly TextBlock _status = new() { FontSize = 23, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
        private readonly TextBlock _detail = new() { FontSize = 15, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 10) };
        private readonly Button _returnToGame = new() { MinWidth = 150, MinHeight = 38, Margin = new Thickness(6) };
        private bool _closedByOwner;

        public string LaunchId { get; private set; } = "";
        public event EventHandler? DismissedByUser;

        public GameLaunchStatusWindow(MainWindow owner, GameLaunchSnapshot snapshot)
        {
            _owner = owner;
            Owner = owner;
            Title = LocalizationService.TranslateKey("GameLaunchScreenTitle");
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            Width = 560;
            SizeToContent = SizeToContent.Height;
            MinHeight = 300;
            MaxHeight = SystemParameters.WorkArea.Height;
            ResizeMode = ResizeMode.NoResize;
            WindowStyle = WindowStyle.None;
            ShowInTaskbar = false;
            ShowActivated = false;
            SetResourceReference(BackgroundProperty, "CanvasBrush");
            SetResourceReference(ForegroundProperty, "TextBrush");

            var root = new Grid { Margin = new Thickness(24) };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var header = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 0, 0, 12) };
            var close = new Button { Content = LocalizationService.TranslateKey("GameLaunchDismiss"), MinWidth = 100, MinHeight = 34, IsCancel = true };
            close.SetResourceReference(StyleProperty, "SecondaryButton");
            close.Click += (_, _) => Dismiss();
            DockPanel.SetDock(close, Dock.Right);
            header.Children.Add(close);
            var logo = new Image
            {
                Source = new BitmapImage(new Uri("/LauncherLess;component/Assets/Brand/launcherless-logo.png", UriKind.Relative)),
                Width = 40, Height = 40, Stretch = Stretch.Uniform, Margin = new Thickness(0, 0, 10, 0)
            };
            DockPanel.SetDock(logo, Dock.Left);
            header.Children.Add(logo);
            header.Children.Add(new TextBlock
            {
                Text = LocalizationService.TranslateKey("GameLaunchScreenTitle"),
                FontSize = 25,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            });
            root.Children.Add(header);

            var body = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
            var cover = new Image { Width = 130, Height = 165, Stretch = Stretch.UniformToFill, Margin = new Thickness(0, 0, 18, 0) };
            var game = owner._viewModel.Games.FirstOrDefault(item => item.Id == snapshot.GameId);
            if (game is not null)
                cover.Source = _images.Convert(game.CoverPath ?? game.MetadataCoverPath ?? "", typeof(ImageSource), 420, CultureInfo.InvariantCulture) as ImageSource;
            body.Children.Add(cover);
            var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            info.Children.Add(new TextBlock { Text = snapshot.GameTitle, FontSize = 21, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
            _status.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
            AutomationProperties.SetLiveSetting(_status, AutomationLiveSetting.Polite);
            info.Children.Add(_status);
            _detail.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            info.Children.Add(_detail);
            _returnToGame.Content = LocalizationService.TranslateKey("GameLaunchReturnToGame");
            _returnToGame.SetResourceReference(StyleProperty, "PrimaryButton");
            _returnToGame.Click += (_, _) => ReturnToGame();
            info.Children.Add(_returnToGame);
            body.Children.Add(info);
            Grid.SetRow(body, 1);
            root.Children.Add(body);
            Content = root;
            Update(snapshot);
            Closed += (_, _) => { if (!_closedByOwner) DismissedByUser?.Invoke(this, EventArgs.Empty); };
            PreviewKeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Escape) { e.Handled = true; Dismiss(); } };
            DesktopAccessibilityService.ApplyToSecondaryWindow(this, owner);
        }

        public void Update(GameLaunchSnapshot snapshot)
        {
            LaunchId = snapshot.LaunchId;
            _status.Text = LocalizationService.TranslateKey(snapshot.State switch
            {
                GameLaunchState.Requested => "GameLaunchRequested",
                GameLaunchState.WaitingForClient => "GameLaunchWaitingForClient",
                GameLaunchState.WaitingForGame => "GameLaunchWaitingForGame",
                GameLaunchState.GameObserved => "GameLaunchObserved",
                GameLaunchState.WindowAvailable => "GameLaunchWindowAvailable",
                GameLaunchState.Running => "GameLaunchRunning",
                GameLaunchState.Ended => "GameLaunchEnded",
                GameLaunchState.Failed => "GameLaunchFailed",
                GameLaunchState.TimedOut => "GameLaunchTimedOut",
                _ => "GameLaunchInterrupted"
            });
            _detail.Text = snapshot.Detail ?? "";
            _returnToGame.Visibility = _owner._viewModel.GameLauncher.ActiveGameLaunch is { Process.WindowHandle: not 0 }
                ? Visibility.Visible : Visibility.Collapsed;
        }

        private void ReturnToGame()
        {
            if (!_owner._viewModel.GameLauncher.TryFocusActiveGame(out var message))
            {
                _detail.Text = message;
                return;
            }
            _owner._minimizedForGameLaunch = true;
            _owner.WindowState = WindowState.Minimized;
            Dismiss();
        }

        public void ShowFocusRecovery(string message)
        {
            _detail.Text = message;
            _returnToGame.Visibility = Visibility.Visible;
        }

        public void CloseWithoutDismissal()
        {
            _closedByOwner = true;
            Close();
        }

        private void Dismiss()
        {
            _closedByOwner = false;
            Close();
        }
    }
}

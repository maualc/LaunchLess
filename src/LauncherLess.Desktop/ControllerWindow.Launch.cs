using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Interop;
using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Services;

namespace LauncherLess.Desktop;

public sealed partial class ControllerWindow
{
    private Border? _launchOverlay;
    private TextBlock? _launchStatus;
    private TextBlock? _launchDetail;
    private string? _launchOverlayId;
    private GameLaunchState? _launchOverlayState;
    private string? _dismissedLaunchId;
    private bool _minimizedForGameLaunch;

    private void LauncherLaunchChanged(GameLaunchSnapshot snapshot)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(() => LauncherLaunchChanged(snapshot)));
            return;
        }
        if (_closed) return;
        if (_launchOverlayId != snapshot.LaunchId && _dismissedLaunchId != snapshot.LaunchId)
            _dismissedLaunchId = null;
        UpdateLaunchPresentation(snapshot);
    }

    private void UpdateLaunchPresentation(GameLaunchSnapshot snapshot)
    {
        if ((snapshot.State is GameLaunchState.WindowAvailable or GameLaunchState.Running)
            && snapshot.Process is { WindowHandle: not 0 })
        {
            if (WindowState == WindowState.Minimized) return;
            if (_vm.GameLauncher.TryFocusActiveGame(out var focusMessage))
            {
                RemoveLaunchOverlay();
                if (IsVisible)
                {
                    _minimizedForGameLaunch = true;
                    WindowState = WindowState.Minimized;
                }
            }
            else
            {
                ShowLaunchOverlay(snapshot);
                _launchStatus!.Text = LaunchStateLabel(snapshot.State);
                _launchDetail!.Text = focusMessage;
            }
            return;
        }

        if (snapshot.State is GameLaunchState.Ended or GameLaunchState.Interrupted)
        {
            RemoveLaunchOverlay();
            _dismissedLaunchId = null;
            if (_minimizedForGameLaunch && WindowState == WindowState.Minimized)
            {
                Show();
                WindowState = WindowState.Normal;
                Activate();
            }
            _minimizedForGameLaunch = false;
            _notice.Text = snapshot.Detail ?? LocalizationService.TranslateKey("GameLaunchEnded");
            return;
        }

        if (_dismissedLaunchId == snapshot.LaunchId)
        {
            if (snapshot.State is GameLaunchState.Failed or GameLaunchState.TimedOut)
                _notice.Text = snapshot.Detail ?? LaunchStateLabel(snapshot.State);
            return;
        }

        if (snapshot.State is GameLaunchState.Failed or GameLaunchState.TimedOut)
        {
            if (WindowState == WindowState.Minimized)
            {
                Show();
                WindowState = WindowState.Normal;
                Activate();
            }
            ShowLaunchOverlay(snapshot);
            _launchStatus!.Text = LaunchStateLabel(snapshot.State);
            _launchDetail!.Text = snapshot.Detail ?? LocalizationService.TranslateKey("GameLaunchRequestFailed");
            return;
        }

        ShowLaunchOverlay(snapshot);
        _launchStatus!.Text = LaunchStateLabel(snapshot.State);
        _launchDetail!.Text = snapshot.Detail ?? "";
    }

    private void ShowLaunchOverlay(GameLaunchSnapshot snapshot)
    {
        if (_launchOverlay is not null && _launchOverlayId == snapshot.LaunchId
            && _launchOverlayState == snapshot.State)
        {
            _launchStatus!.Text = LaunchStateLabel(snapshot.State);
            _launchDetail!.Text = snapshot.Detail ?? "";
            return;
        }
        if (_launchOverlay is null || _launchOverlayId != snapshot.LaunchId || _launchOverlayState != snapshot.State)
        {
            RemoveLaunchOverlay();
            _launchOverlayId = snapshot.LaunchId;
            _launchOverlayState = snapshot.State;
            var game = _vm.Games.FirstOrDefault(item => item.Id == snapshot.GameId);
            var content = new StackPanel { MaxWidth = 690 };
            var heading = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var artwork = new Border { Width = 150, Height = 190, Margin = new Thickness(0, 0, 26, 0), CornerRadius = new CornerRadius(8), ClipToBounds = true };
            if (game is not null && _images.Convert(game.CoverPath ?? game.MetadataCoverPath ?? "", typeof(ImageSource), 420, CultureInfo.InvariantCulture) is ImageSource cover)
                artwork.Child = new Image { Source = cover, Stretch = Stretch.UniformToFill };
            else
            {
                artwork.SetResourceReference(Border.BackgroundProperty, "RaisedBrush");
                artwork.Child = new TextBlock { Text = game?.Title ?? snapshot.GameTitle, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(12), VerticalAlignment = VerticalAlignment.Center, FontSize = 20 };
            }
            heading.Children.Add(artwork);

            var copy = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            var brand = new Image
            {
                Source = new BitmapImage(new Uri("/LauncherLess;component/Assets/Brand/launcherless-logo.png", UriKind.Relative)),
                Width = 80,
                Height = 80,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Left
            };
            copy.Children.Add(brand);
            copy.Children.Add(Text(snapshot.GameTitle, 32));
            copy.Children.Add(Text("GameLaunchScreenTitle", 20));
            heading.Children.Add(copy);
            content.Children.Add(heading);

            _launchStatus = Text("", 26);
            _launchStatus.FontWeight = FontWeights.SemiBold;
            AutomationProperties.SetLiveSetting(_launchStatus, AutomationLiveSetting.Polite);
            content.Children.Add(_launchStatus);
            _launchDetail = Text("", 19);
            _launchDetail.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            content.Children.Add(_launchDetail);

            var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
            var close = Button("GameLaunchDismiss", DismissLaunchOverlayByUser);
            LauncherLess.Desktop.Presentation.ConsoleComponents.StyleButton(close, modern: true);
            close.Margin = new Thickness(6);
            actions.Children.Add(close);
            if (_vm.GameLauncher.ActiveGameLaunch is { Process.WindowHandle: not 0 })
            {
                var backToGame = Button("GameLaunchReturnToGame", ReturnToGame);
                LauncherLess.Desktop.Presentation.ConsoleComponents.StyleButton(backToGame, modern: true);
                backToGame.Margin = new Thickness(6);
                actions.Children.Add(backToGame);
            }
            if (snapshot.State is GameLaunchState.Failed or GameLaunchState.TimedOut)
            {
                var returnButton = Button("GameLaunchReturn", () => { RemoveLaunchOverlay(); BringLauncherToFront(); });
                LauncherLess.Desktop.Presentation.ConsoleComponents.StyleButton(returnButton, modern: true);
                returnButton.Margin = new Thickness(6);
                actions.Children.Add(returnButton);
            }
            content.Children.Add(actions);

            _launchOverlay = new Border
            {
                Tag = "console-game-launch",
                MaxWidth = 820,
                Padding = new Thickness(34),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Child = content
            };
            _launchOverlay.SetResourceReference(FrameworkElement.StyleProperty, "ConsoleDialogSurface");
            AutomationProperties.SetName(_launchOverlay, LocalizationService.TranslateKey("GameLaunchScreenTitle"));
            Panel.SetZIndex(_launchOverlay, 100);
            _root.Children.Add(_launchOverlay);
            _shell.IsEnabled = true;
            close.Focus();
            ScheduleAccessibilityAppearance();
        }
    }

    private string LaunchStateLabel(GameLaunchState state) => LocalizationService.TranslateKey(state switch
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

    private void RemoveLaunchOverlay()
    {
        if (_launchOverlay is not null) _root.Children.Remove(_launchOverlay);
        _launchOverlay = null;
        _launchStatus = null;
        _launchDetail = null;
        _launchOverlayId = null;
        _launchOverlayState = null;
    }

    private void DismissLaunchOverlayByUser()
    {
        if (_launchOverlayId is { } launchId) _dismissedLaunchId = launchId;
        RemoveLaunchOverlay();
    }

    private void BringLauncherToFront()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(BringLauncherToFront));
            return;
        }
        if (_closed) return;
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        if (!Activate())
        {
            _notice.Text = LocalizationService.TranslateKey("GameLaunchLauncherFocusRejected");
            _ = FlashWindow(new WindowInteropHelper(this).Handle, true);
        }
        if (_launchOverlay is null && _vm.GameLauncher.LatestLaunch is { IsTerminal: false } latest)
            ShowLaunchOverlay(latest);
    }

    private void ReturnToGame()
    {
        Dismiss();
        if (!_vm.GameLauncher.TryFocusActiveGame(out var message))
        {
            _notice.Text = message;
            BringLauncherToFront();
            return;
        }
        _minimizedForGameLaunch = true;
        WindowState = WindowState.Minimized;
    }

    private async Task CloseActiveGameAsync()
    {
        Dismiss();
        if (_vm.GameLauncher.ActiveGameLaunch is not { Process.WindowHandle: not 0 })
        {
            _notice.Text = LocalizationService.TranslateKey("GameLaunchWindowNotIdentified");
            return;
        }
        if (!DialogService.Confirm(this, "GameLaunchCloseConfirm", "GameLaunchCloseGame", "GameLaunchCloseGame", AppDialogKind.Warning))
            return;

        var result = await _vm.GameLauncher.RequestNormalCloseActiveGameAsync();
        var forceClosed = false;
        if (result == GameCloseResult.StillRunning)
        {
            if (!DialogService.Confirm(this, "GameLaunchForceConfirm", "GameLaunchCloseGame", "GameLaunchForceClose", AppDialogKind.Warning))
                return;
            result = _vm.GameLauncher.ForceCloseActiveGame();
            forceClosed = result == GameCloseResult.Closed;
        }

        _notice.Text = LocalizationService.TranslateKey(forceClosed ? "GameLaunchForceClosed" : result switch
        {
            GameCloseResult.Closed => "GameLaunchCloseRequested",
            GameCloseResult.StillRunning => "GameLaunchStillRunning",
            GameCloseResult.ProcessNotIdentified => "GameLaunchWindowNotIdentified",
            GameCloseResult.WindowUnavailable => "GameLaunchWindowUnavailable",
            GameCloseResult.Elevated => "GameLaunchElevated",
            GameCloseResult.AccessDenied => "GameLaunchAccessDenied",
            _ => "GameLaunchCloseFailed"
        });
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool FlashWindow(IntPtr window, [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)] bool invert);
}

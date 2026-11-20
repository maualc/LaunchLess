using System.Windows;

namespace LauncherLess.Desktop;

// The friends list of the desktop window: created with the window, read once the library is up, and asked for news only while
// the window (or Console) is on screen.
public partial class MainWindow
{
    private void InitializeFriends()
    {
        _viewModel.InitializeFriends(_steamApi);
        IsVisibleChanged += (_, _) => UpdateFriendsActivity();
        StateChanged += (_, _) => UpdateFriendsActivity();
    }

    private async Task StartFriendsAsync(CancellationToken ct)
    {
        await _viewModel.Friends.StartAsync(ct);
        UpdateFriendsActivity();
    }

    internal void UpdateFriendsActivity()
    {
        if (_viewModel?.Friends is not { } friends) return;
        var desktopShown = IsVisible && WindowState != WindowState.Minimized;
        var consoleShown = _controllerWindow is { IsVisible: true } console && console.WindowState != WindowState.Minimized;
        friends.SetActive(desktopShown || consoleShown);
    }
}

using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using LaunchLess.Desktop.Models;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

[SupportedOSPlatform("linux")]
public sealed class UninstallConfirmationWindow : Window
{
    private readonly CheckBox _trashBox;
    private readonly TextBlock _status;
    private readonly LinuxDownloadQueue _downloads;
    private readonly GameCopy _copy;
    private readonly XdgPlatformPaths _paths;

    public bool Uninstalled { get; private set; }

    public UninstallConfirmationWindow(string gameTitle, string installPath, LinuxDownloadQueue downloads, GameCopy copy, XdgPlatformPaths paths)
    {
        _downloads = downloads;
        _copy = copy;
        _paths = paths;

        Title = $"Uninstall {gameTitle}";
        Width = 500;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        this[!BackgroundProperty] = this.GetResourceObservable("CanvasBrush").ToBinding();
        this[!ForegroundProperty] = this.GetResourceObservable("TextBrush").ToBinding();

        _trashBox = new CheckBox { Content = "Move game files to XDG Trash instead of deleting permanently", IsChecked = true };
        _status = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.85 };

        var confirmBtn = new Button { Content = "Uninstall game" };
        confirmBtn[!ForegroundProperty] = this.GetResourceObservable("ErrorBrush").ToBinding();
        confirmBtn.Click += async (_, _) => await UninstallAsync();
        var cancelBtn = new Button { Content = "Cancel", IsCancel = true };
        cancelBtn.Click += (_, _) => Close();

        Content = new StackPanel
        {
            Margin = new Thickness(24),
            Spacing = 14,
            Children =
            {
                new TextBlock { Text = $"Uninstall {gameTitle}?", FontSize = 20, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap },
                new TextBlock { Text = $"Folder: {installPath}\nSaves and LaunchLess library history are kept.", TextWrapping = TextWrapping.Wrap, Opacity = 0.85 },
                _trashBox,
                _status,
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Spacing = 10,
                    Children = { cancelBtn, confirmBtn }
                }
            }
        };
    }

    private async Task UninstallAsync()
    {
        try
        {
            _status.Text = "Removing installation…";
            var removed = await _downloads.UninstallManagedGameAsync(_copy, _paths, moveToTrash: _trashBox.IsChecked == true);
            if (!removed)
            {
                _status.Text = "No LaunchLess-managed installation record was found for this game.";
                return;
            }
            Uninstalled = true;
            Close();
        }
        catch (Exception ex) { _status.Text = $"Uninstall failed: {ex.Message}"; }
    }
}

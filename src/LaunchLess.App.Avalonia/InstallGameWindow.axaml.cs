using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Platform.Storage;
using LaunchLess.Desktop.Models;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

internal sealed record InstallGameSelection(string Folder, DownloadTargetPlatform Platform);

internal sealed partial class InstallGameWindow : Window
{
    private sealed record PlatformChoice(DownloadTargetPlatform Platform, string Label)
    {
        public override string ToString() => Label;
    }

    private readonly TextBox _folder;
    private readonly ComboBox _platform;
    private readonly Button _queue;
    private readonly Button _close;

    public InstallGameWindow(string title, string folder, bool allowNative)
    {
        AvaloniaXamlLoader.Load(this);
        this.FindControl<TextBlock>("GameTitle")!.Text = title;
        _folder = this.FindControl<TextBox>("FolderBox")!;
        _folder.Text = folder;
        _platform = this.FindControl<ComboBox>("PlatformBox")!;
        var proton = new PlatformChoice(DownloadTargetPlatform.LinuxProton, "Windows with Proton");
        _platform.ItemsSource = allowNative ? new[] { proton, new(DownloadTargetPlatform.LinuxNative, "Native Linux") } : new[] { proton };
        _platform.SelectedIndex = 0;
        _queue = this.FindControl<Button>("QueueButton")!;
        _close = this.FindControl<Button>("CloseButton")!;
        Opened += (_, _) => _queue.Focus();
    }

    internal void HandleGamepad(GamepadNavigationAction action)
    {
        switch (action)
        {
            case GamepadNavigationAction.Back: Close(); break;
            case GamepadNavigationAction.Up: _platform.Focus(); break;
            case GamepadNavigationAction.Down: _queue.Focus(); break;
            case GamepadNavigationAction.Left or GamepadNavigationAction.Right when _platform.IsKeyboardFocusWithin:
                _platform.SelectedIndex = Math.Clamp(_platform.SelectedIndex + (action == GamepadNavigationAction.Left ? -1 : 1), 0, _platform.ItemCount - 1);
                break;
            case GamepadNavigationAction.Left: _queue.Focus(); break;
            case GamepadNavigationAction.Right: _close.Focus(); break;
            case GamepadNavigationAction.Play when _close.IsFocused: Close(); break;
            case GamepadNavigationAction.Play when _queue.IsFocused: QueueClicked(null, new RoutedEventArgs()); break;
        }
    }

    private async void BrowseClicked(object? sender, RoutedEventArgs e)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Choose an installation folder" });
        if (folders.FirstOrDefault()?.TryGetLocalPath() is { } folder) _folder.Text = folder;
    }

    private void QueueClicked(object? sender, RoutedEventArgs e)
    {
        if (_folder.Text?.Trim() is { Length: > 0 } path && Path.IsPathFullyQualified(path) && _platform.SelectedItem is PlatformChoice platform)
            Close(new InstallGameSelection(path, platform.Platform));
        else this.FindControl<TextBlock>("StatusText")!.Text = "Choose an absolute installation folder.";
    }

    private void CloseClicked(object? sender, RoutedEventArgs e) => Close();
}

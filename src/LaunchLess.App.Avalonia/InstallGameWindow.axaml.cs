using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Platform.Storage;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

internal sealed record InstallGameSelection(string Folder, DownloadTargetPlatform Platform, string Operation, string? Language);

internal sealed partial class InstallGameWindow : Window
{
    private sealed record PlatformChoice(DownloadTargetPlatform Platform, string Label)
    {
        public override string ToString() => Label;
    }

    private readonly TextBox _folder;
    private readonly ComboBox _platform;
    private readonly ComboBox _operation;
    private readonly ComboBox _language;
    private readonly LinuxManagedInstallation? _installed;
    private readonly Button _queue;
    private readonly Button _close;

    public InstallGameWindow(string title, string folder, bool allowNative, LinuxManagedInstallation? installed = null)
    {
        AvaloniaXamlLoader.Load(this);
        this.FindControl<TextBlock>("GameTitle")!.Text = title;
        _folder = this.FindControl<TextBox>("FolderBox")!;
        _folder.Text = folder;
        _installed = installed;
        if (installed is not null) Title = "Manage installation";
        this.FindControl<StackPanel>("LocationOptions")!.IsVisible = installed is null;
        _platform = this.FindControl<ComboBox>("PlatformBox")!;
        var proton = new PlatformChoice(DownloadTargetPlatform.LinuxProton, "Windows with Proton");
        _platform.ItemsSource = allowNative ? new[] { proton, new(DownloadTargetPlatform.LinuxNative, "Native Linux") } : new[] { proton };
        _platform.SelectedIndex = 0;
        _language = this.FindControl<ComboBox>("LanguageBox")!;
        _language.IsVisible = allowNative;
        _language.ItemsSource = DownloadContentLanguage.SupportedCodes.Select(code => System.Globalization.CultureInfo.GetCultureInfo(code))
            .OrderBy(culture => culture.DisplayName).Select(culture => new LanguageChoice(culture.Name, culture.DisplayName)).ToArray();
        _language.SelectedItem = _language.Items.Cast<LanguageChoice>().FirstOrDefault(choice => choice.Code == DownloadContentLanguage.DefaultCode);
        _operation = this.FindControl<ComboBox>("OperationBox")!;
        _operation.IsVisible = installed is not null;
        _operation.ItemsSource = new[] { "Update", "Repair" };
        _operation.SelectedIndex = 0;
        _queue = this.FindControl<Button>("QueueButton")!;
        _close = this.FindControl<Button>("CloseButton")!;
        _folder.TextChanged += (_, _) => UpdateFreeSpaceHint();
        UpdateFreeSpaceHint();
        Opened += (_, _) => _queue.Focus();
    }

    private void UpdateFreeSpaceHint()
    {
        try
        {
            var target = _folder.Text?.Trim();
            if (string.IsNullOrWhiteSpace(target)) return;
            var root = Path.GetPathRoot(target);
            if (string.IsNullOrWhiteSpace(root)) return;
            var drive = new DriveInfo(root);
            if (this.FindControl<TextBlock>("StatusText") is { } status)
                status.Text = $"Target drive ({drive.Name}): {drive.AvailableFreeSpace / (1024d * 1024 * 1024):0.1} GiB free of {drive.TotalSize / (1024d * 1024 * 1024):0.1} GiB.";
        }
        catch { }
    }

    private sealed record LanguageChoice(string Code, string Label)
    {
        public override string ToString() => Label;
    }

    internal void HandleGamepad(GamepadNavigationAction action)
    {
        var selectors = _installed is not null ? new[] { _operation } : _language.IsVisible ? new[] { _platform, _language } : new[] { _platform };
        var focused = Array.FindIndex(selectors, selector => selector.IsKeyboardFocusWithin);
        switch (action)
        {
            case GamepadNavigationAction.Back: Close(); break;
            case GamepadNavigationAction.Up: selectors[focused < 0 ? selectors.Length - 1 : Math.Max(0, focused - 1)].Focus(); break;
            case GamepadNavigationAction.Down when focused >= 0 && focused + 1 < selectors.Length: selectors[focused + 1].Focus(); break;
            case GamepadNavigationAction.Down: _queue.Focus(); break;
            case GamepadNavigationAction.Left or GamepadNavigationAction.Right when focused >= 0:
                var selector = selectors[focused];
                selector.SelectedIndex = Math.Clamp(selector.SelectedIndex + (action == GamepadNavigationAction.Left ? -1 : 1), 0, selector.ItemCount - 1);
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
        if (_installed is { } installed && _operation.SelectedItem is string operation)
            Close(new InstallGameSelection(installed.InstallRoot, installed.TargetPlatform, operation, null));
        else if (_folder.Text?.Trim() is { Length: > 0 } path && Path.IsPathFullyQualified(path) && _platform.SelectedItem is PlatformChoice platform)
            Close(new InstallGameSelection(path, platform.Platform, "Install", (_language.SelectedItem as LanguageChoice)?.Code));
        else this.FindControl<TextBlock>("StatusText")!.Text = "Choose an absolute installation folder.";
    }

    private void CloseClicked(object? sender, RoutedEventArgs e) => Close();
}

using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

[SupportedOSPlatform("linux")]
public sealed class AddGameWindow : Window
{
    private readonly LibraryStore _store;
    private readonly XdgPlatformPaths _paths;
    private readonly TextBox _titleBox;
    private readonly TextBox _exeBox;
    private readonly TextBox _argsBox;
    private readonly TextBox _workDirBox;
    private readonly TextBox _tagsBox;
    private readonly ComboBox _desktopEntryBox;
    private readonly TextBlock _status;
    private IReadOnlyList<LinuxDesktopGameEntry> _desktopEntries = [];

    public bool Added { get; private set; }

    public AddGameWindow(LibraryStore store, XdgPlatformPaths paths)
    {
        _store = store;
        _paths = paths;
        Title = "Add local game";
        Width = 600;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        this[!BackgroundProperty] = this.GetResourceObservable("CanvasBrush").ToBinding();
        this[!ForegroundProperty] = this.GetResourceObservable("TextBrush").ToBinding();

        _titleBox = new TextBox { PlaceholderText = "Game title" };
        _exeBox = new TextBox { PlaceholderText = "Absolute path to Linux binary, AppImage, or Windows .exe" };
        _argsBox = new TextBox { PlaceholderText = "Optional launch arguments" };
        _workDirBox = new TextBox { PlaceholderText = "Optional working directory" };
        _tagsBox = new TextBox { PlaceholderText = "Optional comma-separated tags" };
        _desktopEntryBox = new ComboBox { PlaceholderText = "Or pick a detected .desktop Linux game…", HorizontalAlignment = HorizontalAlignment.Stretch };
        _desktopEntryBox.SelectionChanged += (_, _) => ApplyDesktopEntry();
        _status = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.85 };

        var browseBtn = new Button { Content = "Browse…" };
        browseBtn.Click += async (_, _) => await BrowseExecutableAsync();
        var scanDesktopBtn = new Button { Content = "Scan .desktop games" };
        scanDesktopBtn.Click += (_, _) => ScanDesktopEntries();
        var addBtn = new Button { Content = "Add game", Classes = { "accent" } };
        addBtn.Click += async (_, _) => await SaveAsync();
        var cancelBtn = new Button { Content = "Cancel", IsCancel = true };
        cancelBtn.Click += (_, _) => Close();

        var exeRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        Grid.SetColumn(_exeBox, 0);
        Grid.SetColumn(browseBtn, 1);
        exeRow.Children.Add(_exeBox);
        exeRow.Children.Add(browseBtn);

        var desktopRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        Grid.SetColumn(_desktopEntryBox, 0);
        Grid.SetColumn(scanDesktopBtn, 1);
        desktopRow.Children.Add(_desktopEntryBox);
        desktopRow.Children.Add(scanDesktopBtn);

        Content = new StackPanel
        {
            Margin = new Thickness(20),
            Spacing = 10,
            Children =
            {
                new TextBlock { Text = "Add local or native Linux game", FontSize = 20, FontWeight = FontWeight.SemiBold },
                desktopRow,
                new TextBlock { Text = "Title" }, _titleBox,
                new TextBlock { Text = "Executable" }, exeRow,
                new TextBlock { Text = "Arguments" }, _argsBox,
                new TextBlock { Text = "Working directory" }, _workDirBox,
                new TextBlock { Text = "Tags" }, _tagsBox,
                _status,
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Spacing = 10,
                    Children = { cancelBtn, addBtn }
                }
            }
        };
    }

    private void ScanDesktopEntries()
    {
        _desktopEntries = LinuxDesktopEntryScanner.Scan(_paths);
        _desktopEntryBox.ItemsSource = _desktopEntries.Select(e => $"{e.Name} ({e.Executable})").ToArray();
        _status.Text = _desktopEntries.Count == 0
            ? "No Game .desktop entries found in standard XDG application directories."
            : $"Detected {_desktopEntries.Count} Linux .desktop game(s).";
    }

    private void ApplyDesktopEntry()
    {
        var idx = _desktopEntryBox.SelectedIndex;
        if (idx < 0 || idx >= _desktopEntries.Count) return;
        var entry = _desktopEntries[idx];
        _titleBox.Text = entry.Name;
        _exeBox.Text = entry.Executable;
        _argsBox.Text = entry.Arguments;
        _workDirBox.Text = entry.WorkingDirectory ?? "";
    }

    private async Task BrowseExecutableAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Choose game executable",
            AllowMultiple = false
        });
        var path = files.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(path)) return;
        _exeBox.Text = path;
        if (string.IsNullOrWhiteSpace(_titleBox.Text))
            _titleBox.Text = Path.GetFileNameWithoutExtension(path);
        if (string.IsNullOrWhiteSpace(_workDirBox.Text))
            _workDirBox.Text = Path.GetDirectoryName(path) ?? "";
    }

    private async Task SaveAsync()
    {
        var title = _titleBox.Text?.Trim() ?? "";
        var exe = _exeBox.Text?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(exe))
        {
            _status.Text = "Both Title and Executable path are required.";
            return;
        }
        var workDir = string.IsNullOrWhiteSpace(_workDirBox.Text) ? (Path.GetDirectoryName(exe) ?? "") : _workDirBox.Text.Trim();
        try
        {
            await _store.SaveGameAsync(new GameDraft(title, "PC", exe, _argsBox.Text?.Trim() ?? "", workDir, null, _tagsBox.Text?.Trim() ?? "", ""));
            Added = true;
            Close();
        }
        catch (Exception ex) { _status.Text = ex.Message; }
    }
}

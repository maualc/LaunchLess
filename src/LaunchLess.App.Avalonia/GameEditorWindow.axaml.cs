using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Platform.Storage;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Emulation;
using LaunchLess.Desktop.Services.Emulation;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

internal sealed partial class GameEditorWindow : Window
{
    private sealed record Completion(string Value)
    {
        public override string ToString() => GameCompletionStatus.TranslateLabel(Value);
    }

    private sealed record EmuChoice(long? Id, string Label)
    {
        public override string ToString() => Label;
    }

    private readonly Game _game;
    private readonly GameNote _originalNote;
    private readonly GameCopy? _localCopy;
    private readonly IReadOnlyList<long> _collectionIds;
    private readonly LibraryStore? _store;
    private readonly GameCopy? _emulatedCopy;
    private readonly TextBox _notes;
    private IReadOnlyList<RomDiscEntry> _discs = [];

    public GameEditorWindow(Game game, GameNote note, GameCopy? localCopy, IReadOnlyList<long> collectionIds,
        LibraryStore? store = null, GameCopy? emulatedCopy = null)
    {
        (_game, _originalNote, _localCopy, _collectionIds, _store, _emulatedCopy) =
            (game, note, localCopy, collectionIds, store, emulatedCopy);
        AvaloniaXamlLoader.Load(this);
        Find<TextBox>("TitleBox").Text = game.Title;
        Find<TextBox>("TagsBox").Text = game.Tags;
        Find<CheckBox>("HiddenBox").IsChecked = game.IsHidden;
        var choices = GameCompletionStatus.AllIds.Select(id => new Completion(id)).ToArray();
        var completion = Find<ComboBox>("CompletionBox");
        completion.ItemsSource = choices;
        completion.SelectedItem = choices.First(id => id.Value == GameCompletionStatus.Normalize(game.CompletionStatus));
        Find<StackPanel>("LocalCopyFields").IsVisible = localCopy is not null;
        Find<TextBox>("ExecutableBox").Text = localCopy?.LaunchTarget;
        Find<TextBox>("ArgumentsBox").Text = localCopy?.Arguments;
        Find<TextBox>("DirectoryBox").Text = localCopy?.WorkingDirectory;
        _notes = Find<TextBox>("NotesBox");
        _notes.MaxLength = GameNote.MaximumLength;
        _notes.Text = note.Content;
        Opened += async (_, _) =>
        {
            if (_store is not null && _emulatedCopy is not null)
                await LoadEmulationExtrasAsync();
            Find<TextBox>("TitleBox").Focus();
        };
    }

    private async Task LoadEmulationExtrasAsync()
    {
        if (_store is null || _emulatedCopy is null) return;
        Find<StackPanel>("EmulationExtrasFields").IsVisible = true;
        var profiles = await _store.GetEmulatorProfilesAsync();
        var extras = await _store.GetRomGameExtrasAsync(_emulatedCopy.Id);
        _discs = await _store.GetRomDiscEntriesAsync(_emulatedCopy.Id);

        var profileChoices = new[] { new EmuChoice(null, "Inherit from imported copy") }
            .Concat(profiles.Where(p => p.IsEnabled).Select(p => new EmuChoice(p.Id, p.Name)))
            .ToArray();
        var profileBox = Find<ComboBox>("EmuProfileBox");
        profileBox.ItemsSource = profileChoices;
        profileBox.SelectedItem = profileChoices.FirstOrDefault(p => p.Id == extras?.OverrideEmulatorProfileId) ?? profileChoices[0];

        Find<TextBox>("EmuOverrideArgsBox").Text = extras?.OverrideArguments ?? "";
        Find<TextBox>("EmuManualPdfBox").Text = extras?.ManualPdfPath ?? "";
        Find<TextBox>("EmuVideoSnapBox").Text = extras?.VideoSnapPath ?? "";
        Find<TextBox>("EmuBezelBox").Text = extras?.BezelPath ?? "";

        if (_discs.Count > 1)
        {
            Find<StackPanel>("EmuDiscPanel").IsVisible = true;
            var discChoices = new[] { new EmuChoice(null, "Automatic (.m3u / Disc 1)") }
                .Concat(_discs.OrderBy(d => d.DiscNumber).Select(d => new EmuChoice(d.DiscNumber, $"{d.Label} · {Path.GetFileName(d.DiscPath)}")))
                .ToArray();
            var discBox = Find<ComboBox>("EmuDiscBox");
            discBox.ItemsSource = discChoices;
            discBox.SelectedItem = discChoices.FirstOrDefault(d => d.Id == extras?.PreferredDiscNumber) ?? discChoices[0];
        }

        var bezelPanel = Find<WrapPanel>("EmuBezelPresetsPanel");
        bezelPanel.Children.Clear();
        foreach (var bezel in RetroArchShaderCatalogService.DiscoverAvailableBezels(appBaseDir: AppContext.BaseDirectory))
        {
            var captured = bezel;
            var btn = new Button { Content = captured.DisplayName };
            btn.Click += (_, _) => Find<TextBox>("EmuBezelBox").Text = captured.FullPath;
            bezelPanel.Children.Add(btn);
        }
    }

    private async void BrowseManualPdfClicked(object? sender, RoutedEventArgs e) => await BrowseIntoAsync("EmuManualPdfBox", "Choose local manual PDF");
    private async void BrowseVideoSnapClicked(object? sender, RoutedEventArgs e) => await BrowseIntoAsync("EmuVideoSnapBox", "Choose local Video Snap");
    private async void BrowseBezelClicked(object? sender, RoutedEventArgs e) => await BrowseIntoAsync("EmuBezelBox", "Choose bezel (.cfg / .png)");

    private async Task BrowseIntoAsync(string textBoxName, string title)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = title, AllowMultiple = false });
        if (files.FirstOrDefault()?.TryGetLocalPath() is { } path)
            Find<TextBox>(textBoxName).Text = path;
    }

    private void OpenManualPdfClicked(object? sender, RoutedEventArgs e)
    {
        var typed = Find<TextBox>("EmuManualPdfBox").Text?.Trim();
        var pdf = !string.IsNullOrWhiteSpace(typed) && File.Exists(typed)
            ? typed
            : _emulatedCopy is not null ? RomManualService.FindLocalManualPdf(_emulatedCopy.ExternalId, _game.Title) : null;
        if (string.IsNullOrWhiteSpace(pdf) || !File.Exists(pdf))
        {
            Find<TextBlock>("StatusText").Text = "No local manual PDF found for this game.";
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo(OperatingSystem.IsLinux() ? "xdg-open" : pdf)
            {
                Arguments = OperatingSystem.IsLinux() ? pdf : "",
                UseShellExecute = !OperatingSystem.IsLinux()
            })?.Dispose();
        }
        catch (Exception ex) { Find<TextBlock>("StatusText").Text = ex.Message; }
    }

    private async void GenerateM3uClicked(object? sender, RoutedEventArgs e)
    {
        if (_store is null || _emulatedCopy is null || _discs.Count < 2) return;
        var m3u = await RomMultiDiscService.GenerateM3uPlaylistAsync(_game.Title, _discs, overwrite: false);
        if (!string.IsNullOrWhiteSpace(m3u))
        {
            _discs = _discs.Select(d => d with { M3uPath = m3u }).ToArray();
            await _store.SaveRomDiscEntriesAsync(_emulatedCopy.Id, _discs);
            Find<TextBlock>("StatusText").Text = $"Created multi-disc playlist: {Path.GetFileName(m3u)}";
        }
    }

    internal void HandleGamepad(GamepadNavigationAction action)
    {
        var save = Find<Button>("SaveButton");
        var close = Find<Button>("CloseButton");
        var status = Find<ComboBox>("CompletionBox");
        switch (action)
        {
            case GamepadNavigationAction.Back: Close(); break;
            case GamepadNavigationAction.Up: status.Focus(); break;
            case GamepadNavigationAction.Down: save.Focus(); break;
            case GamepadNavigationAction.Left or GamepadNavigationAction.Right when status.IsKeyboardFocusWithin:
                status.SelectedIndex = Math.Clamp(status.SelectedIndex + (action == GamepadNavigationAction.Left ? -1 : 1), 0, status.ItemCount - 1);
                break;
            case GamepadNavigationAction.Left: save.Focus(); break;
            case GamepadNavigationAction.Right: close.Focus(); break;
            case GamepadNavigationAction.Play when save.IsFocused: SaveClicked(null, new()); break;
            case GamepadNavigationAction.Play when close.IsFocused: Close(); break;
        }
    }

    private async void SaveClicked(object? sender, RoutedEventArgs e)
    {
        var title = Find<TextBox>("TitleBox").Text?.Trim();
        if (string.IsNullOrEmpty(title))
        {
            Find<TextBlock>("StatusText").Text = "Enter a game title.";
            Find<TextBox>("TitleBox").Focus();
            return;
        }
        LocalCopyUpdate[]? edits = null;
        if (_localCopy is { } copy)
        {
            var executable = Find<TextBox>("ExecutableBox").Text?.Trim() ?? "";
            var args = Find<TextBox>("ArgumentsBox").Text ?? "";
            var directory = Find<TextBox>("DirectoryBox").Text?.Trim() ?? "";
            if (executable != copy.LaunchTarget || args != copy.Arguments || directory != copy.WorkingDirectory)
            {
                if (!Path.IsPathFullyQualified(executable) || !File.Exists(executable)
                    || (directory.Length != 0 && (!Path.IsPathFullyQualified(directory) || !Directory.Exists(directory))))
                {
                    Find<TextBlock>("StatusText").Text = "Enter an existing executable and working directory.";
                    return;
                }
                edits = [new(copy.Id, executable, args, directory, "")];
            }
        }
        if (_store is not null && _emulatedCopy is not null)
        {
            var existing = await _store.GetRomGameExtrasAsync(_emulatedCopy.Id)
                ?? new RomGameExtras(_emulatedCopy.Id, null, "", "", "", "", "", null, DateTimeOffset.UtcNow);
            var profileOverride = (Find<ComboBox>("EmuProfileBox").SelectedItem as EmuChoice)?.Id;
            var preferredDisc = (int?)(Find<ComboBox>("EmuDiscBox").SelectedItem as EmuChoice)?.Id;
            await _store.SaveRomGameExtrasAsync(existing with
            {
                OverrideEmulatorProfileId = profileOverride,
                OverrideArguments = Find<TextBox>("EmuOverrideArgsBox").Text?.Trim() ?? "",
                ManualPdfPath = Find<TextBox>("EmuManualPdfBox").Text?.Trim() ?? "",
                VideoSnapPath = Find<TextBox>("EmuVideoSnapBox").Text?.Trim() ?? "",
                BezelPath = Find<TextBox>("EmuBezelBox").Text?.Trim() ?? "",
                PreferredDiscNumber = preferredDisc
            });
        }
        var note = _notes.Text ?? "";
        var completion = (Find<ComboBox>("CompletionBox").SelectedItem as Completion)?.Value;
        Close(new GameDetailsUpdate(_game.Id, title, _game.Platform, Find<TextBox>("TagsBox").Text ?? "", _game.IsFavorite,
            Find<CheckBox>("HiddenBox").IsChecked == true, _collectionIds, [], edits, completion,
            note == _originalNote.Content ? null : note));
    }

    private void AddChecklistClicked(object? sender, RoutedEventArgs e)
    {
        var text = _notes.Text ?? "";
        var item = text.Length == 0 || text.EndsWith('\n') ? "- [ ] " : Environment.NewLine + "- [ ] ";
        if (text.Length + item.Length > _notes.MaxLength) return;
        _notes.Text = text + item;
        _notes.CaretIndex = _notes.Text.Length;
        _notes.Focus();
    }

    private void ToggleChecklistClicked(object? sender, RoutedEventArgs e)
    {
        var text = _notes.Text ?? "";
        var caret = Math.Clamp(_notes.CaretIndex, 0, text.Length);
        var start = caret == 0 ? 0 : text.LastIndexOf('\n', caret - 1) + 1;
        var line = text.AsSpan(start);
        if (line.StartsWith("- [ ]", StringComparison.Ordinal)) _notes.Text = text[..(start + 3)] + "x" + text[(start + 4)..];
        else if (line.StartsWith("- [x]", StringComparison.Ordinal)) _notes.Text = text[..(start + 3)] + " " + text[(start + 4)..];
        else return;
        _notes.CaretIndex = start + 5;
        _notes.Focus();
    }

    private void CloseClicked(object? sender, RoutedEventArgs e) => Close();
    private T Find<T>(string name) where T : Control => this.FindControl<T>(name)!;
}

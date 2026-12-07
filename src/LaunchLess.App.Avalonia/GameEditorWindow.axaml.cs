using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Emulation;
using LaunchLess.Desktop.Services.Emulation;
using LaunchLess.Desktop.Services.Metadata;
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

    private sealed record FramingChoice(string Label, double FocusX, double FocusY, HorizontalAlignment HAlign, VerticalAlignment VAlign)
    {
        public override string ToString() => Label;
    }

    private sealed record PhaseChoice(GameLaunchToolPhase Phase, string Label)
    {
        public override string ToString() => Label;
    }

    private static readonly FramingChoice[] FramingChoices =
    [
        new("Center", 0.5, 0.5, HorizontalAlignment.Center, VerticalAlignment.Center),
        new("Top", 0.5, 0.0, HorizontalAlignment.Center, VerticalAlignment.Top),
        new("Bottom", 0.5, 1.0, HorizontalAlignment.Center, VerticalAlignment.Bottom),
        new("Left", 0.0, 0.5, HorizontalAlignment.Left, VerticalAlignment.Center),
        new("Right", 1.0, 0.5, HorizontalAlignment.Right, VerticalAlignment.Center),
        new("Top-Left", 0.0, 0.0, HorizontalAlignment.Left, VerticalAlignment.Top),
        new("Top-Right", 1.0, 0.0, HorizontalAlignment.Right, VerticalAlignment.Top),
        new("Bottom-Left", 0.0, 1.0, HorizontalAlignment.Left, VerticalAlignment.Bottom),
        new("Bottom-Right", 1.0, 1.0, HorizontalAlignment.Right, VerticalAlignment.Bottom)
    ];

    private static readonly PhaseChoice[] PhaseChoices =
    [
        new(GameLaunchToolPhase.PreLaunch, "Pre-Launch (before game starts)"),
        new(GameLaunchToolPhase.Companion, "Companion (alongside game)"),
        new(GameLaunchToolPhase.PostExit, "Post-Launch (after game exits)")
    ];

    private readonly Game _game;
    private GameNote _originalNote;
    private readonly GameCopy? _localCopy;
    private readonly HashSet<long> _selectedCollectionIds;
    private readonly List<string> _newCollectionNames = [];
    private readonly List<(long Id, CheckBox Box)> _collectionCheckBoxes = [];
    private readonly LibraryStore? _store;
    private readonly GameCopy? _emulatedCopy;
    private readonly TextBox _notes;
    private IReadOnlyList<RomDiscEntry> _discs = [];

    // Metadata & artwork tracking
    private GameMetadataSnapshot? _originalMetadata;
    private string _originalCoverPath = "";
    private string _originalHeroPath = "";
    private string _originalDescription = "";
    private FramingChoice _originalFraming = FramingChoices[0];
    private Bitmap? _coverPreviewBitmap;

    // Launch tools tracking
    private List<GameLaunchTool> _tools = [];
    private string? _editingToolId;

    public GameEditorWindow(LibraryStore store, Game game)
        : this(
            game,
            new GameNote(game.Id, "", null),
            game.SourceCopies.FirstOrDefault(c => c.Store == "Equipo"),
            [],
            store,
            game.SourceCopies.FirstOrDefault(c => c.Store == "Emulador"))
    {
        _loadNoteAndCollectionsOnOpen = true;
    }

    private readonly bool _loadNoteAndCollectionsOnOpen;

    public GameEditorWindow(Game game, GameNote note, GameCopy? localCopy, IReadOnlyList<long> collectionIds,
        LibraryStore? store = null, GameCopy? emulatedCopy = null)
    {
        (_game, _originalNote, _localCopy, _store, _emulatedCopy) =
            (game, note, localCopy, store, emulatedCopy);
        _selectedCollectionIds = new HashSet<long>(collectionIds);
        AvaloniaXamlLoader.Load(this);

        Find<TextBox>("TitleBox").Text = game.Title;
        Find<TextBox>("PlatformBox").Text = game.Platform;
        Find<TextBox>("TagsBox").Text = game.Tags;
        Find<CheckBox>("FavoriteBox").IsChecked = game.IsFavorite;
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

        var framingBox = Find<ComboBox>("FramingBox");
        framingBox.ItemsSource = FramingChoices;
        framingBox.SelectedIndex = 0;

        var phaseBox = Find<ComboBox>("ToolPhaseBox");
        phaseBox.ItemsSource = PhaseChoices;
        phaseBox.SelectedIndex = 0;

        Opened += async (_, _) =>
        {
            if (_store is not null)
            {
                if (_loadNoteAndCollectionsOnOpen)
                {
                    _originalNote = await _store.GetGameNoteAsync(_game.Id);
                    _notes.Text = _originalNote.Content;
                }
                if (_emulatedCopy is not null)
                    await LoadEmulationExtrasAsync();
                await LoadMetadataAndArtworkAsync();
                await LoadCollectionsAsync();
                await LoadLaunchToolsAsync();
            }
            Find<TextBox>("TitleBox").Focus();
        };
    }

    protected override void OnClosed(EventArgs e)
    {
        _coverPreviewBitmap?.Dispose();
        _coverPreviewBitmap = null;
        base.OnClosed(e);
    }

    private async Task LoadMetadataAndArtworkAsync()
    {
        if (_store is null) return;
        try
        {
            _originalMetadata = await _store.GetMetadataSnapshotAsync(_game.Id);
            var coverMedia = _originalMetadata.Images.GetValueOrDefault(MetadataImageRole.Cover);
            var heroMedia = _originalMetadata.Images.GetValueOrDefault(MetadataImageRole.Background);

            _originalCoverPath = coverMedia?.LocalPath ?? _game.CoverPath ?? "";
            _originalHeroPath = heroMedia?.LocalPath ?? "";
            _originalDescription = _originalMetadata.GetValue(GameMetadataField.Description) ?? "";

            var pres = coverMedia?.Presentation ?? MetadataImagePresentation.Standard;
            _originalFraming = FindClosestFraming(pres.FocusX, pres.FocusY);

            Find<TextBox>("CoverPathBox").Text = _originalCoverPath;
            Find<TextBox>("HeroPathBox").Text = _originalHeroPath;
            Find<TextBox>("DescriptionBox").Text = _originalDescription;
            Find<ComboBox>("FramingBox").SelectedItem = _originalFraming;
            UpdateCoverPreview(_originalCoverPath, _originalFraming);
        }
        catch
        {
            // Keep defaults if metadata cannot be read.
        }
    }

    private static FramingChoice FindClosestFraming(double focusX, double focusY) =>
        FramingChoices.OrderBy(f => Math.Abs(f.FocusX - focusX) + Math.Abs(f.FocusY - focusY)).First();

    private void CoverPathChanged(object? sender, TextChangedEventArgs e)
    {
        var path = Find<TextBox>("CoverPathBox").Text?.Trim() ?? "";
        var framing = Find<ComboBox>("FramingBox").SelectedItem as FramingChoice ?? FramingChoices[0];
        UpdateCoverPreview(path, framing);
    }

    private void FramingSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        var path = Find<TextBox>("CoverPathBox")?.Text?.Trim() ?? "";
        var framing = Find<ComboBox>("FramingBox")?.SelectedItem as FramingChoice ?? FramingChoices[0];
        UpdateCoverPreview(path, framing);
    }

    private void UpdateCoverPreview(string path, FramingChoice framing)
    {
        var img = this.FindControl<Image>("CoverPreviewImage");
        var placeholder = this.FindControl<TextBlock>("CoverPreviewPlaceholder");
        if (img is null || placeholder is null) return;

        img.HorizontalAlignment = framing.HAlign;
        img.VerticalAlignment = framing.VAlign;

        _coverPreviewBitmap?.Dispose();
        _coverPreviewBitmap = null;
        if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
        {
            try
            {
                _coverPreviewBitmap = new Bitmap(path);
                img.Source = _coverPreviewBitmap;
                placeholder.IsVisible = false;
                return;
            }
            catch
            {
                _coverPreviewBitmap?.Dispose();
                _coverPreviewBitmap = null;
            }
        }
        img.Source = null;
        placeholder.IsVisible = true;
    }

    private async void BrowseCoverClicked(object? sender, RoutedEventArgs e) =>
        await BrowseImageIntoAsync("CoverPathBox", "Choose cover artwork");

    private void ClearCoverClicked(object? sender, RoutedEventArgs e) =>
        Find<TextBox>("CoverPathBox").Text = "";

    private async void BrowseHeroClicked(object? sender, RoutedEventArgs e) =>
        await BrowseImageIntoAsync("HeroPathBox", "Choose hero / background artwork");

    private void ClearHeroClicked(object? sender, RoutedEventArgs e) =>
        Find<TextBox>("HeroPathBox").Text = "";

    private async Task BrowseImageIntoAsync(string textBoxName, string title)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("Images") { Patterns = ["*.png", "*.jpg", "*.jpeg", "*.webp", "*.bmp"] },
                FilePickerFileTypes.All
            ]
        });
        if (files.FirstOrDefault()?.TryGetLocalPath() is { } path)
            Find<TextBox>(textBoxName).Text = path;
    }

    private async Task LoadCollectionsAsync()
    {
        if (_store is null) return;
        var host = Find<StackPanel>("CollectionsHost");
        host.Children.Clear();
        _collectionCheckBoxes.Clear();

        var sidebar = await _store.GetSidebarCollectionsAsync();
        if (_loadNoteAndCollectionsOnOpen)
        {
            _selectedCollectionIds.Clear();
            foreach (var col in sidebar)
            {
                if (col.GameIds.Contains(_game.Id))
                    _selectedCollectionIds.Add(col.Id);
            }
        }

        if (sidebar.Count == 0 && _newCollectionNames.Count == 0)
        {
            host.Children.Add(new TextBlock
            {
                Text = "No collections yet. Add one below to organize this game.",
                Opacity = 0.75
            });
            return;
        }

        foreach (var col in sidebar)
        {
            var cb = new CheckBox
            {
                Content = $"{col.Name} ({col.GameIds.Count})",
                IsChecked = _selectedCollectionIds.Contains(col.Id)
            };
            _collectionCheckBoxes.Add((col.Id, cb));
            host.Children.Add(cb);
        }

        foreach (var newName in _newCollectionNames)
        {
            host.Children.Add(new CheckBox
            {
                Content = $"{newName} (new)",
                IsChecked = true,
                IsEnabled = false
            });
        }
    }

    private async void AddCollectionClicked(object? sender, RoutedEventArgs e)
    {
        var box = Find<TextBox>("NewCollectionBox");
        var name = box.Text?.Trim();
        if (string.IsNullOrWhiteSpace(name)) return;
        if (!_newCollectionNames.Contains(name, StringComparer.OrdinalIgnoreCase))
            _newCollectionNames.Add(name);
        box.Text = "";
        await LoadCollectionsAsync();
    }

    private async Task LoadLaunchToolsAsync()
    {
        if (_store is null) return;
        _tools = (await _store.GetGameLaunchToolsAsync(_game.Id)).ToList();
        var list = Find<ListBox>("ToolsList");
        list.ItemsSource = _tools.Select(t =>
            new ListBoxItem
            {
                Content = $"{(t.IsEnabled ? "●" : "○")} [{FormatPhaseShort(t.Phase)}] {t.Name}",
                Tag = t
            }).ToArray();

        if (_editingToolId is not null)
        {
            var idx = _tools.FindIndex(t => t.Id == _editingToolId);
            if (idx >= 0) list.SelectedIndex = idx;
        }
        else if (_tools.Count > 0)
        {
            list.SelectedIndex = 0;
        }
        else
        {
            ClearToolEditor();
        }
    }

    private static string FormatPhaseShort(GameLaunchToolPhase phase) => phase switch
    {
        GameLaunchToolPhase.PreLaunch => "Pre",
        GameLaunchToolPhase.PostExit => "Post",
        _ => "Comp"
    };

    private void ToolSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (Find<ListBox>("ToolsList").SelectedItem is ListBoxItem { Tag: GameLaunchTool tool })
        {
            _editingToolId = tool.Id;
            Find<TextBox>("ToolNameBox").Text = tool.Name;
            Find<TextBox>("ToolExecutableBox").Text = tool.ExecutablePath;
            Find<TextBox>("ToolArgumentsBox").Text = tool.Arguments;
            Find<TextBox>("ToolWorkingDirBox").Text = tool.WorkingDirectory;
            Find<ComboBox>("ToolPhaseBox").SelectedItem = PhaseChoices.FirstOrDefault(p => p.Phase == tool.Phase) ?? PhaseChoices[0];
            Find<CheckBox>("ToolWaitCheck").IsChecked = tool.WaitForExit;
            Find<CheckBox>("ToolEnabledCheck").IsChecked = tool.IsEnabled;
        }
    }

    private void ClearToolEditor()
    {
        _editingToolId = null;
        Find<TextBox>("ToolNameBox").Text = "";
        Find<TextBox>("ToolExecutableBox").Text = "";
        Find<TextBox>("ToolArgumentsBox").Text = "";
        Find<TextBox>("ToolWorkingDirBox").Text = "";
        Find<ComboBox>("ToolPhaseBox").SelectedIndex = 0;
        Find<CheckBox>("ToolWaitCheck").IsChecked = true;
        Find<CheckBox>("ToolEnabledCheck").IsChecked = true;
    }

    private void NewToolClicked(object? sender, RoutedEventArgs e)
    {
        Find<ListBox>("ToolsList").SelectedIndex = -1;
        ClearToolEditor();
        Find<TextBox>("ToolNameBox").Focus();
        Find<TextBlock>("ToolStatusText").Text = "Enter details for a new launch tool and click Save tool.";
    }

    private async void BrowseToolExecutableClicked(object? sender, RoutedEventArgs e) =>
        await BrowseIntoAsync("ToolExecutableBox", "Choose launch tool executable");

    private async void SaveToolClicked(object? sender, RoutedEventArgs e)
    {
        if (_store is null) return;
        var name = Find<TextBox>("ToolNameBox").Text?.Trim() ?? "";
        var exe = Find<TextBox>("ToolExecutableBox").Text?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(exe))
        {
            Find<TextBlock>("ToolStatusText").Text = "Tool name and executable path are required.";
            return;
        }
        var phase = (Find<ComboBox>("ToolPhaseBox").SelectedItem as PhaseChoice)?.Phase ?? GameLaunchToolPhase.PreLaunch;
        var existing = _editingToolId is not null ? _tools.FirstOrDefault(t => t.Id == _editingToolId) : null;
        var tool = new GameLaunchTool(
            Id: existing?.Id ?? Guid.NewGuid().ToString("N"),
            GameId: _game.Id,
            GameCopyId: existing?.GameCopyId,
            Name: name,
            ExecutablePath: exe,
            Arguments: Find<TextBox>("ToolArgumentsBox").Text?.Trim() ?? "",
            WorkingDirectory: Find<TextBox>("ToolWorkingDirBox").Text?.Trim() ?? "",
            Phase: phase,
            WaitForExit: Find<CheckBox>("ToolWaitCheck").IsChecked == true,
            TimeoutSeconds: existing?.TimeoutSeconds ?? 30,
            FailurePolicy: existing?.FailurePolicy ?? GameLaunchToolFailurePolicy.WarnAndContinue,
            AutoCloseOnGameExit: existing?.AutoCloseOnGameExit ?? (phase == GameLaunchToolPhase.Companion),
            IsEnabled: Find<CheckBox>("ToolEnabledCheck").IsChecked == true,
            SortOrder: existing?.SortOrder ?? _tools.Count);
        try
        {
            var saved = await _store.SaveGameLaunchToolAsync(tool);
            _editingToolId = saved.Id;
            await LoadLaunchToolsAsync();
            Find<TextBlock>("ToolStatusText").Text = $"Saved launch tool '{saved.Name}'.";
        }
        catch (Exception ex)
        {
            Find<TextBlock>("ToolStatusText").Text = ex.Message;
        }
    }

    private async void ToggleToolEnabledClicked(object? sender, RoutedEventArgs e)
    {
        if (_store is null || Find<ListBox>("ToolsList").SelectedItem is not ListBoxItem { Tag: GameLaunchTool tool })
            return;
        await _store.SetGameLaunchToolEnabledAsync(tool.Id, !tool.IsEnabled);
        _editingToolId = tool.Id;
        await LoadLaunchToolsAsync();
        Find<TextBlock>("ToolStatusText").Text = !tool.IsEnabled ? $"Enabled '{tool.Name}'." : $"Disabled '{tool.Name}'.";
    }

    private async void DeleteToolClicked(object? sender, RoutedEventArgs e)
    {
        if (_store is null || Find<ListBox>("ToolsList").SelectedItem is not ListBoxItem { Tag: GameLaunchTool tool })
            return;
        await _store.DeleteGameLaunchToolAsync(tool.Id);
        _editingToolId = null;
        await LoadLaunchToolsAsync();
        Find<TextBlock>("ToolStatusText").Text = $"Deleted launch tool '{tool.Name}'.";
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
        var tabs = Find<TabControl>("EditorTabs");
        switch (action)
        {
            case GamepadNavigationAction.Back: Close(); break;
            case GamepadNavigationAction.NextTab:
                tabs.SelectedIndex = (tabs.SelectedIndex + 1) % tabs.ItemCount;
                break;
            case GamepadNavigationAction.PrevTab:
                tabs.SelectedIndex = (tabs.SelectedIndex - 1 + tabs.ItemCount) % tabs.ItemCount;
                break;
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

    private async Task SaveMetadataChangesIfNeededAsync()
    {
        if (_store is null) return;
        var coverPath = Find<TextBox>("CoverPathBox").Text?.Trim() ?? "";
        var heroPath = Find<TextBox>("HeroPathBox").Text?.Trim() ?? "";
        var description = Find<TextBox>("DescriptionBox").Text?.Trim() ?? "";
        var framing = Find<ComboBox>("FramingBox").SelectedItem as FramingChoice ?? FramingChoices[0];

        var fields = new Dictionary<GameMetadataField, MetadataFieldEdit>();
        var images = new Dictionary<MetadataImageRole, MetadataImageEdit>();
        var prepared = new Dictionary<MetadataImageRole, PreparedMetadataImage>();

        if (!string.Equals(description, _originalDescription, StringComparison.Ordinal))
        {
            fields[GameMetadataField.Description] = string.IsNullOrWhiteSpace(description)
                ? new MetadataFieldEdit(MetadataChangeAction.Clear, null, MetadataFieldSource.Manual)
                : new MetadataFieldEdit(MetadataChangeAction.Set, description, MetadataFieldSource.Manual);
        }

        var framingChanged = framing != _originalFraming;
        var presentation = new MetadataImagePresentation(framing.FocusX, framing.FocusY, 1.0, 0.35);

        if (!string.Equals(coverPath, _originalCoverPath, StringComparison.Ordinal) || (framingChanged && !string.IsNullOrWhiteSpace(coverPath)))
        {
            if (string.IsNullOrWhiteSpace(coverPath))
            {
                images[MetadataImageRole.Cover] = new MetadataImageEdit(MetadataChangeAction.Clear);
            }
            else if (File.Exists(coverPath))
            {
                images[MetadataImageRole.Cover] = new MetadataImageEdit(MetadataChangeAction.Set, coverPath, null, MetadataFieldSource.Manual, null, presentation);
                prepared[MetadataImageRole.Cover] = new PreparedMetadataImage(MetadataImageRole.Cover, coverPath, MetadataFieldSource.Manual, null, IsManual: true);
            }
            else if (framingChanged)
            {
                images[MetadataImageRole.Cover] = new MetadataImageEdit(MetadataChangeAction.Keep, Presentation: presentation);
            }
        }

        if (!string.Equals(heroPath, _originalHeroPath, StringComparison.Ordinal))
        {
            if (string.IsNullOrWhiteSpace(heroPath))
            {
                images[MetadataImageRole.Background] = new MetadataImageEdit(MetadataChangeAction.Clear);
            }
            else if (File.Exists(heroPath))
            {
                images[MetadataImageRole.Background] = new MetadataImageEdit(MetadataChangeAction.Set, heroPath, null, MetadataFieldSource.Manual, null, MetadataImagePresentation.Standard);
                prepared[MetadataImageRole.Background] = new PreparedMetadataImage(MetadataImageRole.Background, heroPath, MetadataFieldSource.Manual, null, IsManual: true);
            }
        }

        if (fields.Count == 0 && images.Count == 0) return;

        var edit = new GameMetadataEdit(_game.Id, fields, images);
        var preview = await _store.CreateMetadataPreviewAsync([edit]);
        if (preview.Items.Count > 0)
            await _store.SaveMetadataPreviewItemAsync(preview.Items[0], preview.LibraryIdentity, prepared);
    }

    private async void SaveClicked(object? sender, RoutedEventArgs e)
    {
        var title = Find<TextBox>("TitleBox").Text?.Trim();
        if (string.IsNullOrEmpty(title))
        {
            Find<TextBlock>("StatusText").Text = "Enter a game title.";
            Find<TabControl>("EditorTabs").SelectedIndex = 0;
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

        try
        {
            await SaveMetadataChangesIfNeededAsync();
        }
        catch (Exception ex)
        {
            Find<TextBlock>("StatusText").Text = ex.Message;
            return;
        }

        var finalCollectionIds = _collectionCheckBoxes.Count > 0
            ? _collectionCheckBoxes.Where(c => c.Box.IsChecked == true).Select(c => c.Id).ToArray()
            : _selectedCollectionIds.ToArray();

        var platform = Find<TextBox>("PlatformBox").Text?.Trim();
        if (string.IsNullOrEmpty(platform)) platform = _game.Platform;

        var note = _notes.Text ?? "";
        var completion = (Find<ComboBox>("CompletionBox").SelectedItem as Completion)?.Value;
        var update = new GameDetailsUpdate(
            _game.Id,
            title,
            platform,
            Find<TextBox>("TagsBox").Text ?? "",
            Find<CheckBox>("FavoriteBox").IsChecked == true,
            Find<CheckBox>("HiddenBox").IsChecked == true,
            finalCollectionIds,
            _newCollectionNames.ToArray(),
            edits,
            completion,
            note == _originalNote.Content ? null : note);

        if (_loadNoteAndCollectionsOnOpen && _store is not null)
            await _store.SaveGameDetailsAsync(update);

        Close(update);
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

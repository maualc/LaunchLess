using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models.Emulation;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Emulation;
using Microsoft.Win32;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace LaunchLess.Desktop;

/// <summary>
/// Native LaunchLess window to detect/configure emulators, manage ROM scan folders,
/// preview rcheevos + RetroAchievements hash matches, and import ROMs safely.
/// </summary>
public sealed class EmulationManagerWindow : Window
{
    private readonly LibraryStore _store;
    private readonly EmulatorDetectorService _detector;
    private readonly RomScannerService _scanner;
    private readonly Func<CancellationToken, Task>? _syncRetroAchievementsAsync;

    // Tab 1: Emulators
    private readonly ListBox _emulatorList = new() { MaxHeight = 190, Margin = new Thickness(0, 8, 0, 10), Visibility = Visibility.Collapsed };
    private readonly TextBlock _noEmulators = Hint("DesktopEmulationNoEmulators");
    private readonly Expander _emulatorSearchLocations = new();
    private readonly ComboBox _presetSelector = new() { Height = 34 };
    private readonly TextBox _emuName = Input();
    private readonly ComboBox _emuSystemSelector = new() { Height = 34 };
    private readonly TextBox _emuExe = Input();
    private readonly TextBox _emuArgs = Input("\"{rom}\"");
    private readonly TextBox _emuCore = Input();

    // Tab 2: ROM Folders & Scan Preview
    private readonly ListBox _folderList = new() { MaxHeight = 160, Margin = new Thickness(0, 8, 0, 10), Visibility = Visibility.Collapsed };
    private readonly TextBlock _noRomFolders = Hint("DesktopEmulationNoConfiguredRomFolders");
    private readonly TextBox _folderPath = Input();
    private readonly ComboBox _folderSystemSelector = new() { Height = 34 };
    private readonly ComboBox _folderEmulatorSelector = new() { Height = 34 };
    private readonly CheckBox _includeSubfolders = new() { Content = LocalizationService.Translate("Incluir subcarpetas"), IsChecked = true, Margin = new Thickness(0, 6, 0, 6) };
    private readonly CheckBox _refreshRaIndexToggle = new() { Content = LocalizationService.Translate("Forzar actualización del índice de RetroAchievements"), IsChecked = false, Margin = new Thickness(0, 4, 0, 4) };
    private readonly CheckBox _syncRaAfterImport = new() { Content = LocalizationService.Translate("Sincronizar logros de RetroAchievements tras importar"), IsChecked = true, Margin = new Thickness(0, 4, 0, 8) };
    private readonly TextBlock _previewSummary = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 6) };
    private readonly ListBox _previewList = new() { Height = 190, Margin = new Thickness(0, 4, 0, 8) };
    private readonly Button _importPreviewButton = new() { Content = LocalizationService.Translate("Importar ROMs previsualizadas"), IsEnabled = false };
    private readonly ListBox _exclusionsList = new() { Height = 96, Margin = new Thickness(0, 4, 0, 6) };
    private readonly TextBox _exclusionPatternInput = Input();
    private readonly CheckBox _exclusionIsRegex = new() { Content = LocalizationService.Translate("Expresión regular (Regex)"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 8, 0) };
    private readonly TextBlock _exclusionsHint = new() { TextWrapping = TextWrapping.Wrap, FontSize = 11.5, Margin = new Thickness(0, 0, 0, 6) };

    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
    private readonly TabControl _tabs = new();
    private readonly CancellationTokenSource _cts = new();

    private IReadOnlyList<EmulatorProfile> _emulators = [];
    private IReadOnlyList<RomScanFolder> _folders = [];
    private RomScanPreview? _currentPreview;
    private bool _busy;

    public bool LibraryChanged { get; private set; }

    public EmulationManagerWindow(
        LibraryStore store,
        EmulatorDetectorService detector,
        RomScannerService scanner,
        Func<CancellationToken, Task>? syncRetroAchievementsAsync = null,
        bool showEmulators = false,
        long? profileId = null,
        long? folderId = null)
    {
        _store = store;
        _detector = detector;
        _scanner = scanner;
        _syncRetroAchievementsAsync = syncRetroAchievementsAsync;

        Title = LocalizationService.Translate("Emulación y autoescaneo de ROMs");
        Width = 900;
        Height = 760;
        MinWidth = 680;
        MinHeight = 560;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SetResourceReference(BackgroundProperty, "CanvasBrush");
        SetResourceReference(ForegroundProperty, "TextBrush");
        DialogWindowAppearance.UseTitleBar(this, allowMinimize: true, allowMaximize: true);

        var root = new DockPanel { Margin = new Thickness(22) };
        root.SetResourceReference(Panel.BackgroundProperty, "CanvasBrush");
        Content = root;

        var header = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
        header.Children.Add(new TextBlock
        {
            Text = LocalizationService.Translate("Emulación y ROMs"),
            FontSize = 24,
            FontWeight = FontWeights.SemiBold
        });
        var sub = new TextBlock
        {
            Text = LocalizationService.Translate("Configura tus emuladores, asigna carpetas de ROMs por consola e identifica tus juegos automáticamente con hashes compatibles con RetroAchievements (rcheevos)."),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 0)
        };
        sub.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        header.Children.Add(sub);
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);

        var footer = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
        var closeBtn = new Button { Content = LocalizationService.Translate("Cerrar"), IsCancel = true };
        closeBtn.SetResourceReference(StyleProperty, "SecondaryButton");
        closeBtn.Click += (_, _) => Close();
        DockPanel.SetDock(closeBtn, Dock.Right);
        footer.Children.Add(closeBtn);
        _status.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        footer.Children.Add(_status);
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);

        _tabs.Items.Add(BuildFoldersTab());
        _tabs.Items.Add(BuildEmulatorsTab());
        _tabs.SelectedIndex = showEmulators ? 1 : 0;
        root.Children.Add(_tabs);

        Loaded += async (_, _) => await ReloadDataAsync(profileId, folderId);
        Closed += (_, _) => { _cts.Cancel(); _cts.Dispose(); };
    }

    private TabItem BuildEmulatorsTab()
    {
        var panel = new StackPanel { Margin = new Thickness(6, 10, 6, 10) };

        var topActions = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        var detectBtn = StyledButton("Detectar emuladores instalados", "PrimaryButton", async () => await DetectEmulatorsAsync());
        var deleteBtn = StyledButton("DesktopEmulationRemoveEmulator", "SecondaryButton", DeleteSelectedEmulatorAsync);
        deleteBtn.IsEnabled = false;
        topActions.Children.Add(detectBtn);
        topActions.Children.Add(StyledButton("DesktopEmulationAddEmulator", "SecondaryButton", () =>
        {
            _emulatorList.SelectedIndex = -1;
            _presetSelector.SelectedItem = EmulatorDetectorService.Presets.First(preset => preset.PresetKey == "custom");
            _emuName.Clear();
            _emuExe.Clear();
            _emuCore.Clear();
            ApplySelectedPreset();
            _emuName.Focus();
            return Task.CompletedTask;
        }));
        topActions.Children.Add(deleteBtn);
        panel.Children.Add(topActions);

        StyleListBox(_emulatorList);
        _emulatorList.DisplayMemberPath = nameof(EmulatorListItem.Label);
        _emulatorList.SelectionChanged += (_, _) =>
        {
            deleteBtn.IsEnabled = _emulatorList.SelectedItem is EmulatorListItem;
            LoadSelectedEmulatorIntoEditor();
        };
        panel.Children.Add(_emulatorList);
        panel.Children.Add(_noEmulators);

        _emulatorSearchLocations.Header = LocalizationService.TranslateKey("DesktopEmulationSearchLocations");
        _emulatorSearchLocations.Margin = new Thickness(0, 0, 0, 8);
        var locations = new StackPanel { Margin = new Thickness(20, 0, 0, 0) };
        locations.Children.Add(Hint("DesktopEmulationSearchLocationsHint"));
        locations.Children.Add(new TextBlock
        {
            Text = string.Join(Environment.NewLine, EmulatorDetectorService.GetDefaultSearchRoots()),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8)
        });
        _emulatorSearchLocations.Content = locations;
        panel.Children.Add(_emulatorSearchLocations);

        var formCard = Card();
        var form = new StackPanel();
        form.Children.Add(SectionHeading("DesktopEmulationConfigureEmulator"));

        _presetSelector.ItemsSource = EmulatorDetectorService.Presets;
        _presetSelector.DisplayMemberPath = nameof(EmulatorPresetDefinition.DisplayName);
        _presetSelector.SelectedIndex = 0;
        _presetSelector.SelectionChanged += (_, _) => ApplySelectedPreset();
        AddField(form, "Plantilla de emulador", _presetSelector);

        var sysOptions = new List<SystemChoice> { new("", LocalizationService.Translate("Cualquier consola / general")) };
        sysOptions.AddRange(EmulationSystemCatalog.All.Select(s => new SystemChoice(s.Key, $"{s.DisplayName} ({s.ShortName})")));
        _emuSystemSelector.ItemsSource = sysOptions;
        _emuSystemSelector.DisplayMemberPath = nameof(SystemChoice.Label);
        _emuSystemSelector.SelectedIndex = 0;

        AddField(form, "DesktopEmulationEmulatorName", _emuName);
        AddField(form, "Consola predeterminada", _emuSystemSelector);
        AddPathField(form, "Ejecutable del emulador (.exe)", _emuExe, () =>
        {
            var picker = new OpenFileDialog { Filter = LocalizationService.Translate("Ejecutables (*.exe)|*.exe|Todos los archivos (*.*)|*.*"), CheckFileExists = true };
            if (picker.ShowDialog(this) != true) return;
            _emuExe.Text = picker.FileName;
            AutoFillEmulatorFromExecutable(picker.FileName);
        });
        AddField(form, "Argumentos (usa {rom} para la ruta de la ROM)", _emuArgs);
        AddPathField(form, "Core de RetroArch (opcional, *_libretro.dll)", _emuCore, () =>
        {
            var picker = new OpenFileDialog { Filter = LocalizationService.Translate("Cores Libretro (*.dll)|*.dll|Todos los archivos (*.*)|*.*"), CheckFileExists = true };
            if (picker.ShowDialog(this) == true)
            {
                _emuCore.Text = picker.FileName;
                if (!_emuArgs.Text.Contains("-L", StringComparison.OrdinalIgnoreCase))
                    _emuArgs.Text = $"-L \"{picker.FileName}\" \"{{rom}}\"";
            }
        });

        var saveBtn = StyledButton("DesktopEmulationSaveEmulator", "PrimaryButton", SaveEmulatorAsync);
        saveBtn.Margin = new Thickness(0, 8, 0, 0);
        form.Children.Add(saveBtn);

        formCard.Child = form;
        panel.Children.Add(formCard);

        return new TabItem
        {
            Header = LocalizationService.Translate("Emuladores"),
            Content = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = panel }
        };
    }

    private TabItem BuildFoldersTab()
    {
        var panel = new StackPanel { Margin = new Thickness(6, 10, 6, 10) };

        var addCard = Card();
        var addForm = new StackPanel();
        addForm.Children.Add(SectionHeading("Añadir carpeta de ROMs"));
        addForm.Children.Add(Hint("DesktopEmulationRomScanLocations"));

        AddPathField(addForm, "Carpeta de ROMs", _folderPath, () =>
        {
            var picker = new OpenFolderDialog { Title = LocalizationService.Translate("Selecciona una carpeta de ROMs") };
            if (picker.ShowDialog(this) != true) return;
            _folderPath.Text = picker.FolderName;
            AutoDetectFolderConsole(picker.FolderName);
        });

        var sysOptions = EmulationSystemCatalog.All
            .Select(s => new SystemChoice(s.Key, $"{s.DisplayName} ({s.ShortName}) · RA #{s.RaConsoleId}"))
            .ToArray();
        _folderSystemSelector.ItemsSource = sysOptions;
        _folderSystemSelector.DisplayMemberPath = nameof(SystemChoice.Label);
        _folderSystemSelector.SelectedIndex = 0;
        _folderSystemSelector.SelectionChanged += (_, _) => SelectBestEmulatorForSelectedSystem();
        AddField(addForm, "Consola / sistema", _folderSystemSelector);

        _folderEmulatorSelector.DisplayMemberPath = nameof(EmulatorListItem.ShortLabel);
        AddField(addForm, "Emulador asignado", _folderEmulatorSelector);

        addForm.Children.Add(_includeSubfolders);
        var addFolderActions = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
        addFolderActions.Children.Add(StyledButton("DesktopEmulationAddAndScanFolder", "PrimaryButton", async () => await AddFolderAndScanAsync()));
        addFolderActions.Children.Add(StyledButton("Detectar emuladores", "SecondaryButton", async () => await DetectEmulatorsAsync()));
        addForm.Children.Add(addFolderActions);
        addCard.Child = addForm;
        panel.Children.Add(addCard);

        panel.Children.Add(SectionHeading("Carpetas configuradas"));
        StyleListBox(_folderList);
        _folderList.DisplayMemberPath = nameof(FolderListItem.Label);
        _folderList.SelectionChanged += (_, _) => _ = AppDiagnosticsLog.RunSafelyAsync(ReloadExclusionsForSelectedFolderAsync, "EmulationExclusions", msg => _status.Text = msg, _cts.Token);
        panel.Children.Add(_folderList);
        panel.Children.Add(_noRomFolders);

        var folderActions = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        folderActions.Children.Add(StyledButton("Previsualizar escaneo", "PrimaryButton", async () => await PreviewSelectedFolderAsync()));
        folderActions.Children.Add(StyledButton("Escanear e importar todas", "SecondaryButton", async () => await ScanAndImportAllAsync()));
        folderActions.Children.Add(StyledButton("Eliminar carpeta", "SecondaryButton", async () => await DeleteSelectedFolderAsync()));
        panel.Children.Add(folderActions);
        panel.Children.Add(_refreshRaIndexToggle);
        panel.Children.Add(_syncRaAfterImport);

        var exclCard = Card();
        var exclStack = new StackPanel();
        exclStack.Children.Add(SectionHeading("Exclusiones por carpeta (glob / regex)"));
        _exclusionsHint.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        _exclusionsHint.Text = LocalizationService.Translate("Selecciona una carpeta arriba para gestionar patrones excluidos del escaneo (ej. *BIOS*, *(Beta)*, saves/*).");
        exclStack.Children.Add(_exclusionsHint);
        var exclRow = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        var addExclBtn = StyledButton("Añadir exclusión", "SecondaryButton", AddExclusionAsync);
        addExclBtn.Margin = new Thickness(0);
        DockPanel.SetDock(addExclBtn, Dock.Right);
        DockPanel.SetDock(_exclusionIsRegex, Dock.Right);
        exclRow.Children.Add(addExclBtn);
        exclRow.Children.Add(_exclusionIsRegex);
        exclRow.Children.Add(_exclusionPatternInput);
        exclStack.Children.Add(exclRow);
        var quickPresets = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
        foreach (var preset in new[] { "*BIOS*", "[BIOS]*", "*(Beta)*", "*(Proto)*", "saves/*", "cheats/*" })
        {
            var p = preset;
            quickPresets.Children.Add(StyledButton($"+ {p}", "SecondaryButton", async () => await AddPresetExclusionAsync(p)));
        }
        exclStack.Children.Add(quickPresets);
        StyleListBox(_exclusionsList);
        _exclusionsList.DisplayMemberPath = nameof(ExclusionListItem.Label);
        exclStack.Children.Add(_exclusionsList);
        exclStack.Children.Add(StyledButton("Eliminar exclusión seleccionada", "SecondaryButton", DeleteSelectedExclusionAsync));
        exclCard.Child = exclStack;
        panel.Children.Add(exclCard);

        var previewCard = Card();
        var previewStack = new StackPanel();
        previewStack.Children.Add(SectionHeading("Vista previa de ROMs e identificación RetroAchievements"));
        _previewSummary.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        _previewSummary.Text = LocalizationService.Translate("Selecciona una carpeta y pulsa «Previsualizar escaneo» para ver las coincidencias antes de importar.");
        previewStack.Children.Add(_previewSummary);
        StyleListBox(_previewList);
        _previewList.DisplayMemberPath = nameof(PreviewRow.Label);
        previewStack.Children.Add(_previewList);
        _importPreviewButton.SetResourceReference(StyleProperty, "PrimaryButton");
        _importPreviewButton.HorizontalAlignment = HorizontalAlignment.Left;
        _importPreviewButton.Click += async (_, _) => await ImportCurrentPreviewAsync();
        previewStack.Children.Add(_importPreviewButton);
        previewCard.Child = previewStack;
        panel.Children.Add(previewCard);

        return new TabItem
        {
            Header = LocalizationService.Translate("Carpetas de ROMs y escaneo"),
            Content = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = panel }
        };
    }

    private async Task ReloadDataAsync(long? profileId = null, long? folderId = null)
    {
        try
        {
            _emulators = await _store.GetEmulatorProfilesAsync(_cts.Token);
            _folders = await _store.GetRomScanFoldersAsync(_cts.Token);

            var emuItems = _emulators.Select(e => new EmulatorListItem(e)).ToArray();
            _emulatorList.ItemsSource = emuItems;
            _emulatorList.Visibility = emuItems.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            _noEmulators.Visibility = emuItems.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (profileId is { } selectedProfileId && emuItems.FirstOrDefault(e => e.Profile.Id == selectedProfileId) is { } emulator)
            {
                _emulatorList.SelectedItem = emulator;
                _emulatorList.ScrollIntoView(emulator);
            }

            var emuMap = _emulators.ToDictionary(e => e.Id);
            _folderEmulatorSelector.ItemsSource = emuItems;
            if (emuItems.Length > 0 && _folderEmulatorSelector.SelectedIndex < 0)
                _folderEmulatorSelector.SelectedIndex = 0;

            var folderItems = _folders.Select(f =>
            {
                var sys = EmulationSystemCatalog.FindByKey(f.SystemKey)?.DisplayName ?? f.SystemKey;
                var emu = f.EmulatorProfileId is { } id && emuMap.TryGetValue(id, out var found) ? found.Name : LocalizationService.Translate("Sin emulador");
                var scanned = !f.IsEnabled ? LocalizationService.TranslateKey("DesktopEmulationRomFolderDisabled")
                    : !Directory.Exists(f.FolderPath) ? LocalizationService.TranslateKey("DesktopEmulationRomFolderMissing")
                    : f.LastScannedAtUtc is { } dt ? dt.ToLocalTime().ToString("g") : LocalizationService.Translate("Nunca escaneada");
                return new FolderListItem(f, $"{sys}  ·  {f.FolderPath}  ({emu} · {scanned})");
            }).ToArray();
            _folderList.ItemsSource = folderItems;
            _folderList.Visibility = folderItems.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            _noRomFolders.Visibility = folderItems.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (folderId is { } selectedFolderId && folderItems.FirstOrDefault(f => f.Folder.Id == selectedFolderId) is { } folder)
            {
                _folderList.SelectedItem = folder;
                _folderList.ScrollIntoView(folder);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { _status.Text = error.Message; }
    }

    private void ApplySelectedPreset()
    {
        if (_presetSelector.SelectedItem is not EmulatorPresetDefinition preset) return;
        if (string.IsNullOrWhiteSpace(_emuName.Text) || EmulatorDetectorService.Presets.Any(p => p.DisplayName == _emuName.Text))
            _emuName.Text = preset.DisplayName;
        _emuArgs.Text = preset.DefaultArgumentsTemplate;
        if (_emuSystemSelector.ItemsSource is IEnumerable<SystemChoice> choices)
            _emuSystemSelector.SelectedItem = choices.FirstOrDefault(c => c.Key == preset.DefaultSystemKey) ?? choices.First();
    }

    private void LoadSelectedEmulatorIntoEditor()
    {
        if (_emulatorList.SelectedItem is not EmulatorListItem item) return;
        var profile = item.Profile;
        _presetSelector.SelectedItem = EmulatorDetectorService.Presets.FirstOrDefault(preset => preset.PresetKey == profile.PresetKey);
        _emuName.Text = profile.Name;
        _emuExe.Text = profile.ExecutablePath;
        _emuArgs.Text = profile.ArgumentsTemplate;
        _emuCore.Text = profile.RetroArchCorePath;
        if (_emuSystemSelector.ItemsSource is IEnumerable<SystemChoice> choices)
            _emuSystemSelector.SelectedItem = choices.FirstOrDefault(c => c.Key == profile.SystemKey) ?? choices.First();
    }

    private async Task DetectEmulatorsAsync()
    {
        if (_busy) return;
        _busy = true;
        _status.Text = LocalizationService.Translate("Buscando emuladores instalados…");
        try
        {
            var found = await Task.Run(() => _detector.DetectInstalledEmulators(), _cts.Token);
            var existing = (await _store.GetEmulatorProfilesAsync(_cts.Token))
                .Select(e => $"{e.ExecutablePath}|{e.ArgumentsTemplate}")
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var added = 0;
            foreach (var profile in found)
            {
                var sig = $"{profile.ExecutablePath}|{profile.ArgumentsTemplate}";
                if (existing.Contains(sig)) continue;
                await _store.SaveEmulatorProfileAsync(profile, _cts.Token);
                existing.Add(sig);
                added++;
            }
            await ReloadDataAsync();
            if (found.Count == 0)
            {
                _emulatorSearchLocations.IsExpanded = true;
                _status.Text = LocalizationService.TranslateKey("DesktopEmulationNoDetectedEmulators");
            }
            else
            {
                _status.Text = LocalizationService.FormatKey("DesktopEmulationDetectionComplete", found.Count, added);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { _status.Text = error.Message; }
        finally { _busy = false; }
    }

    private async Task SaveEmulatorAsync()
    {
        if (_busy) return;
        try
        {
            var selected = (_emulatorList.SelectedItem as EmulatorListItem)?.Profile;
            var preset = (_presetSelector.SelectedItem as EmulatorPresetDefinition)?.PresetKey ?? selected?.PresetKey ?? "custom";
            var sysKey = (_emuSystemSelector.SelectedItem as SystemChoice)?.Key ?? "";
            var executable = _emuExe.Text.Trim();
            var profile = new EmulatorProfile(
                selected?.Id ?? 0,
                _emuName.Text.Trim(),
                preset,
                executable,
                _emuArgs.Text.Trim(),
                Path.GetDirectoryName(executable) ?? "",
                _emuCore.Text.Trim(),
                sysKey,
                IsAutoDetected: false,
                IsEnabled: true,
                DateTimeOffset.UtcNow);
            var saved = await _store.SaveEmulatorProfileAsync(profile, _cts.Token);
            await ReloadDataAsync(profileId: saved.Id);
            _status.Text = LocalizationService.FormatKey("DesktopEmulationEmulatorSaved", profile.Name);
        }
        catch (Exception error) { _status.Text = error.Message; }
    }

    private async Task DeleteSelectedEmulatorAsync()
    {
        if (_emulatorList.SelectedItem is not EmulatorListItem item) return;
        await _store.DeleteEmulatorProfileAsync(item.Profile.Id, _cts.Token);
        await ReloadDataAsync();
        _status.Text = LocalizationService.FormatKey("DesktopEmulationEmulatorRemoved", item.Profile.Name);
    }

    private void AutoFillEmulatorFromExecutable(string executablePath)
    {
        var matchedPreset = EmulatorDetectorService.MatchPresetByExecutable(executablePath);
        if (matchedPreset is not null)
        {
            _presetSelector.SelectedItem = matchedPreset;
            _emuName.Text = matchedPreset.DisplayName;
            _emuArgs.Text = matchedPreset.DefaultArgumentsTemplate;
            if (_emuSystemSelector.ItemsSource is IEnumerable<SystemChoice> choices)
                _emuSystemSelector.SelectedItem = choices.FirstOrDefault(c => c.Key == matchedPreset.DefaultSystemKey) ?? choices.First();
            _status.Text = LocalizationService.FormatKey("DesktopEmulationEmulatorPresetDetected", matchedPreset.DisplayName);
        }
        else if (string.IsNullOrWhiteSpace(_emuName.Text)
                 || EmulatorDetectorService.Presets.Any(p => p.DisplayName == _emuName.Text))
        {
            var inferredName = Path.GetFileNameWithoutExtension(executablePath);
            if (!string.IsNullOrWhiteSpace(inferredName))
                _emuName.Text = inferredName;
            if (string.IsNullOrWhiteSpace(_emuArgs.Text))
                _emuArgs.Text = "\"{rom}\"";
        }
    }

    private void AutoDetectFolderConsole(string folderPath)
    {
        var guessed = EmulationSystemCatalog.GuessSystemForFolder(folderPath);
        if (guessed is null) return;
        if (_folderSystemSelector.ItemsSource is IEnumerable<SystemChoice> choices)
        {
            var match = choices.FirstOrDefault(c => string.Equals(c.Key, guessed.Key, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                _folderSystemSelector.SelectedItem = match;
                SelectBestEmulatorForSelectedSystem();
                _status.Text = LocalizationService.FormatKey("DesktopEmulationConsoleAutoDetected", guessed.DisplayName);
            }
        }
    }

    private void SelectBestEmulatorForSelectedSystem()
    {
        var sysKey = (_folderSystemSelector.SelectedItem as SystemChoice)?.Key;
        if (_folderEmulatorSelector.ItemsSource is not IEnumerable<EmulatorListItem> items) return;
        var list = items.ToArray();
        if (list.Length == 0) return;
        var best = EmulatorDetectorService.FindBestEmulatorForSystem(_emulators, sysKey);
        if (best is not null)
        {
            var item = list.FirstOrDefault(i => i.Profile.Id == best.Id);
            if (item is not null) _folderEmulatorSelector.SelectedItem = item;
        }
    }

    private async Task AddFolderAndScanAsync()
    {
        if (_busy) return;
        try
        {
            var rawPath = _folderPath.Text.Trim();
            if (string.IsNullOrWhiteSpace(rawPath) || !Directory.Exists(rawPath))
            {
                _status.Text = LocalizationService.Translate("Selecciona una carpeta de ROMs.");
                return;
            }

            var systemKey = (_folderSystemSelector.SelectedItem as SystemChoice)?.Key ?? "";
            var system = EmulationSystemCatalog.FindByKey(systemKey);
            var emulatorId = (_folderEmulatorSelector.SelectedItem as EmulatorListItem)?.Profile.Id;
            var folder = new RomScanFolder(
                0,
                rawPath,
                systemKey,
                system?.RaConsoleId ?? 0,
                emulatorId,
                _includeSubfolders.IsChecked == true,
                "",
                IsEnabled: true,
                LastScannedAtUtc: null);
            var saved = await _store.SaveRomScanFolderAsync(folder, _cts.Token);
            _folderPath.Clear();
            await ReloadDataAsync(folderId: saved.Id);

            var emulator = ResolveEmulatorForFolder(saved);
            if (emulator is null)
            {
                _status.Text = LocalizationService.TranslateKey("DesktopEmulationFolderSavedNeedEmulator");
                _tabs.SelectedIndex = 1;
                return;
            }

            _busy = true;
            try
            {
                var progress = new Progress<string>(msg => _status.Text = msg);
                var ct = _cts.Token;
                var refresh = _refreshRaIndexToggle.IsChecked == true;
                var preview = await Task.Run(() => _scanner.ScanFolderAsync(saved, emulator, refresh, progress, ct), ct);
                _currentPreview = preview;
                _previewList.ItemsSource = preview.Candidates.Select(c => new PreviewRow(c)).ToArray();

                if (preview.Candidates.Count == 0)
                {
                    var expectedExts = string.Join(", ", EmulationSystemCatalog.ResolveExtensions(saved));
                    _previewSummary.Text = LocalizationService.FormatKey("DesktopEmulationNoCompatibleRomsWithExts", saved.FolderPath, system?.DisplayName ?? saved.SystemKey, expectedExts);
                    _status.Text = _previewSummary.Text;
                    return;
                }

                var report = await Task.Run(() => _store.ImportScannedRomsAsync(saved, emulator, preview.Candidates, markMissingInFolder: true, ct), ct);
                LibraryChanged = true;
                if (_syncRaAfterImport.IsChecked == true && report.RaLinked > 0 && _syncRetroAchievementsAsync is not null)
                {
                    _status.Text = LocalizationService.Translate("Sincronizando logros de RetroAchievements…");
                    await _syncRetroAchievementsAsync(ct);
                }
                await ReloadDataAsync(folderId: saved.Id);
                _previewSummary.Text = LocalizationService.Format(
                    "Importación terminada: {0} añadidas · {1} actualizadas · {2} reubicadas · {3} enlazadas con RA · {4} marcadas ausentes.",
                    report.Added, report.Updated, report.Relocated, report.RaLinked, report.MarkedMissing);
                _status.Text = _previewSummary.Text;
            }
            finally { _busy = false; }
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { _status.Text = error.Message; }
    }

    private async Task DeleteSelectedFolderAsync()
    {
        if (_folderList.SelectedItem is not FolderListItem item) return;
        await _store.DeleteRomScanFolderAsync(item.Folder.Id, _cts.Token);
        await ReloadDataAsync();
        _status.Text = LocalizationService.Translate("Carpeta eliminada de la lista de escaneo (tus juegos ya importados se conservan).");
    }

    private async Task PreviewSelectedFolderAsync()
    {
        if (_busy) return;
        if (_folderList.SelectedItem is not FolderListItem item)
        {
            _status.Text = LocalizationService.Translate("Selecciona primero una carpeta configurada.");
            return;
        }
        _currentPreview = null;
        _importPreviewButton.IsEnabled = false;
        _previewList.ItemsSource = null;
        _previewSummary.Text = "";
        if (!Directory.Exists(item.Folder.FolderPath))
        {
            _status.Text = LocalizationService.FormatKey("DesktopEmulationRomFolderUnavailable", item.Folder.FolderPath);
            return;
        }
        var emulator = ResolveEmulatorForFolder(item.Folder);
        if (emulator is null)
        {
            _status.Text = LocalizationService.Translate("Configura o detecta al menos un emulador antes de escanear.");
            return;
        }

        _busy = true;
        try
        {
            var progress = new Progress<string>(msg => _status.Text = msg);
            var ct = _cts.Token;
            var refresh = _refreshRaIndexToggle.IsChecked == true;
            var preview = await Task.Run(() => _scanner.ScanFolderAsync(item.Folder, emulator, refresh, progress, ct), ct);
            _currentPreview = preview;
            _previewSummary.Text = LocalizationService.Format(
                "Detectadas {0} ROMs ({1} nuevas) · {2} con logros en RA · {3} sin set RA · {4} sin coincidencia · {5} pistas/discos omitidos.",
                preview.ReadyCount, preview.NewCount, preview.RaMatchedCount, preview.NoSetCount, preview.UnmatchedCount, preview.SkippedTrackFiles)
                + (string.IsNullOrWhiteSpace(preview.RaIndexNotice) ? "" : $"  [{preview.RaIndexNotice}]");
            _previewList.ItemsSource = preview.Candidates.Select(c => new PreviewRow(c)).ToArray();
            _importPreviewButton.IsEnabled = preview.ReadyCount > 0;
            _status.Text = preview.Candidates.Count == 0
                ? LocalizationService.FormatKey("DesktopEmulationNoCompatibleRoms", item.Folder.FolderPath)
                : LocalizationService.Translate("Vista previa lista. Revisa las coincidencias y pulsa «Importar ROMs previsualizadas».");
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { _status.Text = error.Message; }
        finally { _busy = false; }
    }

    private async Task ImportCurrentPreviewAsync()
    {
        if (_busy || _currentPreview is not { Emulator: not null } preview) return;
        _busy = true;
        _importPreviewButton.IsEnabled = false;
        try
        {
            _status.Text = LocalizationService.Translate("Importando ROMs y vinculando RetroAchievements…");
            var ct = _cts.Token;
            var report = await Task.Run(() => _store.ImportScannedRomsAsync(preview.Folder, preview.Emulator, preview.Candidates, markMissingInFolder: true, ct), ct);
            LibraryChanged = true;
            if (_syncRaAfterImport.IsChecked == true && report.RaLinked > 0 && _syncRetroAchievementsAsync is not null)
            {
                _status.Text = LocalizationService.Translate("Sincronizando logros de RetroAchievements…");
                await _syncRetroAchievementsAsync(_cts.Token);
            }
            await ReloadDataAsync();
            _status.Text = LocalizationService.Format(
                "Importación terminada: {0} añadidas · {1} actualizadas · {2} reubicadas · {3} enlazadas con RA · {4} marcadas ausentes.",
                report.Added, report.Updated, report.Relocated, report.RaLinked, report.MarkedMissing);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { _status.Text = error.Message; }
        finally { _busy = false; }
    }

    private async Task ScanAndImportAllAsync()
    {
        if (_busy) return;
        if (!_emulators.Any(e => e.IsEnabled))
        {
            _status.Text = LocalizationService.TranslateKey("DesktopEmulationNeedEmulatorBeforeScan");
            _tabs.SelectedIndex = 1;
            return;
        }
        _busy = true;
        try
        {
            var progress = new Progress<string>(msg => _status.Text = msg);
            var ct = _cts.Token;
            var refresh = _refreshRaIndexToggle.IsChecked == true;
            LibraryChanged = true;
            var report = await Task.Run(() => _scanner.ScanAndImportAllEnabledFoldersAsync(refresh, progress, ct), ct);
            if (_syncRaAfterImport.IsChecked == true && report.RaLinked > 0 && _syncRetroAchievementsAsync is not null)
            {
                _status.Text = LocalizationService.Translate("Sincronizando logros de RetroAchievements…");
                await _syncRetroAchievementsAsync(_cts.Token);
            }
            await ReloadDataAsync();
            _status.Text = LocalizationService.Format(
                "Escaneo global terminado: {0} añadidas · {1} actualizadas · {2} reubicadas · {3} enlazadas con RA.",
                report.Added, report.Updated, report.Relocated, report.RaLinked);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { _status.Text = error.Message; }
        finally { _busy = false; }
    }

    private EmulatorProfile? ResolveEmulatorForFolder(RomScanFolder folder) =>
        EmulatorDetectorService.FindBestEmulatorForSystem(_emulators, folder.SystemKey, folder.EmulatorProfileId);

    private static TextBox Input(string value = "")
    {
        var box = new TextBox { Text = value, Height = 34, Padding = new Thickness(9, 6, 9, 6), VerticalContentAlignment = VerticalAlignment.Center };
        box.SetResourceReference(BackgroundProperty, "SurfaceBrush");
        box.SetResourceReference(ForegroundProperty, "TextBrush");
        box.SetResourceReference(BorderBrushProperty, "LineBrush");
        return box;
    }

    private static Border Card()
    {
        var border = new Border { BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(7), Padding = new Thickness(14), Margin = new Thickness(0, 0, 0, 12) };
        border.SetResourceReference(BackgroundProperty, "RaisedBrush");
        border.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
        return border;
    }

    private static TextBlock SectionHeading(string text) => new()
    {
        Text = LocalizationService.Translate(text),
        FontSize = 15,
        FontWeight = FontWeights.SemiBold,
        Margin = new Thickness(0, 0, 0, 8)
    };

    private static TextBlock Hint(string key)
    {
        var text = new TextBlock
        {
            Text = LocalizationService.TranslateKey(key),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8)
        };
        text.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        return text;
    }

    private static void StyleListBox(ListBox list)
    {
        list.SetResourceReference(BackgroundProperty, "SurfaceBrush");
        list.SetResourceReference(ForegroundProperty, "TextBrush");
        list.SetResourceReference(BorderBrushProperty, "LineBrush");
    }

    private static void AddField(Panel container, string label, FrameworkElement control)
    {
        var text = new TextBlock { Text = LocalizationService.Translate(label), FontSize = 12, Margin = new Thickness(0, 6, 0, 4) };
        text.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        System.Windows.Automation.AutomationProperties.SetLabeledBy(control, text);
        container.Children.Add(text);
        container.Children.Add(control);
    }

    private static void AddPathField(Panel container, string label, TextBox box, Action browse)
    {
        var text = new TextBlock { Text = LocalizationService.Translate(label), FontSize = 12, Margin = new Thickness(0, 6, 0, 4) };
        text.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        System.Windows.Automation.AutomationProperties.SetLabeledBy(box, text);
        container.Children.Add(text);

        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(box, 0);
        row.Children.Add(box);
        var btn = new Button { Content = LocalizationService.Translate("Examinar…") };
        btn.SetResourceReference(StyleProperty, "SecondaryButton");
        btn.Click += (_, _) => browse();
        Grid.SetColumn(btn, 2);
        row.Children.Add(btn);
        container.Children.Add(row);
    }

    private Button StyledButton(string label, string styleKey, Func<Task> action)
    {
        var btn = new Button { Content = LocalizationService.Translate(label), Margin = new Thickness(0, 0, 8, 6) };
        btn.SetResourceReference(StyleProperty, styleKey);
        btn.Click += async (_, _) =>
        {
            if (!_busy) await AppDiagnosticsLog.RunSafelyAsync(action, "Emulation", message => _status.Text = message, _cts.Token);
        };
        return btn;
    }

    private async Task ReloadExclusionsForSelectedFolderAsync()
    {
        if (_folderList.SelectedItem is not FolderListItem { Folder: var folder })
        {
            _exclusionsList.ItemsSource = Array.Empty<ExclusionListItem>();
            _exclusionsHint.Text = LocalizationService.Translate("Selecciona una carpeta arriba para gestionar patrones excluidos del escaneo.");
            return;
        }
        var items = await _store.GetRomFolderExclusionsAsync(folder.Id, _cts.Token);
        _exclusionsList.ItemsSource = items.Select(e => new ExclusionListItem(
            e, $"{e.Pattern}  [{(e.IsRegex ? "Regex" : "Glob")}]  ·  {(e.IsEnabled ? "Activa" : "Desactivada")}")).ToArray();
        _exclusionsHint.Text = LocalizationService.Format("Exclusiones activas para «{0}»: {1}", folder.FolderPath, items.Count);
    }

    private async Task AddExclusionAsync()
    {
        if (_folderList.SelectedItem is not FolderListItem { Folder: var folder })
        {
            _status.Text = LocalizationService.Translate("Selecciona primero una carpeta configurada.");
            return;
        }
        var pattern = _exclusionPatternInput.Text.Trim();
        if (string.IsNullOrWhiteSpace(pattern))
        {
            _status.Text = LocalizationService.Translate("Introduce un patrón de exclusión.");
            return;
        }
        await _store.SaveRomFolderExclusionAsync(new RomFolderExclusion(0, folder.Id, pattern, _exclusionIsRegex.IsChecked == true, true), _cts.Token);
        _exclusionPatternInput.Clear();
        await ReloadExclusionsForSelectedFolderAsync();
        _status.Text = LocalizationService.Format("Exclusión «{0}» guardada.", pattern);
    }

    private async Task AddPresetExclusionAsync(string pattern)
    {
        if (_folderList.SelectedItem is not FolderListItem { Folder: var folder })
        {
            _status.Text = LocalizationService.Translate("Selecciona primero una carpeta configurada.");
            return;
        }
        await _store.SaveRomFolderExclusionAsync(new RomFolderExclusion(0, folder.Id, pattern, false, true), _cts.Token);
        await ReloadExclusionsForSelectedFolderAsync();
        _status.Text = LocalizationService.Format("Exclusión rápida «{0}» añadida.", pattern);
    }

    private async Task DeleteSelectedExclusionAsync()
    {
        if (_exclusionsList.SelectedItem is not ExclusionListItem { Exclusion: var exclusion })
        {
            _status.Text = LocalizationService.Translate("Selecciona una exclusión para eliminar.");
            return;
        }
        await _store.DeleteRomFolderExclusionAsync(exclusion.Id, _cts.Token);
        await ReloadExclusionsForSelectedFolderAsync();
        _status.Text = LocalizationService.Format("Exclusión «{0}» eliminada.", exclusion.Pattern);
    }

    private sealed record ExclusionListItem(RomFolderExclusion Exclusion, string Label);
    private sealed record SystemChoice(string Key, string Label);
    private sealed record FolderListItem(RomScanFolder Folder, string Label);
    private sealed record EmulatorListItem(EmulatorProfile Profile)
    {
        public string ShortLabel => Profile.Name;
        public string Label => $"{Profile.Name}  —  {Profile.ExecutablePath}  ({Profile.ArgumentsTemplate})";
    }
    private sealed record PreviewRow(RomScanCandidate Candidate)
    {
        public string Label
        {
            get
            {
                var raBadge = Candidate.RaMatchState switch
                {
                    RomRaMatchStates.AutoMatched => $"RA ✓ ({LocalizationService.Format("{0} logros", Candidate.RaAchievementCount)})",
                    RomRaMatchStates.NoSet => LocalizationService.Translate("RA (sin set)"),
                    RomRaMatchStates.Ambiguous => LocalizationService.Translate("RA (ambiguo · enlace manual)"),
                    _ when Candidate.RomHashState == RomHashStates.UnsupportedFormat => LocalizationService.Translate("Formato sin hash (enlace manual)"),
                    _ => LocalizationService.Translate("Sin coincidencia RA")
                };
                var libraryStatus = LocalizationService.Translate(Candidate.IsRetired ? "Retirado" : Candidate.IsAlreadyInLibrary ? "En biblioteca" : "Nuevo");
                return $"{Candidate.DisplayTitle}  [{raBadge} · {libraryStatus}]  —  {Candidate.OriginalFileName}";
            }
        }
    }
}

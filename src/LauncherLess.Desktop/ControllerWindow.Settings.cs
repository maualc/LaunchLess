using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using LauncherLess.Desktop.Presentation;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Services.Media;
using Forms = System.Windows.Forms;

namespace LauncherLess.Desktop;

public sealed partial class ControllerWindow
{
    private static readonly IReadOnlyDictionary<string, string> SettingsCategoryNames = new Dictionary<string, string>
    {
        ["accessibility"] = "Accesibilidad",
        ["display"] = "Pantalla y apariencia",
        ["personalization"] = "Personalización de Console",
        ["home"] = "HomeTilesSettingsTitle",
        ["controller"] = "Mando y navegación",
        ["library"] = "Biblioteca",
        ["notifications"] = "NotificationsSettingsTitle",
        ["media"] = "MediaCategoryConsoleTitle",
        ["audio"] = "AudioMusicSettingsTitle",
        ["general"] = "General"
    };

    private void Settings()
    {
        var page = new StackPanel { Width = Math.Max(240, Math.Min(1280, Width - 104)), HorizontalAlignment = HorizontalAlignment.Center };
        if (string.IsNullOrEmpty(_settingsCategory))
        {
            page.Children.Add(SettingsTitle("Ajustes"));
            BuildSettingsRoot(page);
        }
        else
        {
            var categoryName = LocalizationService.Translate(SettingsCategoryNames[_settingsCategory]);
            page.Children.Add(SettingsTitle(categoryName, LocalizationService.Translate("Ajustes") + " / " + categoryName));
            BuildSettingsCategory(page, _settingsCategory);
        }

        _body.Children.Add(new Border
        {
            MaxWidth = 1320,
            HorizontalAlignment = HorizontalAlignment.Center,
            Padding = new Thickness(12, 0, 12, 24),
            Child = page
        });
        RestoreSettingsPagePosition();
    }

    private void BuildSettingsRoot(Panel page)
    {
        AddCategory(page, "accessibility", "Accesibilidad", "Accesibilidad", "Texto, contraste, foco y movimiento.");
        AddCategory(page, "display", "Pantalla", "Pantalla", "Elige en qué monitor se muestra Console.");
        AddCategory(page, "personalization", "Personalización de Console", "Palette", "Paleta, fondo, encuadre y orden de navegación.");
        AddCategory(page, "home", "HomeTilesSettingsTitle", "Panels", "HomeTilesSettingsDescription");
        AddCategory(page, "controller", "Mando y navegación", "Mando", "Mando activo, símbolos y respuesta de navegación.");
        AddCategory(page, "library", "Biblioteca", "Biblioteca", "Filtros y compatibilidad con mando.");
        AddCategory(page, "media", "MediaCategoryConsoleTitle", "Film", "MediaCategoryConsoleDescription");
        AddCategory(page, "audio", "AudioMusicSettingsTitle", "Music", "AudioMusicSettingsDescription");
        AddCategory(page, "notifications", "NotificationsSettingsTitle", "Bell", "NotificationsSettingsDescription");
        AddCategory(page, "general", "General", "Ajustes", "Idioma e inicio del modo consola.");
    }

    private void BuildSettingsCategory(Panel page, string category)
    {
        switch (category)
        {
            case "accessibility": BuildAccessibilitySettings(page); break;
            case "display": BuildDisplaySettings(page); break;
            case "personalization": BuildPersonalizationSettings(page); break;
            case "home": BuildHomeTileSettings(page); break;
            case "controller": BuildControllerSettings(page); break;
            case "library": BuildLibrarySettings(page); break;
            case "media": BuildMediaSettings(page); break;
            case "audio": BuildAudioSettings(page); break;
            case "notifications": BuildNotificationSettings(page); break;
            case "general": BuildGeneralSettings(page); break;
        }
    }

    private void BuildMediaSettings(Panel page)
    {
        var categories = new[]
        {
            (MediaContentCategory.Images, "MediaImagesTitle", "Capturas"),
            (MediaContentCategory.Trailers, "MediaTrailersTitle", "Film"),
            (MediaContentCategory.Music, "MediaMusicTitle", "Music")
        };
        foreach (var (category, title, icon) in categories)
        {
            var current = _mediaPolicySettings.Get(category);
            var categoryTitle = LocalizationService.Translate(title);
            AddSettingsChoice(page, "media-mode-" + category, categoryTitle,
                "ConsoleMediaNetworkQueriesDescription", LocalizationService.Translate(MediaModeResourceKey(current.NetworkMode)),
                icon, [
                    ("off", "MediaModeOff"), ("manual", "MediaModeManual"), ("selection", "MediaModeOnSelection")
                ], async value =>
                {
                    var mode = value switch
                    {
                        "manual" => MediaNetworkMode.Manual,
                        "selection" => MediaNetworkMode.OnSelection,
                        _ => MediaNetworkMode.Off
                    };
                    if (mode == current.NetworkMode) return true;
                    var updated = current with { NetworkMode = mode };
                    if (mode == MediaNetworkMode.OnSelection && !await ConfirmConsoleMediaNetworkChangeAsync(category, updated)) return false;
                    return await SaveMediaCategoryAsync(category, updated);
                }, selectedId: MediaModeId(current.NetworkMode));

            AddSettingsToggle(page, "media-streaming-" + category, "ConsoleMediaStreaming",
                "ConsoleMediaStreamingDescription", current.AllowStreaming, "", settings => settings,
                async enabled =>
                {
                    if (enabled && category is MediaContentCategory.Trailers or MediaContentCategory.Music
                        && !await ConfirmConsoleMediaNetworkChangeAsync(category, current)) return false;
                    return await SaveMediaCategoryAsync(category, current with { AllowStreaming = enabled });
                }, "Streaming");
            AddSettingsToggle(page, "media-persistent-" + category, "ConsoleMediaPersistent",
                "ConsoleMediaPersistentDescription", current.AllowPersistentDownloads, "", settings => settings,
                async enabled =>
                {
                    if (enabled && category is MediaContentCategory.Trailers or MediaContentCategory.Music
                        && !await ConfirmConsoleMediaNetworkChangeAsync(category, current)) return false;
                    return await SaveMediaCategoryAsync(category, current with { AllowPersistentDownloads = enabled });
                }, "Descargas");
        }

        AddSettingsToggle(page, "media-pause-heavy", "MediaPauseHeavyDuringGame",
            "MediaPauseHeavyDuringGameDescription", _mediaPolicySettings.PauseHeavyWorkWhileGameRuns,
            "", settings => settings, async enabled =>
            {
                try
                {
                    _mediaPolicySettings = await _vm.MediaPolicy.SetPauseHeavyWorkAsync(enabled, _vm.MediaJobs);
                    return true;
                }
                catch (Exception error) { Fail(error); return false; }
            }, "Pause");

        var usage = _mediaStorageUsage;
        var storageDescription = usage is null
            ? LocalizationService.TranslateKey("MediaStorageUnavailable")
            : LocalizationService.FormatKey("MediaStorageUsageSummary", usage.ActiveRoot,
                FormatMediaBytes(usage.ActiveRootUsedBytes), FormatMediaBytes(usage.ActiveRootLimitBytes),
                FormatMediaBytes(usage.ActiveRootAvailableBytes), FormatMediaBytes(usage.AllKnownRootsUsedBytes));
        AddSettingsRow(page, "media-storage-usage", "ConsoleMediaStorage", storageDescription, "Drive", null, null,
            () => { _ = Safe(RefreshMediaStorageUsageAsync); }, focusable: true);
        AddSettingsRow(page, "media-storage-folder", "MediaFolderTitle", "ConsoleMediaOpenDesktop", "Folder", null, null,
            () => _desktop(2));

        foreach (var (kind, title) in new[]
        {
            (GameMediaKind.PromotionalScreenshot, "MediaCleanImages"),
            (GameMediaKind.Trailer, "MediaCleanTrailers"),
            (GameMediaKind.Music, "MediaCleanMusic")
        })
            AddSettingsRow(page, "media-clean-" + kind, "ConsoleMediaCleanup", title, "Limpiar", null, null,
                () => _ = Safe(() => ConfirmAndClearMediaAsync(kind)));

        var jobs = _vm.MediaJobs.GetJobs();
        AddSettingsRow(page, "media-jobs-heading", "ConsoleMediaJobs",
            jobs.Count == 0 ? "MediaJobsEmpty" : "MediaJobsConsoleDescription", "Checklist", null, null, () => { }, focusable: false);
        foreach (var job in jobs)
        {
            var transfer = job.TotalBytes is > 0
                ? $"{FormatMediaBytes(job.BytesCompleted)} / {FormatMediaBytes(job.TotalBytes.Value)}"
                : FormatMediaBytes(job.BytesCompleted);
            var details = string.Join(Environment.NewLine, new[] { job.StatusLabel, transfer, job.DisplayStage, job.DisplayErrorMessage }
                .Where(value => !string.IsNullOrWhiteSpace(value)));
            var actionTitle = job.CanCancel ? "MediaJobCancel" : job.CanRetry ? "MediaJobRetry" : job.Title;
            AddSettingsRow(page, "media-job-" + job.Id, job.Title, details, "Transfer", actionTitle, null,
                () => _ = Safe(async () =>
                {
                    if (job.CanCancel) await _vm.MediaJobs.CancelAsync(job.Id);
                    else if (job.CanRetry) await _vm.MediaJobs.RetryAsync(job.Id);
                }), enabled: job.CanCancel || job.CanRetry, focusable: job.CanCancel || job.CanRetry);
        }
    }

    private void BuildAudioSettings(Panel page)
    {
        AddSettingsToggle(page, "audio-pause-on-focus-loss", "AudioPauseOnFocusTitle", "AudioPauseOnFocusDescription",
            _vm.Audio.ConsolePauseOnFocusLoss, "", settings => settings, async enabled =>
            {
                _vm.Audio.ConsolePauseOnFocusLoss = enabled;
                return true;
            }, "Pause");
        AddAudioVolumeSlider(page, "audio-music-volume", "AudioVolume", "Sound", nameof(AudioPlaybackCoordinator.MusicVolume));
        AddSettingsToggle(page, "audio-muted", "AudioMuted", "AudioMuted",
            _vm.Audio.IsMuted, "", settings => settings, async muted =>
            {
                _vm.Audio.IsMuted = muted;
                return true;
            }, "Muted");
        AddSettingsToggle(page, "audio-ambient-enabled", "AudioAmbientEnabled", "AudioAmbientDescription",
            _vm.Audio.AmbientMusicEnabled, "", settings => settings, async enabled =>
            {
                _vm.Audio.AmbientMusicEnabled = enabled;
                return true;
            }, "Headphones");
        AddSettingsChoice(page, "audio-ambient-track", "AudioAmbientTrack", "AudioAmbientTrack",
            _vm.Audio.SelectedAmbientOption.Title, "Music",
            _vm.Audio.AmbientMusicOptions.Select(option => (option.Id, option.Title)).ToArray(), value =>
            {
                _vm.Audio.SelectedAmbientOption = AmbientMusicCatalog.Resolve(value);
                return Task.FromResult(true);
            }, selectedId: _vm.Audio.SelectedAmbientOption.Id);
        AddSettingsToggle(page, "audio-ui-enabled", "AudioUiSoundsEnabled", "AudioUiSoundsDescription",
            _vm.Audio.UiSoundsEnabled, "", settings => settings, async enabled =>
            {
                _vm.Audio.UiSoundsEnabled = enabled;
                return true;
            }, "Bell");
        AddAudioVolumeSlider(page, "audio-ui-volume", "AudioUiSoundVolume", "Equalizer", nameof(AudioPlaybackCoordinator.UiSoundVolume));
        AddSettingsRow(page, "audio-add-files", "AudioAddMusicFiles", "AudioMusicSettingsDescription", "FolderPlus", null, null,
            OpenConsoleMusicFiles);
        var trackOptions = _vm.Audio.MusicTracks.Select(track => (track.Path, track.AvailabilityLabel)).ToArray();
        if (trackOptions.Length > 0)
        {
            var selectedTrack = _vm.Audio.SelectedTrack ?? _vm.Audio.MusicTracks[0];
            AddSettingsChoice(page, "audio-select-track", "AudioSelectMusicTrack", "AudioSelectMusicTrack",
                selectedTrack.AvailabilityLabel, "Playlist", trackOptions, value =>
                {
                    var track = _vm.Audio.MusicTracks.FirstOrDefault(item => string.Equals(item.Path, value, StringComparison.OrdinalIgnoreCase));
                    if (track is null) return Task.FromResult(false);
                    _vm.Audio.SelectedTrack = track;
                    _vm.Audio.PlayByUser();
                    return Task.FromResult(true);
                }, selectedId: selectedTrack.Path);
            AddSettingsRow(page, "audio-remove-track", "AudioRemoveMusicTrack", "AudioRemoveMusicTrack", "Limpiar", null, null,
                () => _ = Safe(async () => await _vm.Audio.RemoveMusicTrackAsync(_vm.Audio.SelectedTrack)));
        }
        else
        {
            AddSettingsRow(page, "audio-no-tracks", "AudioNoTracks", "AudioMusicSettingsDescription", "Informacion", null, null, () => { }, focusable: false);
        }
    }

    private void AddAudioVolumeSlider(Panel page, string id, string title, string iconName, string property)
    {
        var slider = new Slider
        {
            Tag = id, Width = 220, Minimum = 0, Maximum = 100, SmallChange = 2, LargeChange = 10,
            IsMoveToPointEnabled = true
        };
        slider.SetResourceReference(StyleProperty, "AudioVolumeSlider");
        slider.SetBinding(Slider.ValueProperty, new Binding(property)
        {
            Source = _vm.Audio, Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged
        });
        AutomationProperties.SetName(slider, LocalizationService.TranslateKey(title));
        slider.GotKeyboardFocus += (_, _) => { _settingsFocusId = id; MoveConsoleFocus(slider); };

        var percentage = new TextBlock { FontSize = 21, MinWidth = 62, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        percentage.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        percentage.SetBinding(TextBlock.TextProperty, new Binding(nameof(Slider.Value)) { Source = slider, StringFormat = "{0:0}%" });
        var control = new StackPanel { Orientation = Orientation.Horizontal };
        control.Children.Add(slider);
        control.Children.Add(percentage);

        var icon = ControllerIcons.Create(iconName, 27);
        icon.SetResourceReference(Shape.StrokeProperty, "TextBrush");
        var row = ConsoleComponents.CreateRowContent(icon, Text(title, 26), control);
        row.MinHeight = 72;
        row.Margin = new Thickness(16, 0, 16, 0);
        page.Children.Add(row);
        var divider = new Border { Height = 1, Margin = new Thickness(48, 0, 0, 0) };
        divider.SetResourceReference(Border.BackgroundProperty, "LineBrush");
        page.Children.Add(divider);
    }

    private void OpenConsoleMusicFiles()
    {
        var picker = new Microsoft.Win32.OpenFileDialog
        {
            Title = LocalizationService.TranslateKey("AudioAddMusicFiles"),
            Filter = LocalizationService.TranslateKey("AudioMusicFileFilter"),
            Multiselect = true,
            CheckFileExists = true
        };
        if (picker.ShowDialog(this) != true) return;
        _ = Safe(async () => await _vm.Audio.AddMusicFilesAsync(picker.FileNames));
    }

    private async Task<bool> SaveMediaCategoryAsync(MediaContentCategory category, MediaContentPolicy updated)
    {
        try
        {
            _mediaPolicySettings = await _vm.MediaPolicy.SetCategoryAsync(category, updated, _vm.MediaJobs);
            return true;
        }
        catch (Exception error) { Fail(error); return false; }
    }

    private async Task<bool> ConfirmConsoleMediaNetworkChangeAsync(MediaContentCategory category, MediaContentPolicy policy)
    {
        var root = await MediaStorageSettings.GetRootAsync(_store);
        var usage = _mediaStorageUsage;
        if (usage is null)
            try { usage = await new MediaStorageInventoryService(_store).GetUsageAsync(); }
            catch { }
        var name = LocalizationService.Translate(category switch
        {
            MediaContentCategory.Images => "MediaImagesTitle",
            MediaContentCategory.Trailers => "MediaTrailersTitle",
            _ => "MediaMusicTitle"
        });
        var scopeKey = policy.NetworkMode switch
        {
            MediaNetworkMode.OnSelection => "MediaScopeOnSelection",
            MediaNetworkMode.Manual => "MediaScopeManual",
            _ => "MediaScopeOff"
        };
        var message = LocalizationService.FormatKey("MediaEnableConfirm", name,
            LocalizationService.TranslateKey("MediaSourceDescription"), LocalizationService.TranslateKey(scopeKey), root,
            LocalizationService.TranslateKey("MediaPerAssetLimit"), usage is null
                ? LocalizationService.TranslateKey("MediaStorageUnavailable") : FormatMediaBytes(usage.ActiveRootAvailableBytes));
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var panel = new StackPanel { MaxWidth = 920 };
        panel.Children.Add(Text("MediaEnableTitle", 34));
        panel.Children.Add(RawText(message, 21));
        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        actions.Children.Add(Button("ConsoleMediaConfirmCancel", () => CompleteMediaConfirmation(false, completion)));
        actions.Children.Add(Button("ConsoleMediaConfirmContinue", () => CompleteMediaConfirmation(true, completion)));
        panel.Children.Add(actions);
        ShowModal(panel);
        _mediaConfirmationCompletion = completion;
        return await completion.Task;
    }

    private void CompleteMediaConfirmation(bool accepted, TaskCompletionSource<bool> completion)
    {
        if (ReferenceEquals(_mediaConfirmationCompletion, completion)) _mediaConfirmationCompletion = null;
        Dismiss();
        completion.TrySetResult(accepted);
    }

    private void MediaPolicy_Changed(MediaSettingsSnapshot settings) => Dispatcher.BeginInvoke(new Action(() =>
    {
        if (_closed) return;
        _mediaPolicySettings = settings;
        if (_screen == "Ajustes" && _settingsCategory == "media" && _modal is null) Render();
    }));

    private void MediaJobs_Changed() => Dispatcher.BeginInvoke(new Action(() =>
    {
        if (!_closed && _screen == "Ajustes" && _settingsCategory == "media" && _modal is null) Render();
    }));

    private async Task RefreshMediaStorageUsageAsync()
    {
        try { _mediaStorageUsage = await new MediaStorageInventoryService(_store).GetUsageAsync(); }
        catch { _mediaStorageUsage = null; }
        if (!_closed && _screen == "Ajustes" && _settingsCategory == "media" && _modal is null) Render();
    }

    private async Task ConfirmAndClearMediaAsync(GameMediaKind kind)
    {
        var service = new MediaStorageInventoryService(_store);
        var preview = await service.PreviewCleanupAsync(kind);
        if (preview.AssetCount == 0) { _notice.Text = LocalizationService.TranslateKey("MediaCleanupNothing"); return; }
        var mediaName = LocalizationService.Translate(kind switch
        {
            GameMediaKind.PromotionalScreenshot => "MediaImagesTitle",
            GameMediaKind.Trailer => "MediaTrailersTitle",
            _ => "MediaMusicTitle"
        });
        var message = LocalizationService.FormatKey("MediaCleanupConfirm", mediaName, preview.AssetCount,
            FormatMediaBytes(preview.BytesToFree), preview.ProtectedAssetsKept);
        var panel = new StackPanel { MaxWidth = 920 };
        panel.Children.Add(Text("MediaCleanupTitle", 34));
        panel.Children.Add(RawText(message, 21));
        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        actions.Children.Add(Button("ConsoleMediaConfirmCancel", Dismiss));
        actions.Children.Add(AsyncButton("ConsoleMediaCleanup", async () =>
        {
            Dismiss();
            var result = await service.ClearCachedContentAsync(kind);
            _notice.Text = LocalizationService.FormatKey("MediaCleanupResult", result.AssetsCleared,
                FormatMediaBytes(result.BytesFreed), result.FilesRetainedAfterError);
            _mediaStorageUsage = await new MediaStorageInventoryService(_store).GetUsageAsync();
            Render();
        }));
        panel.Children.Add(actions);
        ShowModal(panel);
    }

    private static string MediaModeId(MediaNetworkMode mode) => mode switch
    {
        MediaNetworkMode.Manual => "manual",
        MediaNetworkMode.OnSelection => "selection",
        _ => "off"
    };

    private static string MediaModeResourceKey(MediaNetworkMode mode) => mode switch
    {
        MediaNetworkMode.Manual => "MediaModeManual",
        MediaNetworkMode.OnSelection => "MediaModeOnSelection",
        _ => "MediaModeOff"
    };

    private static string FormatMediaBytes(long bytes)
    {
        string[] units = ["B", "KiB", "MiB", "GiB", "TiB"];
        double value = Math.Max(0, bytes);
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return $"{value:0.##} {units[unit]}";
    }

    private FrameworkElement SettingsTitle(string title, string? breadcrumb = null)
    {
        var block = new StackPanel { Margin = new Thickness(0, 8, 0, 18) };
        if (!string.IsNullOrWhiteSpace(breadcrumb))
        {
            var path = Text(breadcrumb, 18);
            path.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            path.Margin = new Thickness(0, 0, 0, 7);
            block.Children.Add(path);
        }
        block.Children.Add(Text(title, 40));
        // Settings keeps its search next to the title, in line with the rows,
        // instead of in the top bar (hidden on this screen).
        var search = IconButton("Buscar", OpenSettingsSearch);
        search.Tag = "settings-search";
        var searchLabel = LocalizationService.TranslateKey("ConsoleSearchSettingsTitle");
        AutomationProperties.SetName(search, searchLabel);
        ToolTipService.SetIsEnabled(search, true);
        ToolTipService.SetToolTip(search, searchLabel);
        search.Margin = new Thickness(16, 0, 0, 0);
        search.HorizontalAlignment = HorizontalAlignment.Right;
        search.VerticalAlignment = VerticalAlignment.Bottom;
        var header = new Grid { Margin = block.Margin };
        block.Margin = new Thickness(0);
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(search, 1);
        header.Children.Add(block); header.Children.Add(search);
        return header;
    }

    private void AddCategory(Panel page, string id, string title, string icon, string description)
    {
        AddSettingsRow(page, "category-" + id, title, description, icon, null, null,
            () => OpenSettingsCategory(id), isCategory: true);
    }

    private void BuildAccessibilitySettings(Panel page)
    {
        AddSettingsChoice(page, "text-scale", "Tamaño del texto", "Ajusta el tamaño del texto de los menús y sus descripciones.",
            TextScaleLabel(_accessibilitySettings.TextScale), "TextSize", [
            ("75", "75 %"), ("100", "100 %"), ("125", "125 %"), ("150", "150 %")], async value =>
            {
                var scale = ConsoleAccessibilitySettings.ParseTextScale(value);
                return await SaveControllerPreferenceAsync(ConsoleAccessibilitySettings.TextScaleKey, value,
                    settings => settings with { TextScale = scale });
            }, selectedId: _accessibilitySettings.TextScale.ToString(System.Globalization.CultureInfo.InvariantCulture));
        AddSettingsToggle(page, "bold-text", "Texto en negrita", "Usa trazos más gruesos en las etiquetas y los valores.",
            _accessibilitySettings.BoldText, ConsoleAccessibilitySettings.BoldTextKey, settings => settings with { BoldText = !settings.BoldText }, icon: "Bold");
        AddSettingsToggle(page, "high-contrast", "Contraste alto", "Usa superficies opacas y resalta claramente texto, selección y foco.",
            _accessibilitySettings.HighContrast, ConsoleAccessibilitySettings.HighContrastKey, settings => settings with { HighContrast = !settings.HighContrast }, icon: "Contrast");
        if (_accessibilitySettings.FocusStyle == ConsoleFocusStyle.Frame)
            AddSettingsToggle(page, "strong-focus", "Foco reforzado", "Aumenta el grosor del marco que señala el control activo.",
                _accessibilitySettings.StrongFocus, ConsoleAccessibilitySettings.StrongFocusKey, settings => settings with { StrongFocus = !settings.StrongFocus }, icon: "Focus");
        AddSettingsToggle(page, "cover-zoom", "Ampliar carátulas al enfocarlas", "Destaca la carátula seleccionada en Inicio.",
            _accessibilitySettings.FocusCoverZoom, ConsoleAccessibilitySettings.FocusCoverZoomKey,
            settings => settings with { FocusCoverZoom = !settings.FocusCoverZoom }, icon: "ZoomIn");
    }

    private void BuildDisplaySettings(Panel page)
    {
        var currentScreen = Forms.Screen.FromHandle(new System.Windows.Interop.WindowInteropHelper(this).Handle);
        var screens = Forms.Screen.AllScreens
            .OrderByDescending(screen => screen.Primary)
            .ThenBy(screen => screen.Bounds.Left)
            .ThenBy(screen => screen.Bounds.Top)
            .ToArray();
        var monitorNames = GetMonitorFriendlyNames();
        var monitorOptions = screens.Select((screen, index) =>
        {
            var screenLabel = $"{LocalizationService.Translate("Pantalla")} {index + 1}";
            monitorNames.TryGetValue(screen.DeviceName, out var monitorName);
            var resolution = $"{screen.Bounds.Width} × {screen.Bounds.Height}";
            var label = string.IsNullOrWhiteSpace(monitorName)
                ? $"{screenLabel} ({resolution})"
                : $"{screenLabel}: {monitorName}";
            return (screen.DeviceName, label);
        }).ToArray();
        var currentLabel = monitorOptions.FirstOrDefault(option => option.DeviceName == currentScreen.DeviceName).label;
        AddSettingsChoice(page, "monitor", "Pantalla", "Elige en qué monitor se muestra el modo consola.", currentLabel, "Pantalla",
            monitorOptions, async value =>
            {
                var target = Forms.Screen.AllScreens.FirstOrDefault(screen => screen.DeviceName == value);
                if (target is null) { Fail(new InvalidOperationException("La pantalla seleccionada ya no está disponible.")); return false; }
                if (await SaveControllerPreferenceAsync("controller.monitor", value, settings => settings)) SetMonitor(target);
                else return false;
                return true;
            }, selectedId: currentScreen.DeviceName);
    }

    private void BuildPersonalizationSettings(Panel page)
    {
        var current = EnsureControllerAppearanceDraft().Current;
        AddSettingsRow(page, "personalization-save", "Guardar personalización",
            "Guarda en este perfil todos los cambios de apariencia que estás previsualizando.", "Save", null, null,
            () => _ = Safe(SaveControllerAppearanceDraftAsync));
        AddSettingsRow(page, "personalization-cancel", "Cancelar vista previa",
            "Restaura todos los valores que tenía este perfil al abrir la personalización.", "Volver", null, null,
            () =>
            {
                DiscardControllerAppearanceDraft();
                StoreSettingsPagePosition();
                Render();
                FocusSettingsElement("personalization-save");
            });
        AddSettingsRow(page, "personalization-image", "Fondo local",
            "Usa una imagen de este equipo. LauncherLess lee el archivo sin modificarlo.",
            "Folder", string.IsNullOrWhiteSpace(current.LocalBackgroundPath)
                ? "Sin imagen"
                : System.IO.Path.GetFileName(current.LocalBackgroundPath), null,
            () => _ = Safe(ChooseLocalConsoleBackgroundAsync));

        // one choice for every screen: the selected game's art, or the background chosen for the profile (the two below go screen by
        // screen). The game's art is the base: it shows as chosen while any screen uses it.
        var gameArt = current.BackgroundMode == "game" || current.HomeBackgroundMode == "game";
        AddSettingsChoice(page, "game-background", "Fondo al seleccionar un juego",
            "Muestra la imagen del juego seleccionado o el fondo que has elegido, en Inicio y en el resto de Console.",
            LocalizationService.Translate(gameArt ? "Imagen del juego" : "Fondo seleccionado"),
            "Capturas", [("game", "Imagen del juego"), ("selected", "Fondo seleccionado")],
            value => Task.FromResult(StageControllerAppearance(draft =>
            {
                var mode = value == "game" ? "game"
                    : draft.HomeBackgroundMode != "game" ? draft.HomeBackgroundMode
                    : draft.BackgroundMode != "game" ? draft.BackgroundMode : "ambient";
                return draft with { BackgroundMode = mode, HomeBackgroundMode = mode };
            })),
            selectedId: gameArt ? "game" : "selected");
        AddSettingsChoice(page, "background-mode", "Fondo de Console",
            "Elige una imagen del juego, un fondo animado, un color sólido o tu imagen local.",
            LocalizationService.Translate(BackgroundModeLabel(current.BackgroundMode)),
            "Pantalla", [
                ("game", "Imagen del juego"), ("ambient", "Fondo ambiental"),
                ("solid", "Color sólido"), ("local", "Imagen local")],
            value => Task.FromResult(StageControllerAppearance(draft => draft with { BackgroundMode = value })),
            selectedId: current.BackgroundMode);
        AddSettingsChoice(page, "home-background-mode", "Fondo de Inicio",
            "Elige qué fondo aparece en la pantalla de Inicio.",
            LocalizationService.Translate(BackgroundModeLabel(current.HomeBackgroundMode)),
            "Panels", [
                ("game", "Imagen del juego"), ("ambient", "Fondo ambiental"),
                ("solid", "Color sólido"), ("local", "Imagen local")],
            value => Task.FromResult(StageControllerAppearance(draft => draft with { HomeBackgroundMode = value })),
            selectedId: current.HomeBackgroundMode);
        AddSettingsChoice(page, "background-style", "Fondo ambiental",
            "Selecciona el diseño animado que se usa cuando no hay una imagen del juego o local.",
            LocalizationService.Translate(BackgroundStyleLabel(current.BackgroundStyle)),
            "Waves", [
                ("black-stars", "Negro estelar"), ("black-waves", "Ondas negras"),
                ("blue-waves", "Ondas azules"), ("pink-waves", "Ondas rosas"), ("red-waves", "Ondas rojas"),
                (ConsoleAmbientBackground.ThemeDefaultStyle, "Fondo del tema"),
                (ConsoleThemeBackdrop.Gradient, "Degradado del tema"), (ConsoleThemeBackdrop.Dots, "Puntos del tema"),
                (ConsoleThemeBackdrop.Grid, "Retícula del tema"), (ConsoleThemeBackdrop.Lines, "Diagonales del tema"),
                (ConsoleThemeBackdrop.Glow, "Resplandor del tema"),
                .. ConsoleWallpapers.All.Select(id => (ConsoleWallpapers.Style(id), ConsoleWallpapers.Name(ConsoleWallpapers.Style(id))))],
            value => Task.FromResult(StageControllerAppearance(draft => draft with { BackgroundStyle = value })),
            selectedId: current.BackgroundStyle);
        AddSettingsChoice(page, "background-intensity", "Intensidad del fondo",
            "Ajusta cuánto destaca el fondo ambiental detrás de la interfaz.",
            LocalizationService.Translate(current.BackgroundIntensity switch { "subtle" => "Discreta", "intense" => "Intensa", _ => "Normal" }),
            "Brightness", [("subtle", "Discreta"), ("normal", "Normal"), ("intense", "Intensa")],
            value => Task.FromResult(StageControllerAppearance(draft => draft with { BackgroundIntensity = value })),
            selectedId: current.BackgroundIntensity);
        AddSettingsChoice(page, "background-particles", "Partículas del fondo",
            "Reduce o elimina las partículas decorativas.",
            LocalizationService.Translate(current.BackgroundParticles switch { "none" => "Ninguna", "reduced" => "Reducidas", _ => "Normales" }),
            "Sparkles", [("none", "Ninguna"), ("reduced", "Reducidas"), ("normal", "Normales")],
            value => Task.FromResult(StageControllerAppearance(draft => draft with { BackgroundParticles = value })),
            selectedId: current.BackgroundParticles);
        AddSettingsChoice(page, "background-shading", "Sombreado del fondo",
            "Oscurece la imagen para que los títulos, las indicaciones y las acciones sigan siendo legibles.",
            LocalizationService.Translate(current.BackgroundShading switch { "none" => "Ninguno", "soft" => "Suave", "strong" => "Intenso", _ => "Normal" }),
            "Contrast", [("none", "Ninguno"), ("soft", "Suave"), ("normal", "Normal"), ("strong", "Intenso")],
            value => Task.FromResult(StageControllerAppearance(draft => draft with { BackgroundShading = value })),
            selectedId: current.BackgroundShading);

        AddSettingsChoice(page, "background-zoom", "Encuadre · ampliación",
            "Amplía la imagen local manteniendo su proporción.",
            LocalizationService.Translate(current.LocalBackgroundZoom switch { "1.1" => "110 %", "1.25" => "125 %", "1.5" => "150 %", _ => "100 %" }),
            "ZoomIn", [("1", "100 %"), ("1.1", "110 %"), ("1.25", "125 %"), ("1.5", "150 %")],
            value => Task.FromResult(StageControllerAppearance(draft => draft with { LocalBackgroundZoom = value })),
            selectedId: current.LocalBackgroundZoom);
        var framing = new WrapPanel { Margin = new Thickness(0, 0, 0, 18) };
        framing.Children.Add(Button("Encuadre · izquierda", () => NudgeLocalBackground(-.08, 0)));
        framing.Children.Add(Button("Encuadre · arriba", () => NudgeLocalBackground(0, -.08)));
        framing.Children.Add(Button("Encuadre · abajo", () => NudgeLocalBackground(0, .08)));
        framing.Children.Add(Button("Encuadre · derecha", () => NudgeLocalBackground(.08, 0)));
        page.Children.Add(framing);

        AddSettingsToggle(page, "link-colors", "Usar colores del escritorio",
            "Comparte con el escritorio la paleta de superficies y el color de énfasis.",
            current.LinkPalette, "controller.appearance.linked", settings => settings,
            value => Task.FromResult(StageControllerAppearance(draft => draft with
            {
                LinkPalette = value,
                Surface = value ? AppearancePaletteService.SurfacePalette : draft.Surface,
                Accent = value ? AppearancePaletteService.AccentPalette : draft.Accent
            })), icon: "Link");
        var activeTheme = AppearancePaletteService.ActiveTheme(current.Surface, current.Accent);
        var themeValues = new List<(string Id, string Label)> { ("default", "Predeterminado") };
        themeValues.AddRange(AppearanceThemeCatalog.All.Select(theme => (theme.Key, theme.Name)));
        var customTheme = activeTheme is null && !(current.Surface == "charcoal" && current.Accent == "neutral");
        if (customTheme) themeValues.Add(("custom", "Personalizado"));
        AddSettingsChoice(page, "console-theme", "Tema de color",
            "Aplica a la vez una paleta completa de superficies y su color de énfasis. Después puedes ajustar cada parte por separado.",
            activeTheme?.Name ?? LocalizationService.Translate(customTheme ? "Personalizado" : "Predeterminado"),
            "Palette", themeValues,
            value => Task.FromResult(value == "custom" || StageControllerAppearance(draft => draft with
            {
                LinkPalette = false,
                Surface = value == "default" ? "charcoal" : AppearancePaletteService.NormalizeSurface(value),
                Accent = value == "default" ? "neutral" : AppearancePaletteService.NormalizeAccent(value)
            })),
            selectedId: activeTheme?.Key ?? (customTheme ? "custom" : "default"));
        AddSettingsChoice(page, "console-surface", "Superficies de Console",
            "Elige la paleta usada en menús, tarjetas y paneles.",
            LocalizationService.Translate(SurfacePaletteLabel(current.Surface)),
            "Layers", [
                ("charcoal", "Carbón"), ("oled", "Negro"), ("soft", "Gris oscuro"),
                ("midnight", "Azul noche"), ("warm", "Carbón cálido"), .. AppearanceThemeCatalog.All.Select(theme => (theme.Key, theme.Name))],
            value => Task.FromResult(StageControllerAppearance(draft => draft with { LinkPalette = false, Surface = AppearancePaletteService.NormalizeSurface(value) })),
            selectedId: current.Surface);
        AddSettingsChoice(page, "console-accent", "Color de énfasis",
            "Elige el color que señala la selección, el foco y las acciones.",
            LocalizationService.Translate(AccentPaletteLabel(current.Accent)),
            "Droplet", [
                ("neutral", "Gris"), ("blue", "Azul"), ("violet", "Violeta"),
                ("green", "Verde"), ("amber", "Ámbar"), ("red", "Rojo"), ("windows", "Color de Windows"),
                .. AppearanceThemeCatalog.All.Select(theme => (theme.Key, theme.Name))],
            value => Task.FromResult(StageControllerAppearance(draft => draft with { LinkPalette = false, Accent = AppearancePaletteService.NormalizeAccent(value) })),
            selectedId: current.Accent);
        AddSettingsChoice(page, "console-icon-color", "Color de los iconos",
            "Elige el color de los iconos de navegación y acciones.",
            LocalizationService.Translate(IconColorLabel(current.IconColor)),
            "Shapes", [
                ("white", "Blanco"), ("gray", "Gris"), ("accent", "Color de énfasis"),
                ("blue", "Azul"), ("violet", "Violeta"), ("green", "Verde"),
                ("amber", "Ámbar"), ("red", "Rojo"), ("windows", "Color de Windows")],
            value => Task.FromResult(StageControllerAppearance(draft => draft with { IconColor = NormalizeConsoleIconColor(value) })),
            selectedId: current.IconColor);
        AddSettingsChoice(page, "focus-style", "Estilo de foco",
            "Elige entre un marco visible y un fondo de color para el control seleccionado.",
            LocalizationService.Translate(current.FocusStyle == "background" ? "Fondo" : "Marco"),
            "Focus", [("frame", "Marco"), ("background", "Fondo")],
            value => Task.FromResult(StageControllerAppearance(draft => draft with { FocusStyle = value })),
            selectedId: current.FocusStyle);
        AddSettingsChoice(page, "focus-color", "Color del indicador de foco",
            "Elige el color del indicador de selección.",
            LocalizationService.Translate(current.FocusColor switch { "gray" => "Gris", "accent" => "Color de énfasis", _ => "Blanco" }),
            "ColorFocus", [("white", "Blanco"), ("gray", "Gris"), ("accent", "Color de énfasis")],
            value => Task.FromResult(StageControllerAppearance(draft => draft with { FocusColor = value })),
            selectedId: current.FocusColor);
        AddSettingsToggle(page, "focus-transition", "Transición del selector de foco",
            "Desliza el selector de foco entre elementos. Desactívalo para que aparezca directamente en el elemento seleccionado.",
            current.FocusTransition, ConsoleAccessibilitySettings.FocusTransitionKey,
            settings => settings with { FocusTransition = !settings.FocusTransition },
            value => Task.FromResult(StageControllerAppearance(draft => draft with { FocusTransition = value })),
            icon: "Focus");
        AddSettingsToggle(page, "animate-background", "Animar fondo",
            "Permite detener el movimiento decorativo sin cambiar las demás transiciones.",
            current.AnimateBackground, ConsoleAccessibilitySettings.AnimateBackgroundKey,
            settings => settings with { AnimateBackground = !settings.AnimateBackground },
            value => Task.FromResult(StageControllerAppearance(draft => draft with { AnimateBackground = value })),
            icon: "Motion");
        AddSettingsToggle(page, "reduced-motion", "Movimiento reducido",
            "Desactiva las transiciones y el movimiento del fondo. También respeta los ajustes de Windows.",
            current.ReducedMotion, "controller.reducedMotion", settings => settings,
            value => Task.FromResult(StageControllerAppearance(draft => draft with { ReducedMotion = value })),
            icon: "Pause");
        AddSettingsToggle(page, "entry-animation", "Animación al entrar en Console",
            "Muestra la animación del mando al entrar desde el escritorio.",
            current.EntryAnimation, ConsoleAccessibilitySettings.EntryAnimationKey,
            settings => settings with { EntryAnimation = !settings.EntryAnimation },
            value => Task.FromResult(StageControllerAppearance(draft => draft with { EntryAnimation = value })),
            icon: "Enter");
        AddSettingsRow(page, "navigation-order", "Orden de navegación",
            "Reorganiza las pantallas de Console para este perfil.", "Sort", null, null,
            OpenNavigationOrderEditor);
    }

    private static string BackgroundModeLabel(string value) => value switch
    {
        "ambient" => "Fondo ambiental", "solid" => "Color sólido",
        "local" => "Imagen local", _ => "Imagen del juego"
    };

    private static string BackgroundStyleLabel(string value) => value switch
    {
        _ when ConsoleWallpapers.IsWallpaperStyle(value) => ConsoleWallpapers.Name(value),
        "blue-waves" => "Ondas azules", "pink-waves" => "Ondas rosas",
        "red-waves" => "Ondas rojas", "black-stars" => "Negro estelar",
        ConsoleThemeBackdrop.Gradient => "Degradado del tema", ConsoleThemeBackdrop.Dots => "Puntos del tema",
        ConsoleThemeBackdrop.Grid => "Retícula del tema",
        ConsoleThemeBackdrop.Lines => "Diagonales del tema", ConsoleThemeBackdrop.Glow => "Resplandor del tema",
        ConsoleAmbientBackground.ThemeDefaultStyle => "Fondo del tema",
        _ => "Ondas negras"
    };

    private static string SurfacePaletteLabel(string value) => value switch
    {
        "oled" => "Negro", "soft" => "Gris oscuro", "midnight" => "Azul noche",
        "warm" => "Carbón cálido", _ => AppearanceThemeCatalog.Find(value)?.Name ?? "Carbón"
    };

    private static string AccentPaletteLabel(string value) => value switch
    {
        "blue" => "Azul", "violet" => "Violeta", "green" => "Verde",
        "amber" => "Ámbar", "red" => "Rojo", "windows" => "Color de Windows", _ => AppearanceThemeCatalog.Find(value)?.Name ?? "Gris"
    };

    private static string IconColorLabel(string value) => value switch
    {
        "accent" => "Color de énfasis", "gray" => "Gris", "blue" => "Azul",
        "violet" => "Violeta", "green" => "Verde", "amber" => "Ámbar",
        "red" => "Rojo", "windows" => "Color de Windows", _ => "Blanco"
    };

    private static string NormalizeConsoleBackgroundMode(string? value, bool allowLocal, string fallback = "game") => value switch
    {
        "ambient" => "ambient", "solid" => "solid", "game" => "game",
        "local" when allowLocal => "local", _ => fallback
    };

    private static string NormalizeBackgroundShading(string? value) => value is "none" or "soft" or "strong" ? value : "normal";

    private static string NormalizeBackgroundZoom(string? value) => value is "1.1" or "1.25" or "1.5" ? value : "1";

    private static string NormalizeBackgroundOffset(string? value)
    {
        if (!double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var offset)
            || double.IsNaN(offset) || double.IsInfinity(offset)) return "0";
        return Math.Clamp(offset, -.5, .5).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
    }

    private ControllerAppearanceDraft EnsureControllerAppearanceDraft()
    {
        if (_appearanceDraft is not null) return _appearanceDraft;
        _appearanceOriginalLocalImage = _localBackgroundImage;
        _appearanceDraft = new ControllerAppearanceDraft(CurrentControllerAppearance());
        return _appearanceDraft;
    }

    private ControllerAppearancePreferences CurrentControllerAppearance() =>
        new(
            _consolePaletteLinked, _consoleSurfacePalette, _consoleAccentPalette, _consoleIconColor,
            _ambientMode, _homeBackgroundMode, _ambientStyle, _ambientIntensity,
            _ambientVisual.ParticleDensity switch { 0 => "none", < .75 => "reduced", _ => "normal" },
            _backgroundShading, _localBackgroundPath, _localBackgroundZoom, _localBackgroundX, _localBackgroundY,
            _accessibilitySettings.AnimateBackground, _reducedMotion, _accessibilitySettings.EntryAnimation,
            ConsoleAccessibilitySettings.FocusStyleValue(_accessibilitySettings.FocusStyle),
            ConsoleAccessibilitySettings.FocusColorValue(_accessibilitySettings.FocusColor),
            _accessibilitySettings.FocusTransition,
            ControllerNavigationOrder.Serialize(_navigationOrder));

    private bool StageControllerAppearance(Func<ControllerAppearancePreferences, ControllerAppearancePreferences> update,
        ImageSource? localImage = null, bool replaceLocalImage = false)
    {
        var draft = EnsureControllerAppearanceDraft();
        draft.Update(update);
        ApplyControllerAppearancePreferences(draft.Current, localImage, replaceLocalImage);
        return true;
    }

    private void ApplyControllerAppearancePreferences(ControllerAppearancePreferences value,
        ImageSource? localImage = null, bool updateLocalImage = false)
    {
        _consolePaletteLinked = value.LinkPalette;
        _consoleSurfacePalette = AppearancePaletteService.NormalizeSurface(value.Surface);
        _consoleAccentPalette = AppearancePaletteService.NormalizeAccent(value.Accent);
        _consoleIconColor = NormalizeConsoleIconColor(value.IconColor);
        _ambientMode = NormalizeConsoleBackgroundMode(value.BackgroundMode, allowLocal: true);
        _homeBackgroundMode = NormalizeConsoleBackgroundMode(value.HomeBackgroundMode, allowLocal: true, fallback: _ambientMode);
        _ambientStyle = ConsoleAmbientBackground.NormalizeStyle(value.BackgroundStyle);
        _ambientVisual.StyleId = _ambientStyle;
        _ambientIntensity = value.BackgroundIntensity is "subtle" or "intense" ? value.BackgroundIntensity : "normal";
        _ambientVisual.ParticleDensity = value.BackgroundParticles switch { "none" => 0, "reduced" => .5, _ => 1 };
        _backgroundShading = NormalizeBackgroundShading(value.BackgroundShading);
        _localBackgroundPath = value.LocalBackgroundPath ?? "";
        _localBackgroundZoom = NormalizeBackgroundZoom(value.LocalBackgroundZoom);
        _localBackgroundX = NormalizeBackgroundOffset(value.LocalBackgroundX);
        _localBackgroundY = NormalizeBackgroundOffset(value.LocalBackgroundY);
        _reducedMotion = value.ReducedMotion;
        _accessibilitySettings = _accessibilitySettings with
        {
            AnimateBackground = value.AnimateBackground,
            EntryAnimation = value.EntryAnimation,
            FocusStyle = ConsoleAccessibilitySettings.ParseFocusStyle(value.FocusStyle),
            FocusColor = ConsoleAccessibilitySettings.ParseFocusColor(value.FocusColor),
            FocusTransition = value.FocusTransition
        };
        if (updateLocalImage)
        {
            _localBackgroundImage = localImage;
            _localBackground.Source = localImage;
        }
        _navigationOrder = ControllerNavigationOrder.Normalize(value.NavigationOrder, NavigationSections);
        ApplyNavigationOrder(_navigationOrder);
        _appliedConsoleHighContrast = null;
        ApplyConsolePalette();
        ApplyAccessibilityAppearance();
    }

    private async Task SaveControllerAppearanceDraftAsync()
    {
        var draft = _appearanceDraft;
        if (draft is null) return;
        await _settingsSave.WaitAsync();
        try
        {
            await _store.SetPreferencesAsync(draft.Current.ToPreferences());
            _appearanceDraft = null;
            _appearanceOriginalLocalImage = null;
            _notice.Text = LocalizationService.Translate("Personalización guardada para este perfil.");
            StoreSettingsPagePosition();
            Render();
            FocusSettingsElement("personalization-save");
        }
        catch (Exception error) { Fail(error); }
        finally { _settingsSave.Release(); }
    }

    private void DiscardControllerAppearanceDraft()
    {
        if (_appearanceDraft is not { } draft) return;
        draft.Cancel();
        ApplyControllerAppearancePreferences(draft.Current, _appearanceOriginalLocalImage, updateLocalImage: true);
        _appearanceDraft = null;
        _appearanceOriginalLocalImage = null;
    }

    private async Task ChooseLocalConsoleBackgroundAsync()
    {
        var picker = new Microsoft.Win32.OpenFileDialog
        {
            Title = LocalizationService.Translate("Seleccionar imagen de fondo"),
            Filter = "Imágenes (*.png;*.jpg;*.jpeg;*.bmp)|*.png;*.jpg;*.jpeg;*.bmp",
            CheckFileExists = true,
            Multiselect = false
        };
        if (picker.ShowDialog(this) != true) return;
        var image = await LoadConsoleBackgroundImageAsync(picker.FileName);
        if (image is null)
        {
            Fail(new InvalidOperationException("No se pudo abrir la imagen. Usa un PNG, JPG o BMP de menos de 64 MB y 100 megapíxeles."));
            return;
        }
        var path = System.IO.Path.GetFullPath(picker.FileName);
        StageControllerAppearance(draft => draft with { LocalBackgroundPath = path, BackgroundMode = "local" }, image, replaceLocalImage: true);
        StoreSettingsPagePosition();
        Render();
        FocusSettingsElement("personalization-image");
    }

    private static async Task<ImageSource?> LoadConsoleBackgroundImageAsync(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        return await Task.Run(() => DecodeConsoleBackgroundImage(path));
    }

    private static ImageSource? DecodeConsoleBackgroundImage(string path)
    {
        try
        {
            var extension = System.IO.Path.GetExtension(path);
            if (!string.Equals(extension, ".png", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(extension, ".jpg", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(extension, ".jpeg", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(extension, ".bmp", StringComparison.OrdinalIgnoreCase)) return null;
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (input.Length is <= 0 or > 64L * 1024 * 1024) return null;
            var bytes = new byte[checked((int)input.Length)];
            input.ReadExactly(bytes);
            using var stream = new MemoryStream(bytes, writable: false);
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            var frame = decoder.Frames.FirstOrDefault();
            if (frame is null || frame.PixelWidth <= 0 || frame.PixelHeight <= 0
                || frame.PixelWidth > 50000 || frame.PixelHeight > 50000
                || (long)frame.PixelWidth * frame.PixelHeight > 100_000_000L) return null;
            stream.Position = 0;
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = Math.Min(2560, frame.PixelWidth);
            image.StreamSource = stream;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException
            or FileFormatException or ArgumentException or OutOfMemoryException)
        {
            return null;
        }
    }

    private void NudgeLocalBackground(double x, double y)
    {
        var current = EnsureControllerAppearanceDraft().Current;
        var currentX = double.Parse(NormalizeBackgroundOffset(current.LocalBackgroundX), System.Globalization.CultureInfo.InvariantCulture);
        var currentY = double.Parse(NormalizeBackgroundOffset(current.LocalBackgroundY), System.Globalization.CultureInfo.InvariantCulture);
        StageControllerAppearance(draft => draft with
        {
            LocalBackgroundX = NormalizeBackgroundOffset((currentX + x).ToString(System.Globalization.CultureInfo.InvariantCulture)),
            LocalBackgroundY = NormalizeBackgroundOffset((currentY + y).ToString(System.Globalization.CultureInfo.InvariantCulture))
        });
        StoreSettingsPagePosition();
        Render();
        FocusSettingsElement("background-zoom");
    }

    private void OpenNavigationOrderEditor()
    {
        var order = ControllerNavigationOrder.Normalize(EnsureControllerAppearanceDraft().Current.NavigationOrder, NavigationSections).ToList();
        var panel = new StackPanel();
        void RefreshOrder()
        {
            panel.Children.Clear();
            panel.Children.Add(Text("Orden de navegación", 30));
            panel.Children.Add(Text("Los cambios se aplican a la vista previa y se guardan con el resto de la personalización.", 18));
            for (var index = 0; index < order.Count; index++)
            {
                var section = order[index];
                var row = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 3, 0, 3) };
                var up = Button("↑", () => MoveSection(section, -1));
                var down = Button("↓", () => MoveSection(section, 1));
                up.Tag = "navigation-up:" + section;
                down.Tag = "navigation-down:" + section;
                AutomationProperties.SetName(up, LocalizationService.Translate("Mover arriba") + " · " + LocalizationService.Translate(section));
                AutomationProperties.SetName(down, LocalizationService.Translate("Mover abajo") + " · " + LocalizationService.Translate(section));
                up.IsEnabled = index > 0;
                down.IsEnabled = index < order.Count - 1;
                up.MinWidth = down.MinWidth = 72;
                DockPanel.SetDock(down, Dock.Right);
                DockPanel.SetDock(up, Dock.Right);
                row.Children.Add(down);
                row.Children.Add(up);
                row.Children.Add(Button(LocalizationService.Translate(section), () => { _settingsFocusId = "navigation-order"; }));
                panel.Children.Add(row);
            }
            panel.Children.Add(Button("Cerrar", Dismiss));
        }
        void MoveSection(string section, int direction)
        {
            order = ControllerNavigationOrder.Move(order, section, direction).ToList();
            StageControllerAppearance(draft => draft with { NavigationOrder = ControllerNavigationOrder.Serialize(order) });
            RefreshOrder();
        }
        RefreshOrder();
        ShowModal(panel);
    }

    private static IReadOnlyDictionary<string, string> GetMonitorFriendlyNames()
    {
        const uint onlyActivePaths = 0x00000002;
        const int errorInsufficientBuffer = 122;
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // The display configuration API exposes the same friendly monitor names shown by Windows Settings.
        // Retry if the active display topology changes between sizing and querying the buffers.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (GetDisplayConfigBufferSizes(onlyActivePaths, out var pathCount, out var modeCount) != 0 || pathCount == 0)
                return names;

            var paths = new DisplayConfigPathInfo[checked((int)pathCount)];
            var modes = new DisplayConfigModeInfo[checked((int)modeCount)];
            var result = QueryDisplayConfig(onlyActivePaths, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero);
            if (result == errorInsufficientBuffer) continue;
            if (result != 0) return names;

            foreach (var path in paths)
            {
                var source = new DisplayConfigSourceDeviceName
                {
                    Header = new DisplayConfigDeviceInfoHeader
                    {
                        Type = 1, // DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME
                        Size = Marshal.SizeOf<DisplayConfigSourceDeviceName>(),
                        AdapterId = path.SourceInfo.AdapterId,
                        Id = path.SourceInfo.Id
                    },
                    ViewGdiDeviceName = string.Empty
                };
                if (DisplayConfigGetDeviceInfo(ref source) != 0) continue;

                var deviceName = source.ViewGdiDeviceName?.Trim();
                if (string.IsNullOrWhiteSpace(deviceName)) continue;

                var target = new DisplayConfigTargetDeviceName
                {
                    Header = new DisplayConfigDeviceInfoHeader
                    {
                        Type = 2, // DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME
                        Size = Marshal.SizeOf<DisplayConfigTargetDeviceName>(),
                        AdapterId = path.TargetInfo.AdapterId,
                        Id = path.TargetInfo.Id
                    },
                    MonitorFriendlyDeviceName = string.Empty,
                    MonitorDevicePath = string.Empty
                };
                if (DisplayConfigGetDeviceInfo(ref target) != 0) continue;

                var friendlyName = target.MonitorFriendlyDeviceName?.Trim();
                if (!string.IsNullOrWhiteSpace(friendlyName)) names[deviceName] = friendlyName;
            }

            return names;
        }

        return names;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigLuid
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigPathSourceInfo
    {
        public DisplayConfigLuid AdapterId;
        public uint Id;
        public uint ModeInfoIndex;
        public uint StatusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigRational
    {
        public uint Numerator;
        public uint Denominator;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigPathTargetInfo
    {
        public DisplayConfigLuid AdapterId;
        public uint Id;
        public uint ModeInfoIndex;
        public uint OutputTechnology;
        public uint Rotation;
        public uint Scaling;
        public DisplayConfigRational RefreshRate;
        public uint ScanLineOrdering;
        [MarshalAs(UnmanagedType.Bool)] public bool TargetAvailable;
        public uint StatusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigPathInfo
    {
        public DisplayConfigPathSourceInfo SourceInfo;
        public DisplayConfigPathTargetInfo TargetInfo;
        public uint Flags;
    }

    // DISPLAYCONFIG_MODE_INFO is 64 bytes. Its union is unused here, so retain its native size as six 64-bit fields.
    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigModeInfo
    {
        public uint InfoType;
        public uint Id;
        public DisplayConfigLuid AdapterId;
        private long _data0;
        private long _data1;
        private long _data2;
        private long _data3;
        private long _data4;
        private long _data5;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayConfigDeviceInfoHeader
    {
        public uint Type;
        public int Size;
        public DisplayConfigLuid AdapterId;
        public uint Id;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DisplayConfigSourceDeviceName
    {
        public DisplayConfigDeviceInfoHeader Header;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string? ViewGdiDeviceName;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DisplayConfigTargetDeviceName
    {
        public DisplayConfigDeviceInfoHeader Header;
        public uint Flags;
        public uint OutputTechnology;
        public ushort EdidManufactureId;
        public ushort EdidProductCodeId;
        public uint ConnectorInstance;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string? MonitorFriendlyDeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string? MonitorDevicePath;
    }

    [DllImport("user32.dll", EntryPoint = "GetDisplayConfigBufferSizes", ExactSpelling = true)]
    private static extern int GetDisplayConfigBufferSizes(uint flags, out uint numberOfPathArrayElements, out uint numberOfModeInfoArrayElements);

    [DllImport("user32.dll", EntryPoint = "QueryDisplayConfig", ExactSpelling = true)]
    private static extern int QueryDisplayConfig(uint flags, ref uint numberOfPathArrayElements,
        [Out] DisplayConfigPathInfo[] pathInfoArray, ref uint numberOfModeInfoArrayElements,
        [Out] DisplayConfigModeInfo[] modeInfoArray, IntPtr currentTopologyId);

    [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo", ExactSpelling = true)]
    private static extern int DisplayConfigGetDeviceInfo(ref DisplayConfigSourceDeviceName requestPacket);

    [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo", ExactSpelling = true)]
    private static extern int DisplayConfigGetDeviceInfo(ref DisplayConfigTargetDeviceName requestPacket);

    private void BuildControllerSettings(Panel page)
    {
        AddSettingsRow(page, "active-controller", "Mando activo", _input.Name, "Mando", _input.Name, null, () => { }, focusable: false);
        AddSettingsRow(page, "change-controller", "Cambiar mando activo", "Pulsa un botón en el mando que quieres utilizar.", "Switch Profile", null, null,
            () => { _input.ReleaseDevice(); _notice.Text = LocalizationService.Translate("Suelta los botones y pulsa uno en el mando que quieras usar."); Render(); FocusSettingsElement("active-controller"); });
        AddSettingsChoice(page, "button-labels", "Símbolos de botones", "Elige los símbolos que se muestran en las indicaciones.",
            LocalizationService.Translate(_labels switch { "xbox" => "Xbox", "playstation" => "PlayStation", _ => "Automático" }), "Shapes", [
                ("automatic", "Automático"), ("xbox", "Xbox"), ("playstation", "PlayStation")], async value =>
            {
                if (!await SaveControllerPreferenceAsync("controller.labels", value, settings => settings)) return false;
                _labels = NormalizeControllerLabels(value);
                RefreshInputPresentation();
                return true;
            }, selectedId: _labels);
        AddSettingsChoice(page, "navigation-repeat", "Repetición de navegación", "Controla la rapidez al mantener una dirección pulsada.",
            RepeatLabel(_accessibilitySettings.NavigationRepeat), "Repeat", [
                ("none", "Sin repetición"), ("slow", "Lenta"), ("normal", "Normal"), ("fast", "Rápida")], async value =>
            {
                var repeat = ConsoleAccessibilitySettings.ParseRepeat(value);
                if (await SaveControllerPreferenceAsync(ConsoleAccessibilitySettings.NavigationRepeatKey, value,
                    settings => settings with { NavigationRepeat = repeat })) _input.NavigationRepeat = repeat;
                else return false;
                return true;
            }, selectedId: ConsoleAccessibilitySettings.RepeatValue(_accessibilitySettings.NavigationRepeat));
        AddSettingsToggle(page, "game-return-shortcut", "GameLaunchShortcutTitle",
            "GameLaunchShortcutDescription",
            _returnShortcutEnabled, "controller.returnShortcutEnabled", settings => settings,
            async enabled =>
            {
                if (!await SaveControllerPreferenceAsync("controller.returnShortcutEnabled", enabled ? "true" : "false",
                    settings => settings)) return false;
                _returnShortcutEnabled = enabled;
                _input.BackgroundReturnEnabled = enabled;
                return true;
            }, icon: "Enter");
    }

    private void ControllerDeviceChanged()
    {
        if (_closed) return;
        Dispatcher.BeginInvoke(DispatcherPriority.DataBind, new Action(() =>
        {
            if (_closed) return;
            if (_screen == "Ajustes" && _settingsCategory == "controller" && _modal is null)
            {
                StoreSettingsPagePosition();
                Render();
                FocusSettingsElement(_settingsFocusId);
            }
            RefreshInputPresentation();
        }));
    }

    private void BuildLibrarySettings(Panel page)
    {
        AddSettingsChoice(page, "library-game-visibility",
            LocalizationService.TranslateKey("ControllerLibraryGameVisibilityTitle"),
            LocalizationService.TranslateKey("ControllerLibraryGameVisibilityDescription"),
            LocalizationService.Translate(_libraryCompatibleOnly ? "Compatible con mando" : "Todos los juegos"),
            "Mostrar", [("all", "Todos los juegos"), ("compatible", "Compatible con mando")], async value =>
            {
                var compatibleOnly = value == "compatible";
                if (_libraryCompatibleOnly == compatibleOnly) return true;
                try
                {
                    await _store.SetPreferenceAsync(LibraryCompatibleOnlyPreferenceKey, compatibleOnly ? "true" : "false");
                    _libraryCompatibleOnly = compatibleOnly;
                    return true;
                }
                catch (Exception error) { Fail(error); return false; }
            }, selectedId: _libraryCompatibleOnly ? "compatible" : "all");
        AddSettingsChoice(page, "library-grid", "Tamaño de las carátulas", "Elige entre ver más juegos o carátulas de mayor tamaño.",
            LocalizationService.Translate(_consoleGridSize switch { "more" => "Más juegos", "large" => "Carátulas grandes", _ => "Equilibrado" }),
            "Biblioteca", [("more", "Más juegos"), ("balanced", "Equilibrado"), ("large", "Carátulas grandes")], async value =>
            {
                try
                {
                    await _store.SetPreferenceAsync("controller.library.gridSize", value);
                    _consoleGridSize = NormalizeConsoleGrid(value);
                    var focusedIndex = _games.FindIndex(game => game.Id == _focusedGame);
                    if (focusedIndex >= 0) _page = focusedIndex / LibraryPageSize;
                    return true;
                }
                catch (Exception error) { Fail(error); return false; }
            }, selectedId: _consoleGridSize);
        AddSettingsChoice(page, "activity-resume-days", LocalizationService.TranslateKey("ActivityResumeThresholdTitle"),
            LocalizationService.TranslateKey("ActivityResumeThresholdTitle"),
            _vm.ActivityResumeAfterDaysOptions.First(option => option.Id == _vm.ActivityResumeAfterDaysId).Label,
            "Recientes", _vm.ActivityResumeAfterDaysOptions.Select(option => (option.Id, option.Label)).ToArray(), value =>
            {
                if (int.TryParse(value, out var days) && _vm.ActivityResumeAfterDaysOptions.Any(option => option.Id == value))
                {
                    _vm.ActivityResumeAfterDays = days;
                    return Task.FromResult(true);
                }
                return Task.FromResult(false);
            }, selectedId: _vm.ActivityResumeAfterDaysId);
        AddSettingsToggle(page, "partial-support", "Incluir juegos con soporte parcial", "Incluye juegos cuya compatibilidad con mando está confirmada como parcial.",
            _partial, "controller.partial", settings => settings, async value =>
            {
                if (!await SaveControllerPreferenceAsync("controller.partial", value ? "true" : "false", settings => settings)) return false;
                _partial = value;
                return true;
            }, icon: "Mando");
        AddSettingsRow(page, "reset-filters", "Restablecer filtros guardados", "Elimina los filtros personalizados y vuelve a mostrar la biblioteca completa.", "Filtros", null, null,
            ConfirmResetSavedFilters);
    }

    private void BuildGeneralSettings(Panel page)
    {
        AddSettingsToggle(page, "startup", "Iniciar en modo consola", "Abre LauncherLess directamente en la interfaz de consola al iniciar.",
            _startInConsole, "controller.startup", settings => settings, async value =>
            {
                await _store.SetPreferenceAsync("controller.startup", value ? "true" : "false");
                _startInConsole = value;
                return true;
            }, icon: "Power");
        AddSettingsToggle(page, "launch-audio-readiness", "LaunchAudioReadinessTitle", "LaunchAudioReadinessDescription",
            _launchAudioReadiness, GameLaunchService.AudioReadinessPreference, settings => settings, async value =>
            {
                await _store.SetPreferenceAsync(GameLaunchService.AudioReadinessPreference, value ? "true" : "false");
                _launchAudioReadiness = value;
                return true;
            }, icon: "Sound");
        AddIdleScreenSetting(page);
        AddSettingsChoice(page, "language", "Idioma de la aplicación", "Cambia el idioma de LauncherLess.",
            LocalizationService.Languages.FirstOrDefault(option => option.Code == LocalizationService.CurrentCode)?.NativeName ?? "English",
            "Navegador", LocalizationService.Languages.Select(option => (option.Code, option.NativeName)).ToArray(), async value =>
            {
                if (string.Equals(value, LocalizationService.CurrentCode, StringComparison.OrdinalIgnoreCase)) return true;
                var previous = LocalizationService.CurrentCode;
                LocalizationService.SetLanguage(value);
                try { await _store.SetPreferenceAsync(LocalizationService.PreferenceKey, LocalizationService.CurrentCode); return true; }
                catch { LocalizationService.SetLanguage(previous); throw; }
            }, selectedId: LocalizationService.CurrentCode);
        AddSettingsRow(page, "desktop-settings", "Ajustes avanzados en escritorio", "Abre los ajustes completos de LauncherLess.", "Desktop", null, null, () => _desktop(2));
    }

    private void AddSettingsToggle(Panel page, string id, string title, string description, bool current,
        string key, Func<ConsoleAccessibilitySettings, ConsoleAccessibilitySettings> update,
        Func<bool, Task<bool>>? save = null, string icon = "Ajustes")
    {
        AddSettingsRow(page, id, title, description, icon, null, current,
            () => _ = Safe(async () =>
            {
                var next = !current;
                var saved = save is null
                    ? await SaveControllerPreferenceAsync(key, next ? "true" : "false", update)
                    : await save(next);
                StoreSettingsPagePosition();
                if (!saved)
                {
                    Render();
                    FocusSettingsElement(id);
                    return;
                }
                Render();
                FocusSettingsElement(id);
            }));
    }

    private void AddSettingsChoice(Panel page, string id, string title, string description, string current,
        string icon, IReadOnlyList<(string Id, string Label)> values, Func<string, Task<bool>> selected, string? selectedId = null)
    {
        var initialId = selectedId ?? values.FirstOrDefault(option =>
            string.Equals(LocalizationService.Translate(option.Label), current, StringComparison.OrdinalIgnoreCase)).Id;
        if (string.IsNullOrWhiteSpace(initialId)) initialId = values.FirstOrDefault().Id;
        var savedId = initialId;
        Action<string> updateSelectorValue = _ => { };
        var selector = CreateConsoleValueSelector(id, title, description, icon, initialId, values, value =>
        {
            _ = Safe(async () =>
            {
                try
                {
                    if (!await selected(value)) { updateSelectorValue(savedId); return; }
                    savedId = value;
                }
                catch
                {
                    updateSelectorValue(savedId);
                    throw;
                }
                StoreSettingsPagePosition();
                _settingsFocusId = id;
                Render();
                FocusSettingsElement(id);
            });
        });
        updateSelectorValue = selector.UpdateValue;
        page.Children.Add(selector.Row);
        var divider = new Border { Height = 1, Margin = new Thickness(48, 0, 0, 0) };
        divider.SetResourceReference(Border.BackgroundProperty, "LineBrush");
        page.Children.Add(divider);
    }

    private void AddSettingsRow(Panel page, string id, string title, string description, string icon,
        string? value, bool? isChecked, Action action, bool isCategory = false, bool enabled = true, bool focusable = true)
    {
        ContentControl row;
        if (isChecked.HasValue)
        {
            var toggle = new CheckBox { IsChecked = isChecked.Value };
            toggle.SetResourceReference(StyleProperty, "ConsoleSettingsRowToggle");
            toggle.Click += (_, _) => action();
            row = toggle;
        }
        else if (!focusable)
        {
            var information = new ContentControl();
            LauncherLess.Desktop.Presentation.ConsoleComponents.StyleInfoRow(information, UsesModernConsolePresentation);
            row = information;
        }
        else
        {
            var button = Button(title, action);
            LauncherLess.Desktop.Presentation.ConsoleComponents.StyleActionRow(button, UsesModernConsolePresentation);
            row = button;
        }
        row.Tag = id;
        row.IsEnabled = enabled;
        row.Focusable = focusable;
        row.IsTabStop = focusable;
        row.MinHeight = string.IsNullOrWhiteSpace(description) ? 72 : 92;
        row.Margin = new Thickness(0);
        row.Padding = new Thickness(16, 9, 16, 9);
        row.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        row.BorderThickness = new Thickness(0);
        row.GotKeyboardFocus += (_, _) => { _settingsFocusId = id; MoveConsoleFocus(row); };
        row.PreviewMouseDown += (_, _) => _settingsFocusId = id;
        AutomationProperties.SetName(row, LocalizationService.Translate(title));
        AutomationProperties.SetHelpText(row, LocalizationService.Translate(description));
        if (isChecked.HasValue)
            AutomationProperties.SetItemStatus(row, LocalizationService.Translate(isChecked.Value ? "Activado" : "Desactivado"));
        else if (!string.IsNullOrWhiteSpace(value))
            AutomationProperties.SetItemStatus(row, LocalizationService.Translate(value));

        var path = ControllerIcons.Create(icon, 27);
        path.SetResourceReference(Shape.StrokeProperty, "TextBrush");

        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var name = Text(title, 26); name.Margin = new Thickness(0, 0, 12, string.IsNullOrWhiteSpace(description) ? 0 : 3);
        text.Children.Add(name);
        if (!string.IsNullOrWhiteSpace(description))
        {
            var help = Text(description, 18);
            help.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            help.Margin = new Thickness(0);
            text.Children.Add(help);
        }
        FrameworkElement trailing;
        if (isChecked.HasValue)
        {
            var box = new Border { Width = 31, Height = 31, BorderThickness = new Thickness(2), VerticalAlignment = VerticalAlignment.Center };
            box.SetResourceReference(Border.BorderBrushProperty, "TextBrush");
            box.SetResourceReference(Border.BackgroundProperty, "CanvasBrush");
            if (isChecked.Value)
            {
                var check = new TextBlock { Text = "✓", FontSize = 23, FontWeight = FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                check.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
                box.Child = check;
            }
            trailing = box;
        }
        else
        {
            var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            if (!string.IsNullOrWhiteSpace(value))
            {
                var valueText = Text(value, 21);
                valueText.TextAlignment = TextAlignment.Right;
                valueText.VerticalAlignment = VerticalAlignment.Center;
                valueText.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
                valueText.Margin = new Thickness(4, 0, 12, 0);
                right.Children.Add(valueText);
            }
            if (isCategory)
            {
                var arrow = Text("›", 34);
                arrow.VerticalAlignment = VerticalAlignment.Center;
                arrow.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
                arrow.Margin = new Thickness(8, 0, 0, 0);
                right.Children.Add(arrow);
            }
            trailing = right;
        }
        var grid = LauncherLess.Desktop.Presentation.ConsoleComponents.CreateRowContent(path, text, trailing);
        row.Content = grid;
        page.Children.Add(row);
        var divider = new Border { Height = 1, Margin = new Thickness(48, 0, 0, 0) };
        divider.SetResourceReference(Border.BackgroundProperty, "LineBrush");
        page.Children.Add(divider);
    }

    private void OpenSettingsCategory(string category)
    {
        _settingsScrollOffsets["root"] = _bodyScroll.VerticalOffset;
        _settingsCategory = category;
        _settingsFocusId = category switch
        {
            "accessibility" => "text-scale",
            "display" => "monitor",
            "controller" => "change-controller",
            "library" => "partial-support",
            "media" => "media-mode-Images",
            "personalization" => "personalization-save",
            "home" => "home-tile-activity",
            _ => "startup"
        };
        Render();
    }

    private bool BackSettings()
    {
        if (string.IsNullOrEmpty(_settingsCategory)) return false;
        var previousCategory = _settingsCategory;
        _settingsScrollOffsets[previousCategory] = _bodyScroll.VerticalOffset;
        _settingsCategory = "";
        _settingsFocusId = "category-" + previousCategory;
        Render();
        return true;
    }

    private void RestoreSettingsPagePosition()
    {
        var key = string.IsNullOrEmpty(_settingsCategory) ? "root" : _settingsCategory;
        var offset = _settingsScrollOffsets.GetValueOrDefault(key);
        var focusId = _settingsFocusId;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (_closed || _screen != "Ajustes" || _modal is not null) return;
            _bodyScroll.ScrollToVerticalOffset(offset);
            FocusSettingsElement(focusId);
        }));
    }

    private void StoreSettingsPagePosition()
    {
        var key = string.IsNullOrEmpty(_settingsCategory) ? "root" : _settingsCategory;
        _settingsScrollOffsets[key] = _bodyScroll.VerticalOffset;
    }

    private void FocusSettingsElement(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (_closed || _screen != "Ajustes" || _modal is not null) return;
            var control = Descendants(_body).OfType<Control>().FirstOrDefault(candidate => Equals(candidate.Tag, id));
            if (control is null) return;
            _settingsFocusId = id;
            control.Focus();
            BringConsoleFocusIntoView(control);
        }));
    }

    private async Task<bool> SaveControllerPreferenceAsync(string key, string value,
        Func<ConsoleAccessibilitySettings, ConsoleAccessibilitySettings> update)
    {
        await _settingsSave.WaitAsync();
        try
        {
            await _store.SetPreferenceAsync(key, value);
            _accessibilitySettings = update(_accessibilitySettings);
            if (key == "controller.reducedMotion") _reducedMotion = value == "true";
            if (key == ConsoleAccessibilitySettings.NavigationRepeatKey) _input.NavigationRepeat = _accessibilitySettings.NavigationRepeat;
            UpdateAmbientBackground();
            return true;
        }
        catch (Exception error) { Fail(error); return false; }
        finally { _settingsSave.Release(); }
    }

    private void ConfirmResetSavedFilters()
    {
        var panel = new StackPanel();
        panel.Children.Add(Text("¿Restablecer los filtros guardados?", 30));
        panel.Children.Add(Text("Se eliminarán los filtros personalizados y se mostrará la biblioteca completa.", 20));
        panel.Children.Add(Button("Cancelar", Dismiss));
        panel.Children.Add(AsyncButton("Restablecer filtros", async () =>
        {
            await _library.SavePresetsAsync([]);
            _filter = new("current", "Biblioteca");
            StoreSettingsPagePosition();
            Dismiss();
            _notice.Text = LocalizationService.Translate("Filtros restablecidos.");
            Render();
            FocusSettingsElement("reset-filters");
        }));
        ShowModal(panel);
    }

    private static string TextScaleLabel(int scale) => scale.ToString(System.Globalization.CultureInfo.InvariantCulture) + " %";
    private static string RepeatLabel(ControllerNavigationRepeat repeat) => LocalizationService.Translate(repeat switch
    {
        ControllerNavigationRepeat.None => "Sin repetición",
        ControllerNavigationRepeat.Slow => "Lenta",
        ControllerNavigationRepeat.Fast => "Rápida",
        _ => "Normal"
    });

    private static class ConsoleFontScaling
    {
        private sealed record Baseline(double? FontSize, FontWeight? FontWeight);
        private static readonly ConditionalWeakTable<FrameworkElement, Baseline> Baselines = new();

        public static void Apply(DependencyObject root, double scale, bool bold)
        {
            var elements = Enumerate(root).OfType<FrameworkElement>();
            var tracked = new List<(FrameworkElement Element, DependencyProperty? Size, DependencyProperty? Weight, Baseline Baseline)>();
            foreach (var element in elements)
            {
                var sizeProperty = element switch
                {
                    TextBlock => TextBlock.FontSizeProperty,
                    Control => Control.FontSizeProperty,
                    _ => null
                };
                var weightProperty = element switch
                {
                    TextBlock => TextBlock.FontWeightProperty,
                    Control => Control.FontWeightProperty,
                    _ => null
                };
                double? size = sizeProperty is not null && OwnsFontValue(element, sizeProperty)
                    ? element.GetValue(sizeProperty) as double? : null;
                FontWeight? weight = weightProperty is not null && OwnsFontValue(element, weightProperty)
                    ? element.GetValue(weightProperty) as FontWeight? : null;
                var baseline = Baselines.GetValue(element, _ => new Baseline(size, weight));
                tracked.Add((element, sizeProperty, weightProperty, baseline));
            }
            foreach (var (element, sizeProperty, weightProperty, baseline) in tracked)
            {
                if (baseline.FontSize is { } baseSize && sizeProperty is not null
                    && !Equals(element.GetValue(sizeProperty), baseSize * scale)) element.SetCurrentValue(sizeProperty, baseSize * scale);
                if (baseline.FontWeight is { } baseWeight && weightProperty is not null)
                {
                    var desired = bold && baseWeight.ToOpenTypeWeight() < FontWeights.SemiBold.ToOpenTypeWeight() ? FontWeights.SemiBold : baseWeight;
                    if (!Equals(element.GetValue(weightProperty), desired)) element.SetCurrentValue(weightProperty, desired);
                }
            }
        }

        private static bool OwnsFontValue(FrameworkElement element, DependencyProperty property)
        {
            if (BindingOperations.IsDataBound(element, property)) return false;
            // Inherited and template-generated text already follows its owner's scaled font.
            // Capturing it as another baseline multiplies the scale when templates appear.
            var source = DependencyPropertyHelper.GetValueSource(element, property).BaseValueSource;
            return element is Window || source is BaseValueSource.Local or BaseValueSource.Style
                or BaseValueSource.StyleTrigger or BaseValueSource.DefaultStyle or BaseValueSource.DefaultStyleTrigger;
        }

        private static IEnumerable<DependencyObject> Enumerate(DependencyObject root)
        {
            var queue = new Queue<DependencyObject>();
            var seen = new HashSet<DependencyObject>();
            queue.Enqueue(root);
            while (queue.Count > 0)
            {
                var current = queue.Dequeue();
                if (!seen.Add(current)) continue;
                yield return current;
                try
                {
                    foreach (var child in LogicalTreeHelper.GetChildren(current).OfType<DependencyObject>()) queue.Enqueue(child);
                }
                catch (InvalidOperationException) { }
                if (current is not Visual and not System.Windows.Media.Media3D.Visual3D) continue;
                int count;
                try { count = VisualTreeHelper.GetChildrenCount(current); }
                catch (InvalidOperationException) { continue; }
                for (var index = 0; index < count; index++) queue.Enqueue(VisualTreeHelper.GetChild(current, index));
            }
        }
    }

    private void ApplyAccessibilityAppearance()
    {
        if (_closed) return;
        var highContrast = _accessibilitySettings.HighContrast || SystemParameters.HighContrast;
        ApplyConsoleContrastPalette(highContrast);
        ConsoleFontScaling.Apply(this, _accessibilitySettings.TextScale / 100d, _accessibilitySettings.BoldText);
        ApplyConsoleFocusAppearance();
        _consoleFocus.CornerRadius = UsesModernConsoleFocusPresentation ? new CornerRadius(0) : new CornerRadius(6);
        if (highContrast)
        {
            _background.Opacity = 0;
            _ambientBackground.Visibility = Visibility.Collapsed;
            _scrim.Opacity = 0;
        }
        else UpdateAmbientBackground();
        UpdateConsoleFocus();
    }

    internal void ApplyPopupAppearance(Window popup)
    {
        foreach (var key in new[] { "CanvasBrush", "SidebarBrush", "SurfaceBrush", "DetailSurfaceBrush", "RaisedBrush", "LineBrush", "TextBrush", "MutedBrush", "AccentBrush", "AccentTextBrush", "ErrorBrush", "HoverBrush", "SelectedBrush" })
            if (Resources[key] is { } value) popup.Resources[key] = value;
        DesktopAccessibilityService.Apply(popup, _accessibilitySettings.TextScale, _accessibilitySettings.BoldText, _accessibilitySettings.StrongFocus);
    }

    private bool? _appliedConsoleHighContrast;
    private void ApplyConsoleContrastPalette(bool highContrast)
    {
        if (_appliedConsoleHighContrast == highContrast) return;
        _appliedConsoleHighContrast = highContrast;
        if (!highContrast)
        {
            ApplyConsolePalette();
            return;
        }

        var colors = new Dictionary<string, string>
        {
            ["CanvasBrush"] = "#000000", ["SidebarBrush"] = "#000000", ["SurfaceBrush"] = "#000000", ["DetailSurfaceBrush"] = "#000000",
            ["RaisedBrush"] = "#111111", ["LineBrush"] = "#FFFFFF", ["TextBrush"] = "#FFFFFF",
            ["MutedBrush"] = "#FFFFFF", ["AccentBrush"] = "#FFFFFF", ["AccentTextBrush"] = "#000000",
            ["DownloadReadBrush"] = "#FFFFFF", ["DownloadWriteBrush"] = "#B3B3B3",
            ["PlayBrush"] = "#FFFFFF", ["PlayTextBrush"] = "#000000", ["ErrorBrush"] = "#FFFFFF",
            ["HoverBrush"] = "#333333", ["SelectedBrush"] = "#4A4A4A"
        };
        foreach (var (key, color) in colors)
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
            brush.Freeze();
            Resources[key] = brush;
        }
        ApplyConsoleIconColor();
    }
}

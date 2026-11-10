using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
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
        ["controller"] = "Mando y navegación",
        ["library"] = "Biblioteca",
        ["media"] = "MediaCategoryConsoleTitle",
        ["general"] = "General"
    };

    private void Settings()
    {
        var page = new StackPanel { Width = Math.Max(240, Math.Min(1280, Width - 104)), HorizontalAlignment = HorizontalAlignment.Center };
        if (string.IsNullOrEmpty(_settingsCategory))
        {
            page.Children.Add(SettingsTitle("Ajustes"));
            AddCategory(page, "accessibility", "Accesibilidad", "Ajustes", "Texto, contraste, foco y movimiento.");
            AddCategory(page, "display", "Pantalla y apariencia", "Inicio", "Fondo, animaciones y pantalla de salida.");
            AddCategory(page, "controller", "Mando y navegación", "Mando", "Mando activo, símbolos y respuesta de navegación.");
            AddCategory(page, "library", "Biblioteca", "Biblioteca", "Filtros y compatibilidad con mando.");
            AddCategory(page, "media", "MediaCategoryConsoleTitle", "Ajustes", "MediaCategoryConsoleDescription");
            AddCategory(page, "general", "General", "Ajustes", "Idioma e inicio del modo consola.");
        }
        else
        {
            var categoryName = LocalizationService.Translate(SettingsCategoryNames[_settingsCategory]);
            page.Children.Add(SettingsTitle(categoryName, LocalizationService.Translate("Ajustes") + " / " + categoryName));
            switch (_settingsCategory)
            {
                case "accessibility": BuildAccessibilitySettings(page); break;
                case "display": BuildDisplaySettings(page); break;
                case "controller": BuildControllerSettings(page); break;
                case "library": BuildLibrarySettings(page); break;
                case "media": BuildMediaSettings(page); break;
                case "general": BuildGeneralSettings(page); break;
            }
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

    private void BuildMediaSettings(Panel page)
    {
        var categories = new[]
        {
            (MediaContentCategory.Images, "MediaImagesTitle"),
            (MediaContentCategory.Trailers, "MediaTrailersTitle"),
            (MediaContentCategory.Music, "MediaMusicTitle")
        };
        foreach (var (category, title) in categories)
        {
            var current = _mediaPolicySettings.Get(category);
            var categoryTitle = LocalizationService.Translate(title);
            AddSettingsChoice(page, "media-mode-" + category, categoryTitle,
                "ConsoleMediaNetworkQueriesDescription", LocalizationService.Translate(MediaModeResourceKey(current.NetworkMode)),
                "Ajustes", [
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
                }, "Ajustes");
            AddSettingsToggle(page, "media-persistent-" + category, "ConsoleMediaPersistent",
                "ConsoleMediaPersistentDescription", current.AllowPersistentDownloads, "", settings => settings,
                async enabled =>
                {
                    if (enabled && category is MediaContentCategory.Trailers or MediaContentCategory.Music
                        && !await ConfirmConsoleMediaNetworkChangeAsync(category, current)) return false;
                    return await SaveMediaCategoryAsync(category, current with { AllowPersistentDownloads = enabled });
                }, "Ajustes");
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
            }, "Ajustes");

        var usage = _mediaStorageUsage;
        var storageDescription = usage is null
            ? LocalizationService.TranslateKey("MediaStorageUnavailable")
            : LocalizationService.FormatKey("MediaStorageUsageSummary", usage.ActiveRoot,
                FormatMediaBytes(usage.ActiveRootUsedBytes), FormatMediaBytes(usage.ActiveRootLimitBytes),
                FormatMediaBytes(usage.ActiveRootAvailableBytes), FormatMediaBytes(usage.AllKnownRootsUsedBytes));
        AddSettingsRow(page, "media-storage-usage", "ConsoleMediaStorage", storageDescription, "Ajustes", null, null,
            () => { _ = Safe(RefreshMediaStorageUsageAsync); }, focusable: true);
        AddSettingsRow(page, "media-storage-folder", "MediaFolderTitle", "ConsoleMediaOpenDesktop", "Ajustes", null, null,
            () => _desktop(2));

        foreach (var (kind, title) in new[]
        {
            (GameMediaKind.PromotionalScreenshot, "MediaCleanImages"),
            (GameMediaKind.Trailer, "MediaCleanTrailers"),
            (GameMediaKind.Music, "MediaCleanMusic")
        })
            AddSettingsRow(page, "media-clean-" + kind, "ConsoleMediaCleanup", title, "Ajustes", null, null,
                () => _ = Safe(() => ConfirmAndClearMediaAsync(kind)));

        var jobs = _vm.MediaJobs.GetJobs();
        AddSettingsRow(page, "media-jobs-heading", "ConsoleMediaJobs",
            jobs.Count == 0 ? "MediaJobsEmpty" : "MediaJobsConsoleDescription", "Ajustes", null, null, () => { }, focusable: false);
        foreach (var job in jobs)
        {
            var transfer = job.TotalBytes is > 0
                ? $"{FormatMediaBytes(job.BytesCompleted)} / {FormatMediaBytes(job.TotalBytes.Value)}"
                : FormatMediaBytes(job.BytesCompleted);
            var details = string.Join(Environment.NewLine, new[] { job.StatusLabel, transfer, job.DisplayStage, job.DisplayErrorMessage }
                .Where(value => !string.IsNullOrWhiteSpace(value)));
            var actionTitle = job.CanCancel ? "MediaJobCancel" : job.CanRetry ? "MediaJobRetry" : job.Title;
            AddSettingsRow(page, "media-job-" + job.Id, job.Title, details, "Ajustes", actionTitle, null,
                () => _ = Safe(async () =>
                {
                    if (job.CanCancel) await _vm.MediaJobs.CancelAsync(job.Id);
                    else if (job.CanRetry) await _vm.MediaJobs.RetryAsync(job.Id);
                }), enabled: job.CanCancel || job.CanRetry, focusable: job.CanCancel || job.CanRetry);
        }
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
        return block;
    }

    private void AddCategory(Panel page, string id, string title, string icon, string description)
    {
        AddSettingsRow(page, "category-" + id, title, description, icon, null, null,
            () => OpenSettingsCategory(id), isCategory: true);
    }

    private void BuildAccessibilitySettings(Panel page)
    {
        AddSettingsChoice(page, "text-scale", "Tamaño del texto", "Ajusta el tamaño del texto de los menús y sus descripciones.",
            TextScaleLabel(_accessibilitySettings.TextScale), "Accesibilidad", [
            ("75", "75 %"), ("100", "100 %"), ("125", "125 %"), ("150", "150 %")], async value =>
            {
                var scale = ConsoleAccessibilitySettings.ParseTextScale(value);
                return await SaveControllerPreferenceAsync(ConsoleAccessibilitySettings.TextScaleKey, value,
                    settings => settings with { TextScale = scale });
            }, selectedId: _accessibilitySettings.TextScale.ToString(System.Globalization.CultureInfo.InvariantCulture));
        AddSettingsToggle(page, "bold-text", "Texto en negrita", "Usa trazos más gruesos en las etiquetas y los valores.",
            _accessibilitySettings.BoldText, ConsoleAccessibilitySettings.BoldTextKey, settings => settings with { BoldText = !settings.BoldText }, icon: "Accesibilidad");
        AddSettingsToggle(page, "high-contrast", "Contraste alto", "Usa superficies opacas y resalta claramente texto, selección y foco.",
            _accessibilitySettings.HighContrast, ConsoleAccessibilitySettings.HighContrastKey, settings => settings with { HighContrast = !settings.HighContrast }, icon: "Accesibilidad");
        if (_accessibilitySettings.FocusStyle == ConsoleFocusStyle.Frame)
            AddSettingsToggle(page, "strong-focus", "Foco reforzado", "Aumenta el grosor del marco que señala el control activo.",
                _accessibilitySettings.StrongFocus, ConsoleAccessibilitySettings.StrongFocusKey, settings => settings with { StrongFocus = !settings.StrongFocus }, icon: "Accesibilidad");
        AddSettingsToggle(page, "reduced-motion", "Movimiento reducido", "Desactiva transiciones y movimiento del fondo. También respeta los ajustes de Windows.",
            _reducedMotion, "controller.reducedMotion", settings => settings, async value =>
            {
                var saved = await SaveControllerPreferenceAsync("controller.reducedMotion", value ? "true" : "false", settings => settings);
                if (saved) { _reducedMotion = value; UpdateAmbientBackground(); ApplyAccessibilityAppearance(); }
                return saved;
            }, icon: "Accesibilidad");
        AddSettingsToggle(page, "cover-zoom", "Ampliar carátulas al enfocarlas", "Destaca la carátula seleccionada en Inicio.",
            _accessibilitySettings.FocusCoverZoom, ConsoleAccessibilitySettings.FocusCoverZoomKey,
            settings => settings with { FocusCoverZoom = !settings.FocusCoverZoom }, icon: "Accesibilidad");
    }

    private void BuildDisplaySettings(Panel page)
    {
        AddSettingsChoice(page, "background-mode", "Tipo de fondo", "Usa el fondo ambiental, la carátula del juego seleccionado o una superficie sólida.",
            LocalizationService.Translate(_ambientMode switch { "ambient" => "Fondo ambiental", "solid" => "Color sólido", _ => "Imagen del juego" }),
            "Pantalla", [("ambient", "Fondo ambiental"), ("game", "Imagen del juego"), ("solid", "Color sólido")], async value =>
            {
                try { await _store.SetPreferenceAsync("controller.background.mode", value); _ambientMode = value; UpdateAmbientBackground(); return true; }
                catch (Exception error) { Fail(error); return false; }
            }, selectedId: _ambientMode);
        AddSettingsChoice(page, "home-background-mode", "Fondo de Inicio",
            "Elige si Inicio muestra la imagen del juego seleccionado, el fondo de consola elegido o un color sólido.",
            LocalizationService.Translate(_homeBackgroundMode switch { "ambient" => "Fondo ambiental", "solid" => "Color sólido", _ => "Imagen del juego" }),
            "Pantalla", [("game", "Imagen del juego"), ("ambient", "Fondo ambiental"), ("solid", "Color sólido")],
            SaveHomeBackgroundModeAsync, selectedId: _homeBackgroundMode);
        AddSettingsToggle(page, "link-colors", "Usar colores del escritorio", "Comparte la paleta y el color de énfasis con la aplicación de escritorio.",
            _consolePaletteLinked, "controller.appearance.linked", settings => settings, async value =>
            {
                if (value)
                {
                    if (!await SaveControllerPreferenceAsync("controller.appearance.linked", "true", settings => settings)) return false;
                    _consolePaletteLinked = true;
                    ApplyAccessibilityAppearance();
                }
                else
                {
                    try
                    {
                        await _store.SetPreferenceAsync("controller.appearance.surface", AppearancePaletteService.SurfacePalette);
                        await _store.SetPreferenceAsync("controller.appearance.accent", AppearancePaletteService.AccentPalette);
                        await _store.SetPreferenceAsync("controller.appearance.linked", "false");
                        _consoleSurfacePalette = AppearancePaletteService.SurfacePalette;
                        _consoleAccentPalette = AppearancePaletteService.AccentPalette;
                        _consolePaletteLinked = false;
                        ApplyConsolePalette();
                    }
                    catch (Exception error) { Fail(error); return false; }
                }
                return true;
            }, icon: "Pantalla");
        AddSettingsChoice(page, "console-surface", "Fondo de la interfaz", "Elige la paleta de superficies usada en modo consola.",
            LocalizationService.Translate(_consoleSurfacePalette switch { "oled" => "Negro", "soft" => "Gris oscuro", "midnight" => "Azul noche", "warm" => "Carbón cálido", _ => "Carbón" }),
            "Pantalla", [("charcoal", "Carbón"), ("oled", "Negro"), ("soft", "Gris oscuro"), ("midnight", "Azul noche"), ("warm", "Carbón cálido")], async value =>
            {
                try
                {
                    await _store.SetPreferenceAsync("controller.appearance.surface", value);
                    await _store.SetPreferenceAsync("controller.appearance.linked", "false");
                    _consoleSurfacePalette = AppearancePaletteService.NormalizeSurface(value);
                    _consolePaletteLinked = false;
                    ApplyConsolePalette();
                    ApplyAccessibilityAppearance();
                    return true;
                }
                catch (Exception error) { Fail(error); return false; }
            }, selectedId: _consoleSurfacePalette);
        AddSettingsChoice(page, "focus-style", "Estilo de selección",
            "Elige entre marco y fondo; solo se usa uno a la vez.",
            LocalizationService.Translate(_accessibilitySettings.FocusStyle == ConsoleFocusStyle.Background ? "Fondo" : "Marco"),
            "Pantalla", [("frame", "Marco"), ("background", "Fondo")], async value =>
            {
                var style = ConsoleAccessibilitySettings.ParseFocusStyle(value);
                return await SaveControllerPreferenceAsync(ConsoleAccessibilitySettings.FocusStyleKey, value,
                    settings => settings with { FocusStyle = style });
            }, selectedId: ConsoleAccessibilitySettings.FocusStyleValue(_accessibilitySettings.FocusStyle));
        AddSettingsChoice(page, "focus-color", "Color del indicador",
            "Elige el color del indicador de selección.",
            LocalizationService.Translate(_accessibilitySettings.FocusColor switch
            {
                ConsoleFocusColor.White => "Blanco",
                ConsoleFocusColor.Gray => "Gris",
                ConsoleFocusColor.Accent => "Color de énfasis",
                _ => "Blanco"
            }), "Pantalla", [("white", "Blanco"), ("gray", "Gris"), ("accent", "Color de énfasis")], async value =>
            {
                var color = ConsoleAccessibilitySettings.ParseFocusColor(value);
                return await SaveControllerPreferenceAsync(ConsoleAccessibilitySettings.FocusColorKey, value,
                    settings => settings with { FocusColor = color });
            }, selectedId: ConsoleAccessibilitySettings.FocusColorValue(_accessibilitySettings.FocusColor));
        AddSettingsChoice(page, "console-icon-color", "Color de los iconos", "Elige el color de los iconos de navegación y acciones.",
            LocalizationService.Translate(_consoleIconColor switch { "accent" => "Color de énfasis", "gray" => "Gris", "blue" => "Azul", "violet" => "Violeta", "green" => "Verde", "amber" => "Ámbar", "red" => "Rojo", "windows" => "Color de Windows", _ => "Blanco" }),
            "Pantalla", [("white", "Blanco"), ("gray", "Gris"), ("accent", "Color de énfasis"), ("blue", "Azul"), ("violet", "Violeta"), ("green", "Verde"), ("amber", "Ámbar"), ("red", "Rojo"), ("windows", "Color de Windows")], async value =>
            {
                try
                {
                    await _store.SetPreferenceAsync("controller.appearance.iconColor", value);
                    _consoleIconColor = NormalizeConsoleIconColor(value);
                    ApplyConsoleIconColor();
                    return true;
                }
                catch (Exception error) { Fail(error); return false; }
            }, selectedId: _consoleIconColor);
        AddSettingsChoice(page, "console-accent", "Color de énfasis", "Elige el color que señala selección, foco y acciones.",
            LocalizationService.Translate(_consoleAccentPalette switch { "blue" => "Azul", "violet" => "Violeta", "green" => "Verde", "amber" => "Ámbar", "red" => "Rojo", "windows" => "Color de Windows", _ => "Gris" }),
            "Pantalla", [("neutral", "Gris"), ("blue", "Azul"), ("violet", "Violeta"), ("green", "Verde"), ("amber", "Ámbar"), ("red", "Rojo"), ("windows", "Color de Windows")], async value =>
            {
                try
                {
                    await _store.SetPreferenceAsync("controller.appearance.accent", value);
                    await _store.SetPreferenceAsync("controller.appearance.linked", "false");
                    _consoleAccentPalette = AppearancePaletteService.NormalizeAccent(value);
                    _consolePaletteLinked = false;
                    ApplyConsolePalette();
                    ApplyAccessibilityAppearance();
                    return true;
                }
                catch (Exception error) { Fail(error); return false; }
            }, selectedId: _consoleAccentPalette);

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
        AddSettingsChoice(page, "background", "Fondo de consola", "Selecciona uno de los fondos disponibles.",
            LocalizationService.Translate(_ambientStyle switch
            {
                "blue-waves" => "Ondas azules",
                "pink-waves" => "Ondas rosas",
                "red-waves" => "Ondas rojas",
                "black-stars" => "Negro estelar",
                _ => "Ondas negras"
            }), "Pantalla", [
                ("black-stars", "Negro estelar"), ("black-waves", "Ondas negras"),
                ("blue-waves", "Ondas azules"), ("pink-waves", "Ondas rosas"), ("red-waves", "Ondas rojas")], async value =>
            {
                if (!await SaveControllerPreferenceAsync(ConsoleAmbientBackground.PreferenceKey, value, settings => settings)) return false;
                _ambientStyle = ConsoleAmbientBackground.NormalizeStyle(value);
                _ambientVisual.StyleId = _ambientStyle;
                UpdateAmbientBackground();
                return true;
            }, selectedId: _ambientStyle);
        AddSettingsToggle(page, "entry-animation", "Animación al entrar en modo consola", "Muestra la animación del mando durante cinco segundos al entrar desde el escritorio.",
            _accessibilitySettings.EntryAnimation, ConsoleAccessibilitySettings.EntryAnimationKey,
            settings => settings with { EntryAnimation = !settings.EntryAnimation }, icon: "Pantalla");
        AddSettingsToggle(page, "animate-background", "Animar fondo", "Permite detener el movimiento decorativo sin cambiar las demás transiciones.",
            _accessibilitySettings.AnimateBackground, ConsoleAccessibilitySettings.AnimateBackgroundKey,
            settings => settings with { AnimateBackground = !settings.AnimateBackground }, icon: "Pantalla");
        AddSettingsChoice(page, "background-intensity", "Intensidad del fondo", "Ajusta cuánto destaca el fondo ambiental detrás de la interfaz.",
            LocalizationService.Translate(_ambientIntensity switch { "subtle" => "Discreta", "intense" => "Intensa", _ => "Normal" }),
            "Pantalla", [("subtle", "Discreta"), ("normal", "Normal"), ("intense", "Intensa")], async value =>
            {
                try { await _store.SetPreferenceAsync("controller.background.intensity", value); _ambientIntensity = value; UpdateAmbientBackground(); return true; }
                catch (Exception error) { Fail(error); return false; }
            }, selectedId: _ambientIntensity);
        AddSettingsChoice(page, "background-particles", "Partículas del fondo", "Reduce o elimina las partículas decorativas.",
            LocalizationService.Translate(_ambientVisual.ParticleDensity switch { 0 => "Ninguna", < .75 => "Reducidas", _ => "Normales" }),
            "Pantalla", [("none", "Ninguna"), ("reduced", "Reducidas"), ("normal", "Normales")], async value =>
            {
                try
                {
                    await _store.SetPreferenceAsync("controller.background.particles", value);
                    _ambientVisual.ParticleDensity = value switch { "none" => 0, "reduced" => .5, _ => 1 };
                    UpdateAmbientBackground();
                    return true;
                }
                catch (Exception error) { Fail(error); return false; }
            }, selectedId: _ambientVisual.ParticleDensity switch { 0 => "none", < .75 => "reduced", _ => "normal" });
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
        AddSettingsRow(page, "change-controller", "Cambiar mando activo", "Pulsa un botón en el mando que quieres utilizar.", "Mando", null, null,
            () => { _input.ReleaseDevice(); _notice.Text = LocalizationService.Translate("Suelta los botones y pulsa uno en el mando que quieras usar."); Render(); FocusSettingsElement("active-controller"); });
        AddSettingsChoice(page, "button-labels", "Símbolos de botones", "Elige los símbolos que se muestran en las indicaciones.",
            LocalizationService.Translate(_labels switch { "xbox" => "Xbox", "playstation" => "PlayStation", _ => "Automático" }), "Mando", [
                ("automatic", "Automático"), ("xbox", "Xbox"), ("playstation", "PlayStation")], async value =>
            {
                if (!await SaveControllerPreferenceAsync("controller.labels", value, settings => settings)) return false;
                _labels = NormalizeControllerLabels(value);
                UpdateControllerHints(browser: _screen is "Navegador" or "Tiendas");
                return true;
            }, selectedId: _labels);
        AddSettingsChoice(page, "navigation-repeat", "Repetición de navegación", "Controla la rapidez al mantener una dirección pulsada.",
            RepeatLabel(_accessibilitySettings.NavigationRepeat), "Mando", [
                ("none", "Sin repetición"), ("slow", "Lenta"), ("normal", "Normal"), ("fast", "Rápida")], async value =>
            {
                var repeat = ConsoleAccessibilitySettings.ParseRepeat(value);
                if (await SaveControllerPreferenceAsync(ConsoleAccessibilitySettings.NavigationRepeatKey, value,
                    settings => settings with { NavigationRepeat = repeat })) _input.NavigationRepeat = repeat;
                else return false;
                return true;
            }, selectedId: ConsoleAccessibilitySettings.RepeatValue(_accessibilitySettings.NavigationRepeat));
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
            UpdateControllerHints(browser: _screen is "Navegador" or "Tiendas");
        }));
    }

    private void BuildLibrarySettings(Panel page)
    {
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
        AddSettingsToggle(page, "partial-support", "Incluir juegos con soporte parcial", "Incluye juegos cuya compatibilidad con mando está confirmada como parcial.",
            _partial, "controller.partial", settings => settings, async value =>
            {
                if (!await SaveControllerPreferenceAsync("controller.partial", value ? "true" : "false", settings => settings)) return false;
                _partial = value;
                return true;
            }, icon: "Biblioteca");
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
            }, icon: "Ajustes");
        AddSettingsChoice(page, "language", "Idioma de la aplicación", "Cambia el idioma de LauncherLess.",
            LocalizationService.Languages.FirstOrDefault(option => option.Code == LocalizationService.CurrentCode)?.NativeName ?? "English",
            "Ajustes", LocalizationService.Languages.Select(option => (option.Code, option.NativeName)).ToArray(), async value =>
            {
                if (string.Equals(value, LocalizationService.CurrentCode, StringComparison.OrdinalIgnoreCase)) return true;
                var previous = LocalizationService.CurrentCode;
                LocalizationService.SetLanguage(value);
                try { await _store.SetPreferenceAsync(LocalizationService.PreferenceKey, LocalizationService.CurrentCode); return true; }
                catch { LocalizationService.SetLanguage(previous); throw; }
            }, selectedId: LocalizationService.CurrentCode);
        AddSettingsRow(page, "desktop-settings", "Ajustes avanzados en escritorio", "Abre los ajustes completos de LauncherLess.", "Ajustes", null, null, () => _desktop(2));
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

    private Task<bool> SaveHomeBackgroundModeAsync(string value)
    {
        var mode = value is "ambient" or "solid" ? value : "game";
        return SaveControllerPreferenceAsync(HomeBackgroundPreferenceKey, mode, settings =>
        {
            _homeBackgroundMode = mode;
            return settings;
        });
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

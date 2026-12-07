using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Metadata;
using LaunchLess.Desktop.Services.Media;
using Microsoft.Win32;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace LaunchLess.Desktop;

public sealed partial class GameEditorWindow : Window
{
    private readonly LibraryStore _store;
    private readonly Game _game;
    private readonly GameMetadataService _metadata;
    private readonly LibraryOperationGate _gate;
    private readonly MediaWorkQueue? _mediaJobs;
    private readonly Services.Emulation.RetroAchievementsHashIndexService? _raHashIndex;
    private readonly TextBox _title = Input(), _platform = Input(), _tags = Input(), _newCollection = Input();
    private readonly CheckBox _favorite = new() { Content = LocalizationService.Translate("Favorito") }, _hidden = new() { Content = LocalizationService.Translate("Oculto") };
    private readonly ComboBox _completionStatus = new() { Width = 240, HorizontalAlignment = HorizontalAlignment.Left, DisplayMemberPath = "Label", SelectedValuePath = "Id" };
    private readonly List<(SidebarCollection Collection, CheckBox Toggle)> _collections = [];
    private readonly List<(GameCopy Copy, TextBox Path, TextBox Arguments, TextBox Directory, TextBox Rom)> _routes = [];
    private readonly Dictionary<GameMetadataField, TextBox> _fields = [];
    private readonly Dictionary<GameMetadataField, string> _originalFields = [];
    private readonly Dictionary<MetadataImageRole, MetadataImageEdit> _images = [];
    private readonly StackPanel _metadataPanel = new(), _organization = new(), _launchToolsPanel = new();
    private Image? _backgroundPreviewImage;
    private Border? _backgroundPreviewScrim;
    private Slider? _backgroundFocusX;
    private Slider? _backgroundFocusY;
    private Slider? _backgroundZoom;
    private Slider? _backgroundScrim;
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 8) };
    private readonly Button _save = new() { Content = LocalizationService.Translate("Guardar cambios"), IsDefault = true };
    private bool _saving;
    private readonly List<(GameCopy Copy, ComboBox Support)> _controllerSupport = [];
    private readonly CancellationTokenSource _windowCancellation = new();
    public bool OrganizeCopiesRequested { get; private set; }

    public GameEditorWindow(LibraryStore store, Game game, GameMetadataService metadata, LibraryOperationGate gate,
        MediaWorkQueue? mediaJobs = null, Services.Emulation.RetroAchievementsHashIndexService? raHashIndex = null)
    {
        _store = store; _game = game; _metadata = metadata; _gate = gate; _mediaJobs = mediaJobs; _raHashIndex = raHashIndex;
        Title = LocalizationService.Translate("Editar · ") + game.Title; Width = 780; Height = 760; MinWidth = 590; MinHeight = 480;
        ResizeMode = ResizeMode.CanResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SetResourceReference(BackgroundProperty, "CanvasBrush"); SetResourceReference(ForegroundProperty, "TextBrush");
        var body = new DockPanel { Margin = new Thickness(22) }; body.SetResourceReference(Panel.BackgroundProperty, "CanvasBrush");
        Content = body;
        DialogWindowAppearance.UseTitleBar(this, allowMinimize: true, allowMaximize: true);
        var actions = new DockPanel { Margin = new Thickness(0, 14, 0, 0) }; DockPanel.SetDock(actions, Dock.Bottom); body.Children.Add(actions);
        System.Windows.Automation.AutomationProperties.SetLiveSetting(_status, System.Windows.Automation.AutomationLiveSetting.Polite);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        _save.SetResourceReference(StyleProperty, "PrimaryButton");
        _save.Click += async (_, _) => await SaveAsync(false);
        var cancel = ActionButton("Cerrar", () => { Close(); return Task.CompletedTask; });
        cancel.IsCancel = true;
        _save.Margin = new Thickness(0, cancel.Margin.Top, 0, cancel.Margin.Bottom);
        buttons.Children.Add(cancel); buttons.Children.Add(_save); DockPanel.SetDock(buttons, Dock.Right); actions.Children.Add(buttons); actions.Children.Add(_status);
        var heading = new TextBlock { Text = LocalizationService.Translate("Editar juego"), FontSize = 25, Margin = new Thickness(0, 0, 0, 15) };
        DockPanel.SetDock(heading, Dock.Top); body.Children.Add(heading);
        var tabs = new TabControl(); body.Children.Add(tabs);
        var general = new StackPanel(); _title.Text = game.Title; _platform.Text = game.Platform is "Emulación" or "Emulation" ? LocalizationService.Translate("Emulación") : game.Platform; _tags.Text = game.Tags;
        Field(general, "Nombre", _title); Field(general, "Plataforma", _platform); Field(general, "Etiquetas", _tags);
        foreach (var copy in game.Copies.Where(copy => copy.Store is "Equipo" or "Emulador"))
        {
            var path = Input(copy.LaunchTarget); var args = Input(copy.Arguments); var directory = Input(copy.WorkingDirectory); var rom = Input(copy.Store == "Emulador" ? copy.ExternalId : "");
            var routes = new StackPanel(); Field(routes, "Ejecutable", path); Field(routes, "Argumentos", args); Field(routes, "Carpeta de inicio", directory);
            if (copy.Store == "Emulador") Field(routes, "ROM", rom);
            general.Children.Add(new Expander { Header = copy.DisplayLabel + " · " + copy.LaunchTarget, Content = routes, Margin = new Thickness(0, 12, 0, 8) });
            _routes.Add((copy, path, args, directory, rom));
        }
        if (_routes.Count == 0) general.Children.Add(Label("Las rutas y las identidades de tienda se gestionan desde su cliente."));
        tabs.Items.Add(Tab("Información y rutas", general)); tabs.Items.Add(Tab("Metadatos e imágenes", _metadataPanel)); tabs.Items.Add(Tab("Organización y copias", _organization)); tabs.Items.Add(Tab(LocalizationService.TranslateKey("LaunchToolsTabTitle"), _launchToolsPanel));
        _favorite.IsChecked = game.IsFavorite; _hidden.IsChecked = game.IsHidden;
        _completionStatus.ItemsSource = GameCompletionStatus.AllIds
            .Select(id => new LocalizedOption(id, GameCompletionStatus.TranslateLabel(id))).ToArray();
        _completionStatus.SelectedValue = GameCompletionStatus.Normalize(game.CompletionStatus);
        _organization.Children.Add(_favorite); _organization.Children.Add(_hidden);
        Field(_organization, LocalizationService.TranslateKey("CompletionStatusLabel"), _completionStatus);
        _organization.Children.Add(Label("Categorías"));
        Loaded += async (_, _) =>
        {
            _save.IsEnabled = false;
            try
            {
                foreach (var collection in await _store.GetSidebarCollectionsAsync())
                {
                    var toggle = new CheckBox { Content = collection.Name, IsChecked = collection.GameIds.Contains(game.Id), Margin = new Thickness(0, 5, 0, 5) };
                    _collections.Add((collection, toggle)); _organization.Children.Add(toggle);
                }
                Field(_organization, "Nueva categoría", _newCollection);
                _organization.Children.Add(Label("Copias disponibles"));
                foreach (var copy in game.Copies) _organization.Children.Add(Label(copy.DisplayLabel + " · " + copy.LaunchDescription));
                _organization.Children.Add(ActionButton("Guardar y organizar copias…", () => SaveAsync(true)));
                await LoadMetadataAsync();
                await LoadLaunchToolsAsync();
                foreach (var emuCopy in game.Copies.Where(c => c.Store == "Emulador"))
                {
                    var romMeta = await _store.GetRomCopyMetadataAsync(emuCopy.Id, _windowCancellation.Token);
                    await AddEmulatedLaunchSettingsAsync(general, emuCopy, romMeta?.SystemKey);
                    var raTarget = await _store.GetRetroAchievementsTargetForCopyAsync(emuCopy.Id, _windowCancellation.Token);
                    var raBox = new StackPanel { Margin = new Thickness(0, 8, 0, 8) };
                    var raSummary = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6) };
                    void UpdateRaSummary(Models.Emulation.RomCopyMetadata? meta, Models.Achievements.AchievementTarget? target)
                    {
                        var sysText = Services.Emulation.EmulationSystemCatalog.FindByKey(meta?.SystemKey)?.DisplayName ?? _game.Platform;
                        var hashText = string.IsNullOrWhiteSpace(meta?.RomHash)
                            ? LocalizationService.Translate("Sin hash rcheevos calculado")
                            : $"{meta.RomHash} ({meta.RomHashAlgorithm})";
                        var linkText = target is not null
                            ? LocalizationService.Format("RetroAchievements: {0} (ID {1} · {2})", target.Title ?? target.ExternalTitleId, target.ExternalTitleId, meta?.RaMatchState ?? "Vinculado")
                            : LocalizationService.Translate("RetroAchievements: Sin vinculación activa");
                        raSummary.Text = $"{sysText} · {linkText}\nHash: {hashText}";
                    }
                    UpdateRaSummary(romMeta, raTarget);
                    raBox.Children.Add(raSummary);
                    var raActions = new WrapPanel();
                    raActions.Children.Add(ActionButton("Vincular / cambiar en RetroAchievements…", async () =>
                    {
                        var linkDialog = new RetroAchievementsLinkWindow(
                            _store, emuCopy.Id, _game.Title, romMeta?.RaConsoleId ?? 0, _raHashIndex)
                        { Owner = this };
                        if (linkDialog.ShowDialog() == true && linkDialog.BindingChanged)
                        {
                            romMeta = await _store.GetRomCopyMetadataAsync(emuCopy.Id, _windowCancellation.Token);
                            raTarget = await _store.GetRetroAchievementsTargetForCopyAsync(emuCopy.Id, _windowCancellation.Token);
                            UpdateRaSummary(romMeta, raTarget);
                            _status.Text = LocalizationService.Translate("Vinculación de RetroAchievements actualizada.");
                        }
                    }));
                    raActions.Children.Add(ActionButton("Desvincular RA", async () =>
                    {
                        await _store.UnbindRomRetroAchievementsAsync(emuCopy.Id, _windowCancellation.Token);
                        romMeta = await _store.GetRomCopyMetadataAsync(emuCopy.Id, _windowCancellation.Token);
                        raTarget = await _store.GetRetroAchievementsTargetForCopyAsync(emuCopy.Id, _windowCancellation.Token);
                        UpdateRaSummary(romMeta, raTarget);
                        _status.Text = LocalizationService.Translate("Vinculación de RetroAchievements eliminada.");
                    }));
                    raBox.Children.Add(raActions);
                    general.Children.Add(new Expander { Header = LocalizationService.Translate("Identificación de ROM y RetroAchievements"), Content = raBox, IsExpanded = true, Margin = new Thickness(0, 6, 0, 8) });
                }
                general.Children.Add(Label("Compatibilidad de mando por copia (Emulador: confirma también su configuración)"));
                foreach (var copy in game.Copies)
                {
                    var choices = new[] { "Automática", "Completa (configuración verificada)", "Parcial", "Sin soporte", "Desconocida" }
                        .Select(LocalizationService.Translate).ToArray();
                    var saved = await _store.GetPreferenceAsync(ControllerLibraryService.OverrideKey(copy));
                    var selector = new ComboBox { ItemsSource = choices, SelectedIndex = saved switch { "Full" => 1, "Partial" => 2, "Unsupported" => 3, "Unknown" => 4, _ => 0 } };
                    Field(general, LocalizationService.Format("{0} · mando", copy.DisplayLabel), selector); _controllerSupport.Add((copy, selector));
                }
                _save.IsEnabled = true;
            }
            catch (Exception error) { _status.Text = LocalizationService.Translate(error.Message); }
        };
        Closing += (_, e) => { if (_saving) e.Cancel = true; };
        Closed += (_, _) => { _windowCancellation.Cancel(); _windowCancellation.Dispose(); };
    }
    private async Task LoadMetadataAsync()
    {
        var windowToken = _windowCancellation.Token;
        var snapshot = await _metadata.GetSnapshotAsync(_game.Id);
        _metadataPanel.Children.Clear(); _fields.Clear(); _originalFields.Clear();
        foreach (var field in Enum.GetValues<GameMetadataField>())
        {
            var input = Input(snapshot.GetDisplayValue(field));
            if (field == GameMetadataField.Description) { input.AcceptsReturn = true; input.Height = 130; input.TextWrapping = TextWrapping.Wrap; input.VerticalContentAlignment = VerticalAlignment.Top; }
            _fields[field] = input; _originalFields[field] = input.Text;
            Field(_metadataPanel, FieldName(field), input);
        }
        foreach (var role in Enum.GetValues<MetadataImageRole>())
        {
            var roleName = role switch { MetadataImageRole.Cover => "Carátula", MetadataImageRole.Background => "Fondo", MetadataImageRole.Logo => "Logo", _ => "Icono" };
            var path = new TextBlock { Text = snapshot.Images.TryGetValue(role, out var image) ? image.LocalPath : LocalizationService.Translate("Sin imagen manual"), TextWrapping = TextWrapping.Wrap };
            _metadataPanel.Children.Add(Label(roleName)); _metadataPanel.Children.Add(path);
            if (role == MetadataImageRole.Background)
            {
                var presentation = snapshot.Images.TryGetValue(role, out var savedBackground)
                    ? SafePresentation(savedBackground.Presentation)
                    : MetadataImagePresentation.Standard;
                var previewGrid = new Grid();
                _backgroundPreviewImage = new Image { Stretch = Stretch.UniformToFill, RenderTransformOrigin = new Point(presentation.FocusX, presentation.FocusY), RenderTransform = new ScaleTransform(presentation.Zoom, presentation.Zoom) };
                previewGrid.Children.Add(_backgroundPreviewImage);
                _backgroundPreviewScrim = new Border { Background = Brushes.Black, Opacity = presentation.Scrim, IsHitTestVisible = false };
                previewGrid.Children.Add(_backgroundPreviewScrim);
                var preview = new Border { Height = 170, Margin = new Thickness(0, 0, 0, 12), BorderThickness = new Thickness(1), Child = previewGrid, ClipToBounds = true };
                preview.SetResourceReference(BackgroundProperty, "RaisedBrush");
                preview.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
                _metadataPanel.Children.Add(preview);
                _backgroundFocusX = CreatePresentationSlider(0, 1, presentation.FocusX);
                Field(_metadataPanel, "Centro horizontal", _backgroundFocusX);
                _backgroundFocusY = CreatePresentationSlider(0, 1, presentation.FocusY);
                Field(_metadataPanel, "Centro vertical", _backgroundFocusY);
                _backgroundZoom = CreatePresentationSlider(1, 3, presentation.Zoom);
                Field(_metadataPanel, "Ampliación", _backgroundZoom);
                _backgroundScrim = CreatePresentationSlider(0, .8, presentation.Scrim);
                Field(_metadataPanel, "Sombreado", _backgroundScrim);
                var hasExistingImage = savedBackground is not null;
                foreach (var slider in new[] { _backgroundFocusX, _backgroundFocusY, _backgroundZoom, _backgroundScrim })
                    if (slider is not null) slider.IsEnabled = hasExistingImage;
                var selectedPath = savedBackground?.LocalPath ?? _game.MetadataBackgroundPath;
                SetBackgroundPreview(selectedPath);
                RoutedPropertyChangedEventHandler<double> presentationChanged = (_, _) =>
                {
                    var edit = _images.GetValueOrDefault(MetadataImageRole.Background);
                    if (edit?.Action == MetadataChangeAction.Clear) return;
                    var current = CurrentBackgroundPresentation();
                    if (edit?.Action == MetadataChangeAction.Set)
                        _images[MetadataImageRole.Background] = edit with { Presentation = current };
                    else
                        _images[MetadataImageRole.Background] = new MetadataImageEdit(MetadataChangeAction.Keep, Presentation: current);
                    if (_backgroundPreviewImage is not null)
                    {
                        _backgroundPreviewImage.RenderTransformOrigin = new Point(current.FocusX, current.FocusY);
                        _backgroundPreviewImage.RenderTransform = new ScaleTransform(current.Zoom, current.Zoom);
                    }
                    if (_backgroundPreviewScrim is not null) _backgroundPreviewScrim.Opacity = current.Scrim;
                };
                _backgroundFocusX.ValueChanged += presentationChanged;
                _backgroundFocusY.ValueChanged += presentationChanged;
                _backgroundZoom.ValueChanged += presentationChanged;
                _backgroundScrim.ValueChanged += presentationChanged;
            }
            var buttons = new WrapPanel();
            buttons.Children.Add(ActionButton("Elegir archivo…", () =>
            {
                var picker = new OpenFileDialog { Filter = $"{LocalizationService.Translate("Imágenes")}|*.png;*.jpg;*.jpeg;*.bmp;*.gif", CheckFileExists = true };
                if (picker.ShowDialog(this) == true)
                {
                    var presentationForImage = role == MetadataImageRole.Background ? CurrentBackgroundPresentation() : (MetadataImagePresentation?)null;
                    _images[role] = new MetadataImageEdit(MetadataChangeAction.Set, LocalPath: picker.FileName, Presentation: presentationForImage);
                    path.Text = picker.FileName;
                    if (role == MetadataImageRole.Background)
                    {
                        foreach (var slider in new[] { _backgroundFocusX, _backgroundFocusY, _backgroundZoom, _backgroundScrim })
                            if (slider is not null) slider.IsEnabled = true;
                        SetBackgroundPreview(picker.FileName);
                    }
                }
                return Task.CompletedTask;
            }));
            buttons.Children.Add(ActionButton("Quitar imagen manual", () =>
            {
                _images[role] = new(MetadataChangeAction.Clear);
                path.Text = LocalizationService.Translate("Se quitará la imagen manual");
                if (role == MetadataImageRole.Background)
                {
                    foreach (var slider in new[] { _backgroundFocusX, _backgroundFocusY, _backgroundZoom, _backgroundScrim })
                        if (slider is not null) slider.IsEnabled = false;
                    SetBackgroundPreview(null);
                }
                return Task.CompletedTask;
            }));
            _metadataPanel.Children.Add(buttons);
        }
        var catalog = new MediaCatalogService(_store, jobs: _mediaJobs);
        var sources = await catalog.GetSourcesAsync(_game.Id, windowToken);
        var media = await catalog.GetPageAsync(_game.Id, 0, 101, windowToken);
        windowToken.ThrowIfCancellationRequested();
        _metadataPanel.Children.Add(Label("Fuentes de medios"));
        if (snapshot.Associations.Count == 0) _metadataPanel.Children.Add(Label("Sin asociación aprobada"));
        foreach (var association in snapshot.Associations.Values.OrderBy(item => item.Provider, StringComparer.OrdinalIgnoreCase))
            _metadataPanel.Children.Add(Label($"{association.Provider} · {association.ExternalId}"));
        var steamCopies = _game.Copies.Where(copy => copy.Store == "Steam" && !string.IsNullOrWhiteSpace(copy.ExternalId)).ToArray();
        if (steamCopies.Length > 0)
        {
            var steamSource = sources.FirstOrDefault(source => source.Provider == "Steam");
            var choices = steamCopies.Select(copy => new MediaSourceChoice(copy,
                copy.DisplayLabel + " · " + (string.IsNullOrWhiteSpace(copy.SourceTitle) ? _game.Title : copy.SourceTitle) + " · " + copy.ExternalId)).ToArray();
            var selector = new ComboBox { ItemsSource = choices, DisplayMemberPath = nameof(MediaSourceChoice.Label),
                SelectedItem = choices.FirstOrDefault(choice => choice.Copy.ExternalId == steamSource?.ExternalProductId) ?? choices[0] };
            System.Windows.Automation.AutomationProperties.SetName(selector, LocalizationService.Translate("Fuente Steam para medios"));
            Field(_metadataPanel, "Fuente Steam para medios", selector);
            _metadataPanel.Children.Add(Label("La fuente se guarda al pulsar el botón y se usa para futuras consultas."));
            _metadataPanel.Children.Add(ActionButton("Guardar fuente Steam", async () =>
            {
                if (selector.SelectedItem is not MediaSourceChoice choice) return;
                await catalog.SetSourceAsync(_game.Id, "Steam", choice.Copy.ExternalId, windowToken);
                _status.Text = LocalizationService.Translate("Fuente Steam guardada.");
            }));
        }
        _metadataPanel.Children.Add(Label("Medios asociados"));
        if (media.Count == 0) _metadataPanel.Children.Add(Label("Sin medios asociados."));
        foreach (var entry in media.Take(100))
        {
            var description = LocalizationService.Translate(MediaKindLabel(entry.Asset.Kind)) + " · " + entry.Link.Provider + " · "
                + entry.Link.ExternalProductId + " · " + LocalizationService.Translate(MediaAvailabilityLabel(entry.Asset.Availability))
                + (entry.Link.IsPinned ? " · " + LocalizationService.Translate("Fijado") : "");
            _metadataPanel.Children.Add(Label(description));
            if (!string.IsNullOrWhiteSpace(entry.Asset.LocalPath))
                _metadataPanel.Children.Add(Label(LocalizationService.Translate("Ubicación") + ": " + entry.Asset.LocalPath));
        }
        if (media.Count > 100) _metadataPanel.Children.Add(Label("Se muestran los primeros 100 medios."));
        _metadataPanel.Children.Add(ActionButton("Buscar datos e imágenes del proveedor…", async () =>
        {
            if (!DialogService.Confirm(this, "La búsqueda tiene su propia vista previa y guardado. Se descartarán los cambios de metadatos que aún no hayas guardado en este editor. ¿Continuar?", "Buscar metadatos", "Buscar metadatos")) return;
            new MetadataManagerWindow(_store, _metadata, _game.Id, singleGame: true) { Owner = this }.ShowDialog();
            _images.Clear(); await LoadMetadataAsync();
        }));
    }

    private sealed record EmulationChoice(long? Id, string Label);

    private async Task AddEmulatedLaunchSettingsAsync(StackPanel parent, GameCopy copy, string? systemKey)
    {
        var ct = _windowCancellation.Token;
        var profiles = await _store.GetEmulatorProfilesAsync(ct);
        var discs = await _store.GetRomDiscEntriesAsync(copy.Id, ct);
        var extras = await _store.GetRomGameExtrasAsync(copy.Id, ct);
        var config = new StackPanel();
        var profileOptions = new[] { new EmulationChoice(null, LocalizationService.Translate("Heredar de la copia importada")) }
            .Concat(profiles.Where(item => item.IsEnabled && (string.IsNullOrEmpty(item.SystemKey) || string.IsNullOrEmpty(systemKey)
                || string.Equals(item.SystemKey, systemKey, StringComparison.OrdinalIgnoreCase)
                || item.Id == extras?.OverrideEmulatorProfileId)).Select(item => new EmulationChoice(item.Id, item.Name))).ToArray();
        var profileSelector = new ComboBox
        {
            ItemsSource = profileOptions, DisplayMemberPath = nameof(EmulationChoice.Label),
            SelectedItem = profileOptions.FirstOrDefault(item => item.Id == extras?.OverrideEmulatorProfileId) ?? profileOptions[0]
        };
        Field(config, "Perfil de emulador para esta copia", profileSelector);

        var overrideArgsBox = new TextBox { Text = extras?.OverrideArguments ?? "", MinHeight = 32, VerticalContentAlignment = VerticalAlignment.Center };
        Field(config, "Argumentos personalizados (opcional, usa {rom})", overrideArgsBox);

        var manualBox = new TextBox { Text = extras?.ManualPdfPath ?? "", MinHeight = 32, VerticalContentAlignment = VerticalAlignment.Center };
        AddLocalPathPicker(config, "Manual PDF local (opcional)", manualBox, "Documentos PDF (*.pdf)|*.pdf|Todos (*.*)|*.*",
            extraButtonLabel: "Abrir manual",
            extraAction: () =>
            {
                var pdf = !string.IsNullOrWhiteSpace(manualBox.Text) ? manualBox.Text.Trim()
                    : Services.Emulation.RomManualService.FindLocalManualPdf(copy.ExternalId, _game.Title);
                if (string.IsNullOrWhiteSpace(pdf) || !File.Exists(pdf))
                {
                    _status.Text = LocalizationService.Translate("No se encontró ningún manual PDF local para este juego.");
                    return;
                }
                new RomManualViewerWindow(this, pdf, _game.Title).ShowDialog();
            });

        var videoSnapBox = new TextBox { Text = extras?.VideoSnapPath ?? "", MinHeight = 32, VerticalContentAlignment = VerticalAlignment.Center };
        AddLocalPathPicker(config, "Video Snap local (.mp4/.webm, opcional)", videoSnapBox, "Vídeos (*.mp4;*.webm;*.mkv)|*.mp4;*.webm;*.mkv|Todos (*.*)|*.*");

        var bezelBox = new TextBox { Text = extras?.BezelPath ?? "", MinHeight = 32, VerticalContentAlignment = VerticalAlignment.Center };
        AddLocalPathPicker(config, "Bezel / marco de pantalla (.png/.cfg, opcional)", bezelBox, "Overlays / Imágenes (*.cfg;*.png)|*.cfg;*.png|Todos (*.*)|*.*");
        var bundledBezels = Services.Emulation.RetroArchShaderCatalogService.DiscoverAvailableBezels(appBaseDir: AppContext.BaseDirectory);
        if (bundledBezels.Count > 0)
        {
            var bezelPresets = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
            foreach (var b in bundledBezels)
            {
                var bezelOption = b;
                bezelPresets.Children.Add(ActionButton(bezelOption.DisplayName, () =>
                {
                    bezelBox.Text = bezelOption.FullPath;
                    return Task.CompletedTask;
                }));
            }
            config.Children.Add(bezelPresets);
        }

        var discOptions = new[] { new EmulationChoice(null, LocalizationService.Translate("Automático (lista multidisco si existe)")) }
            .Concat(discs.Select(disc => new EmulationChoice(disc.DiscNumber, $"{disc.Label} · {Path.GetFileName(disc.DiscPath)}"))).ToArray();
        var discSelector = new ComboBox
        {
            ItemsSource = discOptions, DisplayMemberPath = nameof(EmulationChoice.Label),
            SelectedItem = discOptions.FirstOrDefault(item => item.Id == extras?.PreferredDiscNumber) ?? discOptions[0]
        };
        if (discs.Count > 0) Field(config, "Disco para el próximo arranque", discSelector);

        var actionsRow = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        actionsRow.Children.Add(ActionButton("Guardar preferencias de esta copia", async () =>
        {
            var profileId = (profileSelector.SelectedItem as EmulationChoice)?.Id;
            var disc = (discSelector.SelectedItem as EmulationChoice)?.Id;
            var current = await _store.GetRomGameExtrasAsync(copy.Id, ct)
                ?? new Models.Emulation.RomGameExtras(copy.Id, null, "", "", "", "", "", null, DateTimeOffset.UtcNow);
            await _store.SaveRomGameExtrasAsync(current with
            {
                OverrideEmulatorProfileId = profileId,
                OverrideArguments = overrideArgsBox.Text.Trim(),
                ManualPdfPath = manualBox.Text.Trim(),
                VideoSnapPath = videoSnapBox.Text.Trim(),
                BezelPath = bezelBox.Text.Trim(),
                PreferredDiscNumber = (int?)disc
            }, ct);
            _status.Text = LocalizationService.Translate("Preferencias de lanzamiento guardadas.");
        }));
        if (discs.Count > 1)
        {
            actionsRow.Children.Add(ActionButton("Generar lista .m3u multidisco", async () =>
            {
                var m3uPath = await Services.Emulation.RomMultiDiscService.GenerateM3uPlaylistAsync(_game.Title, discs, overwrite: false, ct: ct);
                if (string.IsNullOrWhiteSpace(m3uPath))
                {
                    _status.Text = LocalizationService.Translate("No se pudo generar la lista .m3u para esta copia.");
                    return;
                }
                var updatedDiscs = discs.Select(d => d with { M3uPath = m3uPath }).ToArray();
                await _store.SaveRomDiscEntriesAsync(copy.Id, updatedDiscs, ct);
                discs = updatedDiscs;
                _status.Text = LocalizationService.Format("Lista multidisco creada: {0}", Path.GetFileName(m3uPath));
            }));
        }
        config.Children.Add(actionsRow);

        parent.Children.Add(new Expander
        {
            Header = $"{LocalizationService.Translate("Configuración de emulación")} · {Path.GetFileName(copy.ExternalId)}",
            Content = config, Margin = new Thickness(0, 6, 0, 8)
        });
    }

    private void AddLocalPathPicker(StackPanel container, string label, TextBox box, string filter, string? extraButtonLabel = null, Action? extraAction = null)
    {
        var row = new DockPanel();
        if (!string.IsNullOrWhiteSpace(extraButtonLabel) && extraAction is not null)
        {
            var extraBtn = ActionButton(extraButtonLabel, () => { extraAction(); return Task.CompletedTask; });
            extraBtn.Margin = new Thickness(6, 0, 0, 0);
            DockPanel.SetDock(extraBtn, Dock.Right);
            row.Children.Add(extraBtn);
        }
        var browseBtn = ActionButton("Examinar…", () =>
        {
            var picker = new OpenFileDialog { Filter = LocalizationService.Translate(filter), CheckFileExists = true };
            if (picker.ShowDialog(this) == true) box.Text = picker.FileName;
            return Task.CompletedTask;
        });
        browseBtn.Margin = new Thickness(6, 0, 0, 0);
        DockPanel.SetDock(browseBtn, Dock.Right);
        row.Children.Add(browseBtn);
        row.Children.Add(box);
        Field(container, label, row);
    }
    private static string MediaKindLabel(GameMediaKind kind) => kind switch
    {
        GameMediaKind.PromotionalScreenshot => "Captura promocional",
        GameMediaKind.Trailer => "Tráiler",
        GameMediaKind.PersonalScreenshot => "Captura personal",
        _ => "Clip personal"
    };
    private static string MediaAvailabilityLabel(MediaAvailability availability) => availability switch
    {
        MediaAvailability.LocalReady => "Disponible",
        MediaAvailability.RemoteOnly => "Solo remoto",
        MediaAvailability.Missing => "No encontrado",
        _ => "No disponible"
    };
    private sealed record MediaSourceChoice(GameCopy Copy, string Label);

    private static Slider CreatePresentationSlider(double minimum, double maximum, double value)
    {
        var slider = new Slider
        {
            Minimum = minimum, Maximum = maximum, Value = value, TickFrequency = (maximum - minimum) / 100,
            IsMoveToPointEnabled = true, Margin = new Thickness(0, 0, 0, 6), MinWidth = 280
        };
        System.Windows.Automation.AutomationProperties.SetName(slider, LocalizationService.Translate("Ajuste de fondo"));
        return slider;
    }

    private MetadataImagePresentation CurrentBackgroundPresentation() => new MetadataImagePresentation(
        _backgroundFocusX?.Value ?? .5, _backgroundFocusY?.Value ?? .5,
        _backgroundZoom?.Value ?? 1, _backgroundScrim?.Value ?? .35).Validate();

    private void SetBackgroundPreview(string? path)
    {
        if (_backgroundPreviewImage is null) return;
        _backgroundPreviewImage.Source = null;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
        try
        {
            var bitmap = new BitmapImage();
            bitmap.BeginInit(); bitmap.CacheOption = BitmapCacheOption.OnLoad; bitmap.DecodePixelWidth = 640;
            bitmap.UriSource = new Uri(Path.GetFullPath(path)); bitmap.EndInit(); bitmap.Freeze();
            _backgroundPreviewImage.Source = bitmap;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException or UriFormatException) { }
    }

    private static MetadataImagePresentation SafePresentation(MetadataImagePresentation presentation)
    {
        try { return presentation.Validate(); }
        catch (ArgumentOutOfRangeException) { return MetadataImagePresentation.Standard; }
    }

    private async Task SaveAsync(bool organize)
    {
        if (_saving) return;
        _saving = true; _save.IsEnabled = false; IsEnabled = false;
        try
        {
            var pendingOverrides = ValidateAndBuildLaunchOverrides();
            var fields = _fields.Where(pair => pair.Value.Text != _originalFields[pair.Key]).ToDictionary(pair => pair.Key,
                pair => new MetadataFieldEdit(string.IsNullOrWhiteSpace(pair.Value.Text) ? MetadataChangeAction.Clear : MetadataChangeAction.Set, pair.Value.Text));
            var preview = await _metadata.CreateManualPreviewAsync([_game.Id], fields, _images);
            var routes = _routes.Where(row => row.Path.Text != row.Copy.LaunchTarget || row.Arguments.Text != row.Copy.Arguments || row.Directory.Text != row.Copy.WorkingDirectory || row.Copy.Store == "Emulador" && row.Rom.Text != row.Copy.ExternalId)
                .Select(row => new LocalCopyUpdate(row.Copy.Id, row.Path.Text.Trim(), row.Arguments.Text, row.Directory.Text.Trim(), row.Rom.Text.Trim())).ToArray();
            var platform = _platform.Text.Trim();
            if (string.Equals(platform, LocalizationService.Translate("Emulación"), StringComparison.OrdinalIgnoreCase)) platform = "Emulación";
            var completionStatus = _completionStatus.SelectedValue as string ?? GameCompletionStatus.None;
            var update = new GameDetailsUpdate(_game.Id, _title.Text, platform, _tags.Text, _favorite.IsChecked == true, _hidden.IsChecked == true,
                _collections.Where(row => row.Toggle.IsChecked == true).Select(row => row.Collection.Id).ToArray(), string.IsNullOrWhiteSpace(_newCollection.Text) ? [] : [_newCollection.Text], routes, completionStatus);
            await using (await _gate.EnterAsync())
            {
                await _store.SaveGameDetailsAsync(update);
                if (pendingOverrides is not null)
                    await _store.SaveGameLaunchOverridesAsync(pendingOverrides, _windowCancellation.Token);
            }
            var savedGame = (await _store.GetGamesAsync("", _hidden.IsChecked == true ? "hidden" : "all", LibraryStore.AllCollectionsId)).First(game => game.Id == _game.Id);
            foreach (var (copy, selector) in _controllerSupport)
            {
                var updatedCopy = savedGame.Copies.FirstOrDefault(candidate => candidate.Id == copy.Id) ?? copy;
                var key = ControllerLibraryService.OverrideKey(updatedCopy);
                if (key != ControllerLibraryService.OverrideKey(copy)) await _store.DeletePreferencesAsync([ControllerLibraryService.OverrideKey(copy)]);
                if (selector.SelectedIndex == 0) await _store.DeletePreferencesAsync([key]);
                else await _store.SetPreferenceAsync(key, selector.SelectedIndex switch { 1 => "Full", 2 => "Partial", 3 => "Unsupported", _ => "Unknown" });
            }
            if (preview.ChangedGameCount > 0)
            {
                var result = await _metadata.ApplyPreviewAsync(preview);
                if (result.Items.Any(item => item.State is not (MetadataApplyState.Applied or MetadataApplyState.Unchanged)))
                    throw new InvalidOperationException(LocalizationService.Translate("La información general está guardada. No se aplicaron todos los metadatos; revisa los cambios y vuelve a intentarlo."));
            }
            OrganizeCopiesRequested = organize; _saving = false; DialogResult = true;
        }
        catch (Exception error) { _status.Text = LocalizationService.Translate(error.Message); }
        finally { _saving = false; _save.IsEnabled = true; IsEnabled = true; }
    }
    private static TextBox Input(string value = "") => new() { Text = value, Margin = new Thickness(0, 3, 0, 10) };
    private static TextBlock Label(string value) => new() { Text = LocalizationService.Translate(value), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 7, 0, 4) };
    private static void Field(Panel panel, string label, UIElement input) { panel.Children.Add(Label(label)); panel.Children.Add(input); }
    private static TabItem Tab(string name, UIElement content) => new() { Header = LocalizationService.Translate(name), Content = new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(4, 12, 4, 0) } };
    private Button ActionButton(string text, Func<Task> action)
    {
        var button = new Button { Content = LocalizationService.Translate(text), Margin = new Thickness(0, 6, 8, 4), HorizontalAlignment = HorizontalAlignment.Left };
        button.SetResourceReference(StyleProperty, "SecondaryButton");
        button.Click += async (_, _) => { try { button.IsEnabled = false; await action(); } catch (Exception error) { _status.Text = LocalizationService.Translate(error.Message); } finally { button.IsEnabled = true; } };
        return button;
    }
    private static string FieldName(GameMetadataField field) => field switch
    {
        GameMetadataField.Description => "Descripción", GameMetadataField.ReleaseDate => "Lanzamiento (aaaa-mm-dd)", GameMetadataField.Genres => "Géneros",
        GameMetadataField.Developers => "Desarrolladores", GameMetadataField.Publishers => "Editoras", GameMetadataField.UserRating => "Tu valoración / 10", _ => "Valoración del proveedor / 100"
    };
}

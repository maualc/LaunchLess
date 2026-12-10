using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.ViewModels;

namespace LaunchLess.Desktop;

/// <summary>
/// Themed Desktop saved filter preset manager (v2 with full v1 backward compatibility, dynamic provider list,
/// pin/reorder controls, and live match count preview).
/// </summary>
public sealed class SavedFiltersWindow : Window
{
    public SavedFiltersWindow(LibraryStore store, MainViewModel vm)
    {
        Title = LocalizationService.Translate("Filtros guardados");
        var area = SystemParameters.WorkArea;
        Width = Math.Min(680, area.Width);
        Height = Math.Min(780, area.Height);
        MinWidth = Math.Min(460, Width);
        MinHeight = Math.Min(360, Height);
        MaxWidth = area.Width;
        MaxHeight = area.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.CanResizeWithGrip;
        SetResourceReference(BackgroundProperty, "CanvasBrush");
        SetResourceReference(ForegroundProperty, "TextBrush");

        var panel = new StackPanel();
        Content = new ScrollViewer
        {
            Content = panel,
            Margin = new Thickness(24),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        DialogWindowAppearance.UseTitleBar(this);

        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 8) };
        status.SetResourceReference(TextBlock.ForegroundProperty, "ErrorBrush");
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Assertive);

        Button ActionButton(string text, bool primary = false, bool translate = true)
        {
            var button = new Button
            {
                Content = translate ? LocalizationService.Translate(text) : text,
                Margin = new Thickness(0, 5, 8, 0),
                Padding = new Thickness(10, 6, 10, 6),
                MinHeight = 34
            };
            button.SetResourceReference(StyleProperty, primary ? "PrimaryButton" : "SecondaryButton");
            return button;
        }

        void Label(string text, bool isKey = false) =>
            panel.Children.Add(new TextBlock
            {
                Text = isKey ? LocalizationService.TranslateKey(text) : LocalizationService.Translate(text),
                Margin = new Thickness(0, 10, 0, 4),
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold
            });

        async Task Load(LibraryFilterPreset? editing = null)
        {
            panel.Children.Clear();
            status.Text = "";
            panel.Children.Add(status);

            var (presets, sidebarCollections) = await Task.Run(async () =>
            {
                var loadedPresets = await LibraryFilterPresetStore.LoadCustomAsync(store);
                var loadedCollections = await store.GetSidebarCollectionsAsync();
                return (loadedPresets, loadedCollections);
            });

            if (presets.Count > 0)
            {
                for (var idx = 0; idx < presets.Count; idx++)
                {
                    var preset = presets[idx];
                    var presetIndex = idx;
                    var card = new Border
                    {
                        Margin = new Thickness(0, 0, 0, 10),
                        Padding = new Thickness(12, 10, 12, 10),
                        CornerRadius = new CornerRadius(6),
                        BorderThickness = new Thickness(1)
                    };
                    card.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
                    card.SetResourceReference(Border.BorderBrushProperty, "LineBrush");

                    var row = new StackPanel();
                    var name = new TextBox { Text = preset.Name, MinHeight = 34 };
                    row.Children.Add(name);

                    var matchInfo = new TextBlock
                    {
                        Text = LocalizationService.FormatKey("SavedFilterMatchCount", vm.EvaluatePresetMatchCount(preset))
                            + (preset.IsPinned ? " · " + LocalizationService.TranslateKey("SavedFilterPinnedBadge") : ""),
                        FontSize = 11.5,
                        Margin = new Thickness(0, 4, 0, 2)
                    };
                    matchInfo.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
                    row.Children.Add(matchInfo);

                    var actions = new WrapPanel();
                    row.Children.Add(actions);

                    void Add(string text, Func<Task> action, bool translate = true)
                    {
                        var button = ActionButton(text, translate: translate);
                        button.Click += async (_, _) =>
                        {
                            try { await action(); }
                            catch (Exception error) { status.Text = LocalizationService.Translate(error.Message); }
                        };
                        actions.Children.Add(button);
                    }

                    Add("Aplicar a la biblioteca", async () => { await vm.ApplyQuickFilterPresetAsync(preset); Close(); });
                    Add("Editar opciones", () => Load(preset));
                    Add("Renombrar", async () =>
                    {
                        if (name.Text.Trim().Length is < 1 or > 80)
                            throw new InvalidOperationException("Usa un nombre de 1 a 80 caracteres.");
                        presets[presetIndex] = preset with { Name = name.Text.Trim() };
                        await LibraryFilterPresetStore.SaveCustomAsync(store, presets);
                        await vm.ReloadQuickFilterPresetsAsync();
                        await Load();
                    });
                    if (presetIndex > 0)
                    {
                        Add(LocalizationService.TranslateKey("SavedFilterMoveUp"), async () =>
                        {
                            (presets[presetIndex - 1], presets[presetIndex]) = (presets[presetIndex], presets[presetIndex - 1]);
                            await LibraryFilterPresetStore.SaveCustomAsync(store, presets);
                            await vm.ReloadQuickFilterPresetsAsync();
                            await Load();
                        }, translate: false);
                    }
                    if (presetIndex < presets.Count - 1)
                    {
                        Add(LocalizationService.TranslateKey("SavedFilterMoveDown"), async () =>
                        {
                            (presets[presetIndex + 1], presets[presetIndex]) = (presets[presetIndex], presets[presetIndex + 1]);
                            await LibraryFilterPresetStore.SaveCustomAsync(store, presets);
                            await vm.ReloadQuickFilterPresetsAsync();
                            await Load();
                        }, translate: false);
                    }
                    Add("Eliminar", async () =>
                    {
                        if (!DialogService.Confirm(this, LocalizationService.Format("¿Eliminar el filtro {0}?", preset.Name),
                            "Eliminar filtro", "Eliminar")) return;
                        presets.RemoveAt(presetIndex);
                        await LibraryFilterPresetStore.SaveCustomAsync(store, presets);
                        await vm.ReloadQuickFilterPresetsAsync();
                        await Load();
                    });

                    card.Child = row;
                    panel.Children.Add(card);
                }
            }

            // Editor form
            Label("Nombre del filtro");
            var title = new TextBox { Text = editing?.Name ?? LocalizationService.Translate("Mi filtro"), MinHeight = 34 };
            panel.Children.Add(title);

            Label("Tienda (vacío: todas)");
            var provider = new ComboBox
            {
                ItemsSource = ControllerLibraryService.ProviderOptions(editing?.Provider),
                DisplayMemberPath = nameof(LocalizedOption.Label),
                SelectedValuePath = nameof(LocalizedOption.Id),
                SelectedValue = editing?.Provider ?? "",
                MinHeight = 34
            };
            panel.Children.Add(provider);

            Label("Colección");
            var collections = new[] { new SidebarCollection(0, LocalizationService.Translate("Todas las colecciones"), new HashSet<long>()) }
                .Concat(sidebarCollections).ToList();
            if (editing?.CollectionId is { } missingId && collections.All(collection => collection.Id != missingId))
                collections.Add(new SidebarCollection(missingId, LocalizationService.Format("Colección desconocida: {0}", missingId), new HashSet<long>()));
            var category = new ComboBox
            {
                ItemsSource = collections,
                DisplayMemberPath = nameof(SidebarCollection.Name),
                SelectedItem = collections.FirstOrDefault(collection => collection.Id == editing?.CollectionId) ?? collections[0],
                MinHeight = 34
            };
            panel.Children.Add(category);

            Label("Búsqueda");
            var search = new TextBox { Text = editing?.Search ?? vm.SearchText, MinHeight = 34 };
            Presentation.SearchBoxFocus.SetClearFocusOnOutsideClick(search, true);
            panel.Children.Add(search);

            // v2: Completion status + Tags
            Label("SavedFilterCompletionLabel", isKey: true);
            var statusOptions = new List<LocalizedOption> { new("", LocalizationService.TranslateKey("SavedFilterAnyValue")) };
            foreach (var st in GameCompletionStatus.AllIds)
                statusOptions.Add(new(st, GameCompletionStatus.TranslateLabel(st)));
            var selectedStatus = editing?.CompletionStatuses is { Count: > 0 } ? editing.CompletionStatuses[0] : "";
            var completionCombo = new ComboBox
            {
                ItemsSource = statusOptions,
                DisplayMemberPath = nameof(LocalizedOption.Label),
                SelectedValuePath = nameof(LocalizedOption.Id),
                SelectedValue = selectedStatus,
                MinHeight = 34
            };
            panel.Children.Add(completionCombo);

            Label("SavedFilterTagsLabel", isKey: true);
            var tagsBox = new TextBox
            {
                Text = editing?.Tags is { Count: > 0 } ? string.Join(", ", editing.Tags) : "",
                MinHeight = 34
            };
            panel.Children.Add(tagsBox);
            var tagsMatchAll = new CheckBox
            {
                Content = LocalizationService.TranslateKey("SavedFilterTagsMatchAll"),
                IsChecked = editing?.TagsMatchAll ?? false,
                Margin = new Thickness(0, 6, 0, 0)
            };
            panel.Children.Add(tagsMatchAll);

            // v2: Controller mode, Playtime mode, HLTB max hours
            Label("SavedFilterControllerModeLabel", isKey: true);
            var controllerOptions = new LocalizedOption[]
            {
                new(nameof(ControllerFilterMode.Any), LocalizationService.TranslateKey("SavedFilterControllerAny")),
                new(nameof(ControllerFilterMode.CompatibleOnly), LocalizationService.TranslateKey("SavedFilterControllerCompatible")),
                new(nameof(ControllerFilterMode.VerifiedOnly), LocalizationService.TranslateKey("SavedFilterControllerVerified"))
            };
            var controllerCombo = new ComboBox
            {
                ItemsSource = controllerOptions,
                DisplayMemberPath = nameof(LocalizedOption.Label),
                SelectedValuePath = nameof(LocalizedOption.Id),
                SelectedValue = (editing?.ControllerMode ?? ControllerFilterMode.Any).ToString(),
                MinHeight = 34
            };
            panel.Children.Add(controllerCombo);

            Label("SavedFilterPlaytimeModeLabel", isKey: true);
            var playtimeOptions = new LocalizedOption[]
            {
                new(nameof(PlaytimeFilterMode.Any), LocalizationService.TranslateKey("SavedFilterAnyValue")),
                new(nameof(PlaytimeFilterMode.NeverPlayed), LocalizationService.TranslateKey("SavedFilterPlaytimeNever")),
                new(nameof(PlaytimeFilterMode.Played), LocalizationService.TranslateKey("SavedFilterPlaytimePlayed"))
            };
            var playtimeCombo = new ComboBox
            {
                ItemsSource = playtimeOptions,
                DisplayMemberPath = nameof(LocalizedOption.Label),
                SelectedValuePath = nameof(LocalizedOption.Id),
                SelectedValue = (editing?.PlaytimeMode ?? PlaytimeFilterMode.Any).ToString(),
                MinHeight = 34
            };
            panel.Children.Add(playtimeCombo);

            Label("SavedFilterMaxHltbLabel", isKey: true);
            var maxHltbBox = new TextBox
            {
                Text = editing?.HltbMaxMinutes is > 0 ? Math.Round(editing.HltbMaxMinutes.Value / 60d, 1).ToString(CultureInfo.InvariantCulture) : "",
                MinHeight = 34
            };
            panel.Children.Add(maxHltbBox);

            var favorite = new CheckBox { Content = LocalizationService.Translate("Favoritos"), IsChecked = editing?.Favorites ?? false, Margin = new Thickness(0, 9, 0, 0) };
            var installed = new CheckBox { Content = LocalizationService.Translate("Solo instalados"), IsChecked = editing?.Installed ?? false, Margin = new Thickness(0, 7, 0, 0) };
            var hidden = new CheckBox { Content = LocalizationService.Translate("Ocultos"), IsChecked = editing?.Hidden ?? false, Margin = new Thickness(0, 7, 0, 0) };
            var pinned = new CheckBox { Content = LocalizationService.TranslateKey("SavedFilterPinToBar"), IsChecked = editing?.IsPinned ?? true, Margin = new Thickness(0, 7, 0, 0) };
            panel.Children.Add(favorite);
            panel.Children.Add(installed);
            panel.Children.Add(hidden);
            panel.Children.Add(pinned);

            Label("Ordenar por");
            var sort = new ComboBox
            {
                ItemsSource = ControllerLibraryService.SortOptions(editing?.Sort),
                DisplayMemberPath = nameof(LocalizedOption.Label),
                SelectedValuePath = nameof(LocalizedOption.Id),
                SelectedValue = editing?.Sort ?? "Title",
                MinHeight = 34
            };
            panel.Children.Add(sort);

            var livePreview = new TextBlock { FontSize = 12.5, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 12, 0, 0) };
            livePreview.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
            panel.Children.Add(livePreview);

            LibraryFilterPreset BuildDraft()
            {
                var selectedProvider = provider.SelectedValue as string ?? editing?.Provider ?? "";
                var selectedSort = sort.SelectedValue as string ?? editing?.Sort ?? "Title";
                var selectedCollection = category.SelectedItem as SidebarCollection;
                var completionVal = completionCombo.SelectedValue as string ?? "";
                IReadOnlyList<string>? statuses = string.IsNullOrEmpty(completionVal) ? null : [completionVal];
                var parsedTags = string.IsNullOrWhiteSpace(tagsBox.Text)
                    ? null
                    : tagsBox.Text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                var ctrlMode = Enum.TryParse<ControllerFilterMode>(controllerCombo.SelectedValue as string, out var parsedCtrl)
                    ? parsedCtrl : ControllerFilterMode.Any;
                var playMode = Enum.TryParse<PlaytimeFilterMode>(playtimeCombo.SelectedValue as string, out var parsedPlay)
                    ? parsedPlay : PlaytimeFilterMode.Any;
                int? hltbMax = double.TryParse(maxHltbBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var hours) && hours > 0
                    ? (int)Math.Round(hours * 60d)
                    : null;

                var draft = new LibraryFilterPreset(
                    editing?.Id ?? Guid.NewGuid().ToString("N"),
                    title.Text.Trim(),
                    Version: 2,
                    Search: search.Text,
                    Provider: selectedProvider,
                    CollectionId: selectedCollection is { Id: not 0 } ? selectedCollection.Id : null,
                    Favorites: favorite.IsChecked == true,
                    Installed: installed.IsChecked == true,
                    Hidden: hidden.IsChecked == true,
                    Sort: selectedSort,
                    Tags: parsedTags,
                    TagsMatchAll: tagsMatchAll.IsChecked == true,
                    CompletionStatuses: statuses,
                    ControllerMode: ctrlMode,
                    PlaytimeMode: playMode,
                    HltbMaxMinutes: hltbMax,
                    IncludeWithoutHltb: editing?.IncludeWithoutHltb ?? false,
                    SortDescending: editing?.SortDescending ?? false,
                    IsPinned: pinned.IsChecked == true,
                    Scope: editing?.Scope ?? FilterSurfaceScope.Both);

                // Preserve Version = 1 when editing a legacy v1 preset without adding v2 fields.
                if (editing is { Version: 1 } && !draft.HasV2Extensions)
                    draft = draft with { Version = 1 };

                return draft;
            }

            void RefreshLivePreview()
            {
                try
                {
                    var count = vm.EvaluatePresetMatchCount(BuildDraft());
                    livePreview.Text = LocalizationService.FormatKey("SavedFilterLivePreview", count);
                }
                catch { livePreview.Text = ""; }
            }

            provider.SelectionChanged += (_, _) => RefreshLivePreview();
            category.SelectionChanged += (_, _) => RefreshLivePreview();
            search.TextChanged += (_, _) => RefreshLivePreview();
            completionCombo.SelectionChanged += (_, _) => RefreshLivePreview();
            tagsBox.TextChanged += (_, _) => RefreshLivePreview();
            tagsMatchAll.Checked += (_, _) => RefreshLivePreview();
            tagsMatchAll.Unchecked += (_, _) => RefreshLivePreview();
            controllerCombo.SelectionChanged += (_, _) => RefreshLivePreview();
            playtimeCombo.SelectionChanged += (_, _) => RefreshLivePreview();
            maxHltbBox.TextChanged += (_, _) => RefreshLivePreview();
            favorite.Checked += (_, _) => RefreshLivePreview();
            favorite.Unchecked += (_, _) => RefreshLivePreview();
            installed.Checked += (_, _) => RefreshLivePreview();
            installed.Unchecked += (_, _) => RefreshLivePreview();
            hidden.Checked += (_, _) => RefreshLivePreview();
            hidden.Unchecked += (_, _) => RefreshLivePreview();
            RefreshLivePreview();

            var save = ActionButton("Guardar filtro", primary: true);
            save.Margin = new Thickness(0, 14, 0, 0);
            save.IsDefault = true;
            save.Click += async (_, _) =>
            {
                try
                {
                    if (title.Text.Trim().Length is < 1 or > 80)
                        throw new InvalidOperationException("Usa un nombre de 1 a 80 caracteres.");
                    if (provider.SelectedValue is not string || sort.SelectedValue is not string || category.SelectedItem is not SidebarCollection)
                        throw new InvalidOperationException("Selecciona las opciones del filtro.");
                    var next = BuildDraft();
                    var existingIdx = editing is not null ? presets.FindIndex(p => p.Id == editing.Id) : -1;
                    if (existingIdx >= 0) presets[existingIdx] = next;
                    else presets.Add(next);
                    await LibraryFilterPresetStore.SaveCustomAsync(store, presets);
                    await vm.ReloadQuickFilterPresetsAsync();
                    await Load();
                }
                catch (Exception error) { status.Text = LocalizationService.Translate(error.Message); }
            };
            panel.Children.Add(save);

            var clear = ActionButton("Quitar filtro guardado de la biblioteca");
            clear.Margin = new Thickness(0, 8, 0, 0);
            clear.Click += async (_, _) =>
            {
                try { await vm.ApplyQuickFilterPresetAsync(null); Close(); }
                catch (Exception error) { status.Text = LocalizationService.Translate(error.Message); }
            };
            panel.Children.Add(clear);

            title.Focus();
            title.SelectAll();
        }

        Loaded += async (_, _) =>
        {
            try { await Load(); }
            catch (Exception error) { status.Text = LocalizationService.Translate(error.Message); }
        };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == System.Windows.Input.Key.Escape) { e.Handled = true; Close(); }
        };
    }
}

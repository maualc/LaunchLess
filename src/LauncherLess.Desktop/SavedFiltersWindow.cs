using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.ViewModels;

namespace LauncherLess.Desktop;

public sealed class SavedFiltersWindow : Window
{
    public SavedFiltersWindow(LibraryStore store, MainViewModel vm)
    {
        Title = LocalizationService.Translate("Filtros guardados");
        var area = SystemParameters.WorkArea;
        Width = Math.Min(620, area.Width); Height = Math.Min(720, area.Height);
        MinWidth = Math.Min(400, Width); MinHeight = Math.Min(320, Height);
        MaxWidth = area.Width; MaxHeight = area.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner; WindowStyle = WindowStyle.None; ResizeMode = ResizeMode.CanResizeWithGrip;
        SetResourceReference(BackgroundProperty, "CanvasBrush"); SetResourceReference(ForegroundProperty, "TextBrush");
        var root = new Grid { Margin = new Thickness(24) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var header = DialogWindowAppearance.CreateHeader(Title, Close);
        header.MouseLeftButtonDown += (_, e) => { if (e.ButtonState == System.Windows.Input.MouseButtonState.Pressed && e.OriginalSource is not Button) DragMove(); };
        root.Children.Add(header);
        var panel = new StackPanel();
        var scroll = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        Grid.SetRow(scroll, 1); root.Children.Add(scroll); Content = root;
        var service = new ControllerLibraryService(store);
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 8) };
        status.SetResourceReference(TextBlock.ForegroundProperty, "ErrorBrush");
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Assertive);

        Button ActionButton(string text, bool primary = false)
        {
            var button = new Button { Content = LocalizationService.Translate(text), Margin = new Thickness(0, 5, 8, 0), Padding = new Thickness(10, 6, 10, 6), MinHeight = 36 };
            button.SetResourceReference(StyleProperty, primary ? "PrimaryButton" : "SecondaryButton");
            return button;
        }
        void Label(string text) => panel.Children.Add(new TextBlock { Text = LocalizationService.Translate(text), Margin = new Thickness(0, 10, 0, 4), TextWrapping = TextWrapping.Wrap });

        async Task Load(ControllerFilter? editing = null)
        {
            panel.Children.Clear(); status.Text = ""; panel.Children.Add(status);
            var presets = await service.PresetsAsync();
            foreach (var preset in presets)
            {
                var row = new StackPanel { Margin = new Thickness(0, 8, 0, 12) };
                var name = new TextBox { Text = preset.Name, MinHeight = 34 }; row.Children.Add(name);
                var actions = new WrapPanel(); row.Children.Add(actions);
                void Add(string text, Func<Task> action)
                {
                    var button = ActionButton(text);
                    button.Click += async (_, _) => { try { await action(); } catch (Exception error) { status.Text = LocalizationService.Translate(error.Message); } };
                    actions.Children.Add(button);
                }
                Add("Aplicar a la biblioteca", async () => { await vm.ApplyControllerPresetAsync(preset); Close(); });
                Add("Editar opciones", () => Load(preset));
                Add("Renombrar", async () =>
                {
                    if (name.Text.Trim().Length is < 1 or > 80) throw new InvalidOperationException("Usa un nombre de 1 a 80 caracteres.");
                    presets[presets.IndexOf(preset)] = preset with { Name = name.Text.Trim() };
                    await service.SavePresetsAsync(presets); await Load();
                });
                Add("Eliminar", async () =>
                {
                    if (!DialogService.Confirm(this, LocalizationService.Format("¿Eliminar el filtro {0}?", preset.Name),
                        "Eliminar filtro", "Eliminar")) return;
                    presets.Remove(preset); await service.SavePresetsAsync(presets); await Load();
                });
                panel.Children.Add(row);
            }
            Label("Nombre del filtro");
            var title = new TextBox { Text = editing?.Name ?? LocalizationService.Translate("Mi filtro"), MinHeight = 34 }; panel.Children.Add(title);
            Label("Tienda (vacío: todas)");
            var provider = new ComboBox { ItemsSource = ControllerLibraryService.ProviderOptions(editing?.Provider), DisplayMemberPath = nameof(LocalizedOption.Label), SelectedValuePath = nameof(LocalizedOption.Id), SelectedValue = editing?.Provider ?? "", MinHeight = 34 };
            panel.Children.Add(provider);
            Label("Colección");
            var collections = new[] { new SidebarCollection(0, LocalizationService.Translate("Todas las colecciones"), new HashSet<long>()) }.Concat(await store.GetSidebarCollectionsAsync()).ToList();
            if (editing?.CollectionId is { } missingId && collections.All(collection => collection.Id != missingId))
                collections.Add(new SidebarCollection(missingId, LocalizationService.Format("Colección desconocida: {0}", missingId), new HashSet<long>()));
            var category = new ComboBox { ItemsSource = collections, DisplayMemberPath = nameof(SidebarCollection.Name), SelectedItem = collections.FirstOrDefault(collection => collection.Id == editing?.CollectionId) ?? collections[0], MinHeight = 34 }; panel.Children.Add(category);
            Label("Búsqueda");
            var search = new TextBox { Text = editing?.Search ?? vm.SearchText, MinHeight = 34 }; panel.Children.Add(search);
            var favorite = new CheckBox { Content = LocalizationService.Translate("Favoritos"), IsChecked = editing?.Favorites ?? false, Margin = new Thickness(0, 9, 0, 0) };
            var installed = new CheckBox { Content = LocalizationService.Translate("Solo instalados"), IsChecked = editing?.Installed ?? false, Margin = new Thickness(0, 7, 0, 0) };
            var hidden = new CheckBox { Content = LocalizationService.Translate("Ocultos"), IsChecked = editing?.Hidden ?? false, Margin = new Thickness(0, 7, 0, 0) };
            panel.Children.Add(favorite); panel.Children.Add(installed); panel.Children.Add(hidden);
            Label("Ordenar por");
            var sort = new ComboBox { ItemsSource = ControllerLibraryService.SortOptions(editing?.Sort), DisplayMemberPath = nameof(LocalizedOption.Label), SelectedValuePath = nameof(LocalizedOption.Id), SelectedValue = editing?.Sort ?? "Title", MinHeight = 34 }; panel.Children.Add(sort);
            var save = ActionButton("Guardar filtro", true); save.Margin = new Thickness(0, 16, 0, 0);
            save.Click += async (_, _) =>
            {
                try
                {
                    if (title.Text.Trim().Length is < 1 or > 80) throw new InvalidOperationException("Usa un nombre de 1 a 80 caracteres.");
                    if (provider.SelectedValue is not string selectedProvider || sort.SelectedValue is not string selectedSort || category.SelectedItem is not SidebarCollection selectedCollection)
                        throw new InvalidOperationException("Selecciona las opciones del filtro.");
                    if (editing is not null) presets.RemoveAll(p => p.Id == editing.Id);
                    presets.Add(new(editing?.Id ?? Guid.NewGuid().ToString("N"), title.Text.Trim(), Search: search.Text, Provider: selectedProvider,
                        CollectionId: selectedCollection.Id != 0 ? selectedCollection.Id : null, Favorites: favorite.IsChecked == true,
                        Installed: installed.IsChecked == true, Hidden: hidden.IsChecked == true, Sort: selectedSort));
                    await service.SavePresetsAsync(presets); await Load();
                }
                catch (Exception error) { status.Text = LocalizationService.Translate(error.Message); }
            };
            panel.Children.Add(save);
            var clear = ActionButton("Quitar filtro guardado de la biblioteca"); clear.Margin = new Thickness(0, 8, 0, 0);
            clear.Click += async (_, _) => { try { await vm.ApplyControllerPresetAsync(null); Close(); } catch (Exception error) { status.Text = LocalizationService.Translate(error.Message); } };
            panel.Children.Add(clear);
        }
        Loaded += async (_, _) => { try { await Load(); } catch (Exception error) { status.Text = LocalizationService.Translate(error.Message); } };
        PreviewKeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Escape) { e.Handled = true; Close(); } };
    }
}

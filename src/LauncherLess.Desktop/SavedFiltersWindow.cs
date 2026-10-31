using System.Windows;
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
        Title = LocalizationService.Translate("Filtros guardados"); Width = 620; Height = 720; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SetResourceReference(BackgroundProperty, "CanvasBrush"); SetResourceReference(ForegroundProperty, "TextBrush");
        var panel = new StackPanel { Margin = new Thickness(24) }; Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var service = new ControllerLibraryService(store); var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        async Task Load(ControllerFilter? editing = null)
        {
            panel.Children.Clear(); panel.Children.Add(status);
            var presets = await service.PresetsAsync();
            foreach (var preset in presets)
            {
                var row = new StackPanel { Margin = new Thickness(0, 8, 0, 8) };
                var name = new TextBox { Text = preset.Name }; row.Children.Add(name);
                void Add(string text, Func<Task> action)
                {
                    var button = new Button { Content = text, Margin = new Thickness(0, 4, 0, 0) };
                    button.Click += async (_, _) => { try { await action(); } catch (Exception e) { status.Text = e.Message; } }; row.Children.Add(button);
                }
                Add("Aplicar a la biblioteca", async () => { await vm.ApplyControllerPresetAsync(preset); Close(); });
                Add("Editar opciones", () => Load(preset));
                Add("Renombrar", async () => { if (name.Text.Trim().Length is < 1 or > 80) throw new InvalidOperationException("Usa un nombre de 1 a 80 caracteres."); presets[presets.IndexOf(preset)] = preset with { Name = name.Text.Trim() }; await service.SavePresetsAsync(presets); await Load(); });
                Add("Eliminar", async () => { presets.Remove(preset); await service.SavePresetsAsync(presets); await Load(); }); panel.Children.Add(row);
            }
            var title = new TextBox { Text = editing?.Name ?? "Mi filtro", Margin = new Thickness(0, 12, 0, 8) }; panel.Children.Add(title);
            var provider = new ComboBox { ItemsSource = new[] { "", "Steam", "Epic", "GOG", "Rockstar", "Equipo", "Emulador" }, SelectedIndex = 0 }; panel.Children.Add(new TextBlock { Text = LocalizationService.Translate("Tienda (vacío: todas)") }); panel.Children.Add(provider);
            var collections = new[] { new SidebarCollection(0, LocalizationService.Translate("Todas las colecciones"), new HashSet<long>()) }.Concat(await store.GetSidebarCollectionsAsync()).ToArray();
            var category = new ComboBox { ItemsSource = collections, DisplayMemberPath = "Name", SelectedIndex = 0 }; panel.Children.Add(category);
            var search = new TextBox { Text = vm.SearchText }; panel.Children.Add(new TextBlock { Text = LocalizationService.Translate("Búsqueda") }); panel.Children.Add(search);
            var favorite = new CheckBox { Content = LocalizationService.Translate("Favoritos") }; var installed = new CheckBox { Content = LocalizationService.Translate("Solo instalados") }; var hidden = new CheckBox { Content = LocalizationService.Translate("Ocultos") }; panel.Children.Add(favorite); panel.Children.Add(installed); panel.Children.Add(hidden);
            var sort = new ComboBox { ItemsSource = new[] { "Title", "Recent", "Playtime" }, SelectedIndex = 0 }; panel.Children.Add(sort);
            if (editing is not null)
            {
                provider.SelectedItem = editing.Provider; category.SelectedItem = collections.FirstOrDefault(c => c.Id == editing.CollectionId) ?? collections[0];
                search.Text = editing.Search; favorite.IsChecked = editing.Favorites; installed.IsChecked = editing.Installed; hidden.IsChecked = editing.Hidden; sort.SelectedItem = editing.Sort;
            }
            var save = new Button { Content = LocalizationService.Translate("Guardar filtro"), Margin = new Thickness(0, 12, 0, 0) };
            save.Click += async (_, _) =>
            {
                try
                {
                    if (title.Text.Trim().Length is < 1 or > 80) throw new InvalidOperationException("Usa un nombre de 1 a 80 caracteres.");
                    if (editing is not null) presets.RemoveAll(p => p.Id == editing.Id);
                    presets.Add(new(editing?.Id ?? Guid.NewGuid().ToString("N"), title.Text.Trim(), Search: search.Text, Provider: (string)provider.SelectedItem, CollectionId: category.SelectedItem is SidebarCollection { Id: > 0 } c ? c.Id : null, Favorites: favorite.IsChecked == true, Installed: installed.IsChecked == true, Hidden: hidden.IsChecked == true, Sort: (string)sort.SelectedItem));
                    await service.SavePresetsAsync(presets); await Load();
                }
                catch (Exception e) { status.Text = e.Message; }
            }; panel.Children.Add(save);
            var clear = new Button { Content = LocalizationService.Translate("Quitar filtro guardado de la biblioteca"), Margin = new Thickness(0, 12, 0, 0) };
            clear.Click += async (_, _) => { await vm.ApplyControllerPresetAsync(null); Close(); }; panel.Children.Add(clear);
        }
        Loaded += async (_, _) => { try { await Load(); } catch (Exception e) { status.Text = e.Message; } };
    }
}

using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LaunchLess.Desktop;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Presentation;
using LaunchLess.Desktop.Services;
using Microsoft.Data.Sqlite;

internal static partial class Program
{
    private static int RunProfilePickerChecks() =>
        RunDesktopSettingsChecks(CheckProfilePickerAndPalettesAsync, "profile picker");

    private static int RunDesktopSettingsChecks(Func<Task> runChecks, string name)
    {
        Application? app = null;
        try
        {
            app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var xaml = File.ReadAllText("src/LaunchLess.Desktop.Wpf/App.xaml");
            var start = xaml.IndexOf("<Application.Resources>") + "<Application.Resources>".Length;
            app.Resources = (ResourceDictionary)XamlReader.Parse(
                "<ResourceDictionary xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" xmlns:sys=\"clr-namespace:System;assembly=mscorlib\" xmlns:shell=\"clr-namespace:System.Windows.Shell;assembly=PresentationFramework\">"
                + xaml[start..xaml.IndexOf("</Application.Resources>")] + "</ResourceDictionary>");
            AppearancePaletteService.Apply(app.Resources, false, "charcoal", "neutral");
            LocalizationService.SetLanguage("es-ES");
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            var task = runChecks();
            while (!task.IsCompleted)
            {
                var frame = new DispatcherFrame();
                Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
                Dispatcher.PushFrame(frame);
            }
            task.GetAwaiter().GetResult();
            Console.WriteLine($"PASS: {_checks} {name} checks.");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        finally { app?.Shutdown(); }
    }

    private static async Task CheckProfilePickerAndPalettesAsync()
    {
        await CheckProfilePickerAsync();
        await CheckDesktopPaletteSettingsAsync();
    }

    // Settings › Appearance: the palettes, a colour changed, and that change saved as the user's own palette.
    private static async Task CheckDesktopPaletteSettingsAsync()
    {
        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        await library.Store.SetPreferenceAsync("sync.enabled", "false");
        await library.Store.SetPreferenceAsync("offers.autoRefresh", "false");
        await library.SqlAsync("""
            INSERT INTO Games(Id,Title,Platform,ExecutablePath,AddedAtUtc) VALUES(1,'Favourite fixture','Windows','','2026-01-01');
            UPDATE ProfileGameState SET IsFavorite=1 WHERE GameId=1;
            """);
        var window = new MainWindow(library.DatabasePath) { ShowActivated = false, ShowInTaskbar = false, Left = -10000, Top = -10000, Width = 1280, Height = 860 };
        window.Show();
        try
        {
            await window.Initialization.WaitAsync(TimeSpan.FromSeconds(20));
            await Task.Delay(800);
            var title = (TextBlock)window.FindName("LibraryHomeTitle");
            var toolbar = (Grid)window.FindName("LibrarySearchToolbar");
            var leftPanel = (ColumnDefinition)window.FindName("DesktopSidebarColumn");
            var rightPanel = (ColumnDefinition)window.FindName("DesktopFriendsColumn");
            var leftWidth = leftPanel.Width;
            var rightWidth = rightPanel.Width;
            leftPanel.Width = new GridLength(240);
            rightPanel.Width = new GridLength(300);
            window.UpdateLayout();
            Check(Grid.GetRow(toolbar) == 1 && Grid.GetColumnSpan(toolbar) == 2
                && toolbar.Children.OfType<Control>().All(control => control.ActualWidth > 0 && Grid.GetRow(control) == 0),
                "With both side panels expanded, all library controls share a row underneath the heading");
            leftPanel.Width = new GridLength(60);
            rightPanel.Width = new GridLength(60);
            window.Width = Math.Min(1680, SystemParameters.WorkArea.Width);
            window.UpdateLayout();
            Check(Grid.GetRow(toolbar) == 0 && Grid.GetColumn(toolbar) == 1,
                "With room for the heading and toolbar, both share the top row");
            window.Width = 1280;
            leftPanel.Width = leftWidth;
            rightPanel.Width = rightWidth;
            var filter = (TextBlock)window.FindName("LibraryHomeFilterTitle");
            var count = (TextBlock)((StackPanel)filter.Parent).Children[1];
            foreach (var palette in DesktopPaletteCatalog.Presets())
            {
                AppearancePaletteService.Apply(Application.Current.Resources, false, palette.Surface, palette.Accent);
                window.UpdateLayout();
                var text = (SolidColorBrush)window.FindResource("TextBrush");
                var muted = (SolidColorBrush)window.FindResource("MutedBrush");
                Check(title.IsVisible && filter.IsVisible && title.Foreground == text && filter.Foreground == text && count.Foreground == muted,
                    $"Library headings and count follow the desktop palette {palette.Key}");
            }
            AppearancePaletteService.Apply(Application.Current.Resources, false, "charcoal", "neutral");
            CapturePicker(window, "6-desktop-sidebar");
            var pages = (TabControl)window.FindName("MainPages");
            pages.SelectedItem = window.FindName("SettingsTab");
            var categories = (ListBox)window.FindName("SettingsCategoryList");
            categories.SelectedItem = categories.Items.OfType<ListBoxItem>().First(item => Equals(item.Tag, "appearance"));
            await Task.Delay(500);
            var panel = (StackPanel)window.FindName("AppearancePalettePanel");
            panel.BringIntoView();
            await Task.Delay(300);
            var tiles = Descendants(panel).OfType<DesktopPaletteTile>().ToArray();
            Check(tiles.Length >= 27 && panel.IsVisible, "Ajustes muestra las paletas del escritorio");
            var boxes = Descendants(panel).OfType<TextBox>().ToArray();
            Check(boxes.Length == 11 && boxes[0].Text == "#101010" && boxes[9].Text == "#E6E6E6", "Ajustes muestra cada color de la paleta elegida");
            boxes[9].Text = "#FF8800";
            await Task.Delay(100);
            Check(Application.Current.Resources["AccentBrush"] is SolidColorBrush { Color: var accent } && accent == Color.FromRgb(0xFF, 0x88, 0x00),
                "Cambiar un color se ve en toda la aplicación antes de guardarlo");
            CapturePicker(window, "7-settings-palettes");
            var saveNew = Descendants(panel).OfType<Button>().First(button => Equals(button.Content, LocalizationService.TranslateKey("DesktopPaletteSaveNew")));
            saveNew.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            await Task.Delay(500);
            var saved = AppearancePaletteService.ParseUserPalettes(await library.Store.GetPreferenceAsync(AppearancePaletteService.UserPalettesKey));
            Check(saved.Count == 1 && saved[0].Accent == "#FF8800" && await library.Store.GetPreferenceAsync(AppearancePaletteService.SurfaceKey) == saved[0].Key,
                "Guardar crea una paleta propia y la deja elegida");
            Check(Descendants(panel).OfType<DesktopPaletteTile>().First().Palette.UserMade, "La paleta propia aparece la primera");
            CapturePicker(window, "8-settings-saved");
            Descendants(panel).OfType<DesktopPaletteTile>().First(tile => tile.Palette.Surface == "charcoal" && tile.Palette.Accent == "neutral")
                .RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            await Task.Delay(300);
            Check(Application.Current.Resources["AccentBrush"] is SolidColorBrush { Color: var back } && back == Color.FromRgb(0xE6, 0xE6, 0xE6),
                "Elegir otra paleta la aplica");
        }
        finally { window.Close(); SqliteConnection.ClearAllPools(); }
    }

    private static async Task CheckProfilePickerAsync()
    {
        CheckUserPalettes();
        var root = Path.Combine(Path.GetTempPath(), "LaunchLessPickerChecks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var profiles = new ProfileDirectory(root);
            await profiles.InitializeAsync();
            var first = (await profiles.GetProfilesAsync())[0];
            await profiles.UpdateProfileIdentityAsync(first.Id, "Ana", null);
            var second = await profiles.CreateProfileAsync("Beto");
            await profiles.CreateProfileAsync("Carla");
            await profiles.SetActiveProfileAsync(first.Id);
            var store = await profiles.OpenStoreAsync(first.Id);
            await store.SetPreferenceAsync("controller.reducedMotion", "true");
            var gamerpic = XboxGamerpicCatalog.Ids[0];
            var secondRoot = Path.GetDirectoryName(profiles.DatabasePathFor(second.Id))!;
            var cachedGamerpics = Path.Combine(secondRoot, "Cache", "XboxGamerpics", "xl");
            Directory.CreateDirectory(cachedGamerpics);
            File.Copy("src/LaunchLess.Core/Assets/Avatars/pixel-art-orbit.png", Path.Combine(cachedGamerpics, gamerpic + ".png"));
            async Task<Button[]> XboxOptionsAsync(Border editor)
            {
                for (var attempt = 0; attempt < 40; attempt++)
                {
                    var options = Descendants(editor).OfType<Button>()
                        .Where(button => button.ToolTip is string label && label.StartsWith("Xbox ", StringComparison.Ordinal)).ToArray();
                    if (options.Length > 0) return options;
                    await Task.Delay(50);
                }
                return [];
            }

            var picker = new StartupProfileWindow(store) { ShowActivated = false, Left = -4000, Top = 0, WindowStartupLocation = WindowStartupLocation.Manual };
            var flags = BindingFlags.Instance | BindingFlags.NonPublic;
            T Field<T>(string name) => (T)typeof(StartupProfileWindow).GetField(name, flags)!.GetValue(picker)!;
            Task Call(string name, params object?[] arguments) =>
                typeof(StartupProfileWindow).GetMethod(name, flags)!.Invoke(picker, arguments) as Task ?? Task.CompletedTask;
            var loaded = new TaskCompletionSource();
            picker.Loaded += (_, _) => loaded.TrySetResult();
            picker.Show();
            await loaded.Task;
            await Task.Delay(300);
            var cards = Field<List<Button>>("_cards");
            var add = Field<Button>("_add");
            var manage = Field<Button>("_manage");
            Check(cards.Count == 3 && manage.IsVisible && add.ActualWidth <= 49, "De base hay Gestionar perfiles y un botón cuadrado para añadir");
            CapturePicker(picker, "1-picker");

            manage.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            await Task.Delay(500);
            var parts = Field<System.Collections.IList>("_manageParts");
            var bins = parts.Cast<object>().Select(part => (Button?)part.GetType().GetField("Item3")!.GetValue(part)).ToArray();
            var pencils = parts.Cast<object>().Select(part => (FrameworkElement)part.GetType().GetField("Item2")!.GetValue(part)!).ToArray();
            Check(!manage.IsVisible && add.ActualWidth > 200, "Al gestionar, el botón de añadir se estira a todo el ancho");
            Check(bins.All(bin => bin is { IsVisible: true, ActualWidth: > 35 }) && pencils.All(pencil => pencil.IsVisible),
                "Al gestionar, cada perfil muestra un lápiz dentro y una papelera fuera");
            var binRight = bins[0]!.TransformToAncestor(picker).Transform(new Point(0, 0)).X;
            var cardRight = cards[0].TransformToAncestor(picker).Transform(new Point(cards[0].ActualWidth, 0)).X;
            Check(binRight >= cardRight, "La papelera está fuera del cuadro del perfil, a su derecha");
            CapturePicker(picker, "2-manage");

            // edit the second profile (its session is not open here): name and palette
            cards[1].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            await Task.Delay(300);
            var screens = Field<Grid>("_screens");
            Check(screens.IsVisible, "El lápiz abre el editor del perfil");
            var editor = (Border)screens.Children[0];
            var xboxOptions = await XboxOptionsAsync(editor);
            Check(xboxOptions.Length == XboxGamerpicCatalog.Ids.Count, "Editing a desktop profile offers the full Xbox catalog");
            xboxOptions.First(button => Equals(button.ToolTip, "Xbox " + gamerpic)).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            var nameBox = Descendants(editor).OfType<TextBox>().First();
            Check(nameBox.Text == "Beto", "El editor muestra el nombre del perfil");
            var tiles = Descendants(editor).OfType<DesktopPaletteTile>().ToArray();
            Check(tiles.Length >= 27, "El editor ofrece las paletas predeterminadas del escritorio y los temas");
            picker.UpdateLayout();
            var avatarScroll = Descendants(editor).OfType<ScrollViewer>().Single(viewer => viewer.Content is WrapPanel);
            var paletteScroll = Descendants(editor).OfType<ScrollViewer>().Single(viewer => viewer.Content is StackPanel);
            var avatarBottom = avatarScroll.TranslatePoint(new Point(0, avatarScroll.ActualHeight), editor).Y;
            var paletteBottom = paletteScroll.TranslatePoint(new Point(0, paletteScroll.ActualHeight), editor).Y;
            Check(avatarScroll.ScrollableHeight > 0 && Math.Abs(avatarBottom - paletteBottom) < 1,
                "The avatar catalog scrolls within the same lower edge as the palettes");
            if (picker.Height == 570)
            {
                var firstThreeRows = ((WrapPanel)avatarScroll.Content).Children.OfType<Button>().Take(12).ToArray();
                Check(firstThreeRows.Length == 12 && firstThreeRows.All(button =>
                    button.TranslatePoint(new Point(0, button.ActualHeight), avatarScroll).Y <= avatarScroll.ViewportHeight),
                    "Three complete rows of avatars are visible when opening the profile editor");
            }
            paletteScroll.ScrollToEnd();
            picker.UpdateLayout();
            var paletteOffset = paletteScroll.VerticalOffset;
            avatarScroll.ScrollToEnd();
            picker.UpdateLayout();
            Check(avatarScroll.VerticalOffset > 0 && paletteScroll.VerticalOffset == paletteOffset,
                "Scrolling the avatars leaves the palettes in place");
            avatarScroll.ScrollToTop();
            paletteScroll.ScrollToTop();
            picker.UpdateLayout();
            Check(picker.ResizeMode == ResizeMode.NoResize && picker.MinWidth == picker.MaxWidth && picker.MinHeight == picker.MaxHeight
                && System.Windows.Shell.WindowChrome.GetWindowChrome(picker).ResizeBorderThickness == new Thickness(0),
                "The profile picker has no resize edges and keeps a fixed width and height");
            if (picker.Width == 960)
            {
                var palettePanel = (Panel)tiles[0].Parent;
                var rows = tiles.Take(5).Select(tile => tile.TranslatePoint(new Point(), palettePanel).Y).ToArray();
                Check(rows.Take(4).All(y => y == rows[0]) && rows[4] > rows[0],
                    "The profile editor fits exactly four palette tiles per row at its standard width");
            }
            var nord = tiles.First(tile => tile.Palette.Surface == "theme:nord");
            nord.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            await Task.Delay(100);
            Check(editor.Resources["SurfaceBrush"] is SolidColorBrush { Color: var surface } && surface == (Color)ColorConverter.ConvertFromString("#2E3440"),
                "Elegir una paleta la muestra en el editor");
            CapturePicker(picker, "3-editor");
            nameBox.Text = "Beto B";
            var save = Descendants(editor).OfType<Button>().Last();
            save.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            for (var wait = 0; wait < 40 && screens.IsVisible; wait++) await Task.Delay(100);
            Check(!screens.IsVisible, "Guardar vuelve a la lista");
            Check((await profiles.GetProfileAsync(second.Id))?.Name == "Beto B", "El nombre del otro perfil se guarda");
            Check((await profiles.GetProfileAsync(second.Id))?.AvatarPath == LocalProfileAvatarStorage.RelativePathFor(second.Id),
                "The Xbox gamerpic is saved to the profile being edited");
            Check(await profiles.ReadProfilePreferenceAsync(second.Id, AppearancePaletteService.SurfaceKey) == "theme:nord"
                && await profiles.ReadProfilePreferenceAsync(second.Id, AppearancePaletteService.AccentKey) == "theme:nord",
                "La paleta se guarda en el otro perfil");
            Check(await store.GetPreferenceAsync(AppearancePaletteService.SurfaceKey) is null or "charcoal", "El perfil abierto conserva su paleta");
            Check(Field<bool>("_managing") && bins.Length == 3, "Después de editar sigue en modo gestión");

            // add a profile while managing: it is created and the list comes back
            add.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            await Task.Delay(300);
            editor = (Border)screens.Children[0];
            Check((await XboxOptionsAsync(editor)).Length == XboxGamerpicCatalog.Ids.Count,
                "Creating a desktop profile offers the full Xbox catalog");
            nameBox = Descendants(editor).OfType<TextBox>().First();
            Check(nameBox.Text == "", "El editor de un perfil nuevo empieza vacío");
            nameBox.Text = "Dani";
            Descendants(editor).OfType<Button>().Last().RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            for (var wait = 0; wait < 40 && screens.IsVisible; wait++) await Task.Delay(100);
            Check((await profiles.GetProfilesAsync()).Any(profile => profile.Name == "Dani") && Field<List<Button>>("_cards").Count == 4,
                "Añadir crea el perfil y lo muestra en la lista");

            // delete asks first
            var dani = (await profiles.GetProfilesAsync()).First(profile => profile.Name == "Dani");
            await Call("ShowDeleteConfirmation", dani);
            await Task.Delay(200);
            Check(screens.IsVisible && Descendants(screens).OfType<TextBlock>().Any(text => text.Text.Contains("Dani")), "La papelera pide confirmación");
            CapturePicker(picker, "4-delete");
            Descendants(screens).OfType<Button>().Last().RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            for (var wait = 0; wait < 40 && (screens.IsVisible || Field<List<Button>>("_cards").Count != 3); wait++) await Task.Delay(100);
            Check((await profiles.GetProfilesAsync()).All(profile => profile.Name != "Dani") && Field<List<Button>>("_cards").Count == 3,
                "Confirmar elimina el perfil");
            var status = Field<TextBlock>("_status");
            Check(!string.IsNullOrEmpty(status.Text), "Deleting a profile shows a confirmation");
            for (var wait = 0; wait < 60 && status.Text.Length > 0; wait++) await Task.Delay(100);
            Check(status.Text.Length == 0, "The deletion confirmation clears automatically");

            Field<Button>("_done").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            await Task.Delay(500);
            Check(manage.IsVisible && add.ActualWidth <= 49 && Field<List<Button>>("_cards").Count == 3,
                "Listo vuelve a los dos botones");
            CapturePicker(picker, "5-done");
            await Call("AnimateSelectionAsync", second.Id);
            Check(!Field<Border>("_profilePanel").IsVisible, "The entire profile list is hidden while opening a profile");
            picker.Close();
            SqliteConnection.ClearAllPools();
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static void CheckUserPalettes()
    {
        var colors = new[] { "#101010", "#151515", "#1D1D1D", "#282828", "#454545", "#F2F2F2", "#B3B3B3", "#333333", "#3D3D3D" };
        var palette = new UserPalette("abc123", "Mía", colors, "#FF8800");
        var parsed = AppearancePaletteService.ParseUserPalettes(AppearancePaletteService.SerializeUserPalettes([palette]));
        Check(parsed.Count == 1 && parsed[0].Name == "Mía" && parsed[0].Surface.SequenceEqual(colors) && parsed[0].Accent == "#FF8800",
            "Una paleta propia se guarda y se lee igual");
        Check(AppearancePaletteService.ParseUserPalettes("[{\"id\":\"x\",\"name\":\"Mala\",\"surface\":[\"#000\"],\"accent\":\"#FFFFFF\"}]").Count == 0
            && AppearancePaletteService.ParseUserPalettes("no es json").Count == 0, "Una paleta propia dañada se ignora");
        Check(AppearancePaletteService.NormalizeSurface("user:abc123", parsed) == "user:abc123"
            && AppearancePaletteService.NormalizeSurface("user:otra", parsed) == "charcoal", "Una paleta propia que ya no existe vuelve a la predeterminada");
        Check(AppearancePaletteService.SurfaceColors("user:abc123", parsed).SequenceEqual(colors)
            && AppearancePaletteService.AccentColor("user:abc123", parsed) == "#FF8800", "Los colores de una paleta propia se aplican");
        Check(AppearancePaletteService.NormalizeHex("ff8800") == "#FF8800" && AppearancePaletteService.NormalizeHex("#12") is null, "Los colores se escriben como #RRGGBB");
        var presets = DesktopPaletteCatalog.Presets();
        Check(presets[0].Surface == "charcoal" && presets[0].Accent == "neutral" && presets.Select(preset => preset.Key).Distinct().Count() == presets.Count,
            "Las paletas predeterminadas empiezan por la de siempre y no se repiten");
        Check(presets.All(preset => AppearanceThemeCatalog.ContrastRatio(AppearancePaletteService.SurfaceColors(preset.Surface)[5], AppearancePaletteService.SurfaceColors(preset.Surface)[0]) >= 4.5),
            "El texto de cada paleta predeterminada se lee sobre su fondo");
    }

    private static void CapturePicker(Window window, string name)
    {
        window.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(window);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        Directory.CreateDirectory("work/profile-picker");
        using var output = File.Create($"work/profile-picker/{name}.png"); encoder.Save(output);
    }
}

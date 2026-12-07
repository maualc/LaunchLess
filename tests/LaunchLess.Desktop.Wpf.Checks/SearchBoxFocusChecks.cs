using LaunchLess.Desktop;
using LaunchLess.Desktop.Presentation;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

internal static partial class Program
{
    private static async Task CheckSearchBoxFocusAsync()
    {
        static async Task YieldUiAsync()
        {
            await Dispatcher.Yield(DispatcherPriority.Loaded);
            await Dispatcher.Yield(DispatcherPriority.Background);
        }

        SearchBoxFocus.EnsureRegistered();

        var searchBox = new TextBox { Text = "Hades", Width = 220, Height = 36 };
        SearchBoxFocus.SetClearFocusOnOutsideClick(searchBox, true);

        var regularBox = new TextBox { Text = "Notes", Width = 220, Height = 36 };
        var outsideLabel = new TextBlock();
        var outsideRun = new Run("Outside text");
        outsideLabel.Inlines.Add(outsideRun);
        var outsideArea = new Border
        {
            Background = Brushes.Transparent,
            Padding = new Thickness(12),
            Child = outsideLabel
        };

        var layout = new StackPanel();
        layout.Children.Add(searchBox);
        layout.Children.Add(regularBox);
        layout.Children.Add(outsideArea);

        var window = new Window
        {
            Width = 420,
            Height = 260,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -20000,
            Top = -20000,
            ShowInTaskbar = false,
            ShowActivated = true,
            Content = layout
        };

        try
        {
            window.Show();
            await YieldUiAsync();

            // 1. Focus the search box and select all text
            searchBox.Focus();
            Keyboard.Focus(searchBox);
            searchBox.SelectAll();
            await YieldUiAsync();
            Check(searchBox.IsKeyboardFocused, "El cuadro de búsqueda recibe foco de teclado al seleccionarse");
            Check(searchBox.SelectionLength == searchBox.Text.Length, "El texto del cuadro de búsqueda puede seleccionarse antes de clicar fuera");

            // 2. Clicking inside the search box keeps focus and does not blur
            var insideClick = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
            {
                RoutedEvent = UIElement.PreviewMouseDownEvent,
                Source = searchBox
            };
            searchBox.RaiseEvent(insideClick);
            await YieldUiAsync();
            Check(searchBox.IsKeyboardFocused, "Clicar dentro del cuadro de búsqueda mantiene el foco de teclado");

            // 3. Clicking outside on a non-focusable Border clears keyboard and logical focus
            var outsideClick = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
            {
                RoutedEvent = UIElement.PreviewMouseDownEvent,
                Source = outsideArea
            };
            outsideArea.RaiseEvent(outsideClick);
            await YieldUiAsync();
            Check(!searchBox.IsKeyboardFocused, "Clicar fuera del cuadro de búsqueda quita el foco de teclado");
            Check(Keyboard.FocusedElement is null, "Keyboard.FocusedElement queda vacío tras clicar fuera");
            Check(FocusManager.GetFocusedElement(window) is null, "FocusManager no conserva el cuadro de búsqueda como elemento enfocado");
            Check(searchBox.SelectionLength == 0, "La selección de texto se limpia al perder el foco por clic externo");
            Check(searchBox.Text == "Hades", "El texto buscado se conserva al quitar el foco");

            // 4. Clicking on a Run (non-Visual ContentElement) outside the search box also clears focus cleanly
            Keyboard.Focus(searchBox);
            await YieldUiAsync();
            Check(searchBox.IsKeyboardFocused, "El cuadro de búsqueda vuelve a recibir foco");
            Check(SearchBoxFocus.HandleOutsideClick(window, outsideRun), "Clicar sobre un elemento Run fuera del cuadro quita el foco sin error");
            Check(!searchBox.IsKeyboardFocused, "El cuadro de búsqueda pierde el foco al clicar sobre un Run externo");

            // 5. Non-search TextBox keeps default WPF behavior when clicking a non-focusable outside element
            Keyboard.Focus(regularBox);
            await YieldUiAsync();
            Check(regularBox.IsKeyboardFocused, "Un TextBox normal recibe foco");
            var regularOutsideClick = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
            {
                RoutedEvent = UIElement.PreviewMouseDownEvent,
                Source = outsideArea
            };
            outsideArea.RaiseEvent(regularOutsideClick);
            await YieldUiAsync();
            Check(regularBox.IsKeyboardFocused, "Un TextBox que no es de búsqueda conserva el comportamiento estándar");

            // 6. Non-client mouse-down messages (title bar / window frame) are recognized
            Check(SearchBoxFocus.IsNonClientMouseDown(0x00A1), "WM_NCLBUTTONDOWN se reconoce como clic fuera");
            Check(SearchBoxFocus.IsNonClientMouseDown(0x00A4), "WM_NCRBUTTONDOWN se reconoce como clic fuera");
            Check(!SearchBoxFocus.IsNonClientMouseDown(0x0200), "WM_MOUSEMOVE no limpia el foco");
        }
        finally
        {
            window.Close();
        }

        // 7. Verify key app search boxes have ClearFocusOnOutsideClick enabled
        var addGame = new AddGameWindow();
        try
        {
            var steamSearch = addGame.FindName("SteamSearchInput") as TextBox;
            Check(steamSearch is not null && SearchBoxFocus.GetClearFocusOnOutsideClick(steamSearch),
                "AddGameWindow.SteamSearchInput limpia el foco al clicar fuera");
        }
        finally { addGame.Close(); }

        var templates = new LaunchLess.Desktop.Resources.MainWindowTemplates();
        var offersSearchStyle = templates["OffersSearchField"] as Style;
        var offersProbe = new TextBox { Style = offersSearchStyle };
        Check(SearchBoxFocus.GetClearFocusOnOutsideClick(offersProbe),
            "El estilo OffersSearchField (Ofertas y Deseados) limpia el foco al clicar fuera");

        var emulationView = new LaunchLess.Desktop.Views.DesktopEmulationView();
        if (emulationView.FindName("PluginEmulatorSearchInput") is TextBox emulatorSearch)
            Check(SearchBoxFocus.GetClearFocusOnOutsideClick(emulatorSearch),
                "DesktopEmulationView.PluginEmulatorSearchInput limpia el foco al clicar fuera");
        if (emulationView.FindName("PluginRomTitleInput") is TextBox romSearch)
            Check(SearchBoxFocus.GetClearFocusOnOutsideClick(romSearch),
                "DesktopEmulationView.PluginRomTitleInput limpia el foco al clicar fuera");
    }
}

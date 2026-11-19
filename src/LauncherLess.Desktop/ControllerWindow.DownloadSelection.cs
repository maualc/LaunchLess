using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Services.Downloads;

namespace LauncherLess.Desktop;

public sealed partial class ControllerWindow
{
    private bool _downloadSelectorOpen;
    private bool _downloadEnqueueBusy;
    private List<DownloadSelectionWindow.Entry> _downloadEntries = [];
    private string _downloadSearch = "";
    private string _downloadFilter = "all";
    private int _downloadPage;
    private string _downloadSelectionFocus = "download-select:search";

    private Button DownloadToolbarButton(string label, Action action)
    {
        var button = Button(label, action);
        button.SetResourceReference(StyleProperty, "DownloadSelectionButton");
        button.Background = Brushes.Transparent;
        button.Padding = new Thickness(12, 8, 12, 8);
        button.SetResourceReference(BorderBrushProperty, "LineBrush");
        button.BorderThickness = new Thickness(1);
        button.VerticalAlignment = VerticalAlignment.Top;
        button.Width = 220;
        button.Height = 64;
        return button;
    }

    private Button DownloadSelectionIconButton(string tag, string name, FrameworkElement icon, Action action)
    {
        var button = DownloadToolbarButton(name, action);
        button.Width = 64;
        button.Height = 64;
        button.Content = icon;
        ApplyConsoleIconBrush(button, icon);
        button.Tag = tag;
        button.HorizontalContentAlignment = HorizontalAlignment.Center;
        button.VerticalContentAlignment = VerticalAlignment.Center;
        AutomationProperties.SetName(button, LocalizationService.Translate(name));
        return button;
    }

    private static void ApplyConsoleIconBrush(Button button, FrameworkElement icon)
    {
        button.SetResourceReference(ForegroundProperty, "ConsoleIconBrush");
        foreach (var shape in Descendants(icon).OfType<System.Windows.Shapes.Shape>())
            shape.SetBinding(System.Windows.Shapes.Shape.StrokeProperty, new Binding(nameof(Foreground)) { Source = button });
        if (icon is System.Windows.Shapes.Shape rootShape)
            rootShape.SetBinding(System.Windows.Shapes.Shape.StrokeProperty, new Binding(nameof(Foreground)) { Source = button });
    }

    private FrameworkElement DownloadSearchIcon() => new Grid { Width = 28, Height = 28, Children =
    {
        new System.Windows.Shapes.Ellipse { Width = 18, Height = 18, Stroke = Brushes.White, StrokeThickness = 2, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(1) },
        new System.Windows.Shapes.Path { Data = System.Windows.Media.Geometry.Parse("M15,15 L25,25"), Stroke = Brushes.White, StrokeThickness = 2, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round }
    }};

    private FrameworkElement DownloadFilterIcon() => new System.Windows.Shapes.Path
    {
        Data = System.Windows.Media.Geometry.Parse("M2,5 H22 M2,12 H22 M2,19 H22 M7,2 V8 M16,9 V15 M10,16 V22"),
        Width = 26, Height = 26, Stretch = Stretch.Uniform, Stroke = Brushes.White,
        StrokeThickness = 1.8, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round
    };

    private FrameworkElement DownloadBackIcon() => new System.Windows.Shapes.Path
    {
        Data = System.Windows.Media.Geometry.Parse("M19,12 H5 M5,12 L12,5 M5,12 L12,19"),
        Width = 26, Height = 26, Stretch = Stretch.Uniform, Stroke = Brushes.White,
        StrokeThickness = 1.8, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round
    };

    private void ShowDownloadFilter()
    {
        var panel = new StackPanel();
        panel.Children.Add(Text("Filter games", 30));
        var options = new[]
        {
            ("all", "All games"), ("not-installed", "Not installed"), ("installed", "Installed"),
            ("Epic", "Epic Games"), ("GOG", "GOG"), ("Amazon", "Amazon Games")
        };
        foreach (var (id, label) in options)
        {
            var option = Button((_downloadFilter == id ? "✓  " : "    ") + label, () =>
            {
                Dismiss();
                _downloadFilter = id;
                _downloadPage = 0;
                _downloadSelectionFocus = "download-select:filter";
                Render();
            });
            option.HorizontalContentAlignment = HorizontalAlignment.Left;
            option.Margin = new Thickness(0, 2, 0, 2);
            panel.Children.Add(option);
        }
        ShowModal(panel);
    }

    private void StyleDownloadValueSelector(Button row, string title)
    {
        var grid = (Grid)row.Content;
        var value = (FrameworkElement)grid.Children[2];
        var valueStack = (StackPanel)value;
        var selectedValue = (FrameworkElement)valueStack.Children[0];
        valueStack.Children.Remove(selectedValue);
        grid.Children.Clear();
        grid.ColumnDefinitions.Clear();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var content = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var heading = Text(title, 22); heading.Margin = new Thickness(0);
        content.Children.Add(heading);
        if (selectedValue is TextBlock currentValue)
        {
            currentValue.FontSize = 15;
            currentValue.TextAlignment = TextAlignment.Left;
            currentValue.Margin = new Thickness(0);
            content.Children.Add(currentValue);
        }
        grid.Children.Add(content);
        var arrow = Text("›", 32);
        arrow.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        arrow.Margin = new Thickness(12, 0, 0, 0);
        Grid.SetColumn(arrow, 1);
        grid.Children.Add(arrow);
        row.Content = grid;
        row.SetResourceReference(StyleProperty, "DownloadSelectionButton");
        row.Background = Brushes.Transparent;
        row.SetResourceReference(BorderBrushProperty, "LineBrush");
        row.BorderThickness = new Thickness(1);
        row.Padding = new Thickness(18, 10, 18, 10);
        row.Width = 220;
        row.Height = 64;
        row.Margin = new Thickness(0, 0, 12, 12);
        row.VerticalAlignment = VerticalAlignment.Top;
    }

    private Button DownloadCardButton(string label, Action action)
    {
        var button = Button(label, action);
        button.SetResourceReference(StyleProperty, "DownloadSelectionButton");
        button.Background = Brushes.Transparent;
        button.SetResourceReference(BorderBrushProperty, "LineBrush");
        button.BorderThickness = new Thickness(1);
        button.Height = 96;
        button.Margin = new Thickness(0, 0, 10, 10);
        button.Padding = new Thickness(14, 10, 14, 10);
        button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        return button;
    }

    private void OpenConsoleDownloadSelection()
    {
        _downloadEntries = _vm.DesktopSidebarGames.Where(game => !game.IsHidden)
            .SelectMany(game => game.Copies.Where(copy => !copy.IsRetired
                && copy.Store is "Epic" or "GOG" or "Amazon" && (!copy.IsInstalled || copy.IsManagedInstallation))
                .Select(copy => new DownloadSelectionWindow.Entry(game, copy)))
            .OrderBy(entry => entry.Game.Title, StringComparer.CurrentCultureIgnoreCase).ToList();
        _downloadSearch = ""; _downloadFilter = "all"; _downloadPage = 0;
        _downloadSelectionFocus = "download-select:search";
        _downloadSelectorOpen = true;
        Render();
    }

    private void RenderConsoleDownloadSelection()
    {
        var root = new Grid { Height = Math.Max(420, _bodyScroll.ActualHeight - 8), Margin = new Thickness(0, 0, 8, 0) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _body.Children.Add(root);

        var header = new Grid { Margin = new Thickness(0, 0, 0, 12) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var back = DownloadToolbarButton("Back", CloseConsoleDownloadSelection);
        back.Width = 170;
        back.HorizontalAlignment = HorizontalAlignment.Left;
        back.BorderThickness = new Thickness(0);
        back.HorizontalContentAlignment = HorizontalAlignment.Left;
        back.Content = Presentation.ConsoleComponents.CreateRowContent(DownloadBackIcon(), Text("Back", 22), null);
        back.Tag = "download-select:back";
        Grid.SetColumn(back, 0); header.Children.Add(back);
        var toolbar = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var search = DownloadSelectionIconButton("download-select:search", "Search games", DownloadSearchIcon(),
            () => OpenInlineSearch());
        toolbar.Children.Add(search);
        var filter = DownloadSelectionIconButton("download-select:filter", "Filter games", DownloadFilterIcon(), ShowDownloadFilter);
        toolbar.Children.Add(filter);
        Grid.SetColumn(toolbar, 1); header.Children.Add(toolbar);
        Grid.SetRow(header, 0); root.Children.Add(header);

        var title = Text("Download or update games", 34);
        title.Margin = new Thickness(0, 0, 0, 12);
        Grid.SetRow(title, 1); root.Children.Add(title);
        var matches = _downloadEntries.Where(entry =>
            (_downloadSearch.Length == 0 || entry.Game.Title.Contains(_downloadSearch, StringComparison.CurrentCultureIgnoreCase)
                || entry.Copy.DisplayLabel.Contains(_downloadSearch, StringComparison.CurrentCultureIgnoreCase))
            && (_downloadFilter switch { "all" => true, "installed" => entry.Copy.IsInstalled,
                "not-installed" => !entry.Copy.IsInstalled, _ => entry.Copy.Store == _downloadFilter })).ToArray();
        const int pageSize = 12;
        var pages = Math.Max(1, (matches.Length + pageSize - 1) / pageSize);
        _downloadPage = Math.Clamp(_downloadPage, 0, pages - 1);
        var selectionCount = RawText("", 20);
        var proceed = DownloadToolbarButton("Configurar descargas", () => _ = Safe(ConfigureConsoleDownloadsAsync));
        void UpdateCount()
        {
            var count = _downloadEntries.Count(entry => entry.Selected);
            selectionCount.Text = LocalizationService.Format("{0} seleccionados", count);
            proceed.IsEnabled = count > 0;
        }
        var cards = new UniformGrid { Columns = 2 };
        foreach (var entry in matches.Skip(_downloadPage * pageSize).Take(pageSize))
        {
            var tick = new CheckBox { IsChecked = entry.Selected, IsHitTestVisible = false, Focusable = false, VerticalAlignment = VerticalAlignment.Center };
            Presentation.ConsoleComponents.StyleFilterCheckBox(tick, true);
            var description = new StackPanel { Margin = new Thickness(14, 0, 14, 0) };
            description.Children.Add(RawText(entry.Game.Title, 22));
            var store = RawText(entry.Copy.DisplayLabel, 17);
            store.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            description.Children.Add(store);
            var image = new Image { Width = 48, Height = 64, Stretch = Stretch.UniformToFill };
            image.SetBinding(Image.SourceProperty, new Binding(nameof(Game.ArtworkSource)) { Source = entry.Game, Converter = _images, ConverterParameter = 96 });
            var button = DownloadCardButton(entry.AccessibleName, () =>
            { entry.Selected = !entry.Selected; tick.IsChecked = entry.Selected; UpdateCount(); });
            button.Content = Presentation.ConsoleComponents.CreateRowContent(image, description, tick);
            button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            button.Tag = $"download-select:copy:{entry.Copy.Id}";
            button.GotKeyboardFocus += (_, _) => _downloadSelectionFocus = (string)button.Tag;
            AutomationProperties.SetHelpText(button, LocalizationService.Translate("Seleccionar"));
            cards.Children.Add(button);
        }
        // (room around the cards, so the focus outline of a card against an edge is not cut off)
        var cardScroll = new ScrollViewer { Content = FocusOutlineViewport(cards), VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        if (matches.Length == 0) cardScroll.Content = Text("No games match the current filters.", 22);
        Grid.SetRow(cardScroll, 2); root.Children.Add(cardScroll);

        var footer = new Grid { Margin = new Thickness(0, 12, 0, 0) };
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var leftFooter = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        proceed.Width = 220; proceed.Height = 64;
        leftFooter.Children.Add(proceed);
        selectionCount.VerticalAlignment = VerticalAlignment.Center;
        selectionCount.LineHeight = 25;
        selectionCount.Margin = new Thickness(14, -6, 0, 0);
        leftFooter.Children.Add(selectionCount); UpdateCount();
        footer.Children.Add(leftFooter);
        var paging = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var previous = DownloadSelectionIconButton("download-select:previous", "Previous page", DownloadBackIcon(),
            () => { _downloadPage--; _downloadSelectionFocus = "download-select:previous"; Render(); });
        previous.BorderThickness = new Thickness(0);
        previous.Width = 58; previous.Height = 58; previous.IsEnabled = _downloadPage > 0;
        var pageLabel = RawText($"{_downloadPage + 1} / {pages}", 22);
        pageLabel.MinWidth = 74; pageLabel.TextAlignment = TextAlignment.Center; pageLabel.Margin = new Thickness(0, -6, 0, 0); pageLabel.VerticalAlignment = VerticalAlignment.Center;
        pageLabel.RenderTransform = new TranslateTransform(-4, -3);
        var next = DownloadSelectionIconButton("download-select:next", "Next page", new System.Windows.Shapes.Path
        {
            Data = System.Windows.Media.Geometry.Parse("M5,12 H19 M19,12 L12,5 M19,12 L12,19"),
            Width = 26, Height = 26, Stretch = Stretch.Uniform, Stroke = Brushes.White,
            StrokeThickness = 1.8, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round
        }, () => { _downloadPage++; _downloadSelectionFocus = "download-select:next"; Render(); });
        next.BorderThickness = new Thickness(0);
        next.Width = 58; next.Height = 58; next.IsEnabled = _downloadPage + 1 < pages;
        paging.Children.Add(previous); paging.Children.Add(pageLabel); paging.Children.Add(next);
        Grid.SetColumn(paging, 1); footer.Children.Add(paging);
        Grid.SetRow(footer, 3); root.Children.Add(footer);
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
        {
            if (!_downloadSelectorOpen || _modal is not null) return;
            var target = Descendants(_body).OfType<Button>().FirstOrDefault(button => Equals(button.Tag, _downloadSelectionFocus) && button.IsEnabled);
            if (target is not null) target.Focus(); else FocusFirst(_body);
        }));
    }

    private void CloseConsoleDownloadSelection()
    {
        _downloadSelectorOpen = false;
        Render();
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
            Descendants(_body).OfType<Button>().FirstOrDefault(button => Equals(button.Tag, "downloads:queue"))?.Focus()));
    }

    private async Task ConfigureConsoleDownloadsAsync()
    {
        var selected = _downloadEntries.Where(entry => entry.Selected).ToArray();
        if (selected.Length == 0) return;
        var root = await _store.GetPreferenceAsync("downloads.installRoot") ?? DownloadQueueManager.DefaultInstallRoot;
        var language = await _store.GetPreferenceAsync("downloads.language") ?? DownloadContentLanguage.DefaultCode;
        if (_closed || !_downloadSelectorOpen || _screen != "Descargas") return;
        var panel = new StackPanel();
        panel.Children.Add(Text("Configurar descargas", 32));
        panel.Children.Add(RawText(string.Join(" · ", selected.Select(entry => entry.Game.Title)), 22));
        var folderText = RawText(root, 20);
        panel.Children.Add(Button("Carpeta de instalación", () => Keyboard("Carpeta de instalación", root, value =>
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                root = value;
                folderText.Text = root;
            }
        }, "\\:/._- ()", pushCurrentModal: true)));
        panel.Children.Add(folderText);
        panel.Children.Add(Text("Los juegos instalados se actualizarán en su carpeta actual.", 19));
        var languageSelector = CreateConsoleValueSelector("download-setup:language", "Idioma", "", "Biblioteca", language,
            DownloadContentLanguage.SupportedCodes.Select(code => (code, code)).ToArray(),
            value => language = value);
        panel.Children.Add(languageSelector.Row);
        var errorText = RawText("", 19);
        errorText.SetResourceReference(TextBlock.ForegroundProperty, "ErrorBrush");
        panel.Children.Add(errorText);
        FrameworkElement? setupOverlay = null;
        Button start = null!;
        start = AsyncButton("Añadir a la cola", async () =>
        {
            if (_downloadEnqueueBusy) return;
            _downloadEnqueueBusy = true;
            start.IsEnabled = false;
            try
            {
                if (selected.Any(entry => entry.Copy.Store == "GOG") && !_vm.IsGogDownloadConnected)
                    throw new InvalidOperationException(LocalizationService.Translate("Conecta el acceso de descargas de GOG desde el escritorio antes de continuar."));
                foreach (var entry in selected.Where(entry => entry.Selected))
                {
                    await _vm.EnqueueDownloadAsync(entry.Copy, entry.Game.Title,
                        entry.Copy.IsInstalled ? entry.Copy.WorkingDirectory : root, language, entry.Copy.IsInstalled ? "Update" : "Install");
                    entry.Selected = false;
                }
                await _store.SetPreferenceAsync("downloads.installRoot", root);
                await _store.SetPreferenceAsync("downloads.language", language);
                if (ReferenceEquals(_modal, setupOverlay)) { Dismiss(); CloseConsoleDownloadSelection(); }
            }
            catch (Exception error) { errorText.Text = LocalizationService.Translate(error.Message); }
            finally { _downloadEnqueueBusy = false; start.IsEnabled = true; }
        });
        panel.Children.Add(start);
        ShowModal(panel);
        setupOverlay = _modal;
    }
}

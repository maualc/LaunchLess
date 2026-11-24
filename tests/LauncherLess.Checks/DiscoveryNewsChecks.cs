using LauncherLess.Desktop;
using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.ViewModels;
using Microsoft.Data.Sqlite;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using System.Xml;

internal static partial class Program
{
    private static async Task CheckDesktopNewsFeedSettingsAsync()
    {
        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        await library.Store.SetPreferencesAsync(new Dictionary<string, string>
        {
            ["sync.enabled"] = "false",
            ["offers.autoRefresh"] = "false",
            ["news.rss.feedUrls"] = "",
            [LocalizationService.PreferenceKey] = "es-ES",
            ["desktop.accessibility.textScale"] = "150"
        });
        using var http = new HttpClient(new FakeHandler((_, _) => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("<rss version='2.0'><channel><title>News</title></channel></rss>")
        }));
        var window = new MainWindow(library.DatabasePath)
        {
            ShowActivated = false, ShowInTaskbar = false, Left = -10000, Top = -10000, Width = 1080, Height = 700
        };
        var vm = (MainViewModel)window.DataContext;
        var serviceField = typeof(MainViewModel).GetField("_newsFeedService", BindingFlags.Instance | BindingFlags.NonPublic)!;
        ((NewsFeedService)serviceField.GetValue(vm)!).Dispose();
        serviceField.SetValue(vm, new NewsFeedService(http));
        window.Show();
        try
        {
            await window.Initialization.WaitAsync(TimeSpan.FromSeconds(20));
            var pages = (TabControl)window.FindName("MainPages");
            pages.SelectedItem = window.FindName("SettingsTab");
            var categories = (ListBox)window.FindName("SettingsCategoryList");
            categories.SelectedItem = categories.Items.OfType<ListBoxItem>().First(item => Equals(item.Tag, "news"));
            var followed = (ItemsControl)window.FindName("NewsFollowedFeeds");
            var suggested = (ItemsControl)window.FindName("NewsSuggestedFeeds");
            var input = (TextBox)window.FindName("NewsFeedAddressInput");
            var add = (Button)window.FindName("NewsFeedAddButton");
            var status = (TextBlock)window.FindName("NewsFeedEditStatus");
            var empty = (TextBlock)window.FindName("NewsFeedsEmpty");
            await window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.Loaded);

            Button RowAction(ItemsControl list, int index)
            {
                var row = (ContentPresenter)list.ItemContainerGenerator.ContainerFromIndex(index);
                return (Button)row.ContentTemplate.FindName("FeedAction", row);
            }
            static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

            Check(empty.IsVisible && !vm.CanRefreshNews && suggested.Items.Count == NewsFeedCatalog.For("es-ES").Count,
                "News settings show an empty state and localized suggestions");
            var first = NewsFeedCatalog.For("es-ES")[0];
            var follow = RowAction(suggested, 0);
            Check(AutomationProperties.GetName(follow).Contains(first.Name, StringComparison.Ordinal),
                "The keyboard action identifies the suggested source");
            Click(follow);
            await WaitForUiAsync(() => followed.Items.Count == 1 && input.IsEnabled, TimeSpan.FromSeconds(5));
            Check(!empty.IsVisible && suggested.Items.Count == NewsFeedCatalog.For("es-ES").Count - 1
                && await library.Store.GetPreferenceAsync("news.rss.feedUrls") == first.Url,
                "Following a suggested source saves it and moves it into the followed list");

            input.Text = "file:///invalid";
            Click(add);
            Check(status.IsVisible && status.Text == LocalizationService.TranslateKey("NewsFeedInvalid") && followed.Items.Count == 1,
                "Invalid URLs show a validation message by the address field");

            input.Text = "https://one.example/rss\r\nhttps://two.example/atom";
            Click(add);
            await WaitForUiAsync(() => followed.Items.Count == 3 && input.Text.Length == 0, TimeSpan.FromSeconds(5));
            Check((await library.Store.GetPreferenceAsync("news.rss.feedUrls"))?.Contains("https://two.example/atom", StringComparison.Ordinal) == true,
                "Several pasted feed URLs are saved together");
            await window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.Loaded);
            Click(RowAction(followed, 0));
            await WaitForUiAsync(() => followed.Items.Count == 2 && input.IsEnabled, TimeSpan.FromSeconds(5));
            Check(suggested.Items.Count == NewsFeedCatalog.For("es-ES").Count
                && !(await library.Store.GetPreferenceAsync("news.rss.feedUrls"))!.Contains(first.Url, StringComparison.Ordinal),
                "Removing an existing source saves the change and makes the suggestion available again");
        }
        finally { window.Close(); }
    }

    private static async Task CheckDesktopNewsPageAndMoreMenuAsync()
    {
        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        var feedA = "https://alpha.example/rss";
        var feedB = "https://beta.example/rss";
        var imageUrl = "https://cdn.alpha.example/hero.png";
        await library.Store.SetPreferencesAsync(new Dictionary<string, string>
        {
            ["sync.enabled"] = "false",
            ["offers.autoRefresh"] = "false",
            ["news.rss.feedUrls"] = feedA + "\n" + feedB,
            [LocalizationService.PreferenceKey] = "es-ES"
        });

        var pngBytes = CreateSolidPngBytes(320, 180, System.Windows.Media.Color.FromRgb(42, 120, 210));
        using var http = new HttpClient(new FakeHandler((request, _) =>
        {
            var url = request.RequestUri?.AbsoluteUri ?? "";
            if (url == feedA)
            {
                var rss = $"""
                    <rss version="2.0" xmlns:media="http://search.yahoo.com/mrss/">
                      <channel><title>Alpha Gaming</title>
                        <item>
                          <title>Alpha Hero Story</title>
                          <link>https://alpha.example/story-1</link>
                          <description>Big update with visual artwork.</description>
                          <pubDate>Tue, 24 Nov 2026 09:00:00 GMT</pubDate>
                          <media:content url="{imageUrl}" medium="image" />
                        </item>
                      </channel>
                    </rss>
                    """;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(rss, Encoding.UTF8, "application/rss+xml") };
            }
            if (url == feedB)
            {
                var rss = """
                    <rss version="2.0">
                      <channel><title>Beta Press</title>
                        <item>
                          <title>Beta Text Story</title>
                          <link>https://beta.example/story-2</link>
                          <description>Story without feed image falls back to source tint.</description>
                          <pubDate>Tue, 24 Nov 2026 08:00:00 GMT</pubDate>
                        </item>
                      </channel>
                    </rss>
                    """;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(rss, Encoding.UTF8, "application/rss+xml") };
            }
            if (url == imageUrl)
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(pngBytes) };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        var window = new MainWindow(library.DatabasePath)
        {
            ShowActivated = false, ShowInTaskbar = false, Left = -10000, Top = -10000, Width = 1440, Height = 900
        };
        var vm = (MainViewModel)window.DataContext;
        var serviceField = typeof(MainViewModel).GetField("_newsFeedService", BindingFlags.Instance | BindingFlags.NonPublic)!;
        ((NewsFeedService)serviceField.GetValue(vm)!).Dispose();
        serviceField.SetValue(vm, new NewsFeedService(http));

        var desktopNewsView = (DesktopNewsView)typeof(MainWindow).GetField("_desktopNewsView", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;
        desktopNewsView.SetNewsImageCacheForTesting(new NewsImageCache(NewsImageCache.DefaultFolder(library.DatabasePath), http));

        window.Show();
        try
        {
            await window.Initialization.WaitAsync(TimeSpan.FromSeconds(20));
            static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

            var moreButton = (Button)window.FindName("DesktopMoreButton");
            var moreLabel = (TextBlock)window.FindName("DesktopMoreLabel");
            var moreChevron = (FrameworkElement)window.FindName("DesktopMoreChevron");
            var morePopup = (Popup)window.FindName("DesktopMorePopup");
            var capturesMenuItem = (Button)window.FindName("DesktopMoreCapturesButton");
            var capturesMenuLabel = (TextBlock)window.FindName("DesktopMoreCapturesLabel");
            var newsMenuItem = (Button)window.FindName("DesktopMoreNewsButton");
            var newsMenuLabel = (TextBlock)window.FindName("DesktopMoreNewsLabel");
            var browserMenuItem = (Button)window.FindName("DesktopMoreBrowserButton");
            var browserMenuLabel = (TextBlock)window.FindName("DesktopMoreBrowserLabel");
            var desktopBrowserView = (DesktopBrowserView)typeof(MainWindow).GetField("_desktopBrowserView", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;
            desktopBrowserView.DeferWebViewInitializationForTesting = true;
            var consoleButton = (Button)window.FindName("DesktopConsoleButton");
            var sidebarStack = (StackPanel)consoleButton.Parent;

            Check(sidebarStack.Children.IndexOf(moreButton) == sidebarStack.Children.IndexOf(consoleButton) + 1,
                "El botón MÁS ocupa la posición del menú lateral donde estaba Capturas");
            Check(moreLabel.Text == "MÁS" && capturesMenuLabel.Text == "CAPTURAS" && newsMenuLabel.Text == "NOTICIAS" && browserMenuLabel.Text == "NAVEGADOR",
                "El botón MÁS y su cuadro lateral muestran textos en mayúsculas en español (incluyendo NAVEGADOR)");

            LocalizationService.SetLanguage("en-US");
            await window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.Loaded);
            Check(moreLabel.Text == "MORE" && capturesMenuLabel.Text == "CAPTURES" && newsMenuLabel.Text == "NEWS" && browserMenuLabel.Text == "BROWSER",
                "Cambiar a inglés actualiza MÁS/CAPTURAS/NOTICIAS/NAVEGADOR a MORE/CAPTURES/NEWS/BROWSER");
            LocalizationService.SetLanguage("es-ES");
            await window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.Loaded);

            // Profile tab must no longer host the old NewsHeadlines list
            var pages = (TabControl)window.FindName("MainPages");
            vm.SelectedPageIndex = 1;
            await window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.Loaded);
            var profileTab = (TabItem)pages.Items[1];
            var profileHasNewsItems = Descendants(profileTab).OfType<ItemsControl>()
                .Any(items => ReferenceEquals(items.ItemsSource, vm.NewsHeadlines));
            Check(!profileHasNewsItems, "La pestaña Perfil en escritorio ya no muestra la sección de Noticias");

            // Hovering over MORE opens the flyout box to the right and leaving closes it automatically
            var hoverEnter = new System.Windows.Input.MouseEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0) { RoutedEvent = UIElement.MouseEnterEvent };
            var hoverLeave = new System.Windows.Input.MouseEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0) { RoutedEvent = UIElement.MouseLeaveEvent };
            moreButton.RaiseEvent(hoverEnter);
            Check(morePopup.IsOpen && morePopup.Placement == PlacementMode.Right,
                "Al pasar el ratón por MÁS se despliega el cuadro de opciones hacia la derecha");
            moreButton.RaiseEvent(hoverLeave);
            await WaitForUiAsync(() => !morePopup.IsOpen, TimeSpan.FromSeconds(2));
            Check(!morePopup.IsOpen, "Al retirar el ratón de MÁS y del cuadro, el menú lateral se cierra automáticamente");

            // Hover over MORE -> navigate to Captures
            moreButton.RaiseEvent(hoverEnter);
            Check(morePopup.IsOpen, "Volver a pasar el ratón por MÁS vuelve a abrir el cuadro");
            Click(capturesMenuItem);
            Check(!morePopup.IsOpen && vm.SelectedPageIndex == 7,
                "Elegir CAPTURAS en MÁS cierra el cuadro y abre la página de Capturas");

            // Hover over MORE -> navigate to Browser
            moreButton.RaiseEvent(hoverEnter);
            Check(morePopup.IsOpen, "Pasar el ratón por MÁS abre el cuadro para elegir NAVEGADOR");
            Click(browserMenuItem);
            await WaitForUiAsync(() => vm.SelectedPageIndex == 9 && desktopBrowserView.TabCount == 1, TimeSpan.FromSeconds(5));
            Check(!morePopup.IsOpen && vm.SelectedPageIndex == 9 && desktopBrowserView.ActiveTabUrl == DesktopBrowserView.DefaultHomeUri.AbsoluteUri,
                "Elegir NAVEGADOR en MÁS cierra el cuadro y abre el navegador integrado en la página de inicio");

            // Hover over MORE -> navigate to News
            moreButton.RaiseEvent(hoverEnter);
            Check(morePopup.IsOpen, "Pasar el ratón por MÁS abre de nuevo el cuadro para elegir NOTICIAS");
            Click(newsMenuItem);
            Check(!morePopup.IsOpen && vm.SelectedPageIndex == 8,
                "Elegir NOTICIAS en MÁS cierra el cuadro y abre la página de Noticias de escritorio");

            await WaitForUiAsync(() => desktopNewsView.VisibleCardCount == 2 && desktopNewsView.HasAnyLoadedCardImage, TimeSpan.FromSeconds(10));
            Check(desktopNewsView.VisibleCardCount == 2 && desktopNewsView.HasAnyLoadedCardImage,
                "La página de Noticias de escritorio muestra las tarjetas con su imagen de fondo descargada");

            // Clicking a news card opens the article inside the integrated Desktop Browser (replacing untouched home tab)
            Click(desktopNewsView.CardButtons[0]);
            await WaitForUiAsync(() => vm.SelectedPageIndex == 9
                && desktopBrowserView.ActiveTabUrl == "https://alpha.example/story-1", TimeSpan.FromSeconds(5));
            Check(vm.SelectedPageIndex == 9
                && desktopBrowserView.TabCount == 1
                && desktopBrowserView.ActiveTabUrl == "https://alpha.example/story-1"
                && desktopBrowserView.AddressText == "https://alpha.example/story-1",
                "Hacer clic en una noticia la abre directamente en el navegador integrado");

            // Clicking a second news card opens a new tab; clicking the first again reuses its tab
            vm.NavigateCommand.Execute(8);
            await WaitForUiAsync(() => vm.SelectedPageIndex == 8, TimeSpan.FromSeconds(2));
            Click(desktopNewsView.CardButtons[1]);
            await WaitForUiAsync(() => vm.SelectedPageIndex == 9
                && desktopBrowserView.TabCount == 2
                && desktopBrowserView.ActiveTabUrl == "https://beta.example/story-2", TimeSpan.FromSeconds(5));
            Check(desktopBrowserView.TabCount == 2 && desktopBrowserView.ActiveTabUrl == "https://beta.example/story-2",
                "Abrir una segunda noticia crea una nueva pestaña en el navegador integrado");

            vm.NavigateCommand.Execute(8);
            await WaitForUiAsync(() => vm.SelectedPageIndex == 8, TimeSpan.FromSeconds(2));
            Click(desktopNewsView.CardButtons[0]);
            await WaitForUiAsync(() => vm.SelectedPageIndex == 9
                && desktopBrowserView.ActiveTabUrl == "https://alpha.example/story-1", TimeSpan.FromSeconds(5));
            Check(desktopBrowserView.TabCount == 2 && desktopBrowserView.ActiveTabUrl == "https://alpha.example/story-1",
                "Volver a abrir una noticia ya abierta reutiliza su pestaña sin duplicarla");

            // Return to News for filter and manage feeds checks
            vm.NavigateCommand.Execute(8);
            await WaitForUiAsync(() => vm.SelectedPageIndex == 8, TimeSpan.FromSeconds(2));

            // Filter by a single source via the filter pills
            var sourceFilters = (WrapPanel)typeof(DesktopNewsView).GetField("_sourceFiltersPanel", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(desktopNewsView)!;
            var filterButtons = sourceFilters.Children.OfType<Button>().ToArray();
            Check(filterButtons.Length == 3, "Cuando hay varias fuentes se muestran filtros de Últimas y cada fuente");
            Click(filterButtons[2]);
            await WaitForUiAsync(() => desktopNewsView.VisibleCardCount == 1, TimeSpan.FromSeconds(5));
            Check(desktopNewsView.VisibleCardCount == 1, "Filtrar por una fuente muestra solo sus noticias");
            Click(filterButtons[0]);
            await WaitForUiAsync(() => desktopNewsView.VisibleCardCount == 2, TimeSpan.FromSeconds(5));

            // Manage feeds button jumps directly to Settings -> News
            var manageButton = (Button)typeof(DesktopNewsView).GetField("_manageFeedsButton", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(desktopNewsView)!;
            Click(manageButton);
            var settingsCategories = (ListBox)window.FindName("SettingsCategoryList");
            Check(vm.SelectedPageIndex == 2 && Equals((settingsCategories.SelectedItem as ListBoxItem)?.Tag, "news"),
                "Gestionar fuentes desde Noticias de escritorio abre Ajustes en la sección de fuentes");

            // Collapsed sidebar hides More label & chevron and opens popup to the Right
            var sidebarToggle = (Button)window.FindName("DesktopSidebarToggleButton");
            Click(sidebarToggle);
            await window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.Loaded);
            Check(moreLabel.Visibility == Visibility.Collapsed && moreChevron.Visibility == Visibility.Collapsed,
                "Al colapsar la barra lateral se ocultan el texto y la flecha de Más");
            Click(moreButton);
            Check(morePopup.IsOpen && morePopup.Placement == PlacementMode.Right,
                "Con la barra lateral colapsada el menú Más se despliega hacia la derecha");
            morePopup.IsOpen = false;
        }
        finally { window.Close(); }
    }

    private static async Task CheckDesktopBrowserAsync()
    {
        // URL validation & address bar resolution
        Check(DesktopBrowserView.TryNormalizeBrowserUri("https://vandal.elespanol.com/noticia/1", out var validUri)
            && validUri.AbsoluteUri == "https://vandal.elespanol.com/noticia/1",
            "El navegador integrado acepta direcciones HTTPS válidas");
        Check(!DesktopBrowserView.TryNormalizeBrowserUri("javascript:alert(1)", out _)
            && !DesktopBrowserView.TryNormalizeBrowserUri("file:///C:/Windows/win.ini", out _)
            && !DesktopBrowserView.TryNormalizeBrowserUri("https://user:pass@example.com/", out _)
            && !DesktopBrowserView.TryNormalizeBrowserUri("ftp://example.com/file", out _),
            "El navegador integrado rechaza esquemas inseguros y URLs con credenciales");
        Check(DesktopBrowserView.TryResolveAddressInput("example.com", out var domainUri)
            && domainUri.AbsoluteUri == "https://example.com/",
            "Escribir un dominio en la barra de direcciones navega por HTTPS");
        Check(DesktopBrowserView.TryResolveAddressInput("elden ring", out var searchUri)
            && searchUri.AbsoluteUri == "https://www.google.com/search?q=elden%20ring",
            "Escribir texto libre en la barra de direcciones busca en Google");
        Check(DesktopBrowserView.TryResolveAddressInput("steam", out var singleWordSearch)
            && singleWordSearch.AbsoluteUri == "https://www.google.com/search?q=steam",
            "Escribir una sola palabra sin punto busca en Google en lugar de fallar como host");
        Check(!DesktopBrowserView.TryResolveAddressInput("javascript:alert(1)", out _)
            && !DesktopBrowserView.TryResolveAddressInput("file:///secret.txt", out _),
            "La barra de direcciones bloquea esquemas ajenos a HTTP(S)");

        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        await library.Store.SetPreferencesAsync(new Dictionary<string, string>
        {
            ["sync.enabled"] = "false",
            ["offers.autoRefresh"] = "false",
            [LocalizationService.PreferenceKey] = "es-ES"
        });

        var browser = new DesktopBrowserView(library.DatabasePath)
        {
            DeferWebViewInitializationForTesting = true
        };
        try
        {
            await browser.OnNavigatedToAsync();
            Check(browser.TabCount == 1 && browser.ActiveTabUrl == DesktopBrowserView.DefaultHomeUri.AbsoluteUri,
                "Al iniciar el navegador sin sesión previa se abre una pestaña inicial en Google");
            var tabStrip = (StackPanel)typeof(DesktopBrowserView).GetField("_tabStrip", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(browser)!;
            var newTabButton = (Button)typeof(DesktopBrowserView).GetField("_newTabButton", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(browser)!;
            Check(tabStrip.Children.Count == 2 && ReferenceEquals(tabStrip.Children[^1], newTabButton),
                "El botón + de nueva pestaña aparece justo a la derecha de las pestañas");

            browser.SubmitAddressForTesting("javascript:alert(1)");
            Check(browser.NoticeText == LocalizationService.TranslateKey("DesktopBrowserHttpOnly"),
                "Introducir un esquema no permitido muestra aviso y no navega");

            browser.SubmitAddressForTesting("vandal.elespanol.com");
            Check(browser.ActiveTabUrl == "https://vandal.elespanol.com/" && string.IsNullOrEmpty(browser.NoticeText),
                "Navegar a un dominio actualiza la pestaña activa y limpia avisos");

            // Create tabs up to TabLimit and confirm limit enforcement
            for (var i = 1; i < DesktopBrowserView.TabLimit; i++)
            {
                await browser.CreateNewTabForTestingAsync(new Uri($"https://site{i}.example/"));
            }
            Check(browser.TabCount == DesktopBrowserView.TabLimit,
                "El navegador permite crear pestañas hasta el límite configurado");
            await browser.CreateNewTabForTestingAsync(new Uri("https://overflow.example/"));
            Check(browser.TabCount == DesktopBrowserView.TabLimit
                && browser.NoticeText == LocalizationService.FormatKey("DesktopBrowserTabLimit", DesktopBrowserView.TabLimit),
                "Superar el límite de pestañas conserva el máximo y muestra el aviso correspondiente");

            // Release views and restore encrypted session
            browser.ReleaseBrowserViews();
            Check(browser.TabCount == 0, "Liberar las vistas del navegador limpia las pestañas en memoria");
            await browser.OnNavigatedToAsync();
            Check(browser.TabCount == DesktopBrowserView.TabLimit
                && browser.TabUrls[0] == "https://vandal.elespanol.com/",
                "Al volver al navegador se restaura la sesión cifrada con todas las pestañas guardadas");

            // Closing all tabs recreates a clean default tab
            while (browser.TabCount > 1) browser.CloseActiveTabForTesting();
            browser.CloseActiveTabForTesting();
            Check(browser.TabCount == 1 && browser.ActiveTabUrl == DesktopBrowserView.DefaultHomeUri.AbsoluteUri,
                "Cerrar la última pestaña abre automáticamente una nueva pestaña inicial");
        }
        finally
        {
            browser.Dispose();
        }
    }

    private static byte[] CreateSolidPngBytes(int width, int height, System.Windows.Media.Color color)
    {
        var stride = width * 4;
        var pixels = new byte[stride * height];
        for (var i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = color.B;
            pixels[i + 1] = color.G;
            pixels[i + 2] = color.R;
            pixels[i + 3] = 255;
        }
        var bitmap = System.Windows.Media.Imaging.BitmapSource.Create(
            width, height, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null, pixels, stride);
        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    private static async Task RunDiscoveryNewsChecksAsync()
    {
        RunNewsParserChecks();
        RunDiscoveryRankingChecks();
        await RunProfileActivityIsolationChecksAsync();
        await RunLegacyActivityMigrationChecksAsync();
        await RunBoundedFeedResponseChecksAsync();
    }

    private static void RunNewsParserChecks()
    {
        var feeds = NewsFeedService.ParseFeedUrls("https://news.example/rss\r\nhttps://atom.example/feed\nhttps://news.example/rss");
        Check(feeds.Count == 2, "La configuración conserva fuentes HTTP(S) únicas y elimina duplicados");
        Check(!NewsFeedService.TryValidateFeedUrl("javascript:alert(1)", out _)
            && !NewsFeedService.TryValidateFeedUrl("https://user:secret@news.example/feed", out _)
            && !NewsFeedService.TryValidateArticleUrl("file:///secret.txt", out _),
            "Fuentes y artículos rechazan esquemas ajenos a HTTP(S) y URLs con credenciales");
        Check(NewsFeedService.ParseFeedUrls(string.Join('\n', Enumerable.Range(0, NewsFeedService.MaximumFeeds).Select(index => $"https://feed{index}.example/rss"))).Count == NewsFeedService.MaximumFeeds,
            "La configuración acepta tantas fuentes como el máximo");
        try
        {
            NewsFeedService.ParseFeedUrls(string.Join('\n', Enumerable.Range(0, NewsFeedService.MaximumFeeds + 1).Select(index => $"https://feed{index}.example/rss")));
            throw new Exception("Se aceptaron más fuentes configurables que el máximo.");
        }
        catch (InvalidOperationException) { Check(true, "La configuración limita el número de fuentes RSS/Atom al máximo"); }

        var rss = """
            <rss version="2.0"><channel><title>Local games</title>
              <item><title>News &amp; updates</title><link>https://news.example/article</link>
                <description><![CDATA[<p>Short <b>summary</b>.</p><script>bad()</script><img src="remote.png"/>]]></description>
                <pubDate>Tue, 10 Nov 2026 12:00:00 GMT</pubDate></item>
              <item><title>Invalid link</title><link>javascript:alert(1)</link><description>Must be skipped</description></item>
            </channel></rss>
            """;
        var articles = NewsFeedService.ParseFeed(rss, "fallback", new Uri("https://news.example/rss"));
        Check(articles.Count == 1 && articles[0].Title == "News & updates"
            && articles[0].FeedTitle == "Local games" && articles[0].ArticleUrl == "https://news.example/article",
            "RSS produce artículos con título, fuente y enlace HTTP(S) validado");
        Check(articles[0].Summary.Contains("Short summary.", StringComparison.Ordinal)
            && !articles[0].Summary.Contains("<", StringComparison.Ordinal)
            && !articles[0].Summary.Contains("bad()", StringComparison.Ordinal)
            && !articles[0].Summary.Contains("remote.png", StringComparison.Ordinal),
            "El resumen RSS se reduce a texto y descarta scripts y referencias a imágenes");
        Check(articles[0].PublishedAtUtc == DateTimeOffset.Parse("2026-11-10T12:00:00Z"),
            "RSS conserva la fecha de publicación en UTC");

        var atom = """
            <feed xmlns="http://www.w3.org/2005/Atom"><title>Atom source</title>
              <entry><title>Atom article</title><link rel="alternate" href="../entry/1"/>
                <summary>Atom summary</summary><updated>2026-11-10T14:00:00+02:00</updated></entry>
            </feed>
            """;
        var atomArticles = NewsFeedService.ParseFeed(atom, "fallback", new Uri("https://atom.example/feeds/games"));
        Check(atomArticles.Count == 1 && atomArticles[0].ArticleUrl == "https://atom.example/entry/1"
            && atomArticles[0].PublishedAtUtc == DateTimeOffset.Parse("2026-11-10T12:00:00Z"),
            "Atom resuelve enlaces relativos y fechas con zona horaria");

        try
        {
            NewsFeedService.ParseFeed("<!DOCTYPE rss [<!ENTITY xxe SYSTEM 'file:///not-readable'>]><rss><channel><title>&xxe;</title></channel></rss>",
                "fallback", new Uri("https://news.example/rss"));
            throw new Exception("El parser permitió una DTD externa.");
        }
        catch (XmlException) { Check(true, "El parser rechaza DTD y entidades externas"); }
        try
        {
            NewsFeedService.ParseFeed(new string('x', 2 * 1024 * 1024 + 1), "fallback", new Uri("https://news.example/rss"));
            throw new Exception("El parser aceptó un documento superior al límite.");
        }
        catch (InvalidDataException) { Check(true, "El parser rechaza documentos que superan el límite de tamaño"); }
    }

    private static void RunDiscoveryRankingChecks()
    {
        var first = DiscoveryGame(101, "Unplayed", installed: true);
        var second = DiscoveryGame(102, "Played", installed: true);
        var hidden = DiscoveryGame(103, "Hidden", installed: true, hidden: true);
        var activity = new Dictionary<long, LocalGameActivity>
        {
            [second.Id] = new(second.Id, 1, 60, DateTimeOffset.UtcNow)
        };
        Check(GameDiscoveryService.ChooseSurprise([first, first, second, hidden], SurpriseGameScope.NoLocalSession, activity, new Random(1))?.Id == first.Id,
            "Sorpréndeme sin sesión usa IDs únicos y excluye juegos ocultos o ya registrados localmente");
        Check(GameDiscoveryService.ChooseSurprise([first, second, hidden], SurpriseGameScope.Installed, activity, new Random(1))?.Id is 101 or 102,
            "Sorpréndeme con instalados selecciona una copia instalada sin sesgo por copias duplicadas");
        Check(GameDiscoveryService.ChooseSurprise([DiscoveryGame(104, "Not installed")], SurpriseGameScope.Installed, activity) is null,
            "Sorpréndeme devuelve un conjunto vacío cuando el alcance no tiene candidatos");

        var selected = DiscoveryGame(201, "Selected");
        var similar = DiscoveryGame(202, "Similar");
        var unrelated = DiscoveryGame(203, "Unrelated");
        var snapshots = new Dictionary<long, GameMetadataSnapshot>
        {
            [selected.Id] = DiscoveryMetadata(selected.Id, ["Action RPG", "Café"], ["Studio X"]),
            [similar.Id] = DiscoveryMetadata(similar.Id, ["action-rpg", "Cafe"], ["studio x"]),
            [unrelated.Id] = DiscoveryMetadata(unrelated.Id, ["Puzzle"], ["Other"])
        };
        var recommendations = GameDiscoveryService.Recommend(selected, [similar, similar, unrelated], snapshots);
        Check(recommendations.Count == 1 && recommendations[0].Game.Id == similar.Id,
            "Más como este normaliza acentos, mayúsculas y separadores, y elimina duplicados");
        Check(recommendations[0].Score == 7 && recommendations[0].Reason.Contains("genres", StringComparison.Ordinal)
            && recommendations[0].Reason.Contains("developers", StringComparison.Ordinal),
            "La recomendación puntúa desarrolladores y géneros y muestra el motivo de la coincidencia");
        Check(recommendations[0].HasMatchedGenres && recommendations[0].DisplayGenres.SequenceEqual(["Action RPG", "Café"]),
            "La recomendación expone los géneros coincidentes normalizados para las tarjetas");
    }

    private static async Task RunProfileActivityIsolationChecksAsync()
    {
        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        await library.Store.SaveGameAsync(new("Profile activity fixture", "Windows", SessionFixtureExecutable, "", AppContext.BaseDirectory, null, "", ""));
        var game = (await library.Store.GetGamesAsync("Profile activity fixture", "all", LibraryStore.AllCollectionsId)).Single();
        var firstProfileId = await library.Store.GetActiveLocalProfileIdAsync();
        var session = await library.Store.StartSessionAsync(game.Id, game.Copies.Single().Id, null, null, profileId: firstProfileId);
        await library.Store.FinishSessionAsync(session, 90, "Finished");
        await library.SqlAsync($"UPDATE PlaySessions SET StartedAtUtc='{DateTimeOffset.UtcNow.AddDays(-120):O}',EndedAtUtc='{DateTimeOffset.UtcNow.AddDays(-120).AddSeconds(90):O}' WHERE Id={session}; UPDATE GameCopies SET PlaytimeSeconds=3600,PlaytimeState='Available' WHERE Id={game.Copies.Single().Id};");

        var firstSummary = await library.Store.GetProfileAsync(resumeAfterDays: 90);
        Check(firstSummary.LocalSessionSeconds == 90 && firstSummary.RemoteProviderSeconds == 3600
            && firstSummary.SessionsTotal == 1 && firstSummary.RecentlyPlayed.Single().Game.Id == game.Id,
            "El perfil separa horas locales de horas informadas por la tienda");
        Check(firstSummary.GamesToResume.Single().Game.Id == game.Id
            && (await library.Store.GetProfileAsync(resumeAfterDays: 180)).GamesToResume.Count == 0,
            "El umbral de 90/180 días controla de forma visible los juegos que se pueden retomar");

        var second = await library.Store.CreateLocalProfileAsync("Second activity profile");
        await library.Store.SwitchLocalProfileAsync(second.Id);
        var secondSummary = await library.Store.GetProfileAsync();
        var secondActivity = await library.Store.GetLocalGameActivityAsync();
        Check(secondSummary.LocalSessionSeconds == 0 && secondSummary.SessionsTotal == 0
            && secondSummary.RecentlyPlayed.Count == 0 && secondActivity.Count == 0,
            "Las sesiones locales del primer perfil no se muestran al cambiar de perfil");
        Check(secondSummary.PendingLocalGames.Any(pending => pending.Id == game.Id),
            "Las horas remotas no hacen que un juego parezca jugado localmente en el perfil actual");
    }

    private static async Task RunLegacyActivityMigrationChecksAsync()
    {
        using (var singleProfile = new TemporaryLibrary())
        {
            await singleProfile.Store.InitializeAsync();
            await singleProfile.Store.SaveGameAsync(new("Legacy single profile", "Windows", SessionFixtureExecutable, "", AppContext.BaseDirectory, null, "", ""));
            var game = (await singleProfile.Store.GetGamesAsync("Legacy single profile", "all", LibraryStore.AllCollectionsId)).Single();
            await singleProfile.SqlAsync(DowngradeAchievementsToV26Sql + $"\nINSERT INTO PlaySessions(GameId,GameCopyId,StartedAtUtc,EndedAtUtc,DurationSeconds,State,StableId) VALUES({game.Id},{game.Copies.Single().Id},'2020-01-01T00:00:00Z','2020-01-01T00:02:00Z',120,'Finished','migration-unattributed'); DROP TABLE GameSaveSettings; DROP TABLE GameSaveTargets; PRAGMA user_version=24;");
            await DatabaseMigrations.ApplyAsync(singleProfile.Store.DatabasePath, MigrationConnectionString(singleProfile.Store.DatabasePath));
            var profile = await singleProfile.Store.GetProfileAsync();
            Check(await singleProfile.ScalarAsync("SELECT COUNT(*) FROM PlaySessions WHERE StableId='migration-unattributed' AND ProfileId IS NOT NULL;") == 1
                && profile.LocalSessionSeconds == 120,
                "La migración atribuye el historial al perfil único que existía antes de habilitar perfiles múltiples");
        }

        using (var multipleProfiles = new TemporaryLibrary())
        {
            await multipleProfiles.Store.InitializeAsync();
            await multipleProfiles.Store.SaveGameAsync(new("Legacy multi profile", "Windows", SessionFixtureExecutable, "", AppContext.BaseDirectory, null, "", ""));
            var game = (await multipleProfiles.Store.GetGamesAsync("Legacy multi profile", "all", LibraryStore.AllCollectionsId)).Single();
            await multipleProfiles.Store.CreateLocalProfileAsync("Other profile");
            await multipleProfiles.SqlAsync(DowngradeAchievementsToV26Sql + $"\nINSERT INTO PlaySessions(GameId,GameCopyId,StartedAtUtc,EndedAtUtc,DurationSeconds,State,StableId) VALUES({game.Id},{game.Copies.Single().Id},'2020-01-01T00:00:00Z','2020-01-01T00:02:00Z',120,'Finished','migration-ambiguous'); DROP TABLE GameSaveSettings; DROP TABLE GameSaveTargets; PRAGMA user_version=24;");
            await DatabaseMigrations.ApplyAsync(multipleProfiles.Store.DatabasePath, MigrationConnectionString(multipleProfiles.Store.DatabasePath));
            Check(await multipleProfiles.ScalarAsync("SELECT COUNT(*) FROM PlaySessions WHERE StableId='migration-ambiguous' AND ProfileId IS NULL;") == 1
                && (await multipleProfiles.Store.GetProfileAsync()).LocalSessionSeconds == 0,
                "La migración conserva sin atribuir el historial ambiguo cuando ya hay varios perfiles");
        }
    }

    private static async Task RunBoundedFeedResponseChecksAsync()
    {
        var handler = new StaticResponseHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(new byte[1024 * 1024 + 1])
        });
        using var client = new HttpClient(handler);
        using var service = new NewsFeedService(client);
        var articles = await service.RefreshAsync(["https://news.example/rss"]);
        Check(articles.Count == 0 && handler.RequestCount == 1,
            "La descarga rechaza cuerpos mayores de un MiB antes de parsear XML");

        var redirectHandler = new StaticResponseHandler(_ => new HttpResponseMessage(HttpStatusCode.Redirect)
        {
            Headers = { Location = new Uri("https://other.example/rss") }
        });
        using var redirectClient = new HttpClient(redirectHandler);
        using var redirectService = new NewsFeedService(redirectClient);
        Check((await redirectService.RefreshAsync(["https://news.example/rss"])).Count == 0
            && redirectHandler.RequestCount == 1,
            "La descarga rechaza redirecciones de fuentes hacia otro host");
    }

    private static Game DiscoveryGame(long id, string title, bool installed = false, bool hidden = false)
    {
        var copies = installed
            ? new[] { new GameCopy(id * 10, id, "Steam", id.ToString(), "", "", AppContext.BaseDirectory, 0, null, InstallState: "Installed") }
            : [];
        return new Game(id, title, "Windows", "", "", "", null, "", false, hidden, 0, null, "", copies);
    }

    private static GameMetadataSnapshot DiscoveryMetadata(long gameId, string[] genres, string[] developers) =>
        new(gameId, 1, new Dictionary<GameMetadataField, GameMetadataFieldValue>
        {
            [GameMetadataField.Genres] = new(JsonSerializer.Serialize(genres), MetadataFieldSource.Manual, null, null, true),
            [GameMetadataField.Developers] = new(JsonSerializer.Serialize(developers), MetadataFieldSource.Manual, null, null, true)
        }, new Dictionary<MetadataImageRole, GameMetadataMedia>(), null, null, null);

    private static string MigrationConnectionString(string databasePath) => new SqliteConnectionStringBuilder
    {
        DataSource = databasePath,
        Mode = SqliteOpenMode.ReadWriteCreate,
        ForeignKeys = true,
        Pooling = false
    }.ToString();

    private sealed class StaticResponseHandler(Func<HttpRequestMessage, HttpResponseMessage> response) : HttpMessageHandler
    {
        public int RequestCount { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            return Task.FromResult(response(request));
        }
    }
}

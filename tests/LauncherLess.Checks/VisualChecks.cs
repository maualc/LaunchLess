using LauncherLess.Desktop;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.ViewModels;
using System.IO;
using System.Windows;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

internal static partial class Program
{
    private static int RenderAchievementUi(bool offersSearchOnly = false, bool sidebarOnly = false)
    {
        using var library = new TemporaryLibrary();
        library.Store.InitializeAsync().GetAwaiter().GetResult();
        library.SqlAsync("""
            INSERT INTO Games(Id,Title,Platform,ExecutablePath,AddedAtUtc) VALUES(1,'Juego de ejemplo con un título largo','Steam','steam://run/100','2026-01-01');
            INSERT INTO GameCopies(Id,GameId,Store,ExternalId,LaunchTarget) VALUES(1,1,'Steam','100','steam://run/100');
            INSERT INTO ProviderAccounts(Id,Provider,ExternalAccountId,DisplayName,IsActive) VALUES(1,'Steam','76561198000000001','Perfil de ejemplo',1);
            INSERT INTO Preferences(Key,Value) VALUES('achievement.profile.Steam','76561198000000001');
            INSERT INTO AchievementCatalogs(Id,Provider,ScopeId,CatalogState,UniqueDefinitionCount) VALUES(1,'Steam','100','Supported',2);
            INSERT INTO AchievementCatalogCopies VALUES(1,1);
            INSERT INTO AchievementDefinitions(Id,CatalogId,ExternalId,LockedName,UnlockedName,LockedDescription,UnlockedDescription,IsSecret) VALUES
              (1,1,'one','Primer paso','Primer paso','Completa la primera misión','Completa la primera misión',0),
              (2,1,'secret','Spoiler','Spoiler','Descripción secreta','Descripción secreta',1);
            INSERT INTO AchievementPlayerStates(ProviderAccountId,DefinitionId,State,UnlockedAtUtc,ObservedAtUtc) VALUES
              (1,1,'Unlocked','2026-10-26T12:00:00Z','2026-10-27T12:00:00Z'),(1,2,'Locked',NULL,'2026-10-27T12:00:00Z');
            INSERT INTO AchievementSyncStates(ProviderAccountId,CatalogId,ProgressReadState) VALUES(1,1,'Current');
            """).GetAwaiter().GetResult();
        library.SqlAsync("""
            WITH RECURSIVE numbers(n) AS (SELECT 2 UNION ALL SELECT n+1 FROM numbers WHERE n<1201)
            INSERT INTO Games(Id,Title,Platform,ExecutablePath,AddedAtUtc)
            SELECT n,'Stress Game '||n,'Equipo','missing-'||n,'2026-01-01' FROM numbers;
            INSERT INTO Collections(Id,Name) VALUES(1,'A, B');
            INSERT INTO GameCollections(GameId,CollectionId) VALUES(1,1);
            UPDATE Games SET IsFavorite=1 WHERE Id IN (1,2);
            UPDATE ProfileGameState SET IsFavorite=1 WHERE GameId IN (1,2);
            INSERT INTO GameCopies(GameId,Store,ExternalId,LaunchTarget,LastPlayedAtUtc) VALUES
              (1,'Epic','test-epic-1','','2026-10-26T12:00:00Z'),
              (2,'Epic','test-epic-2','','2026-10-26T11:00:00Z'),
              (3,'Steam','','','2026-10-26T10:00:00Z'),
              (4,'Equipo','','','2026-10-26T09:00:00Z'),
              (5,'Equipo','','','2026-10-26T08:00:00Z'),
              (6,'Equipo','','','2026-10-26T07:00:00Z');
            """).GetAwaiter().GetResult();
        library.SqlAsync("""
            INSERT INTO GameCopies(GameId,Store,ExternalId,LaunchTarget) VALUES
              (3,'GOG','gog-test','goggalaxy://openGameView/1'),
              (5,'Rockstar','rdr2','missing-rdr2.exe');
            """).GetAwaiter().GetResult();
        library.Store.SetPreferenceAsync("offers.autoRefresh", "false").GetAwaiter().GetResult();
        library.Store.SetPreferenceAsync("sync.enabled", "false").GetAwaiter().GetResult();
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var xaml = File.ReadAllText("src/LauncherLess.Desktop/App.xaml");
        var start = xaml.IndexOf("<Application.Resources>") + "<Application.Resources>".Length;
        app.Resources = (ResourceDictionary)XamlReader.Parse("<ResourceDictionary xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" xmlns:sys=\"clr-namespace:System;assembly=mscorlib\" xmlns:shell=\"clr-namespace:System.Windows.Shell;assembly=PresentationFramework\">" + xaml[start..xaml.IndexOf("</Application.Resources>")] + "</ResourceDictionary>");
        var result = 0;
        var hadArtifacts = Directory.Exists("artifacts");
        app.Startup += async (_, _) =>
        {
            try
            {
                var window = new MainWindow(library.DatabasePath) { ShowActivated = false, ShowInTaskbar = false, Left = -10000, Top = -10000 };
                window.Show(); await Task.Delay(900);
                var vm = (MainViewModel)window.DataContext;
                if (window.WindowStyle != WindowStyle.None || System.Windows.Shell.WindowChrome.GetWindowChrome(window)?.CaptionHeight != 40)
                    throw new Exception("La cabecera no integra el área nativa de ventana");
                foreach (var buttonName in new[] { "MinimizeWindowButton", "MaximizeWindowButton", "CloseWindowButton" })
                    if (!System.Windows.Shell.WindowChrome.GetIsHitTestVisibleInChrome((UIElement)window.FindName(buttonName)))
                        throw new Exception("Un control de ventana no recibe entrada en la cabecera");
                for (var attempt = 0; (!vm.HasGames || vm.IsLoading) && attempt < 100; attempt++) await Task.Delay(100);
                if (!sidebarOnly) await RunSearchInteractionChecksAsync(window, vm, offersSearchOnly);
                if (offersSearchOnly)
                {
                    await CheckOfferWishlistAsync(window, vm, library);
                    await CheckFeaturedOffersAsync(window, vm);
                    return;
                }
                if (!sidebarOnly) await RunLocalSessionUiChecksAsync(window, vm, library);
                vm.SelectLibraryGameCommand.Execute(vm.Games.First(game => game.Id == 1));
                vm.SelectedGameCopy = vm.SelectedGame!.Copies.First(copy => copy.Store == "Steam");
                await Task.Delay(200);
                System.Windows.Controls.TabControl? FindTabs(DependencyObject node)
                {
                    if (node is System.Windows.Controls.TabControl tabs && tabs.Items.OfType<System.Windows.Controls.TabItem>().Any(item => Equals(item.Header, "Logros") || Equals(item.Header, "Achievements"))) return tabs;
                    for (var index = 0; index < VisualTreeHelper.GetChildrenCount(node); index++)
                        if (FindTabs(VisualTreeHelper.GetChild(node, index)) is { } found) return found;
                    return null;
                }
                var tabs = FindTabs(window) ?? throw new Exception("No se encontró Logros");
                await VerifyLibraryPresentationUiAsync(window, vm, library, tabs);
                tabs = FindTabs(window) ?? tabs;
                tabs.SelectedItem = tabs.Items.OfType<System.Windows.Controls.TabItem>().Single(item => Equals(item.Header, "Logros") || Equals(item.Header, "Achievements"));
                Directory.CreateDirectory("artifacts/achievement-ui");
                foreach (var size in new[] { (1080, 700), (1440, 900) })
                {
                    vm.SelectedPageIndex = 0;
                    window.Width = size.Item1; window.Height = size.Item2;
                    tabs.BringIntoView();
                    await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle); window.UpdateLayout();
                    var root = (FrameworkElement)window.Content;
                    var image = new RenderTargetBitmap((int)root.ActualWidth, (int)root.ActualHeight, 96, 96, PixelFormats.Pbgra32); image.Render(root);
                    var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(image));
                    using var output = File.Create($"artifacts/achievement-ui/dark-{size.Item1}.png"); encoder.Save(output);
                    vm.SelectedPageIndex = 3;
                    await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle); window.UpdateLayout();
                    var connections = (System.Windows.Controls.ScrollViewer)window.FindName("ConnectionsScroll");
                    connections.ScrollToEnd();
                    await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle); window.UpdateLayout();
                    if (connections.ScrollableHeight <= 0) throw new Exception("Las conexiones nuevas no permiten desplazar la página");
                    var connectionImage = new RenderTargetBitmap((int)root.ActualWidth, (int)root.ActualHeight, 96, 96, PixelFormats.Pbgra32); connectionImage.Render(root);
                    var connectionEncoder = new PngBitmapEncoder(); connectionEncoder.Frames.Add(BitmapFrame.Create(connectionImage));
                    using var connectionOutput = File.Create($"artifacts/achievement-ui/connections-dark-{size.Item1}.png"); connectionEncoder.Save(connectionOutput);
                }
                var maximize = (System.Windows.Controls.Button)window.FindName("MaximizeWindowButton");
                maximize.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                if (window.WindowState != WindowState.Maximized || !Equals(maximize.ToolTip, LocalizationService.Translate("Restaurar"))) throw new Exception("Maximizar no actualiza el estado y la acción");
                maximize.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                if (window.WindowState != WindowState.Normal) throw new Exception("Restaurar no devuelve la ventana normal");
                ((System.Windows.Controls.Button)window.FindName("MinimizeWindowButton")).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                if (window.WindowState != WindowState.Minimized) throw new Exception("Minimizar no funciona");
                SystemCommands.RestoreWindow(window);
                await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                await RunSessionWindowCloseSetupAsync(window, vm, library);
                var closed = new TaskCompletionSource();
                window.Closed += (_, _) => closed.TrySetResult();
                typeof(MainWindow).GetField("_allowExit", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(window, true);
                ((System.Windows.Controls.Button)window.FindName("CloseWindowButton")).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
                await closed.Task;
                if (await library.ScalarAsync("SELECT COUNT(*) FROM PlaySessions WHERE State='Running'") != 0
                    || await library.ScalarAsync("SELECT COALESCE(MAX(DurationSeconds),0) FROM PlaySessions WHERE State='Interrupted'") < 2)
                    throw new Exception("Salir no guarda el último intervalo de la partida");
                Console.WriteLine("PASS: integrated caption, minimize, maximize, restore and close.");
            }
            catch (Exception exception) { Console.WriteLine(exception); result = 1; }
            finally { app.Shutdown(); }
        };
        app.Run();
        if (!hadArtifacts && Directory.Exists("artifacts"))
            try { Directory.Delete("artifacts", true); } catch { }
        return result;
    }

    private static int RenderEpicUi()
    {
        var app=new Application{ShutdownMode=ShutdownMode.OnExplicitShutdown};
        var xaml=File.ReadAllText("src/LauncherLess.Desktop/App.xaml");
        var start=xaml.IndexOf("<Application.Resources>")+"<Application.Resources>".Length;
        app.Resources=(ResourceDictionary)XamlReader.Parse("<ResourceDictionary xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" xmlns:sys=\"clr-namespace:System;assembly=mscorlib\" xmlns:shell=\"clr-namespace:System.Windows.Shell;assembly=PresentationFramework\">"+xaml[start..xaml.IndexOf("</Application.Resources>")]+"</ResourceDictionary>");
        app.Startup+=async(_,_)=>
        {
            try
            {
                var window=new MainWindow(Path.GetFullPath("artifacts/epic-ui/library.db")){ShowActivated=false,ShowInTaskbar=false,Left=-10000,Top=-10000};
                var ready=new TaskCompletionSource();
                window.Loaded+=async(_,_)=>{await Task.Delay(800);ready.TrySetResult();};
                window.Show();await ready.Task;
                var vm=(MainViewModel)window.DataContext;
                if(vm.Games.Count<400 || !vm.IsEpicConnected)throw new Exception("La vista no cargó la copia Epic completa");
                async Task Capture(string name,int width,int height,bool revealEpic=false)
                {
                    window.Width=width;window.Height=height;
                    await window.Dispatcher.InvokeAsync(()=>{},DispatcherPriority.ApplicationIdle);window.UpdateLayout();
                    if(revealEpic){((FrameworkElement)window.FindName("EpicConnectionCard")).BringIntoView();await window.Dispatcher.InvokeAsync(()=>{},DispatcherPriority.ApplicationIdle);}
                    var root=(FrameworkElement)window.Content;
                    var image=new RenderTargetBitmap((int)root.ActualWidth,(int)root.ActualHeight,96,96,PixelFormats.Pbgra32);image.Render(root);
                    var encoder=new PngBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(image));using var output=File.Create("artifacts/epic-ui/"+name+".png");encoder.Save(output);
                }
                vm.SelectedPageIndex=3;
                await Capture("connections-wide",1440,900,true);
                await Capture("connections-compact",1080,700,true);
                vm.ShowLibraryHomeCommand.Execute(null);
                await Capture("library-wide",1440,900);
                var game=vm.Games.First(g=>g.Copies.Any(c=>c.Store=="Epic" && !c.IsInstalled && c.PlaytimeState=="Unknown"));
                vm.SelectLibraryGameCommand.Execute(game);vm.SelectedGameCopy=game.Copies.First(c=>c.Store=="Epic");
                await Capture("uninstalled-wide",1440,900);
                await Capture("uninstalled-compact",1080,700);
                vm.SelectedGameCopy=vm.SelectedGameCopy with{InstallState="Installed",WorkingDirectory=Path.GetTempPath()};
                if(vm.IsEpicInstallAction)throw new Exception("La acción instalada no cambió a Jugar");
                await Capture("installed-compact",1080,700);
                var longTitle=vm.Games.Where(g=>g.Copies.Any(c=>c.Store=="Epic")).MaxBy(g=>g.Title.Length)!;
                vm.SelectLibraryGameCommand.Execute(longTitle);
                await Capture("long-title-compact",1080,700);
                var noImage=game with{CoverPath=null,AvailableCopies=[game.Copies.First(c=>c.Store=="Epic") with{CoverCachePath=null,BackgroundCachePath=null,CoverUrl=null,BackgroundUrl=null,IconUrl=null}]};
                vm.SelectLibraryGameCommand.Execute(noImage);
                await Capture("missing-image-compact",1080,700);
                Console.WriteLine("PASS: 9 renders WPF de Epic, biblioteca completa, cuenta, títulos, imágenes y acción por copia.");
                window.Close();
            }
            catch(Exception exception){Console.Error.WriteLine(exception);Environment.ExitCode=1;}
            finally{app.Shutdown();}
        };
        app.Run();return Environment.ExitCode;
    }
}

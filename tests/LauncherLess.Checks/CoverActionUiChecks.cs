using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Threading;
using LauncherLess.Desktop;
using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.ViewModels;

internal static partial class Program
{
    private static int RunCoverActionUiChecks()
    {
        using var library = new TemporaryLibrary();
        library.Store.InitializeAsync().GetAwaiter().GetResult();
        var root = library.Root.Replace("'", "''");
        library.SqlAsync($"""
            INSERT INTO Games(Id,Title,Platform,ExecutablePath,AddedAtUtc) VALUES
                (1,'112 Operator','Windows','','2026-01-01'),(2,'Installed fixture','Windows','','2026-01-01');
            INSERT INTO GameCopies(Id,GameId,Store,ExternalId,LaunchTarget,WorkingDirectory,InstallState,LastPlayedAtUtc) VALUES
                (1,1,'Epic','fixture','','','NotInstalled','2026-10-26T12:00:00Z'),
                (2,1,'Steam','4294967295','steam://run/4294967295','','NotInstalled','2026-10-26T12:00:00Z'),
                (3,2,'Steam','481','steam://run/481','{root}','Installed',NULL);
            UPDATE GameCopies SET ProviderNamespace='fixture', CatalogItemId='fixture' WHERE Id=1;
            INSERT INTO ProviderAccounts(Id,Provider,ExternalAccountId,DisplayName,IsActive) VALUES(99,'Epic','fixture','Fixture',1);
            INSERT INTO GameCopyOwnership(AccountId,GameCopyId,IsPresent,LastSeenAtUtc,LastCompleteSyncId) VALUES(99,1,1,'2026-10-29','fixture');
            INSERT INTO Preferences(Key,Value) VALUES('offers.autoRefresh','false'),('sync.enabled','false');
            """).GetAwaiter().GetResult();
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var xaml = File.ReadAllText("src/LauncherLess.Desktop/App.xaml");
        var start = xaml.IndexOf("<Application.Resources>") + "<Application.Resources>".Length;
        app.Resources = (ResourceDictionary)XamlReader.Parse("<ResourceDictionary xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" xmlns:sys=\"clr-namespace:System;assembly=mscorlib\" xmlns:shell=\"clr-namespace:System.Windows.Shell;assembly=PresentationFramework\">" + xaml[start..xaml.IndexOf("</Application.Resources>")] + "</ResourceDictionary>");
        var result = 0;
        app.Startup += async (_, _) =>
        {
            MainWindow? window = null;
            try
            {
                window = new MainWindow(library.DatabasePath) { ShowInTaskbar = false, ShowActivated = true, WindowStartupLocation = WindowStartupLocation.Manual, Left = 0, Top = 0, Width = 1080, Height = 700, Topmost = true };
                window.Show(); window.Activate();
                var vm = (MainViewModel)window.DataContext;
                await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                await window.Initialization.WaitAsync(TimeSpan.FromSeconds(20));
                await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                window.UpdateLayout();
                Directory.CreateDirectory("artifacts/cover-actions-ui");
                var gallery = (ItemsControl)window.FindName("LibraryHomeItems");
                var recent = (ScrollViewer)window.FindName("RecentGamesScroll");
                Button FindDownloadButton(DependencyObject container) => Descendants(container).OfType<Button>()
                    .FirstOrDefault(item => item.Name == "LibraryCoverDownloadButton" && item.DataContext is Game { Id: 1 }
                        && (container != gallery || !Descendants(recent).Contains(item)))
                    ?? throw new Exception($"Missing download control in {(container == gallery ? "library" : "recent")}: offset {window.LibraryHomeScroll.VerticalOffset}, recent count {vm.LibraryRecentlyPlayed.Count}, recent visible {recent.IsVisible}.");
                foreach (var (width, height, language) in new[] { (1080, 700, "en-US"), (1440, 900, "es-ES") })
                {
                  window.Width = width; window.Height = height; LocalizationService.SetLanguage(language);
                  await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle); window.UpdateLayout();
                  foreach (var (container, label) in new (DependencyObject, string)[] { (gallery, "all"), (recent, "recent") })
                  {
                    Keyboard.ClearFocus();
                    if (container == gallery) window.LibraryHomeScroll.ScrollToEnd();
                    else window.LibraryHomeScroll.ScrollToTop();
                    await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle); window.UpdateLayout();
                    var button = FindDownloadButton(container);
                    FrameworkElement area = (FrameworkElement)button.Parent;
                    area.BringIntoView(); window.UpdateLayout();
                    var selectionButton = ((Panel)area).Children.OfType<Button>().First(item => item.Name != "LibraryCoverDownloadButton");
                    Keyboard.Focus(selectionButton); await Task.Delay(100); window.UpdateLayout();
                    if (!button.IsVisible) throw new Exception($"The download button is not available when its card has keyboard focus in {label}.");
                    var corner = button.TranslatePoint(new Point(button.ActualWidth, button.ActualHeight), area);
                    if (Math.Abs(corner.X - area.ActualWidth) > 12 || Math.Abs(corner.Y - area.ActualHeight) > 12)
                        throw new Exception($"The download button is not in the bottom-right corner in {label}.");
                    SavePresentationImage((FrameworkElement)window.Content, $"artifacts/cover-actions-ui/{label}-{language}.png", 1);
                    button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button));
                    if (button.ContextMenu is not { IsOpen: true } menu || menu.Items.Count != 2)
                        throw new Exception($"The button did not open the copy selector in {label}.");
                    if (menu.Items[0] is not MenuItem first || !first.Header.ToString()!.Contains("LauncherLess", StringComparison.Ordinal))
                        throw new Exception($"LauncherLess is not the first installation option in {label}.");
                    menu.IsOpen = false;
                    var originalGame = (Game)area.DataContext;
                    var installedCopy = originalGame.Copies[0] with { Store = "Steam", InstallState = "Installed", WorkingDirectory = library.Root };
                    area.DataContext = originalGame with { AvailableCopies = [installedCopy] };
                    window.UpdateLayout();
                    if (button.IsVisible) throw new Exception($"The download button is visible for an installed game in {label}.");
                    area.ClearValue(FrameworkElement.DataContextProperty);
                    button = FindDownloadButton(container);
                    area = (FrameworkElement)button.Parent;
                    selectionButton = ((Panel)area).Children.OfType<Button>().First(item => item.Name != "LibraryCoverDownloadButton");
                    Keyboard.Focus(selectionButton); await Task.Delay(150); window.UpdateLayout();
                    if (!button.IsVisible) throw new Exception($"The download button is not available on keyboard focus in {label} (focus: {area.IsKeyboardFocusWithin}, game: {area.DataContext}).");
                  }
                }
                window.LibraryHomeScroll.ScrollToEnd();
                await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                ApplicationCommands.Find.Execute(null, window);
                await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                if (window.LibraryHomeScroll.VerticalOffset != 0 || !((TextBox)window.FindName("LibrarySearchInput")).IsKeyboardFocused)
                    throw new Exception("Finding a game must return to the library header and focus the search field.");
                Keyboard.ClearFocus();
                window.LibraryHomeScroll.ScrollToEnd();
                await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                window.UpdateLayout();
                var activeButton = FindDownloadButton(gallery);
                activeButton.BringIntoView();
                var indicator = (LauncherLess.Desktop.Presentation.DownloadIndicator)activeButton.Content;
                DownloadJob Fixture(string state) => new("indicator-fixture", 1, 1, "Epic", "fixture", "112 Operator", library.Root, library.Root, "en", state: state, progressPercent: 50, progressPhase: "Downloading");
                var fixture = Fixture("Downloading");
                vm.DownloadJobs.Add(fixture);
                await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                window.UpdateLayout();
                if (!indicator.HasJob || !activeButton.IsVisible) throw new Exception("An active cover download must stay visible without hover or focus.");
                if (SystemParameters.ClientAreaAnimation && !indicator.HasAnimatedProperties) throw new Exception("An active download must animate when Windows allows motion.");
                SavePresentationImage((FrameworkElement)window.Content, "artifacts/cover-actions-ui/active-download.png", 1);
                vm.DownloadJobs[vm.DownloadJobs.IndexOf(fixture)] = fixture = Fixture("Paused");
                window.UpdateLayout();
                if (!indicator.HasJob || indicator.HasAnimatedProperties) throw new Exception("A paused download must retain its ring and stop motion.");
                activeButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, activeButton));
                if (vm.SelectedPageIndex != 6) throw new Exception("A paused cover download must open Downloads directly.");
                vm.DownloadJobs[vm.DownloadJobs.IndexOf(fixture)] = Fixture("Completed");
                if (indicator.HasJob || indicator.HasAnimatedProperties) throw new Exception("Completion must clear active download feedback.");
                vm.DownloadJobs.Clear();
                Console.WriteLine("PASS: cover keyboard focus, position, copy selector, active download, pause and completion in All and Recent.");
            }
            catch (Exception error) { Console.Error.WriteLine(error); result = 1; }
            finally
            {
                if (window is not null) { typeof(MainWindow).GetField("_allowExit", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(window, true); window.Close(); }
                app.Shutdown();
            }
        };
        app.Run();
        return result;
    }
}

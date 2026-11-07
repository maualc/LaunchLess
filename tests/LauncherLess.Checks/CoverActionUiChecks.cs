using System.IO;
using System.Runtime.InteropServices;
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
    [StructLayout(LayoutKind.Sequential)]
    private struct CoverTestPoint { public int X; public int Y; }
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out CoverTestPoint point);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);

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
        GetCursorPos(out var originalCursor);
        var result = 0;
        app.Startup += async (_, _) =>
        {
            MainWindow? window = null;
            try
            {
                window = new MainWindow(library.DatabasePath) { ShowInTaskbar = false, ShowActivated = true, WindowStartupLocation = WindowStartupLocation.Manual, Left = 0, Top = 0, Width = 1080, Height = 700, Topmost = true };
                window.Show(); window.Activate();
                var vm = (MainViewModel)window.DataContext;
                for (var attempt = 0; (!vm.HasGames || vm.IsLoading) && attempt < 100; attempt++) await Task.Delay(100);
                await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                window.UpdateLayout();
                var gallery = Descendants(window).OfType<ItemsControl>().First(control => ReferenceEquals(control.ItemsSource, vm.GalleryGames));
                var recent = (ScrollViewer)window.FindName("RecentGamesScroll");
                Directory.CreateDirectory("artifacts/cover-actions-ui");
                foreach (var (width, height, language) in new[] { (1080, 700, "en-US"), (1440, 900, "es-ES") })
                {
                  window.Width = width; window.Height = height; LocalizationService.SetLanguage(language);
                  await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle); window.UpdateLayout();
                  foreach (var (container, label) in new (DependencyObject, string)[] { (gallery, "all"), (recent, "recent") })
                  {
                    var button = Descendants(container).OfType<Button>().First(item => item.Name == "LibraryCoverDownloadButton" && item.DataContext is Game { Id: 1 });
                    var area = (FrameworkElement)button.Parent;
                    area.BringIntoView(); window.UpdateLayout();
                    var point = area.PointToScreen(new Point(area.ActualWidth / 2, area.ActualHeight / 2));
                    SetCursorPos((int)point.X, (int)point.Y); await Task.Delay(350); Mouse.Synchronize(); window.UpdateLayout();
                    if (!area.IsMouseOver || !button.IsVisible) throw new Exception($"The download button is not visible on hover in {label}: screen={point}, mouseOver={area.IsMouseOver}, focused={window.IsActive}, button={button.Visibility}, installed={((Game)button.DataContext).IsInstalled}, copies={string.Join(';', ((Game)button.DataContext).Copies.Select(copy => $"{copy.Store}:{copy.InstallState}:{copy.WorkingDirectory}:{copy.IsInstalled}"))}, directlyOver={Mouse.DirectlyOver?.GetType().Name}.");
                    var corner = button.TranslatePoint(new Point(button.ActualWidth, button.ActualHeight), area);
                    if (Math.Abs(corner.X - area.ActualWidth) > 12 || Math.Abs(corner.Y - area.ActualHeight) > 12)
                        throw new Exception($"The download button is not in the bottom-right corner in {label}.");
                    SavePresentationImage((FrameworkElement)window.Content, $"artifacts/cover-actions-ui/{label}-{language}.png", 1);
                    var buttonPoint = button.PointToScreen(new Point(button.ActualWidth / 2, button.ActualHeight / 2));
                    SetCursorPos((int)buttonPoint.X, (int)buttonPoint.Y); await Task.Delay(200); Mouse.Synchronize();
                    if (!button.IsVisible) throw new Exception($"The button disappeared when the pointer entered it in {label}.");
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
                    var header = window.PointToScreen(new Point(500, 20));
                    SetCursorPos((int)header.X, (int)header.Y); await Task.Delay(150); Mouse.Synchronize();
                    var selectionButton = ((Panel)area).Children.OfType<Button>().First(item => item.Name != "LibraryCoverDownloadButton");
                    Keyboard.Focus(selectionButton); await Task.Delay(150); window.UpdateLayout();
                    if (!button.IsVisible) throw new Exception($"The download button is not available on keyboard focus in {label}.");
                  }
                }
                Keyboard.ClearFocus();
                var activeButton = Descendants(gallery).OfType<Button>().First(item => item.Name == "LibraryCoverDownloadButton" && item.DataContext is Game { Id: 1 });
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
                Console.WriteLine("PASS: cover hover, position, copy selector, active download, pause and completion in All and Recent.");
            }
            catch (Exception error) { Console.Error.WriteLine(error); result = 1; }
            finally
            {
                SetCursorPos(originalCursor.X, originalCursor.Y);
                if (window is not null) { typeof(MainWindow).GetField("_allowExit", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(window, true); window.Close(); }
                app.Shutdown();
            }
        };
        app.Run();
        return result;
    }
}

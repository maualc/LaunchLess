using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using LaunchLess.App.Avalonia;
using LaunchLess.Avalonia.Checks;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Offers;
using LaunchLess.Platform.Linux;
using Microsoft.Data.Sqlite;

if (args is ["--appearance-checks"])
    return await AvaloniaAppearanceChecks.RunAsync();

if (!OperatingSystem.IsLinux())
{
    Console.Error.WriteLine("These checks require Linux.");
    return 2;
}

if (args is ["--video-preview", var fixture]) return VideoCheckApplication.Check(fixture);
if (args is ["--steam-description-preview", var description]) return VideoCheckApplication.Check(description, steamDescription: true);
if (args is ["--plugin-host-check", var application, var plugin])
    return await LinuxPluginHostCheck.RunAsync(application, plugin);

await CheckConsoleAsync();
Console.WriteLine("PASS: Avalonia Console navigation, dedicated Console shell, Game overlay, Desktop parity dialogs, virtual keyboard, filters, game editor, command palette, scheduling, profiles and activity.");
return 0;

[SupportedOSPlatform("linux")]
static async Task CheckConsoleAsync()
{
    var root = Directory.CreateTempSubdirectory("launchless-avalonia-checks-");
    try
    {
        Environment.SetEnvironmentVariable("XDG_DATA_HOME", Path.Combine(root.FullName, "data"));
        Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", Path.Combine(root.FullName, "runtime"));
        using (var library = await LinuxLibrarySession.OpenAsync(XdgPlatformPaths.Resolve()))
        {
            foreach (var title in new[] { "Amber", "Quartz" })
            {
                var executable = Path.Combine(root.FullName, title);
                await File.WriteAllTextAsync(executable, "#!/bin/sh\nexit 0\n");
                File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserExecute);
                await library.Store.SaveGameAsync(new GameDraft($"LaunchLess Test {title}", "Linux", executable, "", "", null, "", ""));
            }
            var favorite = (await library.Store.GetGamesAsync("Quartz", "all", LaunchLess.Desktop.Infrastructure.LibraryStore.AllCollectionsId)).Single();
            await library.Store.SetFavoriteAsync(favorite.Id, true);
            await library.Store.SetPreferenceAsync("audio.ambient.enabled", "false");
            var playSession = await library.Store.StartSessionAsync(favorite.Id, favorite.SourceCopies.Single().Id);
            await library.Store.FinishSessionAsync(playSession, 1800, "Finished");
            await library.Store.SetOfferTrackedAsync(new GameOffer("SteamStore", "42", "Wishlist fixture",
                GameOfferKind.Discount, OfferProductKind.Game, "Steam", "US", null, null, null,
                "https://store.steampowered.com/app/42/", null, null, null, null, null, "Steam", null, DateTimeOffset.UtcNow), true);
        }

        await using var session = HeadlessUnitTestSession.StartNew(typeof(CheckAppBuilder));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await session.Dispatch(async () =>
        {
            if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
            var window = new LibraryWindow(new LinuxActivationRequest(true, "LaunchLess Test "));
            try
            {
                window.Show();
                var games = window.FindControl<ListBox>("GamesList")!;
                while (games.ItemCount < 2 && !timeout.IsCancellationRequested) await Task.Delay(20);
                Check(games.ItemCount == 2, window.FindControl<TextBlock>("StatusText")?.Text ?? "The library did not load.");
                Check(window.WindowState == WindowState.FullScreen && games.SelectedIndex == 0, "Console opens fullscreen with a selection.");
                var activityButton = window.FindControl<Button>("ActivityButton")!;
                activityButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Window? activity;
                while ((activity = window.OwnedWindows.FirstOrDefault(dialog => dialog.Title == "Activity")) is null
                    && !timeout.IsCancellationRequested) await Task.Delay(20);
                if (activity is null) throw new InvalidOperationException("The profile activity dialog did not open.");
                var sections = activity.FindControl<TabControl>("Sections")!;
                Check(activity.FindControl<TextBlock>("Summary")!.Text!.EndsWith("1 session", StringComparison.Ordinal)
                    && sections.ItemCount >= 4, "Activity exposes the persisted session, calendar, stores and year in review.");
                window.HandleGamepad(GamepadNavigationAction.Right);
                Check(sections.SelectedIndex == 1, "The controller can switch activity tabs.");
                window.HandleGamepad(GamepadNavigationAction.Back);
                while (!activityButton.IsEnabled && !timeout.IsCancellationRequested) await Task.Delay(20);
                var offersButton = window.FindControl<Button>("OffersButton")!;
                offersButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Window? offers;
                while ((offers = window.OwnedWindows.FirstOrDefault(dialog => dialog.Title == "Offers and wishlist")) is null
                    && !timeout.IsCancellationRequested) await Task.Delay(20);
                if (offers is null) throw new InvalidOperationException("The offers dialog did not open.");
                await ((OffersWindow)offers).FinishPendingWorkAsync();
                var offerFilter = offers.FindControl<ComboBox>("FilterBox")!;
                for (var index = 0; index < 4; index++) window.HandleGamepad(GamepadNavigationAction.Right);
                var offerList = offers.FindControl<ListBox>("OffersList")!;
                while (offerList.ItemCount != 1 && !timeout.IsCancellationRequested) await Task.Delay(20);
                Check(offerFilter.SelectedIndex == 4 && (offerList.SelectedItem as OfferRow)?.Title == "Wishlist fixture",
                    "The controller can browse an existing wishlist without a network request.");
                window.HandleGamepad(GamepadNavigationAction.QuickMenu);
                await ((OffersWindow)offers).FinishPendingWorkAsync();
                Check(offerList.ItemCount == 0, $"Removing a wishlist entry refreshes the list. {offers.FindControl<TextBlock>("OfferStatus")?.Text}");
                window.HandleGamepad(GamepadNavigationAction.Back);
                while (!offersButton.IsEnabled && !timeout.IsCancellationRequested) await Task.Delay(20);
                var pluginsButton = window.FindControl<Button>("PluginsButton")!;
                Check(pluginsButton.IsEnabled, "The Linux library opened the plugin catalog for this profile.");
                pluginsButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var plugins = window.OwnedWindows.OfType<PluginsWindow>().Single();
                Check(plugins.FindControl<TextBlock>("PluginTitle")!.Text == "No plugins installed",
                    "The plugin manager exposes an empty catalog for a fresh profile.");
                window.HandleGamepad(GamepadNavigationAction.Right);
                Check(plugins.FindControl<Button>("InstallButton")!.IsFocused, "The controller can reach package installation.");
                window.HandleGamepad(GamepadNavigationAction.Back);
                while (!pluginsButton.IsEnabled && !timeout.IsCancellationRequested) await Task.Delay(20);
                var surpriseButton = window.FindControl<Button>("SurpriseButton")!;
                Check(surpriseButton.IsEnabled, "Surprise me is available once the library has games.");
                surpriseButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                SurprisePickerWindow? surprise;
                while ((surprise = window.OwnedWindows.OfType<SurprisePickerWindow>().FirstOrDefault()) is null
                    && !timeout.IsCancellationRequested) await Task.Delay(20);
                if (surprise is null) throw new InvalidOperationException("The Surprise me dialog did not open.");
                var firstPick = surprise.FindControl<TextBlock>("PickedTitle")!.Text;
                Check(firstPick is "LaunchLess Test Amber" or "LaunchLess Test Quartz", "Surprise me picks an eligible installed game.");
                surprise.FindControl<Button>("SpinButton")!.Focus();
                window.HandleGamepad(GamepadNavigationAction.Play);
                var secondPick = surprise.FindControl<TextBlock>("PickedTitle")!.Text;
                Check(secondPick != firstPick && secondPick is "LaunchLess Test Amber" or "LaunchLess Test Quartz",
                    "Spinning again with two candidates avoids repeating the previous pick.");
                window.HandleGamepad(GamepadNavigationAction.Right);
                window.HandleGamepad(GamepadNavigationAction.Play);
                while (!surpriseButton.IsEnabled && !timeout.IsCancellationRequested) await Task.Delay(20);
                Check((games.SelectedItem as LibraryEntry)?.Title == secondPick, "Selecting the picked game focuses it in the library.");
                games.SelectedIndex = 0;
                window.HandleGamepad(GamepadNavigationAction.QuickMenu);
                var menu = window.OwnedWindows.OfType<QuickMenuWindow>().Single();
                var apply = menu.FindControl<Button>("SaveMusicButton")!;
                while (!apply.IsEnabled && !timeout.IsCancellationRequested) await Task.Delay(20);
                var trackChoice = menu.FindControl<ComboBox>("AmbientMusicTrack")!;
                trackChoice.Focus();
                window.HandleGamepad(GamepadNavigationAction.Right);
                Check(trackChoice.SelectedIndex == 1, "The controller can select the second ambient track.");
                var volume = menu.FindControl<Slider>("AmbientMusicVolume")!;
                volume.Focus();
                window.HandleGamepad(GamepadNavigationAction.Left);
                Check(volume.Value == 45, "Controller directions change the ambient volume.");
                apply.Focus();
                window.HandleGamepad(GamepadNavigationAction.Play);
                while (!apply.IsEnabled && !timeout.IsCancellationRequested) await Task.Delay(20);
                Check(menu.FindControl<TextBlock>("StatusText")!.Text == "Console music settings saved.",
                    "Console music settings can be applied with the controller.");
                window.HandleGamepad(GamepadNavigationAction.Back);
                while (!games.IsFocused && !timeout.IsCancellationRequested) await Task.Delay(20);
                games.Focus();
                window.HandleGamepad(GamepadNavigationAction.Down);
                Check(games.SelectedIndex == 1, "Controller direction moves the Console selection.");

                var keyboard = window.FindControl<ConsoleSearchPanel>("ConsoleSearch")!;
                var query = keyboard.FindControl<TextBox>("QueryBox")!;
                window.HandleGamepad(GamepadNavigationAction.Search);
                Check(keyboard.IsVisible && !games.IsEffectivelyEnabled, "Opening the keyboard keeps controller focus outside the library.");
                window.HandleGamepad(GamepadNavigationAction.Play);
                Check(query.Text == "LaunchLess Test Q", "Controller confirmation enters the current key.");
                for (var index = 0; index < 3; index++) window.HandleGamepad(GamepadNavigationAction.Down);
                for (var index = 0; index < 4; index++) window.HandleGamepad(GamepadNavigationAction.Right);
                window.HandleGamepad(GamepadNavigationAction.Play);
                while (games.ItemCount != 1 && !timeout.IsCancellationRequested) await Task.Delay(20);
                Check(!keyboard.IsVisible && games.ItemCount == 1 && ((LibraryEntry)games.SelectedItem!).Title == "LaunchLess Test Quartz",
                    "Submitting the controller search filters and refocuses the library.");

                window.HandleGamepad(GamepadNavigationAction.Search);
                window.HandleGamepad(GamepadNavigationAction.Play);
                window.HandleGamepad(GamepadNavigationAction.Back);
                Check(games.ItemCount == 1 && !keyboard.IsVisible, "Cancelling search preserves the last submitted filter.");

                window.FindControl<TextBox>("SearchBox")!.Text = "";
                games.Focus();
                window.HandleGamepad(GamepadNavigationAction.Up);
                window.HandleGamepad(GamepadNavigationAction.Right);
                Check(window.FindControl<Button>("FiltersButton")!.IsFocused, "The controller can reach saved library filters.");
                window.HandleGamepad(GamepadNavigationAction.Play);
                Window? filters;
                while ((filters = window.OwnedWindows.FirstOrDefault(dialog => dialog.Title == "Library filters")) is null
                    && !timeout.IsCancellationRequested) await Task.Delay(20);
                if (filters is null) throw new InvalidOperationException("The controller did not open the saved filters.");
                var presets = filters.FindControl<ListBox>("PresetsList")!;
                for (var index = 1; index < presets.ItemCount; index++) window.HandleGamepad(GamepadNavigationAction.Down);
                window.HandleGamepad(GamepadNavigationAction.Play);
                while ((games.ItemCount != 1 || !window.FindControl<Button>("FiltersButton")!.IsEnabled)
                    && !timeout.IsCancellationRequested) await Task.Delay(20);
                Check(games.ItemCount == 1 && ((LibraryEntry)games.SelectedItem!).Title == "LaunchLess Test Quartz",
                    "The saved Favorites filter shows only the favorite game.");

                var editButton = window.FindControl<Button>("EditGameButton")!;
                editButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Window? editor;
                while ((editor = window.OwnedWindows.FirstOrDefault(dialog => dialog.Title == "Edit game")) is null
                    && !timeout.IsCancellationRequested) await Task.Delay(20);
                if (editor is null) throw new InvalidOperationException("The selected game did not open in the editor.");
                editor.FindControl<TextBox>("TitleBox")!.Text = "LaunchLess Test Quartz edited";
                editor.FindControl<TextBox>("NotesBox")!.Text = "- [x] Tested on Linux";
                editor.FindControl<Button>("SaveButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                while ((!editButton.IsEnabled || (games.SelectedItem as LibraryEntry)?.Title != "LaunchLess Test Quartz edited")
                    && !timeout.IsCancellationRequested) await Task.Delay(20);
                Check((games.SelectedItem as LibraryEntry)?.Title == "LaunchLess Test Quartz edited", "The game editor saves and refreshes the selected title.");
                editButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                while ((editor = window.OwnedWindows.FirstOrDefault(dialog => dialog.Title == "Edit game")) is null
                    && !timeout.IsCancellationRequested) await Task.Delay(20);
                Check(editor?.FindControl<TextBox>("NotesBox")!.Text == "- [x] Tested on Linux", "The game editor persists checklist notes.");
                editor!.Close();
                while (!editButton.IsEnabled && !timeout.IsCancellationRequested) await Task.Delay(20);

                window.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.K, KeyModifiers = KeyModifiers.Control });
                Window? palette;
                while ((palette = window.OwnedWindows.FirstOrDefault(dialog => dialog.Title == "Command palette")) is null
                    && !timeout.IsCancellationRequested) await Task.Delay(20);
                if (palette is null) throw new InvalidOperationException("Ctrl+K did not open the command palette.");
                palette.FindControl<TextBox>("QueryBox")!.Text = "Amber";
                palette.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
                while ((games.SelectedItem as LibraryEntry)?.Title != "LaunchLess Test Amber" && !timeout.IsCancellationRequested)
                    await Task.Delay(20);
                Check((games.SelectedItem as LibraryEntry)?.Title == "LaunchLess Test Amber",
                    "The command palette opens a game outside the active library filter.");

                var scheduled = new DownloadScheduleWindow(DateTimeOffset.Now.AddMinutes(25));
                var scheduling = scheduled.ShowDialog<DateTimeOffset?>(window);
                scheduled.HandleGamepad(GamepadNavigationAction.Play);
                var start = await scheduling.WaitAsync(timeout.Token);
                Check(start is { } time && time.Offset == TimeSpan.Zero && time > DateTimeOffset.UtcNow,
                    "The scheduling dialog converts the selected local start time to UTC.");

                games.Focus();
                window.HandleGamepad(GamepadNavigationAction.Up);
                Check(window.FindControl<Button>("ProfilesButton")!.IsFocused, "The controller can reach the toolbar from the first game.");
                window.HandleGamepad(GamepadNavigationAction.Play);
                Window? profile = null;
                while ((profile = window.OwnedWindows.FirstOrDefault(dialog => dialog.Title == "Local profiles")) is null
                    && !timeout.IsCancellationRequested) await Task.Delay(20);
                if (profile is null) throw new InvalidOperationException("The controller did not open local profiles from the Console toolbar.");
                window.HandleGamepad(GamepadNavigationAction.Search);
                Check(profile.FindControl<ConsoleSearchPanel>("ProfileKeyboard")!.IsVisible, "The controller opens a keyboard for the profile name.");
                window.HandleGamepad(GamepadNavigationAction.Play);
                for (var index = 0; index < 3; index++) window.HandleGamepad(GamepadNavigationAction.Down);
                for (var index = 0; index < 4; index++) window.HandleGamepad(GamepadNavigationAction.Right);
                window.HandleGamepad(GamepadNavigationAction.Play);
                Check(profile.FindControl<TextBox>("NameBox")!.Text == "Q", "The virtual keyboard submits the name to the profile dialog.");
                window.HandleGamepad(GamepadNavigationAction.Down);
                window.HandleGamepad(GamepadNavigationAction.Play);
                while (games.ItemCount != 0 && !timeout.IsCancellationRequested) await Task.Delay(20);
                Check(games.ItemCount == 0, "The new profile opens its empty library without a physical keyboard.");
            }
            finally { window.Close(); }
            await ExtendedAvaloniaChecks.RunAsync(Check);
            return true;
        }, CancellationToken.None);
    }
    finally
    {
        SqliteConnection.ClearAllPools();
        root.Delete(recursive: true);
    }
}

static void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

public static class CheckAppBuilder
{
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<LaunchLessApplication>().UseHeadless(new AvaloniaHeadlessPlatformOptions());
}

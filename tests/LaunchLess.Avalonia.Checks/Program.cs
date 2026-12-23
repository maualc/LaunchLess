using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using LaunchLess.App.Avalonia;
using LaunchLess.Avalonia.Checks;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Offers;
using LaunchLess.Platform.Linux;
using Microsoft.Data.Sqlite;
using static CheckEnvironment;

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
        UseTemporaryXdgPaths(root.FullName);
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
            await library.Store.SetPreferenceAsync("offers.autoRefresh", "false");
            var playSession = await library.Store.StartSessionAsync(favorite.Id, favorite.SourceCopies.Single().Id);
            await library.Store.FinishSessionAsync(playSession, 1800, "Finished");
            await library.Store.SetOfferTrackedAsync(new GameOffer("SteamStore", "42", "Wishlist fixture",
                GameOfferKind.Discount, OfferProductKind.Game, "Steam", "US", null, null, null,
                "https://store.steampowered.com/app/42/", null, null, null, null, null, "Steam", null, DateTimeOffset.UtcNow), true);
        }

        await using var session = HeadlessUnitTestSession.StartNew(typeof(CheckAppBuilder));
        await session.Dispatch(async () =>
        {
            if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
            var window = new LibraryWindow(new LinuxActivationRequest(true, "LaunchLess Test "));
            try
            {
                window.Show();
                var games = window.FindControl<ListBox>("GamesList")!;
                var activityButton = window.FindControl<Button>("ActivityButton")!;
                // The list is populated before startup finishes enabling library commands.
                await WaitUntilAsync(() => games.ItemCount >= 2 && activityButton.IsEffectivelyEnabled,
                    "the library to load and enable profile activity");
                Check(games.ItemCount == 2, window.FindControl<TextBlock>("StatusText")?.Text ?? "The library did not load.");
                Check(window.WindowState == WindowState.FullScreen && games.SelectedIndex == 0, "Console opens fullscreen with a selection.");
                activityButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var activity = await WaitForDialogAsync<LibraryInsightsWindow>(window);
                var sections = activity.FindControl<TabControl>("Sections")!;
                Check(activity.FindControl<TextBlock>("Summary")!.Text!.EndsWith("1 session", StringComparison.Ordinal)
                    && sections.ItemCount >= 4, "Activity exposes the persisted session, calendar, stores and year in review.");
                window.HandleGamepad(GamepadNavigationAction.Right);
                Check(sections.SelectedIndex == 1, "The controller can switch activity tabs.");
                window.HandleGamepad(GamepadNavigationAction.Back);
                await WaitUntilAsync(() => activityButton.IsEnabled, "profile activity to close");
                var offersButton = window.FindControl<Button>("OffersButton")!;
                offersButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var offers = await WaitForDialogAsync<OffersWindow>(window);
                await offers.FinishPendingWorkAsync();
                var offerFilter = offers.FindControl<ComboBox>("FilterBox")!;
                var offersList = offers.FindControl<ListBox>("OffersList")!;
                for (var index = 0; index < 4; index++) window.HandleGamepad(GamepadNavigationAction.Right);
                await WaitUntilAsync(() => offersList.ItemCount == 1, "the wishlist entry to load");
                Check(offerFilter.SelectedIndex == 4 && offers.CurrentPageItemCount == 1 && offers.SelectedOfferRow?.Title == "Wishlist fixture",
                    "The controller can browse an existing wishlist without a network request.");
                window.HandleGamepad(GamepadNavigationAction.QuickMenu);
                await offers.FinishPendingWorkAsync();
                Check(offers.CurrentPageItemCount == 0, $"Removing a wishlist entry refreshes the list. {offers.FindControl<TextBlock>("OfferStatus")?.Text}");
                window.HandleGamepad(GamepadNavigationAction.Back);
                await WaitUntilAsync(() => offersButton.IsEnabled, "offers to close");
                var pluginsButton = window.FindControl<Button>("PluginsButton")!;
                Check(pluginsButton.IsEnabled, "The Linux library opened the plugin catalog for this profile.");
                pluginsButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var plugins = await WaitForDialogAsync<PluginsWindow>(window);
                Check(plugins.FindControl<TextBlock>("PluginTitle")!.Text == "No plugins installed",
                    "The plugin manager exposes an empty catalog for a fresh profile.");
                window.HandleGamepad(GamepadNavigationAction.Right);
                Check(plugins.FindControl<Button>("InstallButton")!.IsFocused, "The controller can reach package installation.");
                window.HandleGamepad(GamepadNavigationAction.Back);
                await WaitUntilAsync(() => pluginsButton.IsEnabled, "the plugin manager to close");
                var surpriseButton = window.FindControl<Button>("SurpriseButton")!;
                Check(surpriseButton.IsEnabled, "Surprise me is available once the library has games.");
                surpriseButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var surprise = await WaitForDialogAsync<SurprisePickerWindow>(window);
                var firstPick = surprise.FindControl<TextBlock>("PickedTitle")!.Text;
                Check(firstPick is "LaunchLess Test Amber" or "LaunchLess Test Quartz", "Surprise me picks an eligible installed game.");
                surprise.FindControl<Button>("SpinButton")!.Focus();
                window.HandleGamepad(GamepadNavigationAction.Play);
                var secondPick = surprise.FindControl<TextBlock>("PickedTitle")!.Text;
                Check(secondPick != firstPick && secondPick is "LaunchLess Test Amber" or "LaunchLess Test Quartz",
                    "Spinning again with two candidates avoids repeating the previous pick.");
                window.HandleGamepad(GamepadNavigationAction.Right);
                window.HandleGamepad(GamepadNavigationAction.Play);
                await WaitUntilAsync(() => surpriseButton.IsEnabled, "the game picker to close");
                Check((games.SelectedItem as LibraryEntry)?.Title == secondPick, "Selecting the picked game focuses it in the library.");
                games.SelectedIndex = 0;
                window.HandleGamepad(GamepadNavigationAction.QuickMenu);
                var menu = await WaitForDialogAsync<QuickMenuWindow>(window);
                var apply = menu.FindControl<Button>("SaveMusicButton")!;
                await WaitUntilAsync(() => apply.IsEnabled, "music settings to load");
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
                await WaitUntilAsync(() => apply.IsEnabled, "music settings to save");
                Check(menu.FindControl<TextBlock>("StatusText")!.Text == "Console music settings saved.",
                    "Console music settings can be applied with the controller.");
                window.HandleGamepad(GamepadNavigationAction.Back);
                // GamesList holds the selection but is not a focusable view.
                await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background);
                Check(!menu.IsVisible, "Back closes the Quick Menu.");
                var profileAvatar = window.FindControl<Button>("ActiveProfileButton")!;
                window.HandleGamepad(GamepadNavigationAction.Up);
                Check(profileAvatar.IsFocused, "The controller can reach the profile avatar from the first game.");
                window.HandleGamepad(GamepadNavigationAction.Down);
                Check(!profileAvatar.IsFocused && games.SelectedIndex == 0, "Down returns from the toolbar without moving the selection.");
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
                await WaitUntilAsync(() => games.ItemCount == 1, "the controller search to filter the library");
                Check(!keyboard.IsVisible && games.IsEffectivelyEnabled && ((LibraryEntry)games.SelectedItem!).Title == "LaunchLess Test Quartz",
                    "Submitting the controller search filters and re-enables the library.");

                window.HandleGamepad(GamepadNavigationAction.Search);
                window.HandleGamepad(GamepadNavigationAction.Play);
                window.HandleGamepad(GamepadNavigationAction.Back);
                Check(games.ItemCount == 1 && !keyboard.IsVisible, "Cancelling search preserves the last submitted filter.");

                window.FindControl<TextBox>("SearchBox")!.Text = "";
                await WaitUntilAsync(() => games.ItemCount == 2, "clearing the search to restore both games");
                games.SelectedIndex = 0;
                window.HandleGamepad(GamepadNavigationAction.Up);
                window.HandleGamepad(GamepadNavigationAction.Right);
                Check(window.FindControl<Button>("QuickFiltersToggleButton")!.IsFocused, "The controller can reach the quick filter drawer.");
                window.HandleGamepad(GamepadNavigationAction.Play);
                window.HandleGamepad(GamepadNavigationAction.Right);
                Check(window.FindControl<Button>("FiltersButton")!.IsFocused, "The controller can reach saved library filters.");
                window.HandleGamepad(GamepadNavigationAction.Play);
                var filters = await WaitForDialogAsync<LibraryFiltersWindow>(window);
                var presets = filters.FindControl<ListBox>("PresetsList")!;
                for (var index = 1; index < presets.ItemCount; index++) window.HandleGamepad(GamepadNavigationAction.Down);
                window.HandleGamepad(GamepadNavigationAction.Play);
                await WaitUntilAsync(() => games.ItemCount == 1 && window.FindControl<Button>("FiltersButton")!.IsEnabled,
                    "the Favorites filter to apply");
                Check(games.ItemCount == 1 && ((LibraryEntry)games.SelectedItem!).Title == "LaunchLess Test Quartz",
                    "The saved Favorites filter shows only the favorite game.");

                var editButton = window.FindControl<Button>("EditGameButton")!;
                editButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var editor = await WaitForDialogAsync<GameEditorWindow>(window);
                editor.FindControl<TextBox>("TitleBox")!.Text = "LaunchLess Test Quartz edited";
                editor.FindControl<TextBox>("NotesBox")!.Text = "- [x] Tested on Linux";
                editor.FindControl<Button>("SaveButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await WaitUntilAsync(() => editButton.IsEnabled, "the game editor to save and close");
                Check((games.SelectedItem as LibraryEntry)?.Title == "LaunchLess Test Quartz edited", "The game editor saves and refreshes the selected title.");
                editButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                editor = await WaitForDialogAsync<GameEditorWindow>(window);
                Check(editor.FindControl<TextBox>("NotesBox")!.Text == "- [x] Tested on Linux", "The game editor persists checklist notes.");
                editor.Close();
                await WaitUntilAsync(() => editButton.IsEnabled, "the game editor to close");

                window.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.K, KeyModifiers = KeyModifiers.Control });
                var palette = await WaitForDialogAsync<CommandPaletteWindow>(window);
                palette.FindControl<TextBox>("QueryBox")!.Text = "Amber";
                palette.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
                await WaitUntilAsync(() => (games.SelectedItem as LibraryEntry)?.Title == "LaunchLess Test Amber",
                    "the command palette to open a game outside the active library filter");

                var scheduled = new DownloadScheduleWindow(DateTimeOffset.Now.AddMinutes(25));
                var scheduling = scheduled.ShowDialog<DateTimeOffset?>(window);
                scheduled.HandleGamepad(GamepadNavigationAction.Play);
                var start = await scheduling.WaitAsync(TimeSpan.FromSeconds(15));
                Check(start is { } time && time.Offset == TimeSpan.Zero && time > DateTimeOffset.UtcNow,
                    "The scheduling dialog converts the selected local start time to UTC.");

                window.HandleGamepad(GamepadNavigationAction.Up);
                Check(profileAvatar.IsFocused, "The controller can return to the profile avatar after scheduling.");
                window.HandleGamepad(GamepadNavigationAction.Play);
                var profile = await WaitForDialogAsync<ProfileWindow>(window);
                window.HandleGamepad(GamepadNavigationAction.Search);
                Check(profile.FindControl<ConsoleSearchPanel>("ProfileKeyboard")!.IsVisible, "The controller opens a keyboard for the profile name.");
                window.HandleGamepad(GamepadNavigationAction.Play);
                for (var index = 0; index < 3; index++) window.HandleGamepad(GamepadNavigationAction.Down);
                for (var index = 0; index < 4; index++) window.HandleGamepad(GamepadNavigationAction.Right);
                window.HandleGamepad(GamepadNavigationAction.Play);
                Check(profile.FindControl<TextBox>("NameBox")!.Text == "Q", "The virtual keyboard submits the name to the profile dialog.");
                window.HandleGamepad(GamepadNavigationAction.Down);
                window.HandleGamepad(GamepadNavigationAction.Play);
                await WaitUntilAsync(() => games.ItemCount == 0 && activityButton.IsEnabled,
                    "the new profile to finish opening its empty library without a physical keyboard");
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

static async Task<T> WaitForDialogAsync<T>(Window owner) where T : Window
{
    await WaitUntilAsync(() => owner.OwnedWindows.OfType<T>().Any(), $"{typeof(T).Name} to open");
    return owner.OwnedWindows.OfType<T>().Single();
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

internal static class CheckEnvironment
{
    // Each check mode runs in its own process and deletes its root on exit.
    internal static void UseTemporaryXdgPaths(string root)
    {
        Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", Path.Combine(root, "config"));
        Environment.SetEnvironmentVariable("XDG_DATA_HOME", Path.Combine(root, "data"));
        Environment.SetEnvironmentVariable("XDG_CACHE_HOME", Path.Combine(root, "cache"));
        Environment.SetEnvironmentVariable("XDG_STATE_HOME", Path.Combine(root, "state"));
        Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", Path.Combine(root, "runtime"));
    }

    internal static async Task WaitUntilAsync(Func<bool> ready, string description)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (!ready())
        {
            if (timeout.IsCancellationRequested) throw new TimeoutException($"Timed out waiting for {description}.");
            await Task.Delay(20);
        }
    }
}

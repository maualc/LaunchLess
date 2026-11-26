using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Services.Media;
using Microsoft.Data.Sqlite;

internal static partial class Program
{
    private static async Task RunSettingsResetChecksAsync()
    {
        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        await library.Store.SetPreferencesAsync(new Dictionary<string, string>
        {
            ["appearance.surfacePalette"] = "warm",
            ["sync.enabled"] = "false",
            [GameOverlayShortcut.EnabledPreference] = "false",
            [GameOverlayShortcut.ShortcutPreference] = "6:F8",
            ["media.policy.images.networkMode"] = "off",
            ["media.policy.images.persistent"] = "false",
            ["media.policy.pauseHeavyDuringGame"] = "false",
            ["synthetic.preserved"] = "keep"
        });

        var reset = new SettingsResetService(library.Store);
        await library.SqlAsync("""
            CREATE TRIGGER FailSettingsReset BEFORE INSERT ON Preferences
            WHEN NEW.Key = 'controller.labels'
            BEGIN SELECT RAISE(ABORT, 'synthetic settings reset failure'); END;
            """);
        try
        {
            await reset.ResetAsync();
            throw new InvalidOperationException("The synthetic settings reset failure was ignored.");
        }
        catch (SqliteException)
        {
            Check(await library.Store.GetPreferenceAsync("appearance.surfacePalette") == "warm"
                && await library.Store.GetPreferenceAsync("sync.enabled") == "false"
                && await library.Store.GetPreferenceAsync("media.policy.images.networkMode") == "off"
                && await library.Store.GetPreferenceAsync("media.policy.images.persistent") == "false"
                && await library.Store.GetPreferenceAsync("downloads.installRoot") is null,
                "Un fallo durante el restablecimiento revierte todas las preferencias previas");
        }

        await library.SqlAsync("DROP TRIGGER FailSettingsReset;");
        await reset.ResetAsync();
        Check(await library.Store.GetPreferenceAsync("appearance.surfacePalette") == "charcoal"
            && await library.Store.GetPreferenceAsync("sync.enabled") == "true"
            && await library.Store.GetPreferenceAsync("downloads.speedLimitBytesPerSecond") == "0"
            && await library.Store.GetPreferenceAsync(MediaStorageSettings.RootPreference) == MediaStorageSettings.DefaultRoot(library.Store)
            && await library.Store.GetPreferenceAsync("media.policy.images.networkMode") == "selection"
            && await library.Store.GetPreferenceAsync("media.policy.images.persistent") == "true"
            && await library.Store.GetPreferenceAsync("media.policy.pauseHeavyDuringGame") == "true",
            "El restablecimiento aplica los valores predeterminados en una transacción");
        Check(await library.Store.GetPreferenceAsync("synthetic.preserved") == "keep"
            && await library.ScalarAsync("SELECT COUNT(*) FROM Games;") == 0,
            "El restablecimiento conserva datos ajenos a sus preferencias explícitas");
        Check(await library.Store.GetPreferenceAsync(GameOverlayShortcut.EnabledPreference) == "true"
            && GameOverlayShortcut.Parse(await library.Store.GetPreferenceAsync(GameOverlayShortcut.ShortcutPreference)) == GameOverlayShortcut.Default,
            "Restablecer los ajustes activa el overlay y recupera Ctrl+Alt");
    }
}

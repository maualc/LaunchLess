using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Media;
using System.IO;
using System.Security.Cryptography;
using System.Text;

internal static partial class Program
{
    private static async Task RunBrandMigrationChecksAsync()
    {
        // 1. DPAPI: new writes use LaunchLess entropy and reads seamlessly decrypt legacy LauncherLess payloads.
        const string scope = "BrandMigrationTest/v1";
        var secretBytes = Encoding.UTF8.GetBytes("launchless-migration-secret");
        var protectedNew = DataProtectionHelper.Protect(secretBytes, scope);
        var unprotectedNew = DataProtectionHelper.Unprotect(protectedNew, scope);
        Check(unprotectedNew.SequenceEqual(secretBytes), "DPAPI roundtrip with LaunchLess entropy");

        var protectedLegacy = ProtectedData.Protect(secretBytes, Encoding.UTF8.GetBytes("LauncherLess/" + scope), DataProtectionScope.CurrentUser);
        var unprotectedLegacy = DataProtectionHelper.Unprotect(protectedLegacy, scope);
        Check(unprotectedLegacy.SequenceEqual(secretBytes), "DPAPI unprotect falls back to legacy LauncherLess entropy");

        // 2. Offline DASH trailer cache MIME accepts both new and legacy values.
        Check(SteamDashTrailerCacheService.IsPackageMimeType(SteamDashTrailerCacheService.PackageMimeType)
            && SteamDashTrailerCacheService.IsPackageMimeType("application/vnd.launcherless.dash-cache+zip")
            && !SteamDashTrailerCacheService.IsPackageMimeType("application/octet-stream"),
            "DASH trailer cache accepts both LaunchLess and legacy LauncherLess MIME types");

        // 3. AppData migration moves legacy LauncherLess folder to LaunchLess and never overwrites existing LaunchLess data.
        var sandbox = Path.Combine(Path.GetTempPath(), "LaunchLessBrandMigration-" + Guid.NewGuid().ToString("N"));
        try
        {
            var legacyRoot = Path.Combine(sandbox, "LauncherLess");
            var targetRoot = Path.Combine(sandbox, "LaunchLess");
            var legacyProfiles = new ProfileDirectory(legacyRoot);
            await legacyProfiles.InitializeAsync();
            var profileId = await legacyProfiles.GetActiveProfileIdAsync();
            var legacyStore = await legacyProfiles.OpenStoreAsync(profileId);
            var legacyMediaPath = Path.Combine(legacyRoot, "profiles", profileId, "Media", "Metadata", "cover.jpg");
            await legacyStore.SetPreferenceAsync("media.storageRoots",
                System.Text.Json.JsonSerializer.Serialize(new[] { Path.Combine(legacyRoot, "profiles", profileId, "Media") }));
            await legacyStore.SaveGameAsync(new LaunchLess.Desktop.Models.GameDraft(
                "Migration Fixture", "Windows", Path.Combine(AppContext.BaseDirectory, "LaunchLess.Desktop.Wpf.Checks.exe"), "", AppContext.BaseDirectory, legacyMediaPath, "", ""));
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();

            var migrated = AppDataPaths.MigrateLegacyDataIfNeeded(targetRoot, legacyRoot);
            Check(migrated && Directory.Exists(targetRoot) && !Directory.Exists(legacyRoot),
                "AppData migration moves legacy LauncherLess folder to LaunchLess");

            // Opening the migrated profile rebases absolute paths stored in SQLite from LauncherLess -> LaunchLess.
            var migratedProfiles = new ProfileDirectory(targetRoot);
            await migratedProfiles.InitializeAsync();
            var migratedStore = await migratedProfiles.OpenStoreAsync(profileId);
            var migratedGame = (await migratedStore.GetGamesAsync("", "all", LibraryStore.AllCollectionsId)).Single();
            var expectedMediaPath = Path.Combine(targetRoot, "profiles", profileId, "Media", "Metadata", "cover.jpg");
            var migratedRootsRaw = await migratedStore.GetPreferenceAsync("media.storageRoots") ?? "[]";
            var migratedRoots = System.Text.Json.JsonSerializer.Deserialize<string[]>(migratedRootsRaw) ?? [];
            Check(string.Equals(migratedGame.CoverPath, expectedMediaPath, StringComparison.OrdinalIgnoreCase)
                && migratedRoots.Any(path => string.Equals(path, Path.Combine(targetRoot, "profiles", profileId, "Media"), StringComparison.OrdinalIgnoreCase))
                && !migratedRootsRaw.Contains("LauncherLess", StringComparison.OrdinalIgnoreCase),
                "Migrated SQLite paths are rebased from LauncherLess to LaunchLess");

            // If both exist and LaunchLess already has a database, migration refuses to overwrite it.
            Directory.CreateDirectory(legacyRoot);
            File.WriteAllText(Path.Combine(legacyRoot, ProfileDirectory.RegistryFileName), "legacy-sentinel");
            Check(!AppDataPaths.MigrateLegacyDataIfNeeded(targetRoot, legacyRoot)
                && File.Exists(Path.Combine(legacyRoot, ProfileDirectory.RegistryFileName)),
                "AppData migration never overwrites an existing LaunchLess database");

            // 4. Localized strings containing LaunchLess resolve in both en-US and es-ES.
            var previousLanguage = LocalizationService.CurrentCode;
            try
            {
                LocalizationService.SetLanguage("en-US");
                Check(LocalizationService.Translate("Descargar con LaunchLess") == "Download with LaunchLess"
                    && LocalizationService.Translate("LaunchLess · Modo consola") == "LaunchLess · Console Mode"
                    && LocalizationService.Translate("Abrir LaunchLess") == "Open LaunchLess"
                    && LocalizationService.TranslateKey("ProfileModeLaunchLess") == "LaunchLess"
                    && LocalizationService.TranslateKey("QuickExit") == "Exit LaunchLess",
                    "LaunchLess localized strings resolve cleanly in English");

                LocalizationService.SetLanguage("es-ES");
                Check(LocalizationService.Translate("Download with LaunchLess") == "Descargar con LaunchLess"
                    && LocalizationService.Translate("Installed with LaunchLess") == "Instalado con LaunchLess"
                    && LocalizationService.TranslateKey("QuickExit") == "Salir de LaunchLess",
                    "LaunchLess localized strings resolve cleanly in Spanish");
            }
            finally
            {
                LocalizationService.SetLanguage(previousLanguage);
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(sandbox))
            {
                try { Directory.Delete(sandbox, recursive: true); }
                catch { }
            }
        }
    }
}

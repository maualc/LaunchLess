using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Services;
using Microsoft.Data.Sqlite;
using System.IO;

internal static partial class Program
{
    // Each local profile keeps its own library database and data folder: games, store connections, subscriptions and settings
    // are never shared. A library from an earlier version (one database for every profile) goes to the oldest profile.
    private static async Task RunProfileSeparationChecksAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "LauncherLessProfiles-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            // An earlier, shared library with two profiles.
            var shared = new LibraryStore(Path.Combine(root, ProfileDirectory.DatabaseFileName));
            await shared.InitializeAsync();
            var owner = await shared.GetActiveLocalProfileAsync();
            await shared.SetPreferenceAsync("profile.displayName", "Ana");
            await shared.SetPreferenceAsync("appearance.palette", "midnight");
            var second = await shared.CreateLocalProfileAsync("Beto");
            await shared.SaveGameAsync(new LauncherLess.Desktop.Models.GameDraft("Juego de Ana", "Windows", SessionFixtureExecutable, "", AppContext.BaseDirectory, null, "", ""));
            await shared.SetPreferenceAsync("steam.id", "76561198000000001");
            await shared.SetPreferenceAsync("news.rss.feedUrls", "[\"https://example.invalid/feed\"]");
            await shared.SetPreferenceAsync("media.policy.music.streaming", "true");
            await shared.SetPreferenceAsync("ui.language", "en-US");
            await shared.SetPreferenceAsync("startup.tray", "true");
            await shared.SetPreferenceAsync(LibraryStore.ChooseProfileAtStartupPreference, "true");
            // files kept by absolute path move with the library; the application's own folders do not
            await shared.SetPreferenceAsync("checks.coverPath", Path.Combine(root, "Media", "Library", "cover.txt"));
            await shared.SetPreferenceAsync("checks.logPath", Path.Combine(root, "Logs", "epic.log"));
            await shared.SetProfilePreferenceAsync(second.Id, "appearance.palette", "violet");
            await shared.SwitchLocalProfileAsync(second.Id);
            Directory.CreateDirectory(Path.Combine(root, "Media", "Library"));
            await File.WriteAllTextAsync(Path.Combine(root, "Media", "Library", "cover.txt"), "cover");
            Directory.CreateDirectory(Path.Combine(root, "WebProfiles", "Steam"));
            await File.WriteAllTextAsync(Path.Combine(root, "WebProfiles", "Steam", "cookies.txt"), "session");
            Directory.CreateDirectory(Path.Combine(root, "Logs"));
            SqliteConnection.ClearAllPools();

            var profiles = new ProfileDirectory(root);
            await profiles.InitializeAsync();
            await profiles.InitializeAsync();
            var listed = await profiles.GetProfilesAsync();
            Check(listed.Select(profile => profile.Id).SequenceEqual([owner.Id, second.Id]) && listed[0].Name == "Ana" && listed[1].Name == "Beto",
                "Los perfiles existentes pasan a la lista de perfiles con su nombre");
            Check(await profiles.GetActiveProfileIdAsync() == second.Id
                && await profiles.GetPreferenceAsync(LibraryStore.ChooseProfileAtStartupPreference) == "true"
                && await profiles.GetPreferenceAsync("startup.tray") == "true",
                "El perfil activo y los ajustes del equipo se conservan");
            Check(!File.Exists(Path.Combine(root, ProfileDirectory.DatabaseFileName)) && File.Exists(profiles.DatabasePathFor(owner.Id)),
                "La biblioteca compartida pasa a la carpeta del perfil más antiguo");
            Check(File.Exists(Path.Combine(profiles.DataRootFor(owner.Id), "Media", "Library", "cover.txt"))
                && File.Exists(Path.Combine(profiles.DataRootFor(owner.Id), "WebProfiles", "Steam", "cookies.txt"))
                && Directory.Exists(Path.Combine(root, "Logs")),
                "Los medios y las sesiones web van con la biblioteca; los registros siguen en la carpeta de la aplicación");

            var ana = await profiles.OpenStoreAsync(owner.Id);
            var beto = await profiles.OpenStoreAsync(second.Id);
            Check(await ana.GetPreferenceAsync("checks.coverPath") == Path.Combine(profiles.DataRootFor(owner.Id), "Media", "Library", "cover.txt")
                && File.Exists(await ana.GetPreferenceAsync("checks.coverPath"))
                && await ana.GetPreferenceAsync("checks.logPath") == Path.Combine(root, "Logs", "epic.log"),
                "Las rutas guardadas de portadas y medios apuntan a la carpeta del perfil tras moverlos");
            Check((await ana.GetGamesAsync("", "all", LibraryStore.AllCollectionsId)).Count == 1
                && (await beto.GetGamesAsync("", "all", LibraryStore.AllCollectionsId)).Count == 0,
                "Los juegos no se comparten: el segundo perfil empieza con la biblioteca vacía");
            Check(await ana.GetPreferenceAsync("steam.id") == "76561198000000001" && await beto.GetPreferenceAsync("steam.id") is null,
                "Las conexiones de tiendas pertenecen solo al perfil que las tenía");
            Check(await ana.GetPreferenceAsync("news.rss.feedUrls") is not null && await beto.GetPreferenceAsync("news.rss.feedUrls") is null,
                "Las suscripciones a noticias no se comparten");
            Check(await ana.GetPreferenceAsync("media.policy.music.streaming") == "true" && await beto.GetPreferenceAsync("media.policy.music.streaming") is null,
                "Los ajustes de música no se comparten");
            Check(await ana.GetPreferenceAsync("appearance.palette") == "midnight" && await beto.GetPreferenceAsync("appearance.palette") == "violet",
                "Cada perfil conserva su propia apariencia");
            Check(await beto.GetPreferenceAsync("ui.language") == "en-US", "El idioma elegido se mantiene en todos los perfiles al separarlos");
            Check(await ana.GetActiveLocalProfileIdAsync() == owner.Id && await beto.GetActiveLocalProfileIdAsync() == second.Id
                && await CountRowsAsync(profiles.DatabasePathFor(owner.Id), "LocalProfiles") == 1,
                "Cada biblioteca contiene solo su propio perfil");

            await beto.SetPreferenceAsync("news.rss.feedUrls", "[\"https://example.invalid/beto\"]");
            await beto.SetPreferenceAsync("controller.monitor", "2");
            Check(await ana.GetPreferenceAsync("news.rss.feedUrls") == "[\"https://example.invalid/feed\"]" && await ana.GetPreferenceAsync("controller.monitor") is null,
                "Lo que cambia un perfil no altera al otro");
            await beto.SetPreferenceAsync(LibraryStore.ChooseProfileAtStartupPreference, "false");
            Check(await ana.GetPreferenceAsync(LibraryStore.ChooseProfileAtStartupPreference) == "false",
                "Elegir perfil al iniciar es un ajuste del equipo, igual para todos");
            Check(await ana.GetLocalProfilePreferenceAsync(second.Id, "appearance.palette") == "violet",
                "Se puede leer el fondo o la apariencia de otro perfil para su tarjeta");

            await ExpectInvalidOperationAsync(() => beto.SetPreferenceAsync("profile.displayName", "ana"),
                "Un perfil no puede tomar el nombre de otro aunque estén en bibliotecas distintas");
            await beto.SetPreferenceAsync("profile.displayName", "Bea");
            Check((await profiles.GetProfileAsync(second.Id))!.Name == "Bea", "El nombre cambiado en la sesión llega a la lista de perfiles");

            var carla = await ana.CreateLocalProfileAsync("Carla");
            Check(File.Exists(profiles.DatabasePathFor(carla.Id)) && (await ana.GetLocalProfilesAsync()).Count == 3,
                "Un perfil nuevo recibe su propia biblioteca");
            await ana.UpdateLocalProfileIdentityAsync(carla.Id, "Carla M", null);
            var carlaStore = await profiles.OpenStoreAsync(carla.Id);
            Check((await carlaStore.GetActiveLocalProfileAsync()).Name == "Carla M"
                && (await carlaStore.GetGamesAsync("", "all", LibraryStore.AllCollectionsId)).Count == 0
                && await carlaStore.GetPreferenceAsync("steam.id") is null,
                "Un perfil nuevo empieza sin juegos ni conexiones y con el nombre de la lista");

            // A copy of Ana's library restored into Carla's profile becomes Carla's data, with Carla's name.
            var backup = Path.Combine(root, "ana.llbackup");
            await new LibraryBackupService(ana).ExportAsync(backup);
            await new LibraryBackupService(carlaStore).RestoreReplaceAsync(backup);
            Check((await carlaStore.GetGamesAsync("", "all", LibraryStore.AllCollectionsId)).Count == 1
                && (await carlaStore.GetActiveLocalProfileAsync()).Name == "Carla M"
                && await carlaStore.GetActiveLocalProfileIdAsync() == carla.Id
                && await CountRowsAsync(profiles.DatabasePathFor(carla.Id), "LocalProfiles") == 1,
                "Restaurar una copia en un perfil la deja dentro de ese perfil sin cambiar su identidad");
            Check((await ana.GetGamesAsync("", "all", LibraryStore.AllCollectionsId)).Count == 1
                && (await beto.GetGamesAsync("", "all", LibraryStore.AllCollectionsId)).Count == 0,
                "Restaurar en un perfil no toca las bibliotecas de los demás");

            await ana.DeleteLocalProfileAsync(carla.Id);
            SqliteConnection.ClearAllPools();
            Check(!Directory.Exists(profiles.DataRootFor(carla.Id)), "Eliminar otro perfil borra su carpeta de datos");
            await beto.DeleteLocalProfileAsync(second.Id);
            Check(await beto.IsLocalProfileRemovedAsync() && Directory.Exists(profiles.DataRootFor(second.Id))
                && await profiles.GetActiveProfileIdAsync() == owner.Id,
                "Eliminar el perfil en uso lo quita de la lista y mantiene sus datos hasta cerrar su sesión");
            await profiles.PurgeRemovedProfilesAsync(owner.Id);
            Check(!Directory.Exists(profiles.DataRootFor(second.Id)), "Tras cerrar la sesión se borran los datos del perfil eliminado");
            await ExpectInvalidOperationAsync(() => ana.DeleteLocalProfileAsync(owner.Id), "Siempre queda al menos un perfil");

            // A first start without any earlier library creates one profile with its own library.
            var fresh = Path.Combine(root, "fresh");
            var freshProfiles = new ProfileDirectory(fresh);
            await freshProfiles.InitializeAsync();
            var only = (await freshProfiles.GetProfilesAsync()).Single();
            var freshStore = await freshProfiles.OpenStoreAsync(only.Id);
            Check((await freshStore.GetActiveLocalProfileAsync()).Id == only.Id, "La primera vez se crea un perfil con su propia biblioteca");

            // The look chosen while editing a profile is saved in that profile's library, also when another profile is open.
            var other = await freshStore.CreateLocalProfileAsync("Otro");
            await freshStore.SetLocalProfilePreferencesAsync(other.Id, new Dictionary<string, string>
            {
                ["controller.background"] = "wallpaper-nord-black-moon", ["controller.appearance.surface"] = "theme:nord"
            });
            await freshStore.SetLocalProfilePreferencesAsync(only.Id, new Dictionary<string, string> { ["controller.background"] = "blue-waves" });
            Check(await freshStore.GetLocalProfilePreferenceAsync(other.Id, "controller.background") == "wallpaper-nord-black-moon"
                && await freshStore.GetLocalProfilePreferenceAsync(other.Id, "controller.appearance.surface") == "theme:nord"
                && await freshStore.GetPreferenceAsync("controller.background") == "blue-waves"
                && await freshStore.GetLocalProfilePreferenceAsync(only.Id, "controller.background") == "blue-waves",
                "La apariencia elegida al editar un perfil se guarda en ese perfil sin tocar el abierto");
            var rejected = false;
            try { await freshStore.SetLocalProfilePreferencesAsync(other.Id, new Dictionary<string, string> { ["profile.displayName"] = "Otra" }); }
            catch (ArgumentException) { rejected = true; }
            Check(rejected, "Solo se guardan en otro perfil los ajustes que pertenecen al perfil");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static async Task<long> CountRowsAsync(string database, string table)
    {
        await using var connection = new SqliteConnection($"Data Source={database};Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM {table};";
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }
}

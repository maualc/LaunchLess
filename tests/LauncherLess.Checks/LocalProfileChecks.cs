using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Services;
using Microsoft.Data.Sqlite;
using System.IO;
using System.IO.Compression;

internal static partial class Program
{
    private static async Task RunLocalProfileChecksAsync()
    {
        using var source = new TemporaryLibrary();
        await source.Store.InitializeAsync();
        var firstProfile = await source.Store.GetActiveLocalProfileAsync();
        await source.Store.SetPreferenceAsync("profile.displayName", "Ana");
        await source.Store.SetPreferenceAsync("appearance.palette", "midnight");
        await source.Store.SetPreferenceAsync("controller.monitor", "2");
        await source.Store.SetPreferenceAsync("controller.navigation.order", "[\"Biblioteca\",\"Inicio\"]");
        await source.Store.SetPreferenceAsync("controller.home.pinnedGames", "[\"00000000000000000000000000000001\"]");
        await source.Store.SetPreferenceAsync(LibraryStore.ChooseProfileAtStartupPreference, "true");

        var draft = new LauncherLess.Desktop.Models.GameDraft("Shared game", "Windows", SessionFixtureExecutable, "", AppContext.BaseDirectory,
            null, "co-op", "Lista de Ana");
        await source.Store.SaveGameAsync(draft);
        var game = (await source.Store.GetGamesAsync("Shared game", "all", LibraryStore.AllCollectionsId)).Single();
        Check(game.StableId is { Length: 32 } && game.StableId.All(char.IsAsciiHexDigit),
            "La consulta de juegos devuelve la identidad estable necesaria para fijarlos en Inicio");
        await source.Store.SetFavoriteAsync(game.Id, true);
        var copyId = game.Copies.Single().Id;

        var secondProfile = await source.Store.CreateLocalProfileAsync("Beto");
        Check(secondProfile.CreatedAtUtc == DateTimeOffset.Parse(
            await ReadProfileCreatedAtAsync(source.Store.DatabasePath, secondProfile.Id),
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.RoundtripKind), "La fecha devuelta al crear un perfil coincide con la persistida");
        await ExpectInvalidOperationAsync(() => source.Store.CreateLocalProfileAsync("ANA"),
            "No se crean perfiles con nombres duplicados ignorando mayúsculas");
        await ExpectInvalidOperationAsync(() => source.Store.SetPreferenceAsync("profile.displayName", "Beto"),
            "El cambio de nombre impide duplicar otro perfil");
        Check((await source.Store.GetLocalProfilesAsync()).Single(profile => profile.Id == firstProfile.Id).Name == "Ana",
            "Un cambio de nombre rechazado no altera el perfil existente");

        await source.Store.SwitchLocalProfileAsync(secondProfile.Id);
        var secondGames = await source.Store.GetGamesAsync("", "all", LibraryStore.AllCollectionsId);
        Check(secondGames.Count == 1 && !secondGames[0].IsFavorite && secondGames[0].Tags.Length == 0,
            "Los favoritos y etiquetas del primer perfil no aparecen en el segundo");
        Check((await source.Store.GetCollectionsAsync()).Count == 0,
            "Las colecciones personales no aparecen en un perfil nuevo");
        Check(await source.Store.GetPreferenceAsync("appearance.palette") is null,
            "La apariencia se guarda de forma independiente por perfil");
        Check(await source.Store.GetPreferenceAsync("controller.navigation.order") is null
            && await source.Store.GetPreferenceAsync("controller.home.pinnedGames") is null,
            "El orden de Console y los juegos fijados no se comparten entre perfiles");
        Check(await source.Store.GetPreferenceAsync("controller.monitor") == "2",
            "La configuración compartida del mando permanece global");
        Check(await source.Store.GetPreferenceAsync(LibraryStore.ChooseProfileAtStartupPreference) == "true",
            "La selección opcional al iniciar permanece global");
        await source.Store.SetFavoriteAsync(game.Id, true);
        await source.Store.SetPreferenceAsync("appearance.palette", "violet");
        await source.Store.SetPreferenceAsync("controller.navigation.order", "[\"Perfil\",\"Inicio\"]");
        await source.Store.SetPreferenceAsync("controller.home.pinnedGames", "[\"00000000000000000000000000000002\"]");
        await source.Store.CreateCollectionAsync("Lista de Beto");
        Check(await source.ScalarAsync("SELECT COUNT(*) FROM Preferences WHERE Key='appearance.palette';") == 0
            && await source.ScalarAsync("SELECT COUNT(*) FROM ProfilePreferences WHERE Key='appearance.palette';") == 2,
            "Las preferencias personales se almacenan en ProfilePreferences");

        byte[] firstAvatar = [byte.MaxValue, 3, 1];
        byte[] secondAvatar = [byte.MaxValue, 4, 2];
        await WriteAvatarAsync(source.Root, firstProfile.Id, firstAvatar);
        await WriteAvatarAsync(source.Root, secondProfile.Id, secondAvatar);
        await source.Store.SwitchLocalProfileAsync(firstProfile.Id);
        Check(await source.Store.GetPreferenceAsync("controller.navigation.order") == "[\"Biblioteca\",\"Inicio\"]"
            && await source.Store.GetPreferenceAsync("controller.home.pinnedGames") == "[\"00000000000000000000000000000001\"]",
            "Cada perfil recupera su orden y su selección de juegos fijados");
        await source.Store.SetPreferenceAsync("profile.avatarPath", $"profiles/{firstProfile.Id}/avatar.png");
        await source.Store.SwitchLocalProfileAsync(secondProfile.Id);
        await source.Store.SetPreferenceAsync("profile.avatarPath", $"profiles/{secondProfile.Id}/avatar.png");

        await source.Store.SwitchLocalProfileAsync(firstProfile.Id);
        var runningSession = await source.Store.StartSessionAsync(game.Id, copyId, null, null, profileId: firstProfile.Id);
        await source.Store.SwitchLocalProfileAsync(secondProfile.Id);
        Check(await source.ScalarAsync($"SELECT COUNT(*) FROM PlaySessions WHERE Id={runningSession} AND ProfileId='{firstProfile.Id}' AND State='Running';") == 1,
            "Una sesión conserva el perfil que la inició aunque cambie el perfil activo");
        await ExpectInvalidOperationAsync(() => source.Store.DeleteLocalProfileAsync(firstProfile.Id),
            "No se puede eliminar el perfil propietario de una partida activa");
        await source.Store.FinishSessionAsync(runningSession, 42, "Finished");
        await source.SqlAsync($"INSERT INTO PlaySessions(GameId,GameCopyId,StartedAtUtc,EndedAtUtc,DurationSeconds,State,StableId) VALUES({game.Id},{copyId},'2020-01-01T00:00:00Z','2020-01-01T00:01:00Z',60,'Finished','historical-unattributed');");
        Check(await source.ScalarAsync("SELECT COUNT(*) FROM PlaySessions WHERE StableId='historical-unattributed' AND ProfileId IS NULL;") == 1,
            "La actividad histórica permanece sin atribución de perfil");

        var backup = Path.Combine(source.Root, "profiles.llbackup");
        await new LibraryBackupService(source.Store).ExportAsync(backup);
        using (var archive = ZipFile.OpenRead(backup))
        {
            Check(archive.GetEntry($"profiles/{firstProfile.Id}/avatar.png") is not null
                && archive.GetEntry($"profiles/{secondProfile.Id}/avatar.png") is not null,
                "La copia incluye el avatar de cada perfil local");
            Check(archive.GetEntry($"profiles/{firstProfile.Id}/avatar.png")!.Length == firstAvatar.Length
                && archive.GetEntry($"profiles/{secondProfile.Id}/avatar.png")!.Length == secondAvatar.Length,
                "Los archivos de avatar mantienen su contenido en el archivo de copia");
        }

        using var restored = new TemporaryLibrary();
        await restored.Store.InitializeAsync();
        await new LibraryBackupService(restored.Store).RestoreReplaceAsync(backup);
        var restoredProfiles = await restored.Store.GetLocalProfilesAsync();
        Check(restoredProfiles.Count == 2 && restoredProfiles.Any(profile => profile.Id == firstProfile.Id)
            && restoredProfiles.Any(profile => profile.Id == secondProfile.Id),
            "La restauración completa conserva todos los perfiles y sus identidades");
        Check((await File.ReadAllBytesAsync(Path.Combine(restored.Root, "profiles", firstProfile.Id, "avatar.png"))).SequenceEqual(firstAvatar)
            && (await File.ReadAllBytesAsync(Path.Combine(restored.Root, "profiles", secondProfile.Id, "avatar.png"))).SequenceEqual(secondAvatar),
            "La restauración completa repone todos los avatares en su perfil");
        Check(await restored.Store.GetActiveLocalProfileIdAsync() == secondProfile.Id,
            "La restauración conserva el perfil activo");
        await restored.Store.SwitchLocalProfileAsync(firstProfile.Id);
        var restoredFirstGame = (await restored.Store.GetGamesAsync("", "favorites", LibraryStore.AllCollectionsId)).Single();
        Check(restoredFirstGame.Tags == "co-op" && restoredFirstGame.Collections.Contains("Lista de Ana"),
            "La restauración conserva etiquetas, favoritos y colecciones del primer perfil");
        Check(await restored.Store.GetPreferenceAsync("appearance.palette") == "midnight",
            "La restauración conserva la apariencia del primer perfil");
        await restored.Store.SwitchLocalProfileAsync(secondProfile.Id);
        Check(await restored.Store.GetPreferenceAsync("appearance.palette") == "violet"
            && (await restored.Store.GetCollectionsAsync()).SequenceEqual(["Lista de Beto"]),
            "La restauración conserva la apariencia y organización del segundo perfil");
        Check(await restored.ScalarAsync($"SELECT COUNT(*) FROM PlaySessions WHERE ProfileId='{firstProfile.Id}' AND State='Finished';") == 1
            && await restored.ScalarAsync("SELECT COUNT(*) FROM PlaySessions WHERE StableId='historical-unattributed' AND ProfileId IS NULL;") == 1,
            "La restauración conserva la sesión atribuida y mantiene la actividad histórica sin perfil");
        var restoredBackup = new LibraryBackupService(restored.Store);
        await restoredBackup.RestoreMergeAsync(backup);
        await restoredBackup.RestoreMergeAsync(backup);
        Check(await restored.ScalarAsync("SELECT COUNT(*) FROM LocalProfiles;") == 2
            && await restored.ScalarAsync("SELECT COUNT(*) FROM PlaySessions;") == 2,
            "Combinar repetidamente la copia no duplica perfiles ni sesiones");

        await source.Store.SwitchLocalProfileAsync(firstProfile.Id);
        await source.Store.DeleteLocalProfileAsync(firstProfile.Id);
        Check(await source.Store.GetActiveLocalProfileIdAsync() == secondProfile.Id,
            "Eliminar el perfil activo cambia a otro perfil en la misma operación");
        Check(await source.ScalarAsync("SELECT COUNT(*) FROM Games;") == 1
            && await source.ScalarAsync("SELECT COUNT(*) FROM GameCopies;") == 1,
            "Eliminar un perfil conserva juegos e instalaciones compartidos");
        Check(await source.ScalarAsync("SELECT COUNT(*) FROM PlaySessions WHERE ProfileId IS NULL AND StableId='historical-unattributed';") == 1,
            "Eliminar un perfil conserva sesiones históricas sin propietario");
        await ExpectInvalidOperationAsync(() => source.Store.DeleteLocalProfileAsync(secondProfile.Id),
            "La biblioteca siempre conserva al menos un perfil");
        Check(await source.ScalarAsync("SELECT COUNT(*) FROM LocalProfiles;") == 1,
            "La última eliminación rechazada no borra el perfil restante");
    }

    private static async Task<string> ReadProfileCreatedAtAsync(string database, string profileId)
    {
        await using var connection = new SqliteConnection($"Data Source={database};Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT CreatedAtUtc FROM LocalProfiles WHERE Id=$id;";
        command.Parameters.AddWithValue("$id", profileId);
        return (string)(await command.ExecuteScalarAsync() ?? throw new InvalidOperationException("Falta el perfil"));
    }

    private static async Task WriteAvatarAsync(string root, string profileId, byte[] content)
    {
        var path = Path.Combine(root, "profiles", profileId, "avatar.png");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllBytesAsync(path, content);
    }

    private static async Task ExpectInvalidOperationAsync(Func<Task> action, string description)
    {
        try
        {
            await action();
            throw new Exception(description + " (no se rechazó la operación)");
        }
        catch (InvalidOperationException) { Check(true, description); }
    }
}

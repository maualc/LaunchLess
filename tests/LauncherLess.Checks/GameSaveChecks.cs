using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Services;
using Microsoft.Data.Sqlite;
using System.IO;
using System.IO.Compression;

internal static partial class Program
{
    private static async Task RunGameSaveChecksAsync()
    {
        using var library = new TemporaryLibrary();
        using var saveFolder = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        await library.Store.SaveGameAsync(new("Save fixture", "Windows", SessionFixtureExecutable, "", AppContext.BaseDirectory, null, "", ""));
        var game = (await library.Store.GetGamesAsync("Save fixture", "all", LibraryStore.AllCollectionsId)).Single();
        var blockedWithoutFolder = false;
        try { await library.Store.SetGameSaveSettingsAsync(game.Id, new GameSaveSettings(true, 5)); }
        catch (InvalidOperationException) { blockedWithoutFolder = true; }
        Check(blockedWithoutFolder, "Automatic save backups require a reviewed folder");

        var saveFile = Path.Combine(saveFolder.Root, "save.dat");
        await File.WriteAllTextAsync(saveFile, "synthetic-save");
        var target = await library.Store.AddGameSaveTargetAsync(game.Id, saveFolder.Root);
        await library.Store.SetGameSaveSettingsAsync(game.Id, new GameSaveSettings(true, 7));
        Check((await library.Store.GetGameSaveTargetsAsync(game.Id)).Single().Id == target.Id
            && await library.Store.GetGameSaveSettingsAsync(game.Id) == new GameSaveSettings(true, 7),
            "Save folders and retention are persisted for the game");

        var overlappingRejected = false;
        var nested = Path.Combine(saveFolder.Root, "nested");
        Directory.CreateDirectory(nested);
        try { await library.Store.AddGameSaveTargetAsync(game.Id, nested); }
        catch (InvalidOperationException) { overlappingRejected = true; }
        var appDataRejected = false;
        try { await library.Store.AddGameSaveTargetAsync(game.Id, library.Root); }
        catch (ArgumentException) { appDataRejected = true; }
        Check(overlappingRejected && appDataRejected, "Overlapping folders and LauncherLess data cannot be added as save roots");

        var profile = await library.Store.CreateLocalProfileAsync("Other save profile");
        await library.Store.SwitchLocalProfileAsync(profile.Id);
        Check((await library.Store.GetGameSaveTargetsAsync(game.Id)).Single().Id == target.Id
            && (await library.Store.GetGameSaveSettingsAsync(game.Id)).AutoBackup,
            "Save configuration is shared across local profiles");

        var exportPath = Path.Combine(library.Root, "library-export.llbackup");
        await new LibraryBackupService(library.Store).ExportAsync(exportPath);
        var exportedDatabase = Path.Combine(library.Root, "exported.db");
        using (var archive = ZipFile.OpenRead(exportPath))
        {
            var entry = archive.GetEntry("database/library.db") ?? throw new InvalidDataException("Backup database is missing.");
            await using var source = entry.Open();
            await using var destination = File.Create(exportedDatabase);
            await source.CopyToAsync(destination);
        }
        await using (var connection = new SqliteConnection($"Data Source={exportedDatabase};Pooling=False"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT (SELECT COUNT(*) FROM GameSaveTargets) + (SELECT COUNT(*) FROM GameSaveSettings);";
            Check(Convert.ToInt64(await command.ExecuteScalarAsync()) == 0,
                "Library exports omit local save folders and automatic backup settings");
        }

        await new LibraryBackupService(library.Store).RestoreReplaceAsync(exportPath);
        var restoredGame = (await library.Store.GetGamesAsync("Save fixture", "all", LibraryStore.AllCollectionsId)).Single();
        Check((await library.Store.GetGameSaveTargetsAsync(restoredGame.Id)).Single().Id == target.Id
            && await library.Store.GetGameSaveSettingsAsync(restoredGame.Id) == new GameSaveSettings(true, 7)
            && File.Exists(saveFile), "Replacing a library preserves this machine's save configuration by stable game identity");

        await library.Store.RemoveGameSaveTargetAsync(restoredGame.Id, target.Id);
        Check(File.Exists(saveFile) && !(await library.Store.GetGameSaveSettingsAsync(restoredGame.Id)).AutoBackup,
            "Removing the last folder preserves the original and disables automatic backup");

        using var legacy = new TemporaryLibrary();
        await legacy.Store.InitializeAsync();
        await legacy.Store.SaveGameAsync(new("Before migration", "Windows", SessionFixtureExecutable, "", AppContext.BaseDirectory, null, "", ""));
        await legacy.SqlAsync("DROP TABLE GameSaveSettings; DROP TABLE GameSaveTargets; PRAGMA user_version=25;");
        await legacy.Store.InitializeAsync();
        Check(await legacy.ScalarAsync("PRAGMA user_version;") == 26
            && (await legacy.Store.GetGamesAsync("Before migration", "all", LibraryStore.AllCollectionsId)).Count == 1,
            "The version 25 library migrates to save configuration without losing games");
    }
}

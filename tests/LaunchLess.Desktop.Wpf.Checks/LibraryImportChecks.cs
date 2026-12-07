using System.IO;
using System.IO.Compression;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services.Import;

internal static partial class Program
{
    private static async Task RunLibraryImportChecksAsync()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "LaunchLess-ImportChecks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            // 1. Build an authentic 1,000-title synthetic Playnite LiteDB v4 library fixture.
            var playniteLibDir = Path.Combine(tempRoot, "playnite", "library");
            Directory.CreateDirectory(playniteLibDir);

            var tagRpg = Guid.NewGuid();
            var tagCoop = Guid.NewGuid();
            var catBacklog = Guid.NewGuid();
            var catFavorites = Guid.NewGuid();
            var statusPlaying = Guid.NewGuid();
            var statusBeaten = Guid.NewGuid();
            var statusCustom = Guid.NewGuid();

            LiteDbV4Reader.WriteSyntheticLiteDbV4(Path.Combine(playniteLibDir, "tags.db"), [
                new Dictionary<string, object?> { ["_id"] = tagRpg, ["Name"] = "RPG" },
                new Dictionary<string, object?> { ["_id"] = tagCoop, ["Name"] = "Co-op" }
            ]);
            LiteDbV4Reader.WriteSyntheticLiteDbV4(Path.Combine(playniteLibDir, "categories.db"), [
                new Dictionary<string, object?> { ["_id"] = catBacklog, ["Name"] = "Playnite Backlog" },
                new Dictionary<string, object?> { ["_id"] = catFavorites, ["Name"] = "Classics" }
            ]);
            LiteDbV4Reader.WriteSyntheticLiteDbV4(Path.Combine(playniteLibDir, "completionstatuses.db"), [
                new Dictionary<string, object?> { ["_id"] = statusPlaying, ["Name"] = "Playing" },
                new Dictionary<string, object?> { ["_id"] = statusBeaten, ["Name"] = "Beaten" },
                new Dictionary<string, object?> { ["_id"] = statusCustom, ["Name"] = "Speedrun Ready" }
            ]);

            var steamPlugin = Guid.Parse("cb91dfc9-b977-43bf-8e70-55f46e410fab");
            var epicPlugin = Guid.Parse("00000002-dbd1-46c6-b5d0-b1ba559d10e4");
            var gogPlugin = Guid.Parse("aebe8b7c-6dc3-4a66-af31-e7375c6b5e9e");
            var unknownPlugin = Guid.Parse("99999999-1111-2222-3333-444444444444");

            var playniteGames = new List<Dictionary<string, object?>>(1000);
            for (var i = 0; i < 1000; i++)
            {
                var doc = new Dictionary<string, object?>
                {
                    ["_id"] = Guid.NewGuid(),
                    ["Name"] = i switch
                    {
                        0 => "Portal 2",
                        1 => "Portal 2", // multi-store duplicate (Epic)
                        2 => "The Witcher 3",
                        3 => "The Witcher 3 GOTY", // distinct edition
                        4 => "The Witcher 3 Remastered", // distinct edition
                        _ => $"Playnite Title {i:D4}"
                    },
                    ["PluginId"] = i switch
                    {
                        0 => steamPlugin,
                        1 => epicPlugin,
                        5 => unknownPlugin, // unmapped plugin
                        6 => Guid.Empty, // broken local path
                        _ => (i % 3) switch { 0 => steamPlugin, 1 => epicPlugin, _ => gogPlugin }
                    },
                    ["GameId"] = i == 0 ? "620" : i == 6 ? "" : $"ext-{i}",
                    ["Favorite"] = i % 10 == 0,
                    ["Hidden"] = i % 50 == 0 && i > 0,
                    ["Playtime"] = (long)(3600 + i * 60),
                    ["Notes"] = i < 20 ? $"Personal Playnite note #{i}" : "",
                    ["TagIds"] = new List<object?> { tagRpg, tagCoop },
                    ["CategoryIds"] = new List<object?> { catBacklog, catFavorites },
                    ["CompletionStatusId"] = (i % 3) switch
                    {
                        0 => statusPlaying,
                        1 => statusBeaten,
                        _ => statusCustom
                    }
                };
                if (i == 5)
                {
                    doc["CustomPluginPayload"] = "unmapped-ext-data";
                    doc["PreScript"] = "Start-Process calc.exe"; // must NEVER be executed, only skipped & counted!
                }
                if (i == 6)
                {
                    doc["InstallDirectory"] = @"Z:\NonExistentPlaynitePath\BrokenGame";
                    doc["GameActions"] = new List<object?>
                    {
                        new Dictionary<string, object?> { ["Type"] = 0, ["Path"] = @"{InstallDir}\missing.exe" }
                    };
                }
                playniteGames.Add(doc);
            }
            LiteDbV4Reader.WriteSyntheticLiteDbV4(Path.Combine(playniteLibDir, "games.db"), playniteGames);

            // Also package the synthetic library into a Playnite .zip backup and verify passive zip reading + Zip Slip rejection.
            var zipPath = Path.Combine(tempRoot, "playnite-backup.zip");
            ZipFile.CreateFromDirectory(Path.Combine(tempRoot, "playnite"), zipPath);

            var badZipPath = Path.Combine(tempRoot, "zip-slip.zip");
            using (var badArchive = ZipFile.Open(badZipPath, ZipArchiveMode.Create))
            {
                using var escaped = badArchive.CreateEntry("../escaped.db").Open();
                escaped.WriteByte(1);
            }
            var rejectedSlip = false;
            try { await PlayniteLibraryReader.ReadAsync(badZipPath); }
            catch (InvalidDataException) { rejectedSlip = true; }
            Check(rejectedSlip, "PlayniteLibraryReader rechaza archivos .zip con rutas Zip Slip");

            var customMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Speedrun Ready"] = GameCompletionStatus.PlanToPlay
            };
            var packageFromFolder = await PlayniteLibraryReader.ReadAsync(playniteLibDir, customMap);
            var packageFromZip = await PlayniteLibraryReader.ReadAsync(zipPath, customMap);
            Check(packageFromFolder.Games.Count == 1000 && packageFromZip.Games.Count == 1000
                && packageFromFolder.UnmappedPluginGamesCount == 1
                && packageFromFolder.SkippedPluginFieldsTotal >= 2
                && packageFromFolder.CustomCompletionStatuses.Contains("Speedrun Ready"),
                "PlayniteLibraryReader lee los 1.000 títulos desde carpeta y .zip LiteDB v4, detecta estados personalizados y reporta plugins/scripts omitidos sin ejecutarlos");

            // 2. Seed an existing LaunchLess DB with Steam Portal 2 (verified playtime Available) before importing.
            using var library = new TemporaryLibrary();
            await library.Store.InitializeAsync();
            await library.Store.UpsertSteamGamesAsync([
                new SteamOwnedGame(620, "Portal 2", 7200, DateTimeOffset.UtcNow.AddDays(-2))
            ], "76561198000000000");
            var beforeCount = await library.ScalarAsync("SELECT COUNT(*) FROM Games;");
            Check(beforeCount == 1, "Biblioteca inicial tiene 1 juego de Steam con horas verificadas");

            var engine = new LibraryImportEngine(library.Store);
            var options = new ImportOptions(
                PlaytimePolicy: ImportPlaytimePolicy.LocalOrEmptyOnly,
                CollisionPolicy: ImportCollisionPolicy.FillEmptyOnly,
                CustomStatusMappings: customMap,
                CreateRecoveryBackup: true);

            var preview1 = await engine.AnalyzeAsync(packageFromFolder, options);
            Check(preview1.MatchedCount == 1
                && preview1.NewCount == 999
                && preview1.MergeableDuplicatesCount >= 1
                && preview1.BrokenPathCount >= 1
                && preview1.UnmappedPluginCount == 1
                && preview1.SkippedFieldCount >= 2,
                "La vista previa clasifica emparejados (Steam 620), nuevos, duplicados agrupables, rutas rotas y plugins/campos omitidos");

            var commit1 = await engine.CommitAsync(preview1, options);
            Check(commit1.AddedGames == 999 && commit1.UpdatedGames == 1
                && !string.IsNullOrEmpty(commit1.RollbackBackupPath) && File.Exists(commit1.RollbackBackupPath)
                && commit1.ElapsedMs <= 3000,
                $"Importar 1.000 títulos en 1 transacción crea backup previo automático y completa rápido ({commit1.ElapsedMs} ms)");

            // Verify verified Steam playtime was NOT overwritten or double-counted!
            var steamPortalPlaytime = await library.ScalarAsync("SELECT PlaytimeSeconds FROM GameCopies WHERE Store='Steam' AND ExternalId='620';");
            Check(steamPortalPlaytime == 7200,
                "Las horas sincronizadas verificadas de Steam (PlaytimeState=Available) nunca se duplican ni sobrescriben al importar");

            // Verify distinct editions remained separate games.
            Check(await library.ScalarAsync("SELECT COUNT(*) FROM Games WHERE Title IN ('The Witcher 3','The Witcher 3 GOTY','The Witcher 3 Remastered');") == 3,
                "Ediciones distintas (GOTY / Remastered) permanecen separadas al importar");

            // 3. Strict idempotency: running the exact same import a second time creates 0 new games and 0 duplicate copies.
            var preview2 = await engine.AnalyzeAsync(packageFromFolder, options);
            Check(preview2.NewCount == 0 && preview2.MatchedCount == 1000,
                "La segunda vista previa del mismo archivo empareja los 1.000 títulos por ExternalImportLinks");
            var commit2 = await engine.CommitAsync(preview2, options with { CreateRecoveryBackup = false });
            Check(commit2.AddedGames == 0
                && await library.ScalarAsync("SELECT COUNT(*) FROM Games;") == 1000
                && await library.ScalarAsync("SELECT COUNT(*) FROM GameCopies;") == 1000,
                "Re-importar la misma biblioteca es estrictamente idempotente (0 juegos nuevos, 0 copias duplicadas)");

            // 4. Export / Import round-trip in launchless-exchange.v1.json format.
            var exchangePath = Path.Combine(tempRoot, "launchless-exchange.v1.json");
            var exportedCount = await LibraryExchangeService.ExportAsync(library.Store, exchangePath, relativePaths: true);
            Check(exportedCount == 1000 && File.Exists(exchangePath),
                "LibraryExchangeService exporta los 1.000 juegos al formato neutral launchless-exchange.v1.json");

            using var exchangeTarget = new TemporaryLibrary();
            await exchangeTarget.Store.InitializeAsync();
            var exchangePkg = await LibraryExchangeService.ReadAsync(exchangePath);
            var exchangeEngine = new LibraryImportEngine(exchangeTarget.Store);
            var exPreview = await exchangeEngine.AnalyzeAsync(exchangePkg, options with { CreateRecoveryBackup = false });
            var exCommit = await exchangeEngine.CommitAsync(exPreview, options with { CreateRecoveryBackup = false });
            Check(exCommit.AddedGames == 1000
                && await exchangeTarget.ScalarAsync("SELECT COUNT(*) FROM Games;") == 1000
                && await exchangeTarget.ScalarAsync("SELECT COUNT(*) FROM ProfileGameState WHERE Notes LIKE 'Personal Playnite note #%';") == 20
                && await exchangeTarget.ScalarAsync("SELECT COUNT(*) FROM ProfileCollections WHERE Name IN ('Playnite Backlog','Classics');") == 2,
                "Ida y vuelta del formato neutral JSON conserva títulos, notas, colecciones y estado personal");

            // 5. Rollback restores the exact pre-import database state.
            await engine.RollbackAsync(commit1.RollbackBackupPath!);
            Check(await library.ScalarAsync("SELECT COUNT(*) FROM Games;") == 1
                && await library.ScalarAsync("SELECT COUNT(*) FROM GameCopies;") == 1
                && await library.ScalarAsync("SELECT COUNT(*) FROM ExternalImportLinks;") == 0,
                "Deshacer importación restaura el respaldo previo dejando la biblioteca en su estado inicial exacto");
        }
        finally
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }
}

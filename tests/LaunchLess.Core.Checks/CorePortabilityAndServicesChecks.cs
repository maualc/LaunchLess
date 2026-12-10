using LaunchLess.Core.Platform;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Import;
using LaunchLess.Desktop.Services.Media;
using LaunchLess.Desktop.Services.SaveGames;
using SkiaSharp;

internal static partial class Program
{
    private static async Task RunCorePortabilityAndServicesChecksAsync()
    {
        Check(FileSystemPaths.IsOutsideRoot(".."), "FileSystemPaths must reject '..'.");
        Check(FileSystemPaths.IsOutsideRoot("../secret"), "FileSystemPaths must reject POSIX traversal.");
        Check(FileSystemPaths.IsOutsideRoot(@"..\secret"), "FileSystemPaths must reject Windows traversal.");
        Check(!FileSystemPaths.IsOutsideRoot("nested/save.dat"), "FileSystemPaths must accept nested relative paths.");
        Check(FileSystemPaths.Comparison == (OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal),
            "FileSystemPaths.Comparison must match OS case sensitivity.");

        var root = Directory.CreateTempSubdirectory("launchless-core-services-");
        try
        {
            // 1. SkiaImageCodecService validation, resize, and corrupt rejection
            var pngPath = Path.Combine(root.FullName, "sample.png");
            using (var bitmap = new SKBitmap(32, 16))
            {
                bitmap.Erase(new SKColor(40, 120, 220, 255));
                using var image = SKImage.FromBitmap(bitmap);
                using var data = image.Encode(SKEncodedImageFormat.Png, 100);
                File.WriteAllBytes(pngPath, data.ToArray());
            }

            var inspected = SkiaImageCodecService.Shared.InspectFile(pngPath);
            Check(inspected is { Format: "png", Width: 32, Height: 16, FrameCount: 1, IsAnimated: false },
                "SkiaImageCodecService must inspect valid PNG dimensions and format.");

            var thumbPath = Path.Combine(root.FullName, "thumbs", "sample-thumb.png");
            Check(SkiaImageCodecService.Shared.TryCreateThumbnail(pngPath, thumbPath, 16, 16),
                "SkiaImageCodecService must generate a bounded thumbnail.");
            var thumbInfo = SkiaImageCodecService.Shared.InspectFile(thumbPath);
            Check(thumbInfo is { Format: "png", Width: 16, Height: 8 },
                "SkiaImageCodecService thumbnail must preserve aspect ratio within bounds.");

            var badPath = Path.Combine(root.FullName, "corrupt.png");
            File.WriteAllText(badPath, "not-an-image");
            Check(SkiaImageCodecService.Shared.InspectFile(badPath) is null,
                "SkiaImageCodecService must reject corrupt image files.");

            // 2. UiSoundSynth & MusicShuffleQueue in Core
            var wave = UiSoundSynth.ToWave(UiSoundSynth.Render(UiSound.Confirm));
            Check(wave.Length > 44 && wave[0] == (byte)'R' && wave[1] == (byte)'I' && wave[2] == (byte)'F' && wave[3] == (byte)'F',
                "UiSoundSynth must synthesize valid RIFF WAVE PCM audio in Core.");

            var queue = new MusicShuffleQueue();
            var tracks = new[]
            {
                new LocalMusicTrack("/music/a.mp3", "A"),
                new LocalMusicTrack("/music/b.mp3", "B"),
                new LocalMusicTrack("/music/c.mp3", "C")
            };
            var nextTrack = queue.Move(tracks, tracks[0].Path, +1);
            Check(nextTrack is not null && nextTrack != tracks[0].Path,
                "MusicShuffleQueue must advance to another track.");

            // 3. LibraryStore + LibraryBulkEditService + LibraryExchangeService + LibraryImportEngine + LibraryBackupService
            var dbPath = Path.Combine(root.FullName, "library.db");
            var store = new LibraryStore(dbPath);
            await store.InitializeAsync();
            var exePath = Path.Combine(root.FullName, "hk.exe");
            File.WriteAllBytes(exePath, [0x4D, 0x5A]);
            var gameId = await store.SaveGameAsync(new GameDraft(
                "Hollow Knight", "PC", exePath, "", root.FullName, null, "", ""));
            var bulk = new LibraryBulkEditService(store);
            var bulkResult = await bulk.ApplyAsync(new BulkEditCommand([gameId], SetFavorite: true, AddTags: ["Metroidvania", "Indie"]));
            Check(bulkResult.AffectedCount == 1, "LibraryBulkEditService must update target games.");

            var exchangePath = Path.Combine(root.FullName, "exchange.json");
            var exported = await LibraryExchangeService.ExportAsync(store, exchangePath);
            Check(exported == 1 && File.Exists(exchangePath), "LibraryExchangeService must export JSON exchange package.");
            var parsed = await LibraryExchangeService.ReadAsync(exchangePath);
            Check(parsed.Games.Count == 1 && parsed.Games[0].Title == "Hollow Knight",
                "LibraryExchangeService must parse exported JSON exchange package.");

            var targetStore = new LibraryStore(Path.Combine(root.FullName, "target", "library.db"));
            await targetStore.InitializeAsync();
            var importer = new LibraryImportEngine(targetStore);
            var preview = await importer.AnalyzeAsync(parsed, new ImportOptions(CreateRecoveryBackup: false));
            Check(preview.NewCount == 1, "LibraryImportEngine must classify new game in preview.");
            var commit = await importer.CommitAsync(preview, new ImportOptions(CreateRecoveryBackup: false));
            Check(commit.AddedGames == 1, "LibraryImportEngine must commit imported games.");

            var backupPath = Path.Combine(root.FullName, "snapshot.llbackup");
            var backupService = new LibraryBackupService(store);
            await backupService.ExportAsync(backupPath);
            var backupPreview = await backupService.InspectAsync(backupPath);
            Check(backupPreview.Games == 1 && backupPreview.SchemaVersion == DatabaseMigrations.CurrentVersion,
                "LibraryBackupService must export and inspect backups on Core without WPF.");

            // 4. SavePathSafety & LudusaviToolService
            var safeDir = Path.Combine(root.FullName, "saves");
            Directory.CreateDirectory(safeDir);
            var normalized = SavePathSafety.NormalizeExistingDirectory(safeDir, Path.Combine(root.FullName, "data"));
            Check(Directory.Exists(normalized), "SavePathSafety must accept normal user directories.");

            var ludusavi = new LudusaviToolService(Path.Combine(root.FullName, "data"));
            Check(ludusavi.ExecutablePath.EndsWith(OperatingSystem.IsLinux() ? "ludusavi" : "ludusavi.exe", StringComparison.Ordinal),
                "LudusaviToolService must select OS-specific executable name.");
            var restoreArgs = LudusaviToolService.BuildRestoreArguments("Hollow Knight", "backup-1", Path.Combine(root.FullName, "pfx"));
            Check(restoreArgs.Contains("restore") && restoreArgs.Contains("--force") && restoreArgs.Contains("--wine-prefix"),
                "LudusaviToolService.BuildRestoreArguments must include restore, --force, and --wine-prefix.");

            Check(LaunchLess.Desktop.Services.Emulation.EmulatorPresetCatalog.MatchPresetByExecutable("/usr/bin/retroarch")?.PresetKey == "retroarch"
                && LaunchLess.Desktop.Services.Emulation.EmulatorPresetCatalog.MatchPresetByExecutable("/usr/bin/pcsx2-qt")?.PresetKey == "pcsx2",
                "EmulatorPresetCatalog must match Linux executables without .exe.");

            var extPkg = LibraryImportEngine.BuildExternalPackage("Heroic", "heroic-test", parsed.Games);
            Check(extPkg.SourceKind == "Heroic" && extPkg.Games.Count == 1,
                "LibraryImportEngine.BuildExternalPackage must wrap external launcher records.");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { root.Delete(recursive: true); } catch { }
        }
    }
}

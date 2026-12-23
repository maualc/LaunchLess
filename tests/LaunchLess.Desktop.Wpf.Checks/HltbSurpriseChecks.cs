using System.Diagnostics;
using System.Globalization;
using System.IO;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;
using Microsoft.Data.Sqlite;

internal static partial class Program
{
    private static async Task RunHltbSurpriseChecksAsync()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "LaunchLess-hltb-surprise-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            var dbPath = Path.Combine(tempRoot, "library.db");
            var store = new LibraryStore(dbPath);
            await store.InitializeAsync();
            var fakeExe = Path.Combine(AppContext.BaseDirectory, "LaunchLess.Desktop.Wpf.Checks.exe");
            var observed = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(2));

            // 1. Seed 5,000 games and HLTB rows in one transaction, then measure index reloads.
            await using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString()))
            {
                await conn.OpenAsync();
                await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync();
                await using var insGame = conn.CreateCommand();
                insGame.Transaction = tx;
                insGame.CommandText = "INSERT INTO Games(Id, Title, Platform, ExecutablePath, AddedAtUtc) VALUES($id, $title, 'PC', $exe, '2026-01-01T00:00:00Z');";
                var pgId = insGame.Parameters.Add("$id", SqliteType.Integer);
                var pgTitle = insGame.Parameters.Add("$title", SqliteType.Text);
                var pgExe = insGame.Parameters.Add("$exe", SqliteType.Text);
                insGame.Prepare();

                await using var insHltb = conn.CreateCommand();
                insHltb.Transaction = tx;
                insHltb.CommandText = "INSERT INTO GameHowLongToBeat(GameId, HltbGameId, MatchedTitle, MainStoryMinutes, MainExtraMinutes, CompletionistMinutes, ObservedAtUtc, NotFoundObservedAtUtc) VALUES($id, $hid, $title, $main, $extra, $comp, $obs, $nf);";
                var phId = insHltb.Parameters.Add("$id", SqliteType.Integer);
                var phHid = insHltb.Parameters.Add("$hid", SqliteType.Text);
                var phTitle = insHltb.Parameters.Add("$title", SqliteType.Text);
                var phMain = insHltb.Parameters.Add("$main", SqliteType.Integer);
                var phExtra = insHltb.Parameters.Add("$extra", SqliteType.Integer);
                var phComp = insHltb.Parameters.Add("$comp", SqliteType.Integer);
                var phObs = insHltb.Parameters.Add("$obs", SqliteType.Text);
                var phNf = insHltb.Parameters.Add("$nf", SqliteType.Text);
                insHltb.Prepare();

                var obsText = observed.ToString("O", CultureInfo.InvariantCulture);
                var legacyText = observed.UtcDateTime.ToString("u", CultureInfo.InvariantCulture);
                for (var i = 1; i <= 5000; i++)
                {
                    pgId.Value = i;
                    pgTitle.Value = $"HLTB Game {i:D4}";
                    pgExe.Value = fakeExe;
                    await insGame.ExecuteNonQueryAsync();

                    phId.Value = i;
                    phObs.Value = obsText;
                    if (i % 10 == 0)
                    {
                        // Persisted negative cache row
                        phHid.Value = DBNull.Value;
                        phTitle.Value = "";
                        phMain.Value = DBNull.Value;
                        phExtra.Value = DBNull.Value;
                        phComp.Value = DBNull.Value;
                        phNf.Value = i == 10 ? legacyText : obsText;
                    }
                    else
                    {
                        phHid.Value = i.ToString(CultureInfo.InvariantCulture);
                        phTitle.Value = $"HLTB Game {i:D4}";
                        phMain.Value = (i % 5) switch { 0 => 180, 1 => 240, 2 => 600, 3 => 1500, _ => 3000 };
                        phExtra.Value = (int)phMain.Value + 180;
                        phComp.Value = (int)phMain.Value + 480;
                        phNf.Value = DBNull.Value;
                    }
                    await insHltb.ExecuteNonQueryAsync();
                }
                await tx.CommitAsync();
            }

            var index = new HowLongToBeatLibraryIndex(store);
            // Warmup once, then measure median of 5 loads
            var initialCount = await index.LoadAsync();
            Check(initialCount == 5000 && index.CachedEstimateCount == 4500, "HowLongToBeatLibraryIndex carga 5.000 filas (4.500 estimaciones + 500 caché negativo)");
            Check(index.IsNegativeCacheFresh(10) && !index.TryGet(10, out _), "El caché negativo persistido (14 días) se detecta sin tratarlo como estimación válida");
            Check(index.TryGet(1, out var firstEntry) && firstEntry.MainStoryMinutes == 240, "Acceso O(1) TryGet devuelve la duración exacta");

            var loadTimes = new List<double>(5);
            for (var r = 0; r < 5; r++)
            {
                var sw = Stopwatch.StartNew();
                await index.LoadAsync();
                sw.Stop();
                loadTimes.Add(sw.Elapsed.TotalMilliseconds);
            }
            loadTimes.Sort();
            var medianLoadMs = loadTimes[loadTimes.Count / 2];
            Console.WriteLine($"HLTB (5,000 rows): median={medianLoadMs:F2} ms, range={loadTimes[0]:F2}–{loadTimes[^1]:F2} ms");
            Check(medianLoadMs <= 35.0, $"Carga de 5.000 filas en HowLongToBeatLibraryIndex rápida (mediana={medianLoadMs:F2} ms)");

            var selected = await store.GetHowLongToBeatMapAsync([1, 10]);
            Check(index.TryGet(1, out var reloaded) && reloaded == selected[1]
                && reloaded.ObservedAtUtc.EqualsExact(observed)
                && index.TryGetRaw(10, out var missing) && missing == selected[10]
                && index.IsNegativeCacheFresh(10) && !index.IsNegativeCacheFresh(10, observed.AddDays(15)),
                "Full and filtered HLTB reads preserve offsets and expire legacy negative cache entries");

            index.Remove(1);
            index.Set(firstEntry with { GameId = 5001 });
            try
            {
                await index.LoadAsync(new CancellationToken(canceled: true));
                throw new Exception("HLTB reload ignored cancellation");
            }
            catch (OperationCanceledException)
            {
                Check(!index.TryGet(1, out _) && index.TryGet(5001, out _),
                    "A cancelled reload preserves the current index");
            }
            await index.LoadAsync();
            Check(index.TotalIndexedRows == 5000 && index.TryGet(1, out var restored)
                && restored == firstEntry && !index.TryGetRaw(5001, out _),
                "Reload restores persisted entries and drops stale in-memory entries");

            // 2. Test SurpriseSelectionService with/without HLTB, metrics, explanation, non-repeat & parity
            var installedCopy = new GameCopy(1, 1, "Equipo", "", fakeExe, "", tempRoot, 0, null, InstallState: "Installed").WithCachedInstallState();
            var uninstalledCopy = new GameCopy(2, 2, "Steam", "999", "steam://run/999", "", "", 0, null, InstallState: "NotInstalled").WithCachedInstallState();

            var gShort = new Game(1, "Short Indie", "PC", fakeExe, "", tempRoot, null, "", false, false, 0, null, "", [installedCopy])
            {
                CompletionStatus = GameCompletionStatus.PlanToPlay
            };
            var gShortPlayed = new Game(2, "Short Played", "PC", fakeExe, "", tempRoot, null, "", false, false, 3600, DateTimeOffset.UtcNow.AddDays(-2), "", [installedCopy])
            {
                CompletionStatus = GameCompletionStatus.Beaten
            };
            var gMedium = new Game(3, "Medium Adventure", "PC", fakeExe, "", tempRoot, null, "", false, false, 0, null, "", [installedCopy])
            {
                CompletionStatus = GameCompletionStatus.PlanToPlay
            };
            var gNoHltb = new Game(10, "Unknown Duration", "PC", fakeExe, "", tempRoot, null, "", false, false, 0, null, "", [installedCopy])
            {
                CompletionStatus = GameCompletionStatus.PlanToPlay
            };
            var gHidden = new Game(5, "Hidden Short", "PC", fakeExe, "", tempRoot, null, "", false, true, 0, null, "", [installedCopy]);
            var gUninstalled = new Game(6, "Uninstalled Short", "PC", fakeExe, "", tempRoot, null, "", false, false, 0, null, "", [uninstalledCopy]);

            // Set specific HLTB values in index:
            // gShort (id 1): Main = 240 min (4 h -> Short), Main+Extra = 420 min (7 h -> Medium!)
            // gShortPlayed (id 2): Main = 600 min -> let's override id 2 to 180 min (3 h -> Short)
            index.Set(new GameHowLongToBeat(2, "2", "Short Played", 180, 240, 360, DateTimeOffset.UtcNow));
            // gMedium (id 3): Main = 1500 min -> override to 600 min (10 h -> Medium)
            index.Set(new GameHowLongToBeat(3, "3", "Medium Adventure", 600, 720, 900, DateTimeOffset.UtcNow));

            var samplePool = new[] { gShort, gShortPlayed, gMedium, gNoHltb, gHidden, gUninstalled };
            var localActivity = new Dictionary<long, LocalGameActivity>();

            // IncludeGamesWithoutHltb default false when DurationBucket != Any
            var shortCriteria = new SurpriseSelectionCriteria(
                Pool: SurprisePoolKind.Installed,
                DurationBucket: SurpriseDurationBucket.Short,
                DurationMetric: SurpriseDurationMetric.MainStory);
            Check(!shortCriteria.EffectiveIncludeWithoutHltb, "IncludeGamesWithoutHltb es false por defecto cuando hay filtro de duración");

            var shortRes = SurpriseSelectionService.Choose(samplePool, shortCriteria, index, localActivity, new Random(42));
            Check(shortRes.EligibleCount == 2
                && shortRes.ExcludedMissingHltbCount == 1
                && shortRes.Winner is not null
                && (shortRes.Winner.Id == gShort.Id || shortRes.Winner.Id == gShortPlayed.Id),
                "Partida corta (MainStory <= 5h) selecciona solo los 2 juegos cortos instalados y contabiliza 1 excluido sin HLTB");
            Check(shortRes.ExplanationSummary.Contains("2") && shortRes.ExplanationSummary.Contains("HLTB") && shortRes.ExplanationSummary.Contains("1"),
                $"La explicación generada incluye recuento, HLTB y excluidos: '{shortRes.ExplanationSummary}'");

            // IncludeGamesWithoutHltb = true includes gNoHltb
            var shortWithMissing = SurpriseSelectionService.Choose(samplePool, shortCriteria with { IncludeGamesWithoutHltb = true }, index, localActivity, new Random(42));
            Check(shortWithMissing.EligibleCount == 3 && shortWithMissing.ExcludedMissingHltbCount == 0,
                "IncludeGamesWithoutHltb=true incluye los juegos sin datos HLTB en el pool elegible");

            // Metric MainPlusExtra moves gShort (420 min = 7h) from Short to Medium!
            var extraShort = SurpriseSelectionService.Choose(samplePool, shortCriteria with { DurationMetric = SurpriseDurationMetric.MainPlusExtra }, index, localActivity, new Random(42));
            Check(extraShort.EligibleCount == 1 && extraShort.Winner?.Id == gShortPlayed.Id,
                "La métrica MainPlusExtra reclasifica correctamente los juegos según Historia + Extra");

            // Unified NotPlayed excludes gShortPlayed (PlaytimeSeconds > 0) AND any game in localActivity
            var notPlayedRes = SurpriseSelectionService.Choose(
                samplePool,
                new SurpriseSelectionCriteria(Pool: SurprisePoolKind.NotPlayed, DurationBucket: SurpriseDurationBucket.Any),
                index,
                new Dictionary<long, LocalGameActivity> { [gMedium.Id] = new(gMedium.Id, 1, 60, DateTimeOffset.UtcNow) },
                new Random(42));
            Check(notPlayedRes.EligibleCandidates.Select(g => g.Id).OrderBy(x => x).SequenceEqual([gShort.Id, gUninstalled.Id, gNoHltb.Id]),
                "La definición unificada de NotPlayed excluye juegos con horas, última partida o sesión local");

            // Non-repetition of ExcludeLastPickedGameId when EligibleCount > 1
            var noRepeat = SurpriseSelectionService.Choose(samplePool, shortCriteria with { ExcludeLastPickedGameId = gShort.Id }, index, localActivity, new Random(42));
            Check(noRepeat.Winner?.Id == gShortPlayed.Id, "ExcludeLastPickedGameId evita repetir el ganador anterior cuando hay > 1 candidato");

            // Candidate evaluation performance over 5,000 games (<= 2 ms target)
            var fiveThousandGames = new Game[5000];
            for (var i = 0; i < 5000; i++)
                fiveThousandGames[i] = new Game(i + 1, $"Perf {i}", "PC", fakeExe, "", tempRoot, null, "", false, false, 0, null, "", [installedCopy]);

            SurpriseSelectionService.EvaluateCandidates(fiveThousandGames, shortCriteria, index, localActivity);
            var evalTimes = new List<double>(7);
            for (var r = 0; r < 7; r++)
            {
                var sw = Stopwatch.StartNew();
                SurpriseSelectionService.EvaluateCandidates(fiveThousandGames, shortCriteria, index, localActivity);
                sw.Stop();
                evalTimes.Add(sw.Elapsed.TotalMilliseconds);
            }
            evalTimes.Sort();
            var medianEvalMs = evalTimes[3];
            Check(medianEvalMs <= 2.0, $"Evaluación de candidatos Ruleta sobre 5.000 juegos en <= 2 ms (mediana={medianEvalMs:F2} ms)");
        }
        finally
        {
            try { Directory.Delete(tempRoot, true); } catch { }
        }
    }
}

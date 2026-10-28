using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Models.Epic;
using LauncherLess.Desktop.Services.Epic;
using LauncherLess.Desktop.Services;
using System.IO;
using System.Text.Json;

internal static partial class Program
{
    private static async Task<int> RunAchievementLiveAsync(int epicLimit = 60)
    {
        var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LauncherLess");
        var store = new LibraryStore(Path.Combine(data, "library.db"));
        using var api = new EpicApiClient();
        var sessions = new EpicSessionManager(api, new EpicSessionStore(store));
        var observations = new List<object>();
        try
        {
            var session = await sessions.GetValidAsync();
            var games = await store.GetGamesAsync("", "all", "Todas las colecciones");
            var steamObservations = new List<object>();
            var credentials = new SteamCredentialStore(store);
            var steamId = await credentials.GetSteamIdAsync();
            var apiKey = await credentials.GetApiKeyAsync();
            if (!string.IsNullOrWhiteSpace(steamId) && !string.IsNullOrWhiteSpace(apiKey))
            {
                using var steam = new SteamWebApiClient();
                foreach (var copy in games.OrderByDescending(game => game.PlaytimeSeconds).SelectMany(game => game.Copies).Where(copy => copy.Store == "Steam").DistinctBy(copy => copy.ExternalId).Take(15))
                {
                    try
                    {
                        var state = await steam.GetAchievementSnapshotAsync(apiKey, steamId, uint.Parse(copy.ExternalId));
                        steamObservations.Add(new { AppId = copy.ExternalId, state.Catalog.IsComplete, Definitions = state.Catalog.Definitions.Count,
                            ProgressComplete = state.Progress.IsComplete, state.Progress.Status, Unlocked = state.Progress.States.Count(item => item.State == "Unlocked") });
                        if (state.Progress.Status == "Private") break;
                    }
                    catch (InvalidOperationException exception) { steamObservations.Add(new { Status = "Consulta Steam no completada", exception.Message }); }
                    catch (Exception exception) { steamObservations.Add(new { Status = "Consulta Steam no completada", Failure = exception.GetType().Name }); }
                }
            }
            var allScopes = games.OrderByDescending(game => game.PlaytimeSeconds).SelectMany(game => game.Copies).Where(copy => copy.Store == "Epic" && !string.IsNullOrWhiteSpace(copy.ProviderNamespace))
                .Select(copy => copy.ProviderNamespace!).Distinct(StringComparer.Ordinal).ToArray();
            var scopes = allScopes.Take(epicLimit).ToArray();
            var complete = 0;
            foreach (var scope in scopes)
            {
                try
                {
                    var snapshot = await api.GetAchievementSnapshotAsync(session, scope);
                    if (snapshot.Progress.IsComplete) complete++;
                    observations.Add(new { CatalogComplete = snapshot.Catalog.IsComplete, Definitions = snapshot.Catalog.Definitions.Count,
                        ProgressComplete = snapshot.Progress.IsComplete, snapshot.Progress.Status,
                        Unlocked = snapshot.Progress.States.Count(state => state.State == "Unlocked"), Awards = snapshot.Progress.Awards.Count,
                        Platinum = snapshot.Progress.Awards.Count(award => string.Equals(award.AwardType, "platinum", StringComparison.OrdinalIgnoreCase)) });
                }
                catch (EpicApiException exception) { observations.Add(new { Failure = exception.Failure.ToString(), exception.Message }); }
                if (observations.Count % 10 == 0) Console.WriteLine($"Epic: {observations.Count}/{scopes.Length} ámbitos comprobados.");
            }
            var results = observations.Select(item => JsonSerializer.SerializeToElement(item)).ToArray();
            var platinum = results.Sum(item => item.TryGetProperty("Platinum", out var value) ? value.GetInt32() : 0);
            var unavailable = results.Count(item => item.TryGetProperty("Status", out var value) && value.GetString() == "NotExposed");
            var failures = results.Count(item => item.TryGetProperty("Failure", out _));
            var summary = new { TotalEpicScopes = allScopes.Length, AllEpicScopesChecked = scopes.Length == allScopes.Length,
                Queried = scopes.Length, Complete = complete, NotExposed = unavailable, Failures = failures, PlatinumObserved = platinum > 0, Platinum = platinum };
            var report = new { AtUtc = DateTimeOffset.UtcNow, TotalEpicScopes = allScopes.Length, AllEpicScopesChecked = scopes.Length == allScopes.Length,
                Queried = scopes.Length, Complete = complete, Summary = summary, Observations = observations, Steam = steamObservations };
            Directory.CreateDirectory("artifacts");
            await File.WriteAllTextAsync("artifacts/achievement-live-validation.json", JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine(JsonSerializer.Serialize(new { Epic = summary, Steam = steamObservations }));
            return complete > 0 ? 0 : 2;
        }
        catch (EpicApiException exception) { Console.WriteLine($"No se completó la validación: {exception.Failure} · {exception.Message}"); return 2; }
        catch { Console.WriteLine("No se pudo abrir la sesión o la biblioteca local para comprobar los logros."); return 2; }
    }
}

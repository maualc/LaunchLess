using LaunchLess.PluginSdk;

namespace LaunchLess.SamplePlugin;

public sealed class SamplePluginEntry :
    ILaunchLessPlugin,
    IGameLifecyclePlugin,
    IGameActionPlugin,
    IPluginMetadataProvider,
    IPluginOffersProvider,
    IPluginAchievementProvider,
    IPluginFriendSource,
    IPluginLibraryProvider
{
    private IPluginHostContext? _context;

    public string ProviderName => "Sample Store";

    public async Task InitializeAsync(IPluginHostContext context, CancellationToken cancellationToken = default)
    {
        _context = context;
        context.LogInfo("SamplePlugin initialized.");
        await context.SetSecretAsync("handshakeToken", "ok-from-worker", cancellationToken);
        var roundtrip = await context.GetSecretAsync("handshakeToken", cancellationToken);
        var games = await context.GetLibraryGamesAsync(cancellationToken);
        await File.WriteAllTextAsync(
            Path.Combine(context.DataDirectory, "init.txt"),
            $"token={roundtrip};games={games.Count};setting={context.Settings.GetValueOrDefault("mode", "none")}",
            cancellationToken);
        await context.NotifyAsync(new PluginNotificationRequest("init", "SamplePlugin listo", $"Juegos visibles: {games.Count}"), cancellationToken);
    }

    public Task OnGameLaunchingAsync(PluginGameEvent context, CancellationToken cancellationToken = default) =>
        AppendEventAsync($"launching:{context.GameTitle}", cancellationToken);

    public Task OnGameObservedAsync(PluginGameEvent context, CancellationToken cancellationToken = default) =>
        AppendEventAsync($"observed:{context.GameTitle}", cancellationToken);

    public Task OnGameSessionCompletedAsync(PluginSessionCompletedEvent context, CancellationToken cancellationToken = default) =>
        AppendEventAsync($"completed:{context.GameTitle}:{context.DurationSeconds}", cancellationToken);

    public Task<IReadOnlyList<PluginGameAction>> GetGameActionsAsync(PluginGameInfo game, CancellationToken cancellationToken = default)
    {
        IReadOnlyList<PluginGameAction> actions =
        [
            new("sample-ping", "Comprobar juego", "Acción de prueba"),
            new("sample-crash", "Forzar error", "Lanza excepción controlada")
        ];
        return Task.FromResult(actions);
    }

    public Task<PluginActionResult> ExecuteGameActionAsync(string actionId, PluginGameInfo game, CancellationToken cancellationToken = default)
    {
        if (actionId == "sample-crash")
            throw new InvalidOperationException("Error sintético de plugin.");
        return Task.FromResult(new PluginActionResult(true, $"Acción ejecutada sobre {game.Title}"));
    }

    public Task<IReadOnlyList<PluginMetadataCandidate>> SearchAsync(PluginMetadataQuery query, CancellationToken cancellationToken = default)
    {
        IReadOnlyList<PluginMetadataCandidate> items =
        [
            new(
                "sample-meta-1",
                query.Title + " (Sample)",
                ["PC"],
                new DateTimeOffset(2025, 5, 1, 0, 0, 0, TimeSpan.Zero),
                new Dictionary<string, string?>
                {
                    ["Description"] = "Descripción desde SamplePlugin.",
                    ["Genres"] = "Action, Indie"
                },
                new Dictionary<string, string?>())
        ];
        return Task.FromResult(items);
    }

    public Task<PluginMetadataCandidate?> GetDetailsAsync(string externalId, CancellationToken cancellationToken = default)
    {
        var candidate = new PluginMetadataCandidate(
            externalId,
            "Sample Detailed Game",
            ["PC"],
            new DateTimeOffset(2025, 5, 1, 0, 0, 0, TimeSpan.Zero),
            new Dictionary<string, string?>
            {
                ["Description"] = "Detalles completos desde SamplePlugin.",
                ["Developers"] = "Sample Studio"
            },
            new Dictionary<string, string?>());
        return Task.FromResult<PluginMetadataCandidate?>(candidate);
    }

    public Task<PluginOfferBatch> FetchOffersAsync(PluginOffersRequest request, CancellationToken cancellationToken = default)
    {
        var batch = new PluginOfferBatch(
            true,
            [
                new PluginOfferItem(
                    "offer-1",
                    "Sample Indie Hit",
                    "Sample Store",
                    "https://example.com/offer/1",
                    9.99m,
                    19.99m,
                    "EUR",
                    50,
                    IsFree: false)
            ]);
        return Task.FromResult(batch);
    }

    public Task<PluginAchievementCatalog> ReadCatalogAsync(PluginAchievementContext context, CancellationToken cancellationToken = default)
    {
        var catalog = new PluginAchievementCatalog(
            [
                new PluginAchievementItem("ach-1", "Primer paso", "Completa el tutorial"),
                new PluginAchievementItem("ach-2", "Maestro", "Completa todo", IsSecret: true)
            ]);
        return Task.FromResult(catalog);
    }

    public Task<PluginAchievementProgress> ReadProgressAsync(PluginAchievementContext context, CancellationToken cancellationToken = default)
    {
        var progress = new PluginAchievementProgress(
            [
                new PluginAchievementUnlock("ach-1", true, DateTimeOffset.UtcNow),
                new PluginAchievementUnlock("ach-2", false, null)
            ]);
        return Task.FromResult(progress);
    }

    public Task<PluginFriendResult> ReadFriendsAsync(CancellationToken cancellationToken = default)
    {
        var result = new PluginFriendResult(
            true,
            [
                new PluginFriendEntry("friend-1", "AlexSample", "playing", "Hades II")
            ]);
        return Task.FromResult(result);
    }

    public Task<PluginLibrarySnapshot> ReadLibraryAsync(CancellationToken cancellationToken = default)
    {
        var snapshot = new PluginLibrarySnapshot(
            true,
            "sample-acc-1",
            "Jugador Sample",
            [
                new PluginLibraryGame(
                    "lib-1",
                    "Sample Owned Game",
                    "https://example.com/games/lib-1",
                    IsInstalled: false,
                    IsOwned: true,
                    PlaytimeSeconds: 3600),
                new PluginLibraryGame(
                    "lib-2",
                    "Sample Local Game",
                    @"C:\Games\SampleLocal\game.exe",
                    IsInstalled: true,
                    IsOwned: false,
                    PlaytimeSeconds: 1800)
            ]);
        return Task.FromResult(snapshot);
    }

    private async Task AppendEventAsync(string line, CancellationToken ct)
    {
        if (_context is null) return;
        await File.AppendAllTextAsync(Path.Combine(_context.DataDirectory, "events.log"), line + Environment.NewLine, ct);
    }
}

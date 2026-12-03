namespace LaunchLess.PluginSdk;

public static class PluginSdkConstants
{
    public const string ApiVersion = "1.0";
    public const int ApiMajorVersion = 1;
    public const int ProtocolVersion = 1;
}

public interface ILaunchLessPlugin
{
    Task InitializeAsync(IPluginHostContext context, CancellationToken cancellationToken = default);
    Task ShutdownAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
}

public interface IPluginHostContext
{
    string PluginId { get; }
    string PluginDirectory { get; }
    string DataDirectory { get; }
    string AppVersion { get; }
    string UiLanguage { get; }
    IReadOnlyDictionary<string, string> Settings { get; }

    Task<string?> GetSecretAsync(string key, CancellationToken cancellationToken = default);
    Task SetSecretAsync(string key, string? value, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<PluginGameInfo>> GetLibraryGamesAsync(CancellationToken cancellationToken = default);
    Task NotifyAsync(PluginNotificationRequest notification, CancellationToken cancellationToken = default);
    HttpClient CreateHttpClient();

    void LogInfo(string message);
    void LogWarning(string message);
    void LogError(string message, Exception? error = null);
}

public interface IGameLifecyclePlugin
{
    Task OnGameLaunchingAsync(PluginGameEvent context, CancellationToken cancellationToken = default) => Task.CompletedTask;
    Task OnGameObservedAsync(PluginGameEvent context, CancellationToken cancellationToken = default) => Task.CompletedTask;
    Task OnGameSessionCompletedAsync(PluginSessionCompletedEvent context, CancellationToken cancellationToken = default) => Task.CompletedTask;
}

public interface IGameActionPlugin
{
    Task<IReadOnlyList<PluginGameAction>> GetGameActionsAsync(PluginGameInfo game, CancellationToken cancellationToken = default);
    Task<PluginActionResult> ExecuteGameActionAsync(string actionId, PluginGameInfo game, CancellationToken cancellationToken = default);
}

public interface IPluginMetadataProvider
{
    string ProviderName { get; }
    Task<IReadOnlyList<PluginMetadataCandidate>> SearchAsync(PluginMetadataQuery query, CancellationToken cancellationToken = default);
    Task<PluginMetadataCandidate?> GetDetailsAsync(string externalId, CancellationToken cancellationToken = default);
}

public interface IPluginOffersProvider
{
    string ProviderName { get; }
    Task<PluginOfferBatch> FetchOffersAsync(PluginOffersRequest request, CancellationToken cancellationToken = default);
}

public interface IPluginAchievementProvider
{
    string ProviderName { get; }
    Task<PluginAchievementCatalog> ReadCatalogAsync(PluginAchievementContext context, CancellationToken cancellationToken = default);
    Task<PluginAchievementProgress> ReadProgressAsync(PluginAchievementContext context, CancellationToken cancellationToken = default);
}

public interface IPluginFriendSource
{
    string ProviderName { get; }
    Task<PluginFriendResult> ReadFriendsAsync(CancellationToken cancellationToken = default);
}

public interface IPluginLibraryProvider
{
    string ProviderName { get; }
    Task<PluginLibrarySnapshot> ReadLibraryAsync(CancellationToken cancellationToken = default);
}

public interface IPluginEmulatorCatalogProvider
{
    string ProviderName { get; }
    Task<PluginEmulatorCatalog> GetCatalogAsync(CancellationToken cancellationToken = default);
}

public interface IPluginRomCatalogProvider
{
    string ProviderName { get; }
    Task<PluginRomCatalogInfo> GetCatalogInfoAsync(CancellationToken cancellationToken = default);
    Task<PluginRomSearchPage> SearchRomsAsync(PluginRomSearchQuery query, CancellationToken cancellationToken = default);
    Task<PluginRomDownloadResult> DownloadRomAsync(PluginRomDownloadRequest request, CancellationToken cancellationToken = default);
}

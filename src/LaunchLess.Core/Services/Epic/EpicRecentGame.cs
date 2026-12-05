namespace LaunchLess.Desktop.Services.Epic;

public sealed record EpicRecentGame(string Namespace, string CatalogItemId, string AppName, DateTimeOffset LastPlayedAtUtc);

namespace LauncherLess.Desktop.Models;

public sealed record SyncJob(string Kind, string Provider, string ScopeId, DateTimeOffset? DueAtUtc, DateTimeOffset? LastRunAtUtc, string State, int Attempts, string? LastErrorCategory);

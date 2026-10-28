namespace LauncherLess.Desktop.Models;

public sealed record SyncJob(string Kind, string Provider, string ScopeId, DateTimeOffset? DueAtUtc, DateTimeOffset? LastRunAtUtc, string State, int Attempts, string? LastErrorCategory);
public sealed record SyncJobResult(int ItemsProcessed = 0, bool NeedsReconnect = false, string? ErrorCategory = null);

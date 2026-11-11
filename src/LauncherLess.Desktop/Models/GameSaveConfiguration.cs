namespace LauncherLess.Desktop.Models;

public sealed record GameSaveTarget(string Id, long GameId, string RootPath, DateTimeOffset CreatedAtUtc);
public sealed record GameSaveSettings(bool AutoBackup, int RetentionCount)
{
    public static GameSaveSettings Default { get; } = new(false, 5);
}

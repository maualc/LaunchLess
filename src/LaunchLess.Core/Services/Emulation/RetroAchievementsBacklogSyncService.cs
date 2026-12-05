using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Achievements;

namespace LaunchLess.Desktop.Services.Emulation;

/// <summary>
/// Opt-in automation that promotes a game's Backlog status based on RetroAchievements progress
/// (Completed when 100% of main set is unlocked, Beaten when a win_condition achievement is earned).
/// Never downgrades an existing Completed or user-curated higher status.
/// </summary>
public sealed class RetroAchievementsBacklogSyncService(LibraryStore store)
{
    public const string PreferenceKey = "emulation.ra.autoBacklog";

    public async Task<bool> IsEnabledAsync(CancellationToken ct = default)
    {
        var raw = await store.GetPreferenceAsync(PreferenceKey, ct).ConfigureAwait(false);
        return string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase);
    }

    public Task SetEnabledAsync(bool enabled, CancellationToken ct = default) =>
        store.SetPreferenceAsync(PreferenceKey, enabled ? "true" : "false", ct);

    public async Task<string?> ApplyForCopyAsync(Game game, GameCopy copy, CancellationToken ct = default)
    {
        if (copy.Store != "Emulador") return null;
        var softcore = await store.GetAchievementViewAsync(copy.Id, AchievementMode.Softcore, ct).ConfigureAwait(false);
        if (softcore.Achievements.Count == 0) return null;

        var total = softcore.Achievements.Count;
        var unlocked = softcore.Achievements.Count(a => a.IsUnlocked);
        if (unlocked == 0) return null;

        var hasWinCondition = softcore.Achievements.Any(a =>
            a.IsUnlocked && string.Equals(a.Tier, "win_condition", StringComparison.OrdinalIgnoreCase));

        string? desiredStatus = null;
        if (unlocked == total)
            desiredStatus = GameCompletionStatus.Completed;
        else if (hasWinCondition)
            desiredStatus = GameCompletionStatus.Beaten;
        else if (game.CompletionStatus is GameCompletionStatus.None or GameCompletionStatus.PlanToPlay)
            desiredStatus = GameCompletionStatus.Playing;

        if (desiredStatus is null || !ShouldPromote(game.CompletionStatus, desiredStatus))
            return null;

        await store.UpdateGameCompletionStatusAsync(game.Id, desiredStatus, ct).ConfigureAwait(false);
        return desiredStatus;
    }

    private static bool ShouldPromote(string? current, string desired)
    {
        var cur = GameCompletionStatus.Normalize(current);
        var rankCur = cur switch
        {
            GameCompletionStatus.Completed => 4,
            GameCompletionStatus.Beaten => 3,
            GameCompletionStatus.Playing => 2,
            GameCompletionStatus.OnHold => 2,
            GameCompletionStatus.PlanToPlay => 1,
            GameCompletionStatus.Abandoned => 4, // Respect explicit user Abandoned state
            _ => 0
        };
        var rankDes = desired switch
        {
            GameCompletionStatus.Completed => 4,
            GameCompletionStatus.Beaten => 3,
            GameCompletionStatus.Playing => 2,
            _ => 0
        };
        return rankDes > rankCur;
    }
}

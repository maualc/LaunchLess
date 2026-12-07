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

    /// <summary>
    /// Evaluates and promotes a game's backlog status after an RA sync when auto-backlog is enabled.
    /// Safe to call from any sync pipeline; no-ops if disabled or if the copy is not an emulated title.
    /// </summary>
    public async Task<string?> ApplyIfEnabledForCopyIdAsync(long? gameId, long? gameCopyId, CancellationToken ct = default)
    {
        if (gameId is null || gameCopyId is null) return null;
        if (!await IsEnabledAsync(ct).ConfigureAwait(false)) return null;

        var games = await store.GetGamesAsync("", "includingHidden", LibraryStore.AllCollectionsId, ct).ConfigureAwait(false);
        var game = games.FirstOrDefault(g => g.Id == gameId.Value);
        if (game is null) return null;
        var copy = game.Copies.FirstOrDefault(c => c.Id == gameCopyId.Value);
        if (copy is null || copy.Store != "Emulador") return null;

        return await ApplyForCopyAsync(game, copy, ct).ConfigureAwait(false);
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

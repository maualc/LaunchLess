using System.Windows.Threading;
using LauncherLess.Desktop.Models;

namespace LauncherLess.Desktop;

public sealed partial class ControllerWindow
{
    private CancellationTokenSource? _achievementPreparationCancellation;
    private bool _achievementTransitionRunning;
    private readonly List<GameCopy> _trophyPageCopies = [];

    private void CancelConsoleAchievementPreparation()
    {
        _achievementPreparationCancellation?.Cancel();
        _achievementPreparationCancellation?.Dispose();
        _achievementPreparationCancellation = null;
    }

    private async void ScheduleConsoleAchievementPreparation()
    {
        CancelConsoleAchievementPreparation();
        if (_closed || _achievementTransitionRunning || _consoleProfileSigningIn || _consoleProfileEntryRequired || _modal is not null) return;
        var copies = _achievementPage && _vm.SelectedGameCopy is { } selected ? new[] { selected }
            : _screen == "Logros" && _detail is null ? _trophyPageCopies.ToArray() : [];
        if (copies.Length == 0) return;
        // Prioritize the focused game's provider once local reads for the page are ready.
        if (_focusedTrophyGame is { } focused)
            copies = copies.OrderByDescending(copy => copy.GameId == focused).ToArray();
        var cancellation = new CancellationTokenSource();
        _achievementPreparationCancellation = cancellation;
        var ct = cancellation.Token;
        try
        {
            await Task.Delay(500, ct);
            await Dispatcher.Yield(DispatcherPriority.Background);
            ct.ThrowIfCancellationRequested();
            if (_closed || _achievementTransitionRunning || _modal is not null) return;
            await _vm.PrepareAchievementViewsAsync(copies, ct);
            if (!_achievementPage)
            {
                var apps = copies.Where(copy => copy.Store == "Steam" && uint.TryParse(copy.ExternalId, out _))
                    .Select(copy => uint.Parse(copy.ExternalId, System.Globalization.CultureInfo.InvariantCulture)).ToHashSet();
                await BackfillConsoleSteamRarityAsync(ct, apps);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception error) { System.Diagnostics.Debug.WriteLine("Console achievement preparation: " + error.GetType().Name); }
        finally
        {
            if (ReferenceEquals(_achievementPreparationCancellation, cancellation))
            {
                _achievementPreparationCancellation = null;
                cancellation.Dispose();
            }
        }
    }
}

using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Services;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Windows.Controls;

namespace LauncherLess.Desktop;

public sealed partial class ControllerWindow
{
    private void AddConsoleDiscoveryBand(Panel information, Game game)
    {
        var activity = new StackPanel();
        activity.Children.Add(RawText(LocalizationService.Translate("Actividad de este perfil"), 20));
        activity.Children.Add(RawText(_vm.LocalGameActivityById.TryGetValue(game.Id, out var local)
            ? LocalizationService.FormatKey("SelectedGameLocalActivity", local.SessionCount, Game.FormatDuration(local.TrackedSeconds))
            : LocalizationService.TranslateKey("ActivityNoLocalSessions"), 16));
        var storeSeconds = game.SourceCopies.Where(copy => copy.PlaytimeState is "Available" or "Stale")
            .Sum(copy => copy.PlaytimeSeconds);
        activity.Children.Add(RawText(LocalizationService.TranslateKey("ActivityStoreTime") + ": " + Game.FormatDuration(storeSeconds), 15));
        information.Children.Add(activity);

    }

    private void SimilarGames_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_closed || !Dispatcher.CheckAccess())
        {
            if (!_closed) Dispatcher.BeginInvoke(new Action(PopulateGameSimilarLibrary));
            return;
        }
        PopulateGameSimilarLibrary();
    }
}

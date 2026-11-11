using LauncherLess.Desktop.Services;

namespace LauncherLess.Desktop;

public sealed partial class ControllerWindow
{
    private async Task OpenConsoleYouTubeTrailerAsync(Models.Game game)
    {
        try { await _vm.YouTubeTrailers.OpenForGameAsync(game.Id); }
        catch (Services.Media.MediaPolicyDeniedException)
        {
            if (DialogService.Show(this, LocalizationService.TranslateKey("MediaTrailerPolicyPrompt"),
                    LocalizationService.TranslateKey("YouTubeTrailerTitle"), AppDialogButtons.YesNo, AppDialogKind.Question) == AppDialogResult.Yes)
                Go("Ajustes");
        }
    }

    private async Task SetConsoleYouTubeTrailerAsync(Models.Game game)
    {
        var current = await _vm.YouTubeTrailers.GetVideoIdAsync(game.Id);
        if (_closed || (_detail is not null && _detail.Id != game.Id)) return;
        var initial = current is null ? "https://youtu.be/" : Services.Media.YouTubeTrailerService.CreateWatchUri(current).AbsoluteUri;
        void Prompt(string value, bool invalid = false)
        {
            if (_closed) return;
            Keyboard(LocalizationService.TranslateKey(invalid ? "YouTubeTrailerInvalidUrl" : "YouTubeTrailerDialogTitle"),
                value, input =>
                {
                    if (!Services.Media.YouTubeTrailerService.TryNormalizeVideoId(input, out _))
                    {
                        Prompt(input, true);
                        return;
                    }
                    _ = Safe(async () =>
                    {
                        await _vm.YouTubeTrailers.SaveForGameAsync(game.Id, input);
                        if (!_closed && _detail?.Id == game.Id) Render();
                    });
                }, "abcdefghijklmnopqrstuvwxyz:/?&=._-%");
        }
        Prompt(initial);
    }

    private async Task ClearConsoleYouTubeTrailerAsync(Models.Game game)
    {
        await _vm.YouTubeTrailers.ClearForGameAsync(game.Id);
        if (!_closed && _detail?.Id == game.Id) Render();
    }
}

using LauncherLess.Desktop.Services;

namespace LauncherLess.Desktop;

public sealed partial class ControllerWindow
{
    private async Task SearchConsoleYouTubeTrailerAsync(Models.Game game)
    {
        _vm.YouTubeTrailers.SelectGame(game.Id);
        var selectionVersion = _vm.YouTubeTrailers.SelectionVersion;
        var keys = new Services.Media.YouTubeApiKeyStore(Path.GetDirectoryName(Path.GetFullPath(_store.DatabasePath))!);
        var key = await keys.GetAsync();
        if (_closed || (_detail?.Id ?? _focusedGame) != game.Id || !_vm.YouTubeTrailers.IsCurrentSelection(game.Id, selectionVersion)) return;
        if (key is null)
        {
            var missing = new System.Windows.Controls.StackPanel();
            missing.Children.Add(Text("YouTubeKeyMissingConsole", 22));
            ShowModal(missing);
            return;
        }
        IReadOnlyList<Services.Media.YouTubeTrailerCandidate> candidates;
        try { candidates = await new Services.Media.YouTubeTrailerSearch(_store, _vm.MediaPolicy).SearchAsync(game.Title, key); }
        catch (Services.Media.YouTubeConsentRequiredException)
        {
            if (_closed || !_vm.YouTubeTrailers.IsCurrentSelection(game.Id, selectionVersion)) return;
            var consent = new System.Windows.Controls.StackPanel();
            consent.Children.Add(Text("YouTubeConsentConsole", 22));
            ShowModal(consent);
            return;
        }
        catch (Services.Media.MediaPolicyDeniedException)
        {
            if (_closed || !_vm.YouTubeTrailers.IsCurrentSelection(game.Id, selectionVersion)) return;
            var denied = new System.Windows.Controls.StackPanel();
            denied.Children.Add(Text("MediaTrailerPolicyPrompt", 22));
            denied.Children.Add(Button("Ajustes", () => { Dismiss(); Go("Ajustes"); }));
            ShowModal(denied);
            return;
        }
        if (_closed || (_detail?.Id ?? _focusedGame) != game.Id || !_vm.YouTubeTrailers.IsCurrentSelection(game.Id, selectionVersion)) return;
        var panel = new System.Windows.Controls.StackPanel();
        panel.Children.Add(Presentation.YouTubeBranding.CreateLogoButton());
        panel.Children.Add(Text("YouTubeSearchReview", 22));
        if (candidates.Count == 0) panel.Children.Add(Text("YouTubeSearchEmpty", 20));
        foreach (var candidate in candidates)
        {
            panel.Children.Add(RawAsyncButton(candidate.Title + " · " + candidate.Channel, async () =>
            {
                if (_closed || (_detail?.Id ?? _focusedGame) != game.Id || !_vm.YouTubeTrailers.IsCurrentSelection(game.Id, selectionVersion)) { Dismiss(); return; }
                Dismiss();
                try { await _vm.YouTubeTrailers.OpenSearchCandidateAsync(game.Id, selectionVersion, candidate.VideoId); }
                catch (Services.Media.MediaPolicyDeniedException)
                {
                    var denied = new System.Windows.Controls.StackPanel();
                    denied.Children.Add(Text("MediaTrailerPolicyPrompt", 22));
                    denied.Children.Add(Button("Ajustes", () => { Dismiss(); Go("Ajustes"); }));
                    ShowModal(denied);
                }
                catch (Services.Media.YouTubeConsentRequiredException)
                {
                    var consent = new System.Windows.Controls.StackPanel();
                    consent.Children.Add(Text("YouTubeConsentConsole", 22));
                    ShowModal(consent);
                }
            }));
        }
        ShowModal(panel);
        var searchModal = _modal;
        var expiry = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMinutes(30) };
        expiry.Tick += (_, _) => { expiry.Stop(); if (ReferenceEquals(_modal, searchModal)) Dismiss(); };
        panel.Unloaded += (_, _) => expiry.Stop();
        expiry.Start();
    }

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

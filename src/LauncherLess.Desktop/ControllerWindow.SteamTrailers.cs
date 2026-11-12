using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Services.Media;
using System.Windows.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace LauncherLess.Desktop;

public sealed partial class ControllerWindow
{
    private readonly DispatcherTimer _steamTrailerPreviewTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    private CancellationTokenSource? _steamTrailerPreviewCancellation;
    private Game? _steamTrailerPreviewGame;
    private GameCopy? _steamTrailerPreviewCopy;
    private long? _steamTrailerPreviewSelectionCopyId;
    private Border? _detailTrailerHost;
    private int _steamTrailerPreviewGeneration;

    internal void AttachTrailerBackground(UIElement surface)
    {
        if (_detail is not null && _detailTrailerHost is not null)
            _detailTrailerHost.Child = surface;
        else
            _root.Children.Insert(_root.Children.IndexOf(_scrim), surface);
    }

    internal void DetachTrailerBackground(UIElement surface)
    {
        if (surface is FrameworkElement { Parent: Border host } && ReferenceEquals(host.Child, surface)) host.Child = null;
        else _root.Children.Remove(surface);
    }

    private void InitializeSteamTrailerPreview() => _steamTrailerPreviewTimer.Tick += SteamTrailerPreviewTimer_Tick;

    private void DisposeSteamTrailerPreview()
    {
        _steamTrailerPreviewTimer.Stop();
        _steamTrailerPreviewTimer.Tick -= SteamTrailerPreviewTimer_Tick;
        CancelSteamTrailerPreview();
    }

    private void ScheduleSteamTrailerPreview(Game game, GameCopy? copy)
    {
        var selectionCopyId = copy?.Id;
        var sameSelection = _steamTrailerPreviewGame?.Id == game.Id
            && _steamTrailerPreviewSelectionCopyId == selectionCopyId;
        CancelSteamTrailerPreview(stopAnyTrailer: !sameSelection);
        if (_closed) return;

        var steamCopy = game.SourceCopies.FirstOrDefault(item => !item.IsRetired
            && string.Equals(item.Store, "Steam", StringComparison.Ordinal));
        if (_detail is not null && steamCopy is null)
        {
            if (_mediaGalleryService is null || _youtubeTrailerEmbed is null) return;
            _steamTrailerPreviewGame = game;
            _steamTrailerPreviewCopy = copy;
            _steamTrailerPreviewSelectionCopyId = selectionCopyId;
            var generation = _steamTrailerPreviewGeneration;
            var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_discoveryCancellation.Token);
            _steamTrailerPreviewCancellation = cancellation;
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
                _ = PlayIgdbTrailerPreviewAsync(game, copy, generation, cancellation.Token)));
            return;
        }

        var trailerCopy = steamCopy ?? (copy?.Store == "Steam" ? copy : null);
        if (_steamTrailerPlayback is null || trailerCopy is null || _detail is null && _screen != "Inicio") return;
        _steamTrailerPreviewGame = game;
        _steamTrailerPreviewCopy = trailerCopy;
        _steamTrailerPreviewSelectionCopyId = selectionCopyId;
        _steamTrailerPreviewTimer.Stop();
        if (_detail is not null)
        {
            var generation = _steamTrailerPreviewGeneration;
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                if (generation == _steamTrailerPreviewGeneration)
                    SteamTrailerPreviewTimer_Tick(null, EventArgs.Empty);
            }));
        }
        else _steamTrailerPreviewTimer.Start();
    }

    private void CancelSteamTrailerPreview(bool stopAnyTrailer = false)
    {
        _steamTrailerPreviewTimer.Stop();
        ++_steamTrailerPreviewGeneration;
        var cancellation = _steamTrailerPreviewCancellation;
        _steamTrailerPreviewCancellation = null;
        _steamTrailerPreviewGame = null;
        _steamTrailerPreviewCopy = null;
        _steamTrailerPreviewSelectionCopyId = null;
        try { cancellation?.Cancel(); } catch (ObjectDisposedException) { }
        _steamTrailerPlayback?.StopTrailerStream(previewOnly: !stopAnyTrailer);
        _youtubeTrailerEmbed?.Stop();
    }

    private async Task PlayIgdbTrailerPreviewAsync(Game game, GameCopy? copy, int generation,
        CancellationToken cancellationToken)
    {
        bool IsStillSelected() => generation == _steamTrailerPreviewGeneration && _detail?.Id == game.Id
            && _detailPlayCopyId == _steamTrailerPreviewSelectionCopyId && _screen is "Inicio" or "Biblioteca";
        try
        {
            var embed = _youtubeTrailerEmbed;
            var gallery = _mediaGalleryService;
            if (embed is null || gallery is null || !IsStillSelected()) return;
            if (!await embed.HasConsentAsync(cancellationToken))
            {
                if (IsStillSelected()) _notice.Text = LocalizationService.TranslateKey("YouTubeConsentConsole");
                return;
            }
            if (!embed.HasApiKey)
            {
                if (IsStillSelected()) _notice.Text = LocalizationService.TranslateKey("YouTubeKeyMissingConsole");
                return;
            }

            var candidates = await gallery.GetIgdbTrailerCandidatesAsync(game.Id, copy?.Id,
                MediaRequestTrigger.Selection, cancellationToken);
            if (!IsStillSelected() || candidates.Count == 0) return;
            var selected = await embed.FindEmbeddableCandidateAsync(candidates, cancellationToken);
            if (!IsStillSelected() || selected is null || _detailTrailerHost is not { } host) return;
            await embed.PlayAsync(selected, host, IsTrailerHostMostlyVisible(), cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (MediaPolicyDeniedException) { }
        catch (YouTubeConsentRequiredException)
        {
            if (IsStillSelected()) _notice.Text = LocalizationService.TranslateKey("YouTubeConsentConsole");
        }
        catch (YouTubeApiKeyRequiredException)
        {
            if (IsStillSelected()) _notice.Text = LocalizationService.TranslateKey("YouTubeKeyMissingConsole");
        }
        catch (InvalidOperationException) when (IsStillSelected()) { }
        catch (Exception)
        {
            if (IsStillSelected()) _notice.Text = LocalizationService.TranslateKey("YouTubeTrailerEmbedFailed");
        }
    }

    private bool IsTrailerHostMostlyVisible()
    {
        if (_detailTrailerHost is not { IsVisible: true } host || host.ActualWidth < 200 || host.ActualHeight < 200)
            return false;
        var viewport = Descendants(_bodyScroll).OfType<ScrollContentPresenter>().FirstOrDefault(item => item.IsVisible);
        if (viewport is null || viewport.ActualWidth <= 0 || viewport.ActualHeight <= 0) return false;
        try
        {
            var bounds = host.TransformToAncestor(viewport).TransformBounds(new Rect(new Point(), host.RenderSize));
            var visible = Rect.Intersect(bounds, new Rect(0, 0, viewport.ActualWidth, viewport.ActualHeight));
            return !visible.IsEmpty && visible.Width * visible.Height > bounds.Width * bounds.Height * .5;
        }
        catch (InvalidOperationException) { return false; }
    }

    private async void SteamTrailerPreviewTimer_Tick(object? sender, EventArgs e)
    {
        _steamTrailerPreviewTimer.Stop();
        if (_closed || _steamTrailerPlayback is null || _modal is not null
            || _steamTrailerPreviewGame is not { } game || _steamTrailerPreviewCopy is not { } copy) return;
        var generation = _steamTrailerPreviewGeneration;
        bool IsStillSelected() => generation == _steamTrailerPreviewGeneration && (_detail is not null
            ? _detail.Id == game.Id && _detailPlayCopyId == _steamTrailerPreviewSelectionCopyId
            : _screen == "Inicio" && _focusedGame == game.Id);
        try
        {
            var settings = await _vm.MediaPolicy.LoadAsync(_discoveryCancellation.Token);
            if (!IsStillSelected()) return;
            var canStream = settings.Trailers.NetworkMode == MediaNetworkMode.OnSelection && settings.Trailers.AllowStreaming;
            if (!canStream && !await _steamTrailerPlayback.HasCachedTrailerAsync(game.Id, copy.ExternalId, _discoveryCancellation.Token)) return;
            if (!IsStillSelected()) return;
        }
        catch (OperationCanceledException) when (_discoveryCancellation.IsCancellationRequested) { return; }
        catch { return; }

        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_discoveryCancellation.Token);
        _steamTrailerPreviewCancellation = cancellation;
        try
        {
            if (!IsStillSelected()) return;
            await _steamTrailerPlayback.PlayAsync(game, copy, this, MediaRequestTrigger.Selection,
                preview: true, cancellation.Token);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (MediaPolicyDeniedException) { }
        catch (Exception)
        {
            // A missing or unavailable trailer must leave the selected game details usable.
        }
        finally
        {
            if (ReferenceEquals(_steamTrailerPreviewCancellation, cancellation))
                _steamTrailerPreviewCancellation = null;
            cancellation.Dispose();
        }
    }
}

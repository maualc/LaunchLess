using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services.Media;
using System.Windows.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace LaunchLess.Desktop;

public sealed partial class ControllerWindow : ITrailerPreviewHost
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
        else if (OfferDetailActive)
            AttachStoreTrailerSurface(surface);
        else
            _root.Children.Insert(_root.Children.IndexOf(_scrim), surface);
    }

    void ITrailerPreviewHost.AttachTrailerBackground(UIElement surface) => AttachTrailerBackground(surface);
    void ITrailerPreviewHost.DetachTrailerBackground(UIElement surface) => DetachTrailerBackground(surface);

    internal void DetachTrailerBackground(UIElement surface)
    {
        if (surface is FrameworkElement { Parent: Border host } && ReferenceEquals(host.Child, surface)) host.Child = null;
        else if (surface is FrameworkElement { Parent: Panel panel }) panel.Children.Remove(surface);
        else _root.Children.Remove(surface);
        if (ReferenceEquals(_storeTrailerSurface, surface)) _storeTrailerSurface = null;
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
        if (_loadingScreen is not null || _entryOverlay is not null) return;
        var selectionCopyId = copy?.Id;
        var sameSelection = _steamTrailerPreviewGame?.Id == game.Id
            && _steamTrailerPreviewSelectionCopyId == selectionCopyId;
        CancelSteamTrailerPreview(stopAnyTrailer: !sameSelection);
        if (_closed) return;

        var steamCopy = game.SourceCopies.FirstOrDefault(item => !item.IsRetired
            && string.Equals(item.Store, "Steam", StringComparison.Ordinal));
        var trailerCopy = copy is { IsRetired: false, Store: "Xbox" } ? copy
            : steamCopy ?? (copy is { IsRetired: false } ? copy : game.SourceCopies.FirstOrDefault(item => !item.IsRetired));
        if (_steamTrailerPlayback is null || _detail is null && _screen != "Inicio") return;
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

    private async Task PlayYouTubeTrailerPreviewAsync(Game game, GameCopy? copy, int generation,
        CancellationToken cancellationToken)
    {
        bool IsStillSelected() => generation == _steamTrailerPreviewGeneration && (_detail is not null
            ? _detail.Id == game.Id && _detailPlayCopyId == _steamTrailerPreviewSelectionCopyId
            : _screen == "Inicio" && _focusedGame == game.Id);
        try
        {
            if (!IsStillSelected()) return;
            if (_steamTrailerPlayback is { } playback
                && await playback.PlayYouTubePreviewAsync(game, this, cancellationToken)) return;

            var embed = _youtubeTrailerEmbed;
            var gallery = _mediaGalleryService;
            if (embed is null || gallery is null || _detail is null || !IsStillSelected()) return;
            if (!await embed.HasConsentAsync(cancellationToken) || !embed.HasApiKey) return;

            var candidates = await gallery.GetIgdbTrailerCandidatesAsync(game.Id, copy?.Id,
                MediaRequestTrigger.Selection, cancellationToken);
            if (!IsStillSelected() || candidates.Count == 0) return;
            var selected = await embed.FindEmbeddableCandidateAsync(candidates, cancellationToken);
            if (!IsStillSelected() || selected is null || _detailTrailerHost is not { } host) return;
            if (await embed.PlayAsync(selected, host, IsTrailerHostMostlyVisible(), cancellationToken)) NoteGameTrailerReady(true);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (MediaPolicyDeniedException) { }
        catch (InvalidOperationException) when (IsStillSelected()) { }
        catch (Exception diagnosticError) { LaunchLess.Desktop.Services.AppDiagnosticsLog.Warning("ControllerWindow.SteamTrailers", "ControllerWindow.SteamTrailers suppressed exception", diagnosticError); }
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
            || _steamTrailerPreviewGame is not { } game) return;
        var copy = _steamTrailerPreviewCopy;
        var generation = _steamTrailerPreviewGeneration;
        bool IsStillSelected() => generation == _steamTrailerPreviewGeneration && (_detail is not null
            ? _detail.Id == game.Id && _detailPlayCopyId == _steamTrailerPreviewSelectionCopyId
            : _screen == "Inicio" && _focusedGame == game.Id);
        bool canPlaySteam;
        try
        {
            var settings = await _vm.MediaPolicy.LoadAsync(_discoveryCancellation.Token);
            if (!IsStillSelected()) return;
            var canStream = settings.Trailers.NetworkMode == MediaNetworkMode.OnSelection && settings.Trailers.AllowStreaming;
            canPlaySteam = canStream || (copy?.Store == "Steam" && uint.TryParse(copy.ExternalId, out var steamAppId)
                && await _steamTrailerPlayback.HasCachedTrailerAsync(game.Id, steamAppId.ToString(), _discoveryCancellation.Token));
            if (!IsStillSelected()) return;
        }
        catch (OperationCanceledException) when (_discoveryCancellation.IsCancellationRequested) { return; }
        catch { return; }

        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_discoveryCancellation.Token);
        _steamTrailerPreviewCancellation = cancellation;
        try
        {
            if (!IsStillSelected()) return;
            var played = canPlaySteam && await _steamTrailerPlayback.PlayAsync(game, copy, this, MediaRequestTrigger.Selection,
                preview: true, cancellation.Token);
            if (!played)
                await PlayYouTubeTrailerPreviewAsync(game, copy, generation, cancellation.Token);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (MediaPolicyDeniedException) { }
        catch (Exception)
        {
            await PlayYouTubeTrailerPreviewAsync(game, copy, generation, cancellation.Token);
        }
        finally
        {
            if (ReferenceEquals(_steamTrailerPreviewCancellation, cancellation))
                _steamTrailerPreviewCancellation = null;
            cancellation.Dispose();
        }
    }
}

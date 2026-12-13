using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using LaunchLess.Desktop.Models;

namespace LaunchLess.App.Avalonia.ConsoleMode;

/// <summary>
/// Viewport-aware lazy artwork loader for Linux Console Mode.
/// Only decodes/downloads images when their host control enters (or approaches within overscan of)
/// the active viewport, cancels pending loads if scrolled away, and optionally releases distant offscreen
/// Image.Source references so Skia GPU textures stay bounded on long lists and multi-shelf views.
/// </summary>
internal static class ConsoleViewportMediaLoader
{
    public const double DefaultOverscanPx = 360;

    /// <summary>
    /// Binds <paramref name="target"/> to load lazily from <paramref name="getCandidates"/> only when
    /// <paramref name="viewportAnchor"/> intersects the effective viewport (expanded by <paramref name="overscanPx"/>).
    /// Performs an instant zero-I/O memory cache check first so warm bitmaps bind synchronously with zero flicker.
    /// </summary>
    public static void AttachLazyImage(
        Image target,
        Control viewportAnchor,
        Func<IReadOnlyList<string>> getCandidates,
        int decodeWidth,
        Action<bool>? onLoaded = null,
        CancellationToken lifetimeToken = default,
        double overscanPx = DefaultOverscanPx,
        bool releaseWhenFarOffscreen = true,
        bool isLogo = false,
        float blurSigma = 0f)
    {
        IReadOnlyList<string>? cachedCandidates = null;
        IReadOnlyList<string> ResolveCandidates() => cachedCandidates ??= getCandidates();

        // Zero-I/O RAM hit: bind immediately without waiting for viewport layout.
        var initialCandidates = ResolveCandidates();
        if (initialCandidates.Count == 0)
        {
            onLoaded?.Invoke(false);
            return;
        }

        if (blurSigma <= 0f)
        {
            var hit = isLogo
                ? AvaloniaArtworkCache.TryGetCachedLogoBitmap(initialCandidates, decodeWidth, out var warmLogo)
                : AvaloniaArtworkCache.TryGetCachedBitmap(initialCandidates, decodeWidth, out warmLogo);
            if (hit && warmLogo is not null)
            {
                target.Source = warmLogo;
                onLoaded?.Invoke(true);
                if (!releaseWhenFarOffscreen)
                    return;
            }
        }

        var loadQueued = target.Source is not null;
        var permanentlyFailed = false;

        void TriggerLoad()
        {
            if (loadQueued || permanentlyFailed || lifetimeToken.IsCancellationRequested)
                return;
            var candidates = ResolveCandidates();
            if (candidates.Count == 0)
            {
                permanentlyFailed = true;
                onLoaded?.Invoke(false);
                return;
            }

            loadQueued = true;
            Action<bool> callback = ok =>
            {
                if (!ok)
                {
                    loadQueued = false;
                    permanentlyFailed = true;
                }
                onLoaded?.Invoke(ok);
            };

            if (isLogo)
                AvaloniaArtworkCache.LoadLogoIntoImage(target, candidates, decodeWidth, callback, lifetimeToken, ArtworkLoadPriority.High);
            else if (blurSigma > 0f)
                AvaloniaArtworkCache.LoadBlurredIntoImage(target, candidates, decodeWidth, blurSigma, callback, lifetimeToken, ArtworkLoadPriority.Normal);
            else
                AvaloniaArtworkCache.LoadIntoImage(target, candidates, decodeWidth, callback, lifetimeToken, ArtworkLoadPriority.High);
        }

        void ReleaseIfNeeded()
        {
            if (!loadQueued && target.Source is null)
                return;
            AvaloniaArtworkCache.CancelImageLoad(target);
            loadQueued = false;
            if (releaseWhenFarOffscreen && target.Source is not null)
            {
                target.Source = null;
                onLoaded?.Invoke(false);
            }
        }

        viewportAnchor.EffectiveViewportChanged += (_, e) =>
        {
            if (lifetimeToken.IsCancellationRequested)
                return;
            if (IsWithinViewport(viewportAnchor, e.EffectiveViewport, overscanPx, out var farOffscreen))
            {
                TriggerLoad();
            }
            else if (farOffscreen)
            {
                ReleaseIfNeeded();
            }
            else if (target.Source is null && loadQueued)
            {
                // Still loading while scrolled outside the near overscan window: cancel in-flight decode/download.
                AvaloniaArtworkCache.CancelImageLoad(target);
                loadQueued = false;
            }
        };

        viewportAnchor.AttachedToVisualTree += (_, _) =>
        {
            if (lifetimeToken.IsCancellationRequested)
                return;
            // If there is no enclosing ScrollViewer (e.g. direct panel or headless snapshot), load right away.
            if (!HasAncestorScrollViewer(viewportAnchor))
                TriggerLoad();
        };

        viewportAnchor.DetachedFromVisualTree += (_, _) =>
        {
            if (target.Source is null)
                loadQueued = false;
            AvaloniaArtworkCache.CancelImageLoad(target);
        };
    }

    /// <summary>Convenience overload when candidates are already materialized.</summary>
    public static void AttachLazyImage(
        Image target,
        Control viewportAnchor,
        IReadOnlyList<string> candidates,
        int decodeWidth,
        Action<bool>? onLoaded = null,
        CancellationToken lifetimeToken = default,
        double overscanPx = DefaultOverscanPx,
        bool releaseWhenFarOffscreen = true,
        bool isLogo = false,
        float blurSigma = 0f) =>
        AttachLazyImage(
            target,
            viewportAnchor,
            () => candidates,
            decodeWidth,
            onLoaded,
            lifetimeToken,
            overscanPx,
            releaseWhenFarOffscreen,
            isLogo,
            blurSigma);

    internal static bool IsWithinViewport(Control anchor, Rect effectiveViewport, double overscanPx, out bool isFarOffscreen)
    {
        isFarOffscreen = false;
        if (effectiveViewport.Width <= 0 || effectiveViewport.Height <= 0)
            return false;
        if (double.IsInfinity(effectiveViewport.Width) || double.IsInfinity(effectiveViewport.Height))
            return true;

        var bounds = anchor.Bounds;
        var w = bounds.Width > 0 ? bounds.Width : (anchor.Width > 0 ? anchor.Width : 160);
        var h = bounds.Height > 0 ? bounds.Height : (anchor.Height > 0 ? anchor.Height : 160);
        var localRect = new Rect(0, 0, w, h);
        var nearViewport = effectiveViewport.Inflate(overscanPx);
        if (nearViewport.Intersects(localRect))
            return true;

        var keepMargin = Math.Max(overscanPx * 3.0, Math.Max(effectiveViewport.Width, effectiveViewport.Height) * 1.5);
        var keepViewport = effectiveViewport.Inflate(keepMargin);
        isFarOffscreen = !keepViewport.Intersects(localRect);
        return false;
    }

    private static bool HasAncestorScrollViewer(Visual visual)
    {
        foreach (var ancestor in visual.GetVisualAncestors())
        {
            if (ancestor is ScrollViewer)
                return true;
        }
        return false;
    }
}

/// <summary>
/// Debounced, cancellable low-priority background prefetcher for upcoming Console artwork
/// (e.g. next/previous Library pages and directional lookahead along the Home rail).
/// Automatically cancels stale batches whenever the user navigates so animations keep full priority.
/// </summary>
internal sealed class ConsoleBackgroundPrefetcher : IDisposable
{
    private readonly object _gate = new();
    private CancellationTokenSource? _activeCts;
    private bool _disposed;

    public void ScheduleCovers(
        IEnumerable<Game> games,
        int decodeWidth = AvaloniaArtworkCache.ConsoleCoverDecodeWidth,
        bool allowNetwork = true,
        int delayMs = 180)
    {
        var items = new List<(IReadOnlyList<string> Candidates, int DecodeWidth, bool IsLogo)>();
        foreach (var game in games)
        {
            var candidates = AvaloniaArtworkCache.GetCoverCandidates(game);
            if (candidates.Count > 0)
                items.Add((candidates, decodeWidth, false));
        }
        ScheduleItems(items, allowNetwork, delayMs);
    }

    public void ScheduleItems(
        IReadOnlyList<(IReadOnlyList<string> Candidates, int DecodeWidth, bool IsLogo)> items,
        bool allowNetwork = true,
        int delayMs = 180)
    {
        CancellationToken token;
        lock (_gate)
        {
            if (_disposed) return;
            CancelLocked();
            if (items.Count == 0) return;
            _activeCts = new CancellationTokenSource();
            token = _activeCts.Token;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                if (delayMs > 0)
                    await Task.Delay(delayMs, token).ConfigureAwait(false);
                if (token.IsCancellationRequested) return;
                await AvaloniaArtworkCache.PreloadBatchAsync(
                    items,
                    allowNetwork: allowNetwork && !AvaloniaArtworkCache.LocalOnly,
                    ct: token,
                    priority: ArtworkLoadPriority.Low).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }, token);
    }

    public void Cancel()
    {
        lock (_gate) CancelLocked();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            CancelLocked();
        }
    }

    private void CancelLocked()
    {
        if (_activeCts is null) return;
        try { _activeCts.Cancel(); } catch { }
        try { _activeCts.Dispose(); } catch { }
        _activeCts = null;
    }
}

using System.Windows;
using LauncherLess.Desktop.Services;

namespace LauncherLess.Desktop.Services.Media;

public sealed class VideoPlaybackService : IDisposable
{
    private VideoPlayerWindow? _window;
    private bool _disposed;

    public VideoPlayerWindow? ActiveWindow => _window;
    public bool IsWindowActive => _window is { IsVisible: true, IsActive: true };

    public async Task PlayAsync(MediaAsset selected, IReadOnlyList<MediaAsset> collection, Window owner)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(selected);
        ArgumentNullException.ThrowIfNull(collection);
        ArgumentNullException.ThrowIfNull(owner);

        var playlist = VideoPlaybackMediaResolver.CreatePlaylist(selected, collection, out var selectedIndex, out var error);
        if (playlist.Count == 0)
            throw new InvalidOperationException(LocalizationService.Translate(string.IsNullOrWhiteSpace(error)
                ? "No playable video clips are available." : error));

        _window?.Close();
        var window = new VideoPlayerWindow(owner is ControllerWindow);
        if (owner is ControllerWindow consoleOwner) consoleOwner.ApplyPopupAppearance(window);
        _window = window;
        window.Owner = owner;
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_window, window)) _window = null;
        };
        window.Show();
        await window.OpenAsync(playlist, selectedIndex);
    }

    public bool HandleControllerAction(ControllerAction action)
    {
        if (!IsWindowActive || _window is null) return false;
        _window.HandleControllerAction(action);
        return true;
    }

    public void Close()
    {
        var window = _window;
        _window = null;
        if (window is { IsVisible: true }) window.Close();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Close();
    }
}

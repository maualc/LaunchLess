using System.Windows;

namespace LauncherLess.Desktop.Services.Media;

/// <summary>
/// A window that shows a muted trailer preview inside itself (Console's background, the desktop's hover preview of a game)
/// instead of in a player window of its own.
/// </summary>
internal interface ITrailerPreviewHost
{
    void AttachTrailerBackground(UIElement surface);
    void DetachTrailerBackground(UIElement surface);
}

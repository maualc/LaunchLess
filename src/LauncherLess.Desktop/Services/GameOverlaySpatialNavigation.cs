using System.Windows;

namespace LauncherLess.Desktop.Services;

internal readonly record struct OverlaySpatialNode(string Id, Rect Bounds);

internal static class GameOverlaySpatialNavigation
{
    public static string? FindNext(Rect current, IReadOnlyList<OverlaySpatialNode> candidates, ControllerAction direction)
    {
        var currentCenterX = current.Left + current.Width / 2;
        var currentCenterY = current.Top + current.Height / 2;
        string? bestId = null;
        var bestScore = double.MaxValue;

        foreach (var candidate in candidates)
        {
            var target = candidate.Bounds;
            if (target.Width <= 0 || target.Height <= 0) continue;
            var targetCenterX = target.Left + target.Width / 2;
            var targetCenterY = target.Top + target.Height / 2;

            double primaryGap;
            double perpendicularOverlap;
            double perpendicularGap;
            double centerOffset;

            switch (direction)
            {
                case ControllerAction.Right:
                    if (targetCenterX <= currentCenterX + 4 || target.Left < current.Left + 8) continue;
                    primaryGap = Math.Max(0, target.Left - current.Right);
                    perpendicularOverlap = Math.Max(0, Math.Min(current.Bottom, target.Bottom) - Math.Max(current.Top, target.Top));
                    perpendicularGap = perpendicularOverlap > 0 ? 0 : (target.Top >= current.Bottom ? target.Top - current.Bottom : current.Top - target.Bottom);
                    centerOffset = Math.Abs(targetCenterY - currentCenterY);
                    break;
                case ControllerAction.Left:
                    if (targetCenterX >= currentCenterX - 4 || target.Right > current.Right - 8) continue;
                    primaryGap = Math.Max(0, current.Left - target.Right);
                    perpendicularOverlap = Math.Max(0, Math.Min(current.Bottom, target.Bottom) - Math.Max(current.Top, target.Top));
                    perpendicularGap = perpendicularOverlap > 0 ? 0 : (target.Top >= current.Bottom ? target.Top - current.Bottom : current.Top - target.Bottom);
                    centerOffset = Math.Abs(targetCenterY - currentCenterY);
                    break;
                case ControllerAction.Down:
                    if (targetCenterY <= currentCenterY + 4 || target.Top < current.Top + 8) continue;
                    primaryGap = Math.Max(0, target.Top - current.Bottom);
                    perpendicularOverlap = Math.Max(0, Math.Min(current.Right, target.Right) - Math.Max(current.Left, target.Left));
                    perpendicularGap = perpendicularOverlap > 0 ? 0 : (target.Left >= current.Right ? target.Left - current.Right : current.Left - target.Right);
                    centerOffset = Math.Abs(targetCenterX - currentCenterX);
                    break;
                case ControllerAction.Up:
                    if (targetCenterY >= currentCenterY - 4 || target.Bottom > current.Bottom - 8) continue;
                    primaryGap = Math.Max(0, current.Top - target.Bottom);
                    perpendicularOverlap = Math.Max(0, Math.Min(current.Right, target.Right) - Math.Max(current.Left, target.Left));
                    perpendicularGap = perpendicularOverlap > 0 ? 0 : (target.Left >= current.Right ? target.Left - current.Right : current.Left - target.Right);
                    centerOffset = Math.Abs(targetCenterX - currentCenterX);
                    break;
                default:
                    continue;
            }

            // Directly contiguous panels (sharing perpendicular projection) always beat diagonal ones.
            var score = perpendicularOverlap > 0
                ? primaryGap * 2.0 + centerOffset * 0.35
                : 10_000.0 + primaryGap * 2.0 + perpendicularGap * 3.0 + centerOffset * 0.2;

            if (score < bestScore)
            {
                bestScore = score;
                bestId = candidate.Id;
            }
        }

        return bestId;
    }

    public static string? FindFromRail(double railItemCenterY, IReadOnlyList<OverlaySpatialNode> panels)
    {
        if (panels.Count == 0) return null;
        string? bestId = null;
        var bestScore = double.MaxValue;
        foreach (var panel in panels)
        {
            var bounds = panel.Bounds;
            if (bounds.Width <= 0 || bounds.Height <= 0) continue;
            var centerY = bounds.Top + bounds.Height / 2;
            var verticalGap = railItemCenterY >= bounds.Top && railItemCenterY <= bounds.Bottom
                ? 0
                : Math.Min(Math.Abs(railItemCenterY - bounds.Top), Math.Abs(railItemCenterY - bounds.Bottom));
            var score = bounds.Left * 2.5 + verticalGap * 1.5 + Math.Abs(centerY - railItemCenterY) * 0.25;
            if (score < bestScore)
            {
                bestScore = score;
                bestId = panel.Id;
            }
        }
        return bestId;
    }
}

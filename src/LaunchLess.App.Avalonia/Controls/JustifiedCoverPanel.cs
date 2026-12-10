using Avalonia;
using Avalonia.Controls;

namespace LaunchLess.App.Avalonia.Controls;

/// <summary>
/// Row-justified cover art panel matching LaunchLess's Desktop Library grid layout.
/// </summary>
public sealed class JustifiedCoverPanel : Panel
{
    public static readonly StyledProperty<double> TargetRowHeightProperty =
        AvaloniaProperty.Register<JustifiedCoverPanel, double>(nameof(TargetRowHeight), 220d);

    public static readonly StyledProperty<double> ItemSpacingProperty =
        AvaloniaProperty.Register<JustifiedCoverPanel, double>(nameof(ItemSpacing), 14d);

    public static readonly StyledProperty<double> ItemWidthProperty =
        AvaloniaProperty.Register<JustifiedCoverPanel, double>(nameof(ItemWidth), 156d);

    public double TargetRowHeight
    {
        get => GetValue(TargetRowHeightProperty);
        set => SetValue(TargetRowHeightProperty, value);
    }

    public double ItemSpacing
    {
        get => GetValue(ItemSpacingProperty);
        set => SetValue(ItemSpacingProperty, value);
    }

    public double ItemWidth
    {
        get => GetValue(ItemWidthProperty);
        set => SetValue(ItemWidthProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = double.IsInfinity(availableSize.Width) || availableSize.Width <= 0 ? 800d : availableSize.Width;
        var spacing = Math.Max(0, ItemSpacing);
        var minCardWidth = Math.Max(110, ItemWidth);
        var columns = Math.Max(1, (int)Math.Floor((width + spacing) / (minCardWidth + spacing)));
        var cardWidth = Math.Max(minCardWidth, (width - spacing * (columns - 1)) / columns);
        var cardHeight = Math.Max(140, TargetRowHeight);
        var childConstraint = new Size(cardWidth, cardHeight);

        var visibleCount = 0;
        foreach (var child in Children)
        {
            if (!child.IsVisible) continue;
            child.Measure(childConstraint);
            visibleCount++;
        }

        if (visibleCount == 0) return new Size(width, 0);
        var rows = (int)Math.Ceiling((double)visibleCount / columns);
        var totalHeight = rows * cardHeight + Math.Max(0, rows - 1) * spacing;
        return new Size(width, totalHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var width = Math.Max(120, finalSize.Width);
        var spacing = Math.Max(0, ItemSpacing);
        var minCardWidth = Math.Max(110, ItemWidth);
        var columns = Math.Max(1, (int)Math.Floor((width + spacing) / (minCardWidth + spacing)));
        var cardWidth = Math.Max(minCardWidth, (width - spacing * (columns - 1)) / columns);
        var cardHeight = Math.Max(140, TargetRowHeight);

        var index = 0;
        foreach (var child in Children)
        {
            if (!child.IsVisible) continue;
            var col = index % columns;
            var row = index / columns;
            var x = col * (cardWidth + spacing);
            var y = row * (cardHeight + spacing);
            child.Arrange(new Rect(x, y, cardWidth, cardHeight));
            index++;
        }

        return finalSize;
    }
}

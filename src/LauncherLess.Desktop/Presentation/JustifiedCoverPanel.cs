using System.Windows;
using System.Windows.Controls;

namespace LauncherLess.Desktop.Presentation;

public sealed class JustifiedCoverPanel : Panel
{
    public static readonly DependencyProperty MinimumItemWidthProperty = DependencyProperty.Register(
        nameof(MinimumItemWidth), typeof(double), typeof(JustifiedCoverPanel),
        new FrameworkPropertyMetadata(190d, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsArrange),
        static value => value is double width && width > 0);

    public static readonly DependencyProperty ItemSpacingProperty = DependencyProperty.Register(
        nameof(ItemSpacing), typeof(double), typeof(JustifiedCoverPanel),
        new FrameworkPropertyMetadata(16d, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsArrange),
        static value => value is double spacing && spacing >= 0);

    public static readonly DependencyProperty RowSpacingProperty = DependencyProperty.Register(
        nameof(RowSpacing), typeof(double), typeof(JustifiedCoverPanel),
        new FrameworkPropertyMetadata(20d, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsArrange),
        static value => value is double spacing && spacing >= 0);

    public double MinimumItemWidth
    {
        get => (double)GetValue(MinimumItemWidthProperty);
        set => SetValue(MinimumItemWidthProperty, value);
    }

    public double ItemSpacing
    {
        get => (double)GetValue(ItemSpacingProperty);
        set => SetValue(ItemSpacingProperty, value);
    }

    public double RowSpacing
    {
        get => (double)GetValue(RowSpacingProperty);
        set => SetValue(RowSpacingProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (InternalChildren.Count == 0) return new Size(0, 0);

        var availableWidth = double.IsFinite(availableSize.Width)
            ? Math.Max(MinimumItemWidth, availableSize.Width)
            : InternalChildren.Count * MinimumItemWidth + (InternalChildren.Count - 1) * ItemSpacing;
        var maximumColumns = Math.Max(1, (int)Math.Floor((availableWidth + ItemSpacing) / (MinimumItemWidth + ItemSpacing)));
        var columns = Math.Min(maximumColumns, InternalChildren.Count);
        var itemWidth = columns < maximumColumns
            ? MinimumItemWidth
            : Math.Max(MinimumItemWidth, (availableWidth - (columns - 1) * ItemSpacing) / columns);

        var totalHeight = 0d;
        var rowHeight = 0d;
        for (var index = 0; index < InternalChildren.Count; index++)
        {
            var child = InternalChildren[index];
            child.Measure(new Size(itemWidth, double.PositiveInfinity));
            rowHeight = Math.Max(rowHeight, child.DesiredSize.Height);

            if ((index + 1) % columns != 0 && index != InternalChildren.Count - 1) continue;
            totalHeight += rowHeight;
            if (index != InternalChildren.Count - 1) totalHeight += RowSpacing;
            rowHeight = 0;
        }

        return new Size(availableWidth, totalHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (InternalChildren.Count == 0) return finalSize;

        var availableWidth = Math.Max(MinimumItemWidth, finalSize.Width);
        var maximumColumns = Math.Max(1, (int)Math.Floor((availableWidth + ItemSpacing) / (MinimumItemWidth + ItemSpacing)));
        var columns = Math.Min(maximumColumns, InternalChildren.Count);
        var itemWidth = columns < maximumColumns
            ? MinimumItemWidth
            : Math.Max(MinimumItemWidth, (availableWidth - (columns - 1) * ItemSpacing) / columns);

        var y = 0d;
        for (var first = 0; first < InternalChildren.Count; first += columns)
        {
            var count = Math.Min(columns, InternalChildren.Count - first);
            var rowHeight = 0d;
            for (var offset = 0; offset < count; offset++)
                rowHeight = Math.Max(rowHeight, InternalChildren[first + offset].DesiredSize.Height);

            for (var offset = 0; offset < count; offset++)
            {
                var x = offset * (itemWidth + ItemSpacing);
                InternalChildren[first + offset].Arrange(new Rect(x, y, itemWidth, rowHeight));
            }

            y += rowHeight + RowSpacing;
        }

        return finalSize;
    }
}

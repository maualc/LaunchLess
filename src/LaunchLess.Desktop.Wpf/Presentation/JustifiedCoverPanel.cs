using System.Windows;
using System.Windows.Controls;

namespace LaunchLess.Desktop.Presentation;

public sealed class JustifiedCoverPanel : Panel
{
    internal const double DefaultItemSpacing = 16d;

    public static readonly DependencyProperty MinimumItemWidthProperty = DependencyProperty.Register(
        nameof(MinimumItemWidth), typeof(double), typeof(JustifiedCoverPanel),
        new FrameworkPropertyMetadata(190d, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsArrange),
        static value => value is double width && width > 0);

    public static readonly DependencyProperty ItemSpacingProperty = DependencyProperty.Register(
        nameof(ItemSpacing), typeof(double), typeof(JustifiedCoverPanel),
        new FrameworkPropertyMetadata(DefaultItemSpacing, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsArrange),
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

    internal static int CalculateColumnCount(double width, double minimumItemWidth, double itemSpacing) =>
        Math.Max(1, (int)Math.Floor((width + itemSpacing) / (minimumItemWidth + itemSpacing)));

    private (int Columns, double ItemWidth) CalculateGrid(double width)
    {
        var columns = CalculateColumnCount(width, MinimumItemWidth, ItemSpacing);
        return (columns, (width - (columns - 1) * ItemSpacing) / columns);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (InternalChildren.Count == 0) return new Size(0, 0);

        var availableWidth = double.IsFinite(availableSize.Width)
            ? Math.Max(MinimumItemWidth, availableSize.Width)
            : InternalChildren.Count * MinimumItemWidth + (InternalChildren.Count - 1) * ItemSpacing;
        var (columns, itemWidth) = CalculateGrid(availableWidth);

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
        var (columns, itemWidth) = CalculateGrid(availableWidth);

        var y = 0d;
        for (var first = 0; first < InternalChildren.Count; first += columns)
        {
            var count = Math.Min(columns, InternalChildren.Count - first);
            var rowHeight = 0d;
            for (var offset = 0; offset < count; offset++)
                rowHeight = Math.Max(rowHeight, InternalChildren[first + offset].DesiredSize.Height);

            for (var offset = 0; offset < count; offset++)
                InternalChildren[first + offset].Arrange(new Rect(offset * (itemWidth + ItemSpacing), y, itemWidth, rowHeight));

            y += rowHeight + RowSpacing;
        }

        return finalSize;
    }
}

using System.Windows;
using System.Windows.Controls;

namespace LauncherLess.Desktop.Presentation;

public sealed class CenteredItemsPanel : Panel
{
    public static readonly DependencyProperty ColumnsProperty = DependencyProperty.Register(
        nameof(Columns), typeof(int), typeof(CenteredItemsPanel),
        new FrameworkPropertyMetadata(2, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsArrange),
        static value => value is int columns && columns > 0);

    public int Columns
    {
        get => (int)GetValue(ColumnsProperty);
        set => SetValue(ColumnsProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var columns = Math.Max(1, Columns);
        var maximumRowWidth = 0d;
        var totalHeight = 0d;
        var rowWidth = 0d;
        var rowHeight = 0d;
        var rowItems = 0;

        foreach (UIElement child in InternalChildren)
        {
            child.Measure(availableSize);
            rowWidth += child.DesiredSize.Width;
            rowHeight = Math.Max(rowHeight, child.DesiredSize.Height);

            if (++rowItems < columns) continue;
            maximumRowWidth = Math.Max(maximumRowWidth, rowWidth);
            totalHeight += rowHeight;
            rowWidth = 0;
            rowHeight = 0;
            rowItems = 0;
        }

        if (rowItems > 0)
        {
            maximumRowWidth = Math.Max(maximumRowWidth, rowWidth);
            totalHeight += rowHeight;
        }

        return new Size(
            double.IsInfinity(availableSize.Width) ? maximumRowWidth : Math.Min(maximumRowWidth, availableSize.Width),
            totalHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var columns = Math.Max(1, Columns);
        var y = 0d;
        var first = 0;

        while (first < InternalChildren.Count)
        {
            var count = Math.Min(columns, InternalChildren.Count - first);
            var rowWidth = 0d;
            var rowHeight = 0d;
            for (var offset = 0; offset < count; offset++)
            {
                var desired = InternalChildren[first + offset].DesiredSize;
                rowWidth += desired.Width;
                rowHeight = Math.Max(rowHeight, desired.Height);
            }

            var x = Math.Max(0, (finalSize.Width - rowWidth) / 2);
            for (var offset = 0; offset < count; offset++)
            {
                var child = InternalChildren[first + offset];
                var desired = child.DesiredSize;
                child.Arrange(new Rect(x, y, desired.Width, desired.Height));
                x += desired.Width;
            }

            y += rowHeight;
            first += count;
        }

        return finalSize;
    }
}

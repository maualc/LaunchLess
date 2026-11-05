using System.Windows;
using System.Windows.Controls;

namespace LauncherLess.Desktop.Presentation;

public sealed class CoverAspectBorder : Border
{
    public static readonly DependencyProperty HeightToWidthRatioProperty = DependencyProperty.Register(
        nameof(HeightToWidthRatio), typeof(double), typeof(CoverAspectBorder),
        new FrameworkPropertyMetadata(1.5d, FrameworkPropertyMetadataOptions.AffectsMeasure),
        static value => value is double ratio && ratio > 0);

    public double HeightToWidthRatio
    {
        get => (double)GetValue(HeightToWidthRatioProperty);
        set => SetValue(HeightToWidthRatioProperty, value);
    }

    protected override Size MeasureOverride(Size constraint)
    {
        var width = double.IsFinite(constraint.Width) ? Math.Max(0, constraint.Width) : MinWidth;
        var height = width * HeightToWidthRatio;
        base.MeasureOverride(new Size(width, height));
        return new Size(width, height);
    }
}

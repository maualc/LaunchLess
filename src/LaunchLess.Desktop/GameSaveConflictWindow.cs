using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;

namespace LaunchLess.Desktop;

/// <summary>Side-by-side save conflict resolution dialog for Epic/GOG cloud saves and local folder/USB sync.</summary>
public sealed class GameSaveConflictWindow : Window
{
    public CloudSaveResolution Resolution { get; private set; } = CloudSaveResolution.Skip;

    public GameSaveConflictWindow(Window? owner, string gameTitle, CloudSaveComparison comparison)
    {
        if (owner is { IsLoaded: true }) Owner = owner;
        Title = LocalizationService.FormatKey("CloudSaveConflictTitle", gameTitle);
        Width = 760;
        Height = 520;
        MinWidth = 600;
        MinHeight = 420;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.CanResizeWithGrip;
        ShowInTaskbar = false;
        SetResourceReference(BackgroundProperty, "CanvasBrush");
        SetResourceReference(ForegroundProperty, "TextBrush");

        var root = new Grid { Margin = new Thickness(24) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var intro = new TextBlock
        {
            Text = LocalizationService.TranslateKey("CloudSaveConflictIntro"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 14)
        };
        Grid.SetRow(intro, 0);
        root.Children.Add(intro);

        var cards = new Grid { Margin = new Thickness(0, 0, 0, 12) };
        cards.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        cards.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
        cards.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var localCard = BuildSideCard(LocalizationService.TranslateKey("CloudSaveConflictLocalCard"), comparison.Local);
        var remoteCard = BuildSideCard(LocalizationService.TranslateKey("CloudSaveConflictRemoteCard"), comparison.Remote);
        Grid.SetColumn(localCard, 0);
        Grid.SetColumn(remoteCard, 2);
        cards.Children.Add(localCard);
        cards.Children.Add(remoteCard);
        Grid.SetRow(cards, 1);
        root.Children.Add(cards);

        var diffBox = new TextBox
        {
            IsReadOnly = true,
            TextWrapping = TextWrapping.NoWrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            Padding = new Thickness(10),
            Text = comparison.DifferingRelativePaths.Count == 0
                ? comparison.Summary
                : LocalizationService.TranslateKey("CloudSaveConflictChangedFiles") + Environment.NewLine
                  + string.Join(Environment.NewLine, comparison.DifferingRelativePaths.Take(50))
        };
        diffBox.SetResourceReference(BackgroundProperty, "SurfaceBrush");
        diffBox.SetResourceReference(ForegroundProperty, "TextBrush");
        Grid.SetRow(diffBox, 2);
        root.Children.Add(diffBox);

        var footer = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        var skipBtn = new Button
        {
            Content = LocalizationService.TranslateKey("CloudSaveConflictSkip"),
            MinHeight = 42,
            Padding = new Thickness(14, 8, 14, 8),
            Margin = new Thickness(0, 0, 8, 0),
            IsCancel = true
        };
        skipBtn.SetResourceReference(StyleProperty, "SecondaryButton");
        skipBtn.Click += (_, _) => { Resolution = CloudSaveResolution.Skip; DialogResult = false; };

        var useRemoteBtn = new Button
        {
            Content = LocalizationService.TranslateKey("CloudSaveConflictUseRemote"),
            MinHeight = 42,
            Padding = new Thickness(14, 8, 14, 8),
            Margin = new Thickness(0, 0, 8, 0)
        };
        useRemoteBtn.SetResourceReference(StyleProperty, "SecondaryButton");
        useRemoteBtn.Click += (_, _) => { Resolution = CloudSaveResolution.UseRemoteDownload; DialogResult = true; };

        var keepLocalBtn = new Button
        {
            Content = LocalizationService.TranslateKey("CloudSaveConflictKeepLocal"),
            MinHeight = 42,
            Padding = new Thickness(14, 8, 14, 8),
            IsDefault = true
        };
        keepLocalBtn.SetResourceReference(StyleProperty, "PrimaryButton");
        keepLocalBtn.Click += (_, _) => { Resolution = CloudSaveResolution.KeepLocalUpload; DialogResult = true; };

        AutomationProperties.SetName(skipBtn, skipBtn.Content.ToString());
        AutomationProperties.SetName(useRemoteBtn, useRemoteBtn.Content.ToString());
        AutomationProperties.SetName(keepLocalBtn, keepLocalBtn.Content.ToString());

        footer.Children.Add(skipBtn);
        footer.Children.Add(useRemoteBtn);
        footer.Children.Add(keepLocalBtn);
        Grid.SetRow(footer, 3);
        root.Children.Add(footer);

        Content = root;
        DialogWindowAppearance.UseTitleBar(this);
        if (owner is not null) GameSaveManagerWindow.ApplyOwnerAppearance(this, owner);
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            Resolution = CloudSaveResolution.Skip;
            DialogResult = false;
        };
    }

    private static Border BuildSideCard(string title, CloudSaveSideSummary side)
    {
        var border = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(12)
        };
        border.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
        border.SetResourceReference(Border.BorderBrushProperty, "LineBrush");

        var stack = new StackPanel();
        stack.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, FontSize = 14, Margin = new Thickness(0, 0, 0, 6) });
        var modifiedText = side.LatestModifiedUtc is { } dt
            ? dt.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)
            : LocalizationService.Translate("Not available");
        stack.Children.Add(new TextBlock
        {
            Text = LocalizationService.FormatKey("CloudSaveSideModified", modifiedText),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 2, 0, 2)
        });
        stack.Children.Add(new TextBlock
        {
            Text = LocalizationService.FormatKey("CloudSaveSideStats", side.FileCount, DownloadSetupWindow.FormatBytes(side.TotalBytes)),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 2, 0, 2)
        });
        if (!string.IsNullOrWhiteSpace(side.LocationLabel))
        {
            var loc = new TextBlock { Text = side.LocationLabel, FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) };
            loc.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            stack.Children.Add(loc);
        }
        border.Child = stack;
        return border;
    }
}

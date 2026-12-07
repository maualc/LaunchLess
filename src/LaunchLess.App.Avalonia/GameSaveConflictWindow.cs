using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

public enum SaveConflictResolution
{
    Cancel,
    KeepLocal,
    UseCloud,
    KeepBothSnapshot
}

/// <summary>
/// LaunchLess-themed save conflict resolution dialog comparing local vs cloud save state
/// and letting the user keep local saves, use cloud saves, snapshot local before downloading cloud, or cancel.
/// </summary>
public sealed class GameSaveConflictWindow : Window
{
    private readonly Button[] _buttons;
    private int _focusIndex;

    public SaveConflictResolution Resolution { get; private set; } = SaveConflictResolution.Cancel;

    public GameSaveConflictWindow(
        string gameTitle,
        string summary,
        DateTimeOffset? localUpdatedUtc = null,
        DateTimeOffset? cloudUpdatedUtc = null)
    {
        Title = string.IsNullOrWhiteSpace(gameTitle)
            ? "Save conflict"
            : $"Save conflict · {gameTitle}";
        Width = 680;
        MinWidth = 520;
        MaxHeight = 600;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        CanResize = false;
        this[!BackgroundProperty] = this.GetResourceObservable("CanvasBrush").ToBinding();
        this[!ForegroundProperty] = this.GetResourceObservable("TextBrush").ToBinding();

        var localText = localUpdatedUtc is { } localDt
            ? localDt.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)
            : "Unknown timestamp";
        var cloudText = cloudUpdatedUtc is { } cloudDt
            ? cloudDt.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)
            : "Unknown timestamp";

        var comparisonGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,12,*")
        };
        var localCard = BuildSideCard("Local saves", localText, "Saves currently on this device.");
        var cloudCard = BuildSideCard("Cloud / sync saves", cloudText, "Saves available from the remote/sync location.");
        Grid.SetColumn(localCard, 0);
        Grid.SetColumn(cloudCard, 2);
        comparisonGrid.Children.Add(localCard);
        comparisonGrid.Children.Add(cloudCard);

        var summaryBox = new TextBox
        {
            Text = string.IsNullOrWhiteSpace(summary)
                ? "Local and cloud saves have both changed since the last synchronization. Choose how to resolve this conflict."
                : summary,
            IsReadOnly = true,
            TextWrapping = TextWrapping.Wrap,
            AcceptsReturn = true,
            MaxHeight = 160
        };
        summaryBox[!BackgroundProperty] = this.GetResourceObservable("SurfaceBrush").ToBinding();
        summaryBox[!ForegroundProperty] = this.GetResourceObservable("TextBrush").ToBinding();

        var keepLocalBtn = new Button { Content = "Keep Local", MinWidth = 112 };
        keepLocalBtn.Click += (_, _) => Choose(SaveConflictResolution.KeepLocal);

        var useCloudBtn = new Button { Content = "Use Cloud", MinWidth = 112 };
        useCloudBtn.Click += (_, _) => Choose(SaveConflictResolution.UseCloud);

        var snapshotCloudBtn = new Button
        {
            Content = "Snapshot Local & Use Cloud",
            Classes = { "accent" },
            IsDefault = true,
            MinWidth = 180
        };
        snapshotCloudBtn.Click += (_, _) => Choose(SaveConflictResolution.KeepBothSnapshot);

        var cancelBtn = new Button { Content = "Cancel", IsCancel = true, MinWidth = 96 };
        cancelBtn.Click += (_, _) => Choose(SaveConflictResolution.Cancel);

        _buttons = [cancelBtn, keepLocalBtn, useCloudBtn, snapshotCloudBtn];
        _focusIndex = _buttons.Length - 1;

        var actionsRow = new WrapPanel
        {
            HorizontalAlignment = HorizontalAlignment.Right,
            ItemSpacing = 8,
            LineSpacing = 8,
            Children = { cancelBtn, keepLocalBtn, useCloudBtn, snapshotCloudBtn }
        };

        var header = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(gameTitle)
                ? "Save synchronization conflict"
                : $"Save conflict for {gameTitle}",
            FontSize = 20,
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap
        };

        var subtitle = new TextBlock
        {
            Text = "Both local and remote saves have changes. Snapshot Local & Use Cloud backs up your current files locally before downloading.",
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.85
        };

        Content = new Border
        {
            Padding = new Thickness(24),
            Child = new StackPanel
            {
                Spacing = 14,
                Children = { header, subtitle, comparisonGrid, summaryBox, actionsRow }
            }
        };

        Opened += (_, _) => snapshotCloudBtn.Focus();
    }

    private void Choose(SaveConflictResolution resolution)
    {
        Resolution = resolution;
        Close(resolution);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Choose(SaveConflictResolution.Cancel);
            return;
        }
        base.OnKeyDown(e);
    }

    internal void HandleGamepad(GamepadNavigationAction action)
    {
        switch (action)
        {
            case GamepadNavigationAction.Left or GamepadNavigationAction.Up:
                _focusIndex = Math.Max(0, _focusIndex - 1);
                _buttons[_focusIndex].Focus();
                break;
            case GamepadNavigationAction.Right or GamepadNavigationAction.Down:
                _focusIndex = Math.Min(_buttons.Length - 1, _focusIndex + 1);
                _buttons[_focusIndex].Focus();
                break;
            case GamepadNavigationAction.Play:
                _buttons[_focusIndex].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                break;
            case GamepadNavigationAction.Back:
                Choose(SaveConflictResolution.Cancel);
                break;
        }
    }

    private Border BuildSideCard(string title, string timestamp, string caption)
    {
        var border = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(14)
        };
        border[!Border.BackgroundProperty] = this.GetResourceObservable("SurfaceBrush").ToBinding();
        border[!Border.BorderBrushProperty] = this.GetResourceObservable("LineBrush").ToBinding();

        var captionBlock = new TextBlock
        {
            Text = caption,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap
        };
        captionBlock[!TextBlock.ForegroundProperty] = this.GetResourceObservable("MutedBrush").ToBinding();

        border.Child = new StackPanel
        {
            Spacing = 6,
            Children =
            {
                new TextBlock { Text = title, FontWeight = FontWeight.SemiBold, FontSize = 14 },
                new TextBlock { Text = $"Last updated: {timestamp}", TextWrapping = TextWrapping.Wrap },
                captionBlock
            }
        };
        return border;
    }
}

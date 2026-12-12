using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using LaunchLess.Core.Services.Friends;
using LaunchLess.Desktop.Models.Friends;
using LaunchLess.Desktop.Presentation;

namespace LaunchLess.Desktop;

/// <summary>
/// Quick preview card that opens beside a friend's avatar in the collapsed friends rail after 0.3 seconds,
/// showing their profile picture, name, current game/activity, and platform(s).
/// </summary>
public partial class MainWindow
{
    private const double FriendHoverCardWidth = 280, FriendHoverGap = 10, FriendHoverEdge = 8;
    private readonly DispatcherTimer _friendHoverOpenTimer = new() { Interval = TimeSpan.FromMilliseconds(300) };
    private readonly DispatcherTimer _friendHoverCloseTimer = new() { Interval = TimeSpan.FromMilliseconds(180) };
    private Canvas? _friendHoverLayer;
    private Border? _friendHoverCard;
    private FrameworkElement? _friendHoverPendingTarget, _friendHoverTarget;
    private FriendEntry? _friendHoverPendingFriend, _friendHoverFriend;

    private void InitializeFriendHoverPreview()
    {
        _friendHoverOpenTimer.Tick += FriendHoverOpenTimer_Tick;
        _friendHoverCloseTimer.Tick += FriendHoverCloseTimer_Tick;
        PreviewMouseWheel += (_, _) => CloseFriendHoverPreview();
        PreviewMouseDown += (_, _) =>
        {
            if (_friendHoverCard?.IsMouseOver == true) return;
            CloseFriendHoverPreview();
        };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && _friendHoverCard is not null)
            {
                CloseFriendHoverPreview();
                e.Handled = true;
            }
        };
        Deactivated += (_, _) => CloseFriendHoverPreview();
    }

    private void DisposeFriendHoverPreview()
    {
        _friendHoverOpenTimer.Tick -= FriendHoverOpenTimer_Tick;
        _friendHoverCloseTimer.Tick -= FriendHoverCloseTimer_Tick;
        CloseFriendHoverPreview();
    }

    internal void DesktopCollapsedFriend_MouseEnter(object sender, MouseEventArgs e)
    {
        if (_desktopFriendsExpanded || FriendDetailPopup.IsOpen) return;
        if (sender is not FrameworkElement { Tag: FriendEntry friend } target) return;
        if (ReferenceEquals(_friendHoverPendingTarget, target) && _friendHoverPendingFriend?.PersonId == friend.PersonId) return;

        CancelPendingFriendHover();
        if (_friendHoverCard is not null && ReferenceEquals(_friendHoverTarget, target) && _friendHoverFriend?.PersonId == friend.PersonId)
        {
            _friendHoverCloseTimer.Stop();
            return;
        }

        _friendHoverPendingTarget = target;
        _friendHoverPendingFriend = friend;
        _friendHoverOpenTimer.Start();
    }

    internal void DesktopCollapsedFriend_MouseLeave(object sender, MouseEventArgs e)
    {
        if (ReferenceEquals(_friendHoverPendingTarget, sender)) CancelPendingFriendHover();
        if (_friendHoverCard is not null && ReferenceEquals(_friendHoverTarget, sender)) _friendHoverCloseTimer.Start();
    }

    private void FriendHoverOpenTimer_Tick(object? sender, EventArgs e)
    {
        _friendHoverOpenTimer.Stop();
        if (_desktopFriendsExpanded || FriendDetailPopup.IsOpen || !IsActive || _exitCancellation.IsCancellationRequested
            || _friendHoverPendingTarget is not { IsVisible: true, IsMouseOver: true, Tag: FriendEntry friend } target
            || _friendHoverPendingFriend?.PersonId != friend.PersonId)
        {
            CancelPendingFriendHover();
            return;
        }

        _friendHoverPendingTarget = null;
        _friendHoverPendingFriend = null;
        OpenFriendHoverPreview(target, friend);
    }

    private void FriendHoverCloseTimer_Tick(object? sender, EventArgs e)
    {
        _friendHoverCloseTimer.Stop();
        if (_friendHoverCard is null || _friendHoverCard.IsMouseOver || _friendHoverTarget?.IsMouseOver == true) return;
        CloseFriendHoverCard();
    }

    private void CancelPendingFriendHover()
    {
        _friendHoverOpenTimer.Stop();
        _friendHoverPendingTarget = null;
        _friendHoverPendingFriend = null;
    }

    private void CloseFriendHoverPreview()
    {
        CancelPendingFriendHover();
        CloseFriendHoverCard();
    }

    private void CloseFriendHoverCard()
    {
        _friendHoverCloseTimer.Stop();
        if (_friendHoverCard is not null)
        {
            _friendHoverLayer?.Children.Remove(_friendHoverCard);
            _friendHoverCard = null;
        }
        _friendHoverTarget = null;
        _friendHoverFriend = null;
    }

    private void OpenFriendHoverPreview(FrameworkElement target, FriendEntry friend)
    {
        CloseFriendHoverCard();
        if (Content is not Grid root) return;
        if (_friendHoverLayer is null)
        {
            _friendHoverLayer = new Canvas();
            Grid.SetRowSpan(_friendHoverLayer, Math.Max(1, root.RowDefinitions.Count));
            Grid.SetColumnSpan(_friendHoverLayer, Math.Max(1, root.ColumnDefinitions.Count));
            Panel.SetZIndex(_friendHoverLayer, 910);
            root.Children.Add(_friendHoverLayer);
        }

        _friendHoverTarget = target;
        _friendHoverFriend = friend;
        var card = _friendHoverCard = BuildFriendHoverCard(target, friend);
        card.Opacity = 0;
        _friendHoverLayer.Children.Add(card);
        PlaceFriendHoverCard(card, target);
        card.BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(120)));
    }

    private Border BuildFriendHoverCard(FrameworkElement target, FriendEntry friend)
    {
        var card = new Border
        {
            Width = FriendHoverCardWidth,
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 10, 12, 10),
            Cursor = Cursors.Hand,
            SnapsToDevicePixels = true,
            Effect = new DropShadowEffect
            {
                Color = Colors.Black,
                BlurRadius = 18,
                ShadowDepth = 4,
                Opacity = 0.45
            }
        };
        card.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
        card.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
        card.MouseEnter += (_, _) => _friendHoverCloseTimer.Stop();
        card.MouseLeave += (_, _) => _friendHoverCloseTimer.Start();
        card.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            CloseFriendHoverPreview();
            ShowFriendDetail(friend, target);
        };
        AutomationProperties.SetName(card, friend.Name);

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(54) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var avatarPresenter = new ContentPresenter { Content = friend };
        if (TryFindResource("FriendAvatar") is DataTemplate avatarTemplate)
            avatarPresenter.ContentTemplate = avatarTemplate;
        var avatarBox = new Viewbox
        {
            Width = 46,
            Height = 46,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Child = avatarPresenter
        };
        grid.Children.Add(avatarBox);

        var info = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 0, 0)
        };

        var nameText = new TextBlock
        {
            Text = friend.Name,
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        nameText.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        info.Children.Add(nameText);

        var activityLabel = !string.IsNullOrWhiteSpace(friend.ActivityText)
            ? friend.ActivityText
            : friend.Availability.ToString();
        var activityText = new TextBlock
        {
            Text = activityLabel,
            FontSize = 12,
            Margin = new Thickness(0, 2, 0, 0),
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxHeight = 36
        };
        if (friend.IsPlaying)
            activityText.Foreground = FriendAvailabilityBrushConverter.Playing;
        else
            activityText.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        info.Children.Add(activityText);

        var providers = friend.Providers
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (providers.Length > 0)
        {
            var platformRow = new WrapPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(0, 6, 0, 0)
            };
            var logoConverter = TryFindResource("FriendProviderLogo") as System.Windows.Data.IValueConverter;
            foreach (var provider in providers.Take(3))
            {
                var chip = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Margin = new Thickness(0, 0, 10, 0),
                    VerticalAlignment = VerticalAlignment.Center
                };
                if (logoConverter?.Convert(provider, typeof(Geometry), null, System.Globalization.CultureInfo.InvariantCulture) is Geometry geom)
                {
                    var icon = new System.Windows.Shapes.Path
                    {
                        Data = geom,
                        Width = 12,
                        Height = 12,
                        Stretch = Stretch.Uniform,
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(0, 0, 5, 0)
                    };
                    icon.SetResourceReference(Shape.FillProperty, "MutedBrush");
                    chip.Children.Add(icon);
                }
                var label = new TextBlock
                {
                    Text = CoreFriendProviders.DisplayName(provider),
                    FontSize = 11.5,
                    VerticalAlignment = VerticalAlignment.Center
                };
                label.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
                chip.Children.Add(label);
                platformRow.Children.Add(chip);
            }
            info.Children.Add(platformRow);
        }

        Grid.SetColumn(info, 1);
        grid.Children.Add(info);
        card.Child = grid;
        return card;
    }

    private void PlaceFriendHoverCard(Border card, FrameworkElement target)
    {
        if (_friendHoverLayer is null) return;
        _friendHoverLayer.UpdateLayout();
        card.Measure(new Size(FriendHoverCardWidth, double.PositiveInfinity));
        var height = card.DesiredSize.Height;
        Rect bounds;
        try { bounds = target.TransformToVisual(_friendHoverLayer).TransformBounds(new Rect(target.RenderSize)); }
        catch (InvalidOperationException) { return; }

        var x = bounds.Left - FriendHoverGap - FriendHoverCardWidth;
        if (x < FriendHoverEdge)
            x = Math.Min(_friendHoverLayer.ActualWidth - FriendHoverCardWidth - FriendHoverEdge, bounds.Right + FriendHoverGap);
        x = Math.Max(FriendHoverEdge, x);

        var top = Content is Grid { RowDefinitions.Count: > 0 } root ? root.RowDefinitions[0].ActualHeight + FriendHoverEdge : FriendHoverEdge;
        var y = bounds.Top + (bounds.Height - height) / 2;
        y = Math.Max(top, Math.Min(_friendHoverLayer.ActualHeight - height - FriendHoverEdge, y));

        Canvas.SetLeft(card, x);
        Canvas.SetTop(card, y);
    }
}

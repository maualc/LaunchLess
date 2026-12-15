using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using LaunchLess.Core.Services.Friends;
using LaunchLess.Desktop.Models.Friends;

namespace LaunchLess.App.Avalonia;

/// <summary>
/// Quick preview card that opens beside a friend's avatar in the collapsed friends rail after 0.3 seconds,
/// showing their profile picture, name, current game/activity, and platform(s) (matching Windows MainWindow.FriendHoverPreview).
/// </summary>
public sealed partial class LibraryWindow
{
    private const double FriendHoverCardWidth = 280;
    private const double FriendHoverGap = 10;
    private const double FriendHoverEdge = 8;

    private readonly DispatcherTimer _friendHoverOpenTimer = new() { Interval = TimeSpan.FromMilliseconds(300) };
    private readonly DispatcherTimer _friendHoverCloseTimer = new() { Interval = TimeSpan.FromMilliseconds(180) };

    private Canvas? _friendHoverLayer;
    private Border? _friendHoverCard;
    private Control? _friendHoverPendingTarget;
    private FriendEntry? _friendHoverPendingFriend;
    private Control? _friendHoverTarget;
    private FriendEntry? _friendHoverFriend;
    private bool _friendHoverInitialized;

    private void InitializeFriendHoverPreview()
    {
        if (_friendHoverInitialized) return;
        _friendHoverInitialized = true;

        _friendHoverOpenTimer.Tick += FriendHoverOpenTimer_Tick;
        _friendHoverCloseTimer.Tick += FriendHoverCloseTimer_Tick;

        AddHandler(InputElement.PointerWheelChangedEvent, (_, _) => CloseFriendHoverPreview(), RoutingStrategies.Tunnel);
        AddHandler(InputElement.PointerPressedEvent, (_, _) =>
        {
            if (_friendHoverCard?.IsPointerOver == true) return;
            CloseFriendHoverPreview();
        }, RoutingStrategies.Tunnel);
        AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Escape && _friendHoverCard is not null)
            {
                CloseFriendHoverPreview();
                e.Handled = true;
            }
        }, RoutingStrategies.Tunnel);
        Deactivated += (_, _) => CloseFriendHoverPreview();
    }

    private void DisposeFriendHoverPreview()
    {
        if (_friendHoverInitialized)
        {
            _friendHoverOpenTimer.Tick -= FriendHoverOpenTimer_Tick;
            _friendHoverCloseTimer.Tick -= FriendHoverCloseTimer_Tick;
        }
        CloseFriendHoverPreview();
    }

    private void OnCollapsedFriendPointerEntered(Control target, FriendEntry friend)
    {
        if (_closed || _friendsExpanded || Classes.Contains("console") || _activeConsoleShell is not null)
            return;
        if (this.FindControl<Grid>("FriendDetailPopupOverlay")?.IsVisible == true)
            return;
        if (ReferenceEquals(_friendHoverPendingTarget, target) && _friendHoverPendingFriend?.PersonId == friend.PersonId)
            return;

        CancelPendingFriendHover();
        if (_friendHoverCard is not null
            && ReferenceEquals(_friendHoverTarget, target)
            && _friendHoverFriend?.PersonId == friend.PersonId)
        {
            _friendHoverCloseTimer.Stop();
            return;
        }

        _friendHoverPendingTarget = target;
        _friendHoverPendingFriend = friend;
        _friendHoverOpenTimer.Start();
    }

    private void OnCollapsedFriendPointerExited(Control target)
    {
        if (ReferenceEquals(_friendHoverPendingTarget, target))
            CancelPendingFriendHover();
        if (_friendHoverCard is not null && ReferenceEquals(_friendHoverTarget, target))
            _friendHoverCloseTimer.Start();
    }

    private void FriendHoverOpenTimer_Tick(object? sender, EventArgs e)
    {
        _friendHoverOpenTimer.Stop();
        if (_closed || _friendsExpanded || !IsActive
            || Classes.Contains("console") || _activeConsoleShell is not null
            || this.FindControl<Grid>("FriendDetailPopupOverlay")?.IsVisible == true
            || _friendHoverPendingTarget is not { IsVisible: true, IsPointerOver: true } target
            || _friendHoverPendingFriend is not { } friend)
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
        if (_friendHoverCard is null || _friendHoverCard.IsPointerOver || _friendHoverTarget?.IsPointerOver == true)
            return;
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

    private void OpenFriendHoverPreview(Control target, FriendEntry friend)
    {
        CloseFriendHoverCard();
        if (Content is not Grid root) return;

        if (_friendHoverLayer is null)
        {
            _friendHoverLayer = new Canvas
            {
                Background = null,
                ZIndex = 910
            };
            Grid.SetRowSpan(_friendHoverLayer, Math.Max(1, root.RowDefinitions.Count));
            Grid.SetColumnSpan(_friendHoverLayer, Math.Max(1, root.ColumnDefinitions.Count));
            root.Children.Add(_friendHoverLayer);
        }

        _friendHoverTarget = target;
        _friendHoverFriend = friend;
        var card = _friendHoverCard = BuildFriendHoverCard(friend);
        card.Opacity = 0;
        _friendHoverLayer.Children.Add(card);
        PlaceFriendHoverCard(card, target);
        card.Opacity = 1;
    }

    private Border BuildFriendHoverCard(FriendEntry friend)
    {
        var palette = AvaloniaAppearanceService.Current;
        var surfaceBrush = AvaloniaAppearanceService.Brush(palette, "SurfaceBrush", "#1D1D1D");
        var raisedBrush = AvaloniaAppearanceService.Brush(palette, "RaisedBrush", "#282828");
        var sidebarBrush = AvaloniaAppearanceService.Brush(palette, "SidebarBrush", "#151515");
        var lineBrush = AvaloniaAppearanceService.Brush(palette, "LineBrush", "#454545");
        var textBrush = AvaloniaAppearanceService.Brush(palette, "TextBrush", "#F2F2F2");
        var mutedBrush = AvaloniaAppearanceService.Brush(palette, "MutedBrush", "#B3B3B3");
        var accentBrush = AvaloniaAppearanceService.Brush(palette, "AccentBrush", "#E6E6E6");

        var avatar = BuildFriendAvatarControl(friend, size: 46, dotSize: 14, raisedBrush, lineBrush, sidebarBrush, accentBrush);

        var isPlaying = friend.Availability == FriendAvailability.Playing;
        var activityLabel = !string.IsNullOrWhiteSpace(friend.GameTitle)
            ? $"Playing {friend.GameTitle}"
            : !string.IsNullOrWhiteSpace(friend.ActivityText)
                ? friend.ActivityText
                : friend.Availability.ToString();

        var info = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Spacing = 2,
            Children =
            {
                new TextBlock
                {
                    Text = friend.Name,
                    FontSize = 14,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = textBrush,
                    TextTrimming = TextTrimming.CharacterEllipsis
                },
                new TextBlock
                {
                    Text = activityLabel,
                    FontSize = 12,
                    Foreground = isPlaying ? WindowsParityIcons.FriendPlayingBrush : mutedBrush,
                    TextWrapping = TextWrapping.Wrap,
                    MaxLines = 2,
                    TextTrimming = TextTrimming.CharacterEllipsis
                }
            }
        };

        var providers = friend.Accounts
            .Select(a => a.Provider)
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (providers.Length > 0)
        {
            var platformRow = new WrapPanel
            {
                Orientation = Orientation.Horizontal,
                ItemSpacing = 10,
                LineSpacing = 4,
                Margin = new Thickness(0, 4, 0, 0)
            };
            foreach (var provider in providers.Take(3))
            {
                var chip = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 5,
                    VerticalAlignment = VerticalAlignment.Center
                };
                if (StorefrontIconView.Create(provider, 12, mutedBrush) is { } icon)
                    chip.Children.Add(icon);
                chip.Children.Add(new TextBlock
                {
                    Text = CoreFriendProviders.DisplayName(provider),
                    FontSize = 11.5,
                    Foreground = mutedBrush,
                    VerticalAlignment = VerticalAlignment.Center
                });
                platformRow.Children.Add(chip);
            }
            info.Children.Add(platformRow);
        }

        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            ColumnSpacing = 12,
            Children = { avatar, WithColumn(info, 1) }
        };

        var card = new Border
        {
            Width = FriendHoverCardWidth,
            Background = surfaceBrush,
            BorderBrush = lineBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 10),
            Cursor = new Cursor(StandardCursorType.Hand),
            BoxShadow = BoxShadows.Parse("0 8 22 0 #88000000"),
            Transitions =
            [
                new DoubleTransition
                {
                    Property = OpacityProperty,
                    Duration = TimeSpan.FromMilliseconds(120),
                    Easing = new CubicEaseOut()
                }
            ],
            Child = grid
        };
        card.PointerEntered += (_, _) => _friendHoverCloseTimer.Stop();
        card.PointerExited += (_, _) => _friendHoverCloseTimer.Start();
        card.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(card).Properties.IsLeftButtonPressed) return;
            e.Handled = true;
            var anchor = _friendHoverTarget;
            CloseFriendHoverPreview();
            OpenFriendDetailPopup(friend, anchor);
        };
        return card;
    }

    private void PlaceFriendHoverCard(Border card, Control target)
    {
        if (_friendHoverLayer is null) return;
        card.Measure(new Size(FriendHoverCardWidth, double.PositiveInfinity));
        var cardHeight = card.DesiredSize.Height > 0 ? card.DesiredSize.Height : 76;
        var origin = target.TranslatePoint(new Point(0, 0), _friendHoverLayer);
        if (origin is null) return;

        var bounds = new Rect(origin.Value, target.Bounds.Size);
        var layerWidth = _friendHoverLayer.Bounds.Width > 0 ? _friendHoverLayer.Bounds.Width : Bounds.Width;
        var layerHeight = _friendHoverLayer.Bounds.Height > 0 ? _friendHoverLayer.Bounds.Height : Bounds.Height;
        var headerHeight = this.FindControl<Border>("LibraryHeader")?.Bounds.Height ?? 52;

        var x = bounds.Left - FriendHoverGap - FriendHoverCardWidth;
        if (x < FriendHoverEdge)
            x = Math.Min(layerWidth - FriendHoverCardWidth - FriendHoverEdge, bounds.Right + FriendHoverGap);
        x = Math.Max(FriendHoverEdge, x);

        var top = headerHeight + FriendHoverEdge;
        var y = bounds.Top + (bounds.Height - cardHeight) / 2;
        y = Math.Max(top, Math.Min(layerHeight - cardHeight - FriendHoverEdge, y));

        Canvas.SetLeft(card, x);
        Canvas.SetTop(card, y);
    }
}

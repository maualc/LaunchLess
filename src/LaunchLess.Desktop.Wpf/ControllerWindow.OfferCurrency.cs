using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Presentation;
using LaunchLess.Desktop.Services;

namespace LaunchLess.Desktop;

public sealed partial class ControllerWindow
{
    private const string OfferCurrencyButtonTag = "store:tool:currency";

    private sealed record OfferCurrencyPicker(UniformGrid Tiles, DockPanel Hints)
    {
        public bool IsClosing { get; set; }
    }

    private void AddControllerOfferCurrencyTool()
    {
        var market = _vm.SelectedOfferMarket;
        var button = RawButton(market.Currency, ShowControllerOfferCurrencyPicker);
        button.Tag = OfferCurrencyButtonTag;
        button.MinHeight = 48;
        button.FontSize = 16;
        button.FontWeight = FontWeights.SemiBold;
        button.Padding = new Thickness(10, 0, 10, 0);
        button.Margin = new Thickness(0, 0, 8, 0);
        var title = LocalizationService.TranslateKey("OfferCurrencyTitle");
        var label = $"{title} · {market.Label}";
        AutomationProperties.SetName(button, label);
        ToolTipService.SetIsEnabled(button, true);
        ToolTipService.SetToolTip(button, label);
        _storeToolbarButtons.Add(button);
        _storeToolbarActions.Children.Add(button);
    }

    private void ShowControllerOfferCurrencyPicker()
    {
        DismissAllModals();
        CancelConsoleAchievementPreparation();
        _returnFocus = System.Windows.Input.Keyboard.FocusedElement;

        var overlay = new Grid { ClipToBounds = true };
        overlay.SetResourceReference(Panel.BackgroundProperty, "CanvasBrush");
        AddOfferCurrencyBackdrop(overlay);

        var panel = new StackPanel
        {
            MaxWidth = 1180, Margin = new Thickness(8, 20, 8, 20), VerticalAlignment = VerticalAlignment.Center
        };
        var heading = new StackPanel { Margin = new Thickness(0, 0, 0, 26) };
        var title = RawText(LocalizationService.TranslateKey("OfferCurrencyTitle"), 36);
        AutomationProperties.SetName(overlay, title.Text);
        title.FontWeight = FontWeights.SemiBold;
        title.TextAlignment = TextAlignment.Center;
        title.Margin = new Thickness(0, 0, 0, 8);
        heading.Children.Add(title);
        var help = RawText(LocalizationService.TranslateKey("OfferCurrencyHelp"), 17);
        help.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        help.TextAlignment = TextAlignment.Center;
        help.Margin = new Thickness(0);
        heading.Children.Add(help);
        panel.Children.Add(heading);

        var tiles = new UniformGrid { Columns = 3, Margin = new Thickness(0, 4, 0, 8) };
        tiles.SizeChanged += (_, e) =>
        {
            var columns = Math.Clamp((int)(e.NewSize.Width / 145), 2, 6);
            if (tiles.Columns != columns) tiles.Columns = columns;
        };
        panel.Children.Add(tiles);

        Button? selectedTile = null;
        foreach (var market in _vm.OfferCountries)
        {
            var selected = market.Code == _vm.SelectedOfferCountry;
            var label = selected
                ? LocalizationService.FormatKey("OfferCurrencyCurrent", market.Label, market.CurrencyName)
                : $"{market.Label} · {market.CurrencyName}";
            var tile = RawButton(label, () => CloseControllerOfferCurrencyPicker(market.Code));
            ConsoleComponents.StyleButton(tile, modern: true);
            tile.Tag = market.Code;
            tile.Margin = new Thickness(5);
            tile.Padding = new Thickness(8, 10, 8, 10);
            tile.MinHeight = 92;
            tile.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            tile.SetResourceReference(Control.BackgroundProperty, selected ? "SelectedBrush" : "RaisedBrush");
            var content = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            var currency = new TextBlock
            {
                Text = market.Currency, FontSize = 25, FontWeight = FontWeights.SemiBold, TextAlignment = TextAlignment.Center
            };
            var name = new TextBlock
            {
                Text = market.CurrencyName, FontSize = 13, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap
            };
            var country = new TextBlock
            {
                Text = market.Name, FontSize = 12, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap
            };
            country.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            content.Children.Add(currency);
            content.Children.Add(name);
            content.Children.Add(country);
            tile.Content = content;
            tiles.Children.Add(tile);
            if (selected)
            {
                selectedTile = tile;
                currency.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
            }
        }

        var layout = new Grid { Margin = new Thickness(32, 0, 32, 18) };
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var centeredContent = new Grid { Children = { panel } };
        var scroll = new ScrollViewer
        {
            Content = centeredContent, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        centeredContent.SetBinding(MinHeightProperty, new Binding(nameof(ScrollViewer.ViewportHeight)) { Source = scroll });
        layout.Children.Add(scroll);
        var hints = new DockPanel { LastChildFill = false, Margin = new Thickness(0, 12, 0, 0) };
        Grid.SetRow(hints, 1);
        layout.Children.Add(hints);
        overlay.Children.Add(layout);

        overlay.Tag = new OfferCurrencyPicker(tiles, hints);
        KeyboardNavigation.SetTabNavigation(overlay, KeyboardNavigationMode.Cycle);
        KeyboardNavigation.SetDirectionalNavigation(overlay, KeyboardNavigationMode.Contained);
        Panel.SetZIndex(overlay, 91);
        _modal = overlay;
        _root.Children.Add(overlay);
        _shell.IsEnabled = false;
        UpdateControllerHints();
        overlay.UpdateLayout();
        HideConsoleFocus();
        if (selectedTile?.Focus() != true) FocusFirst(tiles);
        AnimateOfferCurrencyEntrance(overlay, heading, tiles);
        ScheduleAccessibilityAppearance();
    }

    private void AddOfferCurrencyBackdrop(Grid overlay)
    {
        if (_accessibilitySettings.HighContrast || SystemParameters.HighContrast || _ambientMode == "solid") return;

        if (_ambientMode == "local" && _localBackground.Source is { } localImage)
        {
            overlay.Children.Add(new Image { Source = localImage, Stretch = Stretch.UniformToFill, IsHitTestVisible = false });
        }
        else
        {
            var ambient = new ConsoleAmbientBackground
            {
                StyleId = _ambientStyle,
                ParticleDensity = _ambientVisual.ParticleDensity
            };
            overlay.Children.Add(ambient);
            overlay.Unloaded += (_, _) => ambient.Dispose();
            ambient.SetPlaybackEnabled(MotionEnabled && _accessibilitySettings.AnimateBackground);
        }

        // Keep the text legible over bright wallpapers while retaining the profile's colors.
        var shade = new Border { Opacity = .58, IsHitTestVisible = false };
        shade.SetResourceReference(Border.BackgroundProperty, "CanvasBrush");
        overlay.Children.Add(shade);
    }

    private void AnimateOfferCurrencyEntrance(Grid overlay, FrameworkElement heading, UniformGrid tiles)
    {
        if (!MotionEnabled) return;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        overlay.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(240))
        {
            EasingFunction = ease, FillBehavior = FillBehavior.Stop
        });
        Rise(heading, 0);
        var index = 0;
        foreach (var tile in tiles.Children.OfType<Button>())
        {
            var delay = 55 + index++ * 24;
            tile.Opacity = 0;
            tile.BeginAnimation(OpacityProperty, Reveal(delay, 0, 1));
            Rise((FrameworkElement)tile.Content, delay);
        }

        DoubleAnimation Reveal(int delay, double from, double to) => new(from, to, TimeSpan.FromMilliseconds(270))
        {
            BeginTime = TimeSpan.FromMilliseconds(delay), EasingFunction = ease, FillBehavior = FillBehavior.HoldEnd
        };

        void Rise(FrameworkElement element, int delay)
        {
            var slide = new TranslateTransform(0, 14);
            element.RenderTransform = slide;
            slide.BeginAnimation(TranslateTransform.YProperty, Reveal(delay, 14, 0));
        }
    }

    private void CloseControllerOfferCurrencyPicker(string? country = null)
    {
        if (_modal is not Grid { Tag: OfferCurrencyPicker { IsClosing: false } picker } overlay) return;
        if (!MotionEnabled)
        {
            Finish();
            return;
        }

        picker.IsClosing = true;
        overlay.IsHitTestVisible = false;
        HideConsoleFocus();
        var fade = new DoubleAnimation(overlay.Opacity, 0, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut }
        };
        fade.Completed += (_, _) => Finish();
        overlay.BeginAnimation(OpacityProperty, fade);

        void Finish()
        {
            if (_closed || !ReferenceEquals(_modal, overlay)) return;
            Dismiss();
            UpdateControllerHints();
            if (country is not null) SelectControllerOfferCurrency(country);
        }
    }

    private void SelectControllerOfferCurrency(string country)
    {
        if (country == _vm.SelectedOfferCountry) return;

        _storeItems = [];
        _storeSnapshot = null;
        _storeSelectedItem = null;
        _storePendingOfferKey = null;
        _storeReturnShelfKey = null;
        _storeReturnFocusKey = OfferCurrencyButtonTag;
        if (_storeRoute == ControllerStoreRoute.Detail) _storeRoute = ControllerStoreRoute.Browse;
        _storeScroller.ScrollToTop();
        StopStoreOfferTrailer();
        UpdateControllerStorePreview(null);
        _vm.SelectedOfferCountry = country;
        RenderControllerStore();
    }

    private bool HandleOfferCurrencyGridInput(ControllerAction action, FrameworkElement? focused)
    {
        if (_modal?.Tag is not OfferCurrencyPicker picker || focused is not Button tile
            || action is not (ControllerAction.Left or ControllerAction.Right or ControllerAction.Up or ControllerAction.Down)) return false;
        var tiles = picker.Tiles;
        var index = tiles.Children.IndexOf(tile);
        if (index < 0) return false;
        var columns = tiles.Columns;
        var next = action switch
        {
            ControllerAction.Left when index % columns > 0 => index - 1,
            ControllerAction.Right when index % columns < columns - 1 => index + 1,
            ControllerAction.Up => index - columns,
            ControllerAction.Down => index + columns,
            _ => -1
        };
        if (next >= 0 && next < tiles.Children.Count && tiles.Children[next] is Button target) target.Focus();
        return true;
    }
}

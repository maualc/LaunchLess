using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Navigation;

namespace LaunchLess.Desktop.Views;

public partial class DesktopOffersView : UserControl
{
    internal MainWindow? OwnerWindow { get; set; }

    private MainWindow? HostWindow => OwnerWindow ?? Window.GetWindow(this) as MainWindow;

    public DesktopOffersView()
    {
        InitializeComponent();
    }

    private void CloseOfferWishlist_Click(object sender, RoutedEventArgs e) => HostWindow?.CloseOfferWishlist_Click(sender, e);
    private void FeaturedNext_Click(object sender, RoutedEventArgs e) => HostWindow?.FeaturedNext_Click(sender, e);
    private void FeaturedPrevious_Click(object sender, RoutedEventArgs e) => HostWindow?.FeaturedPrevious_Click(sender, e);
    private void FeaturedScreenshot_Click(object sender, RoutedEventArgs e) => HostWindow?.FeaturedScreenshot_Click(sender, e);
    private void FeaturedScreenshot_Entered(object sender, RoutedEventArgs e) => HostWindow?.FeaturedScreenshot_Entered(sender, e);
    private void FeaturedScreenshot_Left(object sender, RoutedEventArgs e) => HostWindow?.FeaturedScreenshot_Left(sender, e);
    private void OffersContentScroller_ScrollChanged(object sender, ScrollChangedEventArgs e) => HostWindow?.OffersContentScroller_ScrollChanged(sender, e);
    private void OffersContentScroller_SizeChanged(object sender, SizeChangedEventArgs e) => HostWindow?.OffersContentScroller_SizeChanged(sender, e);
    private void OffersFeaturedCarousel_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e) => HostWindow?.OffersFeaturedCarousel_IsVisibleChanged(sender, e);
    private void OffersHero_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) => HostWindow?.OffersHero_GotKeyboardFocus(sender, e);
    private void OffersHero_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) => HostWindow?.OffersHero_LostKeyboardFocus(sender, e);
    private void OffersHero_MouseEnter(object sender, MouseEventArgs e) => HostWindow?.OffersHero_MouseEnter(sender, e);
    private void OffersHero_MouseLeave(object sender, MouseEventArgs e) => HostWindow?.OffersHero_MouseLeave(sender, e);
    private void OfferWishlist_KeyDown(object sender, System.Windows.Input.KeyEventArgs e) => HostWindow?.OfferWishlist_KeyDown(sender, e);
    private void OpenLinkedOfferGame_Click(object sender, RoutedEventArgs e) => HostWindow?.OpenLinkedOfferGame_Click(sender, e);
    private void OpenOffer_Click(object sender, RoutedEventArgs e) => HostWindow?.OpenOffer_Click(sender, e);
    private void OpenOfferWishlist_Click(object sender, RoutedEventArgs e) => HostWindow?.OpenOfferWishlist_Click(sender, e);
}

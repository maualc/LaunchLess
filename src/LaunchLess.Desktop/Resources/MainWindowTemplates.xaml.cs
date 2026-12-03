using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Navigation;

namespace LaunchLess.Desktop.Resources;

public partial class MainWindowTemplates : ResourceDictionary
{
    public MainWindowTemplates()
    {
        InitializeComponent();
    }

    private static MainWindow? FindMainWindow(object sender)
    {
        if (sender is DependencyObject dependency)
        {
            if (Window.GetWindow(dependency) is MainWindow window)
                return window;

            var current = dependency;
            while (current is not null)
            {
                if (current is MainWindow mainWindow)
                    return mainWindow;

                current = LogicalTreeHelper.GetParent(current)
                    ?? (current is Visual or Visual3D ? VisualTreeHelper.GetParent(current) : null);
            }
        }

        return Application.Current?.MainWindow as MainWindow;
    }

    private void CancelRemoveImportedGames_Click(object sender, RoutedEventArgs e) => FindMainWindow(sender)?.CancelRemoveImportedGames_Click(sender, e);
    private void ChangeConnectionAccount_Click(object sender, RoutedEventArgs e) => FindMainWindow(sender)?.ChangeConnectionAccount_Click(sender, e);
    private void ClearOffersSearchField_Click(object sender, RoutedEventArgs e) => FindMainWindow(sender)?.ClearOffersSearchField_Click(sender, e);
    private void ConfigureOfferWatch_Click(object sender, RoutedEventArgs e) => FindMainWindow(sender)?.ConfigureOfferWatch_Click(sender, e);
    private void ConfirmRemoveImportedGames_Click(object sender, RoutedEventArgs e) => FindMainWindow(sender)?.ConfirmRemoveImportedGames_Click(sender, e);
    private void ConnectEpicWithCode_Click(object sender, RoutedEventArgs e) => FindMainWindow(sender)?.ConnectEpicWithCode_Click(sender, e);
    private void ConnectGogDownloads_Click(object sender, RoutedEventArgs e) => FindMainWindow(sender)?.ConnectGogDownloads_Click(sender, e);
    private void ConnectionDisconnect_Click(object sender, RoutedEventArgs e) => FindMainWindow(sender)?.ConnectionDisconnect_Click(sender, e);
    private void ConnectionPrimaryAction_Click(object sender, RoutedEventArgs e) => FindMainWindow(sender)?.ConnectionPrimaryAction_Click(sender, e);
    private void DesktopFriendRow_Click(object sender, RoutedEventArgs e) => FindMainWindow(sender)?.DesktopFriendRow_Click(sender, e);
    private void DesktopFriendRow_ContextMenuOpening(object sender, ContextMenuEventArgs e) => FindMainWindow(sender)?.DesktopFriendRow_ContextMenuOpening(sender, e);
    private void GameCover_MouseEnter(object sender, MouseEventArgs e) => FindMainWindow(sender)?.GameCover_MouseEnter(sender, e);
    private void GameCover_MouseLeave(object sender, MouseEventArgs e) => FindMainWindow(sender)?.GameCover_MouseLeave(sender, e);
    private void GameCoverImage_Failed(object sender, ExceptionRoutedEventArgs e) => FindMainWindow(sender)?.GameCoverImage_Failed(sender, e);
    private void LibraryCard_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e) => FindMainWindow(sender)?.LibraryCard_PreviewMouseLeftButtonDown(sender, e);
    private void LibraryCoverDownload_Click(object sender, RoutedEventArgs e) => FindMainWindow(sender)?.LibraryCoverDownload_Click(sender, e);
    private void LibraryCoverDownload_ToolTipOpening(object sender, ToolTipEventArgs e) => FindMainWindow(sender)?.LibraryCoverDownload_ToolTipOpening(sender, e);
    private void LibraryListGameMenu_Click(object sender, RoutedEventArgs e) => FindMainWindow(sender)?.LibraryListGameMenu_Click(sender, e);
    private void LinkOffer_Click(object sender, RoutedEventArgs e) => FindMainWindow(sender)?.LinkOffer_Click(sender, e);
    private void OfferStoreShelf_SizeChanged(object sender, SizeChangedEventArgs e) => FindMainWindow(sender)?.OfferStoreShelf_SizeChanged(sender, e);
    private void OpenLinkedOfferGame_Click(object sender, RoutedEventArgs e) => FindMainWindow(sender)?.OpenLinkedOfferGame_Click(sender, e);
    private void OpenOffer_Click(object sender, RoutedEventArgs e) => FindMainWindow(sender)?.OpenOffer_Click(sender, e);
    private void OpenSteamKeyPage_Click(object sender, RequestNavigateEventArgs e) => FindMainWindow(sender)?.OpenSteamKeyPage_Click(sender, e);
    private void RemoveImportedGames_Click(object sender, RoutedEventArgs e) => FindMainWindow(sender)?.RemoveImportedGames_Click(sender, e);
    private void RemoveOfferWishlistItem_Click(object sender, RoutedEventArgs e) => FindMainWindow(sender)?.RemoveOfferWishlistItem_Click(sender, e);
    private void SidebarGame_ContextMenuOpening(object sender, ContextMenuEventArgs e) => FindMainWindow(sender)?.SidebarGame_ContextMenuOpening(sender, e);
    private void SyncSteam_Click(object sender, RoutedEventArgs e) => FindMainWindow(sender)?.SyncSteam_Click(sender, e);
}

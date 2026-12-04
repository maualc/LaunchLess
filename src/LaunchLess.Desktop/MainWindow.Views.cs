using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;

namespace LaunchLess.Desktop;

public partial class MainWindow
{
    private void AttachSubViews()
    {
        if (Application.Current?.Resources["ProfileRowButton"] is { } profileRowStyle)
            Resources["ProfileRowButton"] = profileRowStyle;
        DesktopProfileViewHost.OwnerWindow = this;
        DesktopSettingsViewHost.OwnerWindow = this;
        DesktopConnectionsViewHost.OwnerWindow = this;
        DesktopOffersViewHost.OwnerWindow = this;
        MirrorSubViewNames(
            DesktopProfileViewHost,
            DesktopSettingsViewHost,
            DesktopConnectionsViewHost,
            DesktopOffersViewHost);
    }

    private void MirrorSubViewNames(params FrameworkElement[] views)
    {
        foreach (var view in views)
        {
            if (NameScope.GetNameScope(view) is IEnumerable<KeyValuePair<string, object>> scope)
            {
                foreach (var (name, element) in scope)
                {
                    if (FindName(name) is null)
                        RegisterName(name, element);
                }
            }
        }
    }

    internal Grid ProfileEditorHost => DesktopProfileViewHost.ProfileEditorHost;
    internal ScrollViewer ProfileStatsView => DesktopProfileViewHost.ProfileStatsView;
    internal Grid ProfileHeroAvatarHost => DesktopProfileViewHost.ProfileHeroAvatarHost;
    internal ScrollViewer SettingsScroll => DesktopSettingsViewHost.SettingsScroll;
    internal StackPanel SettingsCategoryPages => DesktopSettingsViewHost.SettingsCategoryPages;
    internal LaunchLess.Desktop.Presentation.InternetSpeedTestView DesktopSpeedTestView => DesktopSettingsViewHost.DesktopSpeedTestView;
    internal CheckBox NotifyDownloadsFailedToggle => DesktopSettingsViewHost.NotifyDownloadsFailedToggle;
    internal CheckBox NotifyDownloadsCompletedToggle => DesktopSettingsViewHost.NotifyDownloadsCompletedToggle;
    internal CheckBox NotifyPriceAlertsToggle => DesktopSettingsViewHost.NotifyPriceAlertsToggle;
    internal CheckBox NotifyReconnectToggle => DesktopSettingsViewHost.NotifyReconnectToggle;
    internal CheckBox NotifySoundToggle => DesktopSettingsViewHost.NotifySoundToggle;
    internal CheckBox NotifySessionSummaryToggle => DesktopSettingsViewHost.NotifySessionSummaryToggle;
    internal CheckBox ConsoleAnimateBackgroundToggle => DesktopSettingsViewHost.ConsoleAnimateBackgroundToggle;
    internal CheckBox ConsoleEntryAnimationToggle => DesktopSettingsViewHost.ConsoleEntryAnimationToggle;
    internal CheckBox ConsoleFocusCoverZoomToggle => DesktopSettingsViewHost.ConsoleFocusCoverZoomToggle;
    internal CheckBox ConsoleReducedMotionToggle => DesktopSettingsViewHost.ConsoleReducedMotionToggle;
    internal CheckBox ConsoleFocusTransitionToggle => DesktopSettingsViewHost.ConsoleFocusTransitionToggle;
    internal CheckBox ConsoleStrongFocusToggle => DesktopSettingsViewHost.ConsoleStrongFocusToggle;
    internal ComboBox ConsoleFocusColorCombo => DesktopSettingsViewHost.ConsoleFocusColorCombo;
    internal ComboBox ConsoleFocusStyleCombo => DesktopSettingsViewHost.ConsoleFocusStyleCombo;
    internal CheckBox ConsoleHighContrastToggle => DesktopSettingsViewHost.ConsoleHighContrastToggle;
    internal CheckBox ConsoleBoldTextToggle => DesktopSettingsViewHost.ConsoleBoldTextToggle;
    internal ComboBox ConsoleTextScaleCombo => DesktopSettingsViewHost.ConsoleTextScaleCombo;
    internal CheckBox DesktopStrongFocusToggle => DesktopSettingsViewHost.DesktopStrongFocusToggle;
    internal CheckBox DesktopBoldTextToggle => DesktopSettingsViewHost.DesktopBoldTextToggle;
    internal ComboBox DesktopTextScaleCombo => DesktopSettingsViewHost.DesktopTextScaleCombo;
    internal CheckBox DesktopHighContrastToggle => DesktopSettingsViewHost.DesktopHighContrastToggle;
    internal ComboBox NavigationRepeatCombo => DesktopSettingsViewHost.NavigationRepeatCombo;
    internal ComboBox ControllerLabelsCombo => DesktopSettingsViewHost.ControllerLabelsCombo;
    internal ComboBox ConsoleDisplayMonitorCombo => DesktopSettingsViewHost.ConsoleDisplayMonitorCombo;
    internal ComboBox LaunchWindowBehaviorCombo => DesktopSettingsViewHost.LaunchWindowBehaviorCombo;
    internal ComboBox AutoHdrModeCombo => DesktopSettingsViewHost.AutoHdrModeCombo;
    internal CheckBox PerformanceHudEnabledToggle => DesktopSettingsViewHost.PerformanceHudEnabledToggle;
    internal ComboBox PerformanceHudPositionCombo => DesktopSettingsViewHost.PerformanceHudPositionCombo;
    internal ComboBox PerformanceHudDetailCombo => DesktopSettingsViewHost.PerformanceHudDetailCombo;
    internal CheckBox ConsoleStartupToggle => DesktopSettingsViewHost.ConsoleStartupToggle;
    internal TextBox InstallFolderInput => DesktopSettingsViewHost.InstallFolderInput;
    internal System.Windows.Shapes.Path StorageRefreshIcon => DesktopSettingsViewHost.StorageRefreshIcon;
    internal ComboBox StorageDriveCombo => DesktopSettingsViewHost.StorageDriveCombo;
    internal TextBlock StorageStatusText => DesktopSettingsViewHost.StorageStatusText;
    internal ProgressBar StorageScanProgress => DesktopSettingsViewHost.StorageScanProgress;
    internal CheckBox FriendsNotificationsToggle => DesktopSettingsViewHost.FriendsNotificationsToggle;
    internal StackPanel NewsFeedSettingsPanel => DesktopSettingsViewHost.NewsFeedSettingsPanel;
    internal ItemsControl NewsSuggestedFeeds => DesktopSettingsViewHost.NewsSuggestedFeeds;
    internal TextBlock NewsFeedEditStatus => DesktopSettingsViewHost.NewsFeedEditStatus;
    internal Grid NewsFeedEntry => DesktopSettingsViewHost.NewsFeedEntry;
    internal Button NewsFeedAddButton => DesktopSettingsViewHost.NewsFeedAddButton;
    internal TextBox NewsFeedAddressInput => DesktopSettingsViewHost.NewsFeedAddressInput;
    internal ItemsControl NewsFollowedFeeds => DesktopSettingsViewHost.NewsFollowedFeeds;
    internal TextBlock NewsFeedCount => DesktopSettingsViewHost.NewsFeedCount;
    internal ItemsControl MediaJobsList => DesktopSettingsViewHost.MediaJobsList;
    internal TextBlock MediaJobsEmptyText => DesktopSettingsViewHost.MediaJobsEmptyText;
    internal TextBlock YouTubeKeyStatus => DesktopSettingsViewHost.YouTubeKeyStatus;
    internal PasswordBox YouTubeApiKeyInput => DesktopSettingsViewHost.YouTubeApiKeyInput;
    internal TextBlock YouTubeConsentStatus => DesktopSettingsViewHost.YouTubeConsentStatus;
    internal TextBlock MediaRelocationStatus => DesktopSettingsViewHost.MediaRelocationStatus;
    internal Button CancelMediaCopyButton => DesktopSettingsViewHost.CancelMediaCopyButton;
    internal TextBox MediaFolderInput => DesktopSettingsViewHost.MediaFolderInput;
    internal Button ChangeMediaRootButton => DesktopSettingsViewHost.ChangeMediaRootButton;
    internal Button CopyExistingMediaButton => DesktopSettingsViewHost.CopyExistingMediaButton;
    internal TextBlock MediaFolderDescription => DesktopSettingsViewHost.MediaFolderDescription;
    internal TextBlock MediaStorageUsageText => DesktopSettingsViewHost.MediaStorageUsageText;
    internal ComboBox GogContentLanguageCombo => DesktopSettingsViewHost.GogContentLanguageCombo;
    internal PasswordBox IsThereAnyDealApiKeyInput => DesktopSettingsViewHost.IsThereAnyDealApiKeyInput;
    internal CheckBox SyncPauseToggle => DesktopSettingsViewHost.SyncPauseToggle;
    internal ComboBox SyncIntervalCombo => DesktopSettingsViewHost.SyncIntervalCombo;
    internal CheckBox AutoSyncToggle => DesktopSettingsViewHost.AutoSyncToggle;
    internal CheckBox LibraryRememberSearchToggle => DesktopSettingsViewHost.LibraryRememberSearchToggle;
    internal CheckBox LibraryRememberFiltersToggle => DesktopSettingsViewHost.LibraryRememberFiltersToggle;
    internal ComboBox LibraryViewOnOpenCombo => DesktopSettingsViewHost.LibraryViewOnOpenCombo;
    internal ComboBox LibraryHomeStartCombo => DesktopSettingsViewHost.LibraryHomeStartCombo;
    internal ComboBox SavedLibraryPresentationCombo => DesktopSettingsViewHost.SavedLibraryPresentationCombo;
    internal ComboBox LibraryPresentationPresetCombo => DesktopSettingsViewHost.LibraryPresentationPresetCombo;
    internal StackPanel AppearancePalettePanel => DesktopSettingsViewHost.AppearancePalettePanel;
    internal ComboBox DesktopSidebarContentModeCombo => DesktopSettingsViewHost.DesktopSidebarContentModeCombo;
    internal TextBlock AppUpdateStatusText => DesktopSettingsViewHost.AppUpdateStatusText;
    internal Button InstallPendingUpdateButton => DesktopSettingsViewHost.InstallPendingUpdateButton;
    internal Button CheckUpdatesNowButton => DesktopSettingsViewHost.CheckUpdatesNowButton;
    internal CheckBox UpdateCheckOnStartupToggle => DesktopSettingsViewHost.UpdateCheckOnStartupToggle;
    internal StackPanel AutoCloseClientsOptionsPanel => DesktopSettingsViewHost.AutoCloseClientsOptionsPanel;
    internal CheckBox AutoCloseItchToggle => DesktopSettingsViewHost.AutoCloseItchToggle;
    internal CheckBox AutoCloseXboxToggle => DesktopSettingsViewHost.AutoCloseXboxToggle;
    internal CheckBox AutoCloseRockstarToggle => DesktopSettingsViewHost.AutoCloseRockstarToggle;
    internal CheckBox AutoCloseBattleNetToggle => DesktopSettingsViewHost.AutoCloseBattleNetToggle;
    internal CheckBox AutoCloseUbisoftToggle => DesktopSettingsViewHost.AutoCloseUbisoftToggle;
    internal CheckBox AutoCloseEaToggle => DesktopSettingsViewHost.AutoCloseEaToggle;
    internal CheckBox AutoCloseGogToggle => DesktopSettingsViewHost.AutoCloseGogToggle;
    internal CheckBox AutoCloseEpicToggle => DesktopSettingsViewHost.AutoCloseEpicToggle;
    internal CheckBox AutoCloseSteamToggle => DesktopSettingsViewHost.AutoCloseSteamToggle;
    internal ComboBox AutoCloseClientsDelayCombo => DesktopSettingsViewHost.AutoCloseClientsDelayCombo;
    internal ComboBox AutoCloseClientsModeCombo => DesktopSettingsViewHost.AutoCloseClientsModeCombo;
    internal CheckBox LaunchAudioReadinessToggle => DesktopSettingsViewHost.LaunchAudioReadinessToggle;
    internal CheckBox CloseToTrayToggle => DesktopSettingsViewHost.CloseToTrayToggle;
    internal CheckBox StartInTrayToggle => DesktopSettingsViewHost.StartInTrayToggle;
    internal CheckBox StartWithWindowsToggle => DesktopSettingsViewHost.StartWithWindowsToggle;
    internal ComboBox LanguageCombo => DesktopSettingsViewHost.LanguageCombo;
    internal TextBlock GameOverlayShortcutStatus => DesktopSettingsViewHost.GameOverlayShortcutStatus;
    internal Button GameOverlayShortcutButton => DesktopSettingsViewHost.GameOverlayShortcutButton;
    internal CheckBox GameOverlayEnabledToggle => DesktopSettingsViewHost.GameOverlayEnabledToggle;
    internal ListBox SettingsCategoryList => DesktopSettingsViewHost.SettingsCategoryList;
    internal ScrollViewer ConnectionsScroll => DesktopConnectionsViewHost.ConnectionsScroll;
    internal TextBox OfferWishlistSearchInput => DesktopOffersViewHost.OfferWishlistSearchInput;
    internal ScrollViewer OffersContentScroller => DesktopOffersViewHost.OffersContentScroller;
    internal Grid OffersCatalogSection => DesktopOffersViewHost.OffersCatalogSection;
    internal TextBlock OffersCatalogHeading => DesktopOffersViewHost.OffersCatalogHeading;
    internal ContentControl FreeOfferShelfHost => DesktopOffersViewHost.FreeOfferShelfHost;
    internal ContentControl HighDiscountOfferShelfHost => DesktopOffersViewHost.HighDiscountOfferShelfHost;
    internal ItemsControl OfferStoreShelvesList => DesktopOffersViewHost.OfferStoreShelvesList;
    internal ContentControl PopularOfferShelfHost => DesktopOffersViewHost.PopularOfferShelfHost;
    internal StackPanel OffersFeaturedCarousel => DesktopOffersViewHost.OffersFeaturedCarousel;
    internal Grid OffersHero => DesktopOffersViewHost.OffersHero;
    internal Button FeaturedNextButton => DesktopOffersViewHost.FeaturedNextButton;
    internal LaunchLess.Desktop.Presentation.OfferArtworkImage FeaturedNextArtwork => DesktopOffersViewHost.FeaturedNextArtwork;
    internal Button FeaturedPreviousButton => DesktopOffersViewHost.FeaturedPreviousButton;
    internal LaunchLess.Desktop.Presentation.OfferArtworkImage FeaturedPreviousArtwork => DesktopOffersViewHost.FeaturedPreviousArtwork;
    internal Grid FeaturedScreenshotLayerA => DesktopOffersViewHost.FeaturedScreenshotLayerA;
    internal Grid FeaturedScreenshotLayerB => DesktopOffersViewHost.FeaturedScreenshotLayerB;
    internal LaunchLess.Desktop.Presentation.OfferArtworkImage FeaturedScreenshotImageA => DesktopOffersViewHost.FeaturedScreenshotImageA;
    internal LaunchLess.Desktop.Presentation.OfferArtworkImage FeaturedScreenshotImageB => DesktopOffersViewHost.FeaturedScreenshotImageB;
    internal ColumnDefinition FeaturedNextColumn => DesktopOffersViewHost.FeaturedNextColumn;
    internal ColumnDefinition FeaturedDetailsColumn => DesktopOffersViewHost.FeaturedDetailsColumn;
    internal ColumnDefinition FeaturedPreviousColumn => DesktopOffersViewHost.FeaturedPreviousColumn;
    internal Button OfferWishlistButton => DesktopOffersViewHost.OfferWishlistButton;
    internal TextBox OfferSearchInput => DesktopOffersViewHost.OfferSearchInput;
}

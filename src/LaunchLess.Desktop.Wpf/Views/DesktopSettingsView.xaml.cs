using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Navigation;

namespace LaunchLess.Desktop.Views;

public partial class DesktopSettingsView : UserControl
{
    internal MainWindow? OwnerWindow { get; set; }

    private MainWindow? HostWindow => OwnerWindow ?? Window.GetWindow(this) as MainWindow;

    private void QuickResumeToggle_Changed(object sender, RoutedEventArgs e) => HostWindow?.QuickResumeToggle_Changed(sender, e);
    private void LaunchWindowBehavior_SelectionChanged(object sender, SelectionChangedEventArgs e) => HostWindow?.LaunchWindowBehavior_SelectionChanged(sender, e);
    private void AutoHdrMode_SelectionChanged(object sender, SelectionChangedEventArgs e) => HostWindow?.AutoHdrMode_SelectionChanged(sender, e);
    private void ConsoleDisplayMonitor_SelectionChanged(object sender, SelectionChangedEventArgs e) => HostWindow?.ConsoleDisplayMonitor_SelectionChanged(sender, e);
    private void PerformanceHudSetting_Changed(object sender, RoutedEventArgs e) => HostWindow?.PerformanceHudSetting_Changed(sender, e);
    private void PortableCopy_Click(object sender, RoutedEventArgs e) => HostWindow?.PortableCopy_Click(sender, e);
    private void PortableCopyCancel_Click(object sender, RoutedEventArgs e) => HostWindow?.PortableCopyCancel_Click(sender, e);
    private void InstallPluginPackage_Click(object sender, RoutedEventArgs e) => HostWindow?.InstallPluginPackage_Click(sender, e);
    private void InstallPluginFolder_Click(object sender, RoutedEventArgs e) => HostWindow?.InstallPluginFolder_Click(sender, e);
    private void OpenPluginsFolder_Click(object sender, RoutedEventArgs e) => HostWindow?.OpenPluginsFolder_Click(sender, e);
    private void ReloadPlugins_Click(object sender, RoutedEventArgs e) => HostWindow?.ReloadPlugins_Click(sender, e);
    private void PluginsExitSafeModeDisableSuspects_Click(object sender, RoutedEventArgs e) => HostWindow?.PluginsExitSafeModeDisableSuspects_Click(sender, e);
    private void PluginsExitSafeModeResumeAll_Click(object sender, RoutedEventArgs e) => HostWindow?.PluginsExitSafeModeResumeAll_Click(sender, e);

    public DesktopSettingsView()
    {
        InitializeComponent();
    }

    private void AddNewsFeed_Click(object sender, RoutedEventArgs e) => HostWindow?.AddNewsFeed_Click(sender, e);
    private void AudioAddMusicFiles_Click(object sender, RoutedEventArgs e) => HostWindow?.AudioAddMusicFiles_Click(sender, e);
    private void AudioEditMusicTrackName_Click(object sender, RoutedEventArgs e) => HostWindow?.AudioEditMusicTrackName_Click(sender, e);
    private void AudioRemoveMusicTrack_Click(object sender, RoutedEventArgs e) => HostWindow?.AudioRemoveMusicTrack_Click(sender, e);
    private void AutoCloseClientsDelay_SelectionChanged(object sender, SelectionChangedEventArgs e) => HostWindow?.AutoCloseClientsDelay_SelectionChanged(sender, e);
    private void AutoCloseClientsMode_SelectionChanged(object sender, SelectionChangedEventArgs e) => HostWindow?.AutoCloseClientsMode_SelectionChanged(sender, e);
    private void AutoCloseClientsSetting_Changed(object sender, RoutedEventArgs e) => HostWindow?.AutoCloseClientsSetting_Changed(sender, e);
    private void AutoSyncToggle_Changed(object sender, RoutedEventArgs e) => HostWindow?.AutoSyncToggle_Changed(sender, e);
    private void CancelMediaCopy_Click(object sender, RoutedEventArgs e) => HostWindow?.CancelMediaCopy_Click(sender, e);
    private void CancelMediaJob_Click(object sender, RoutedEventArgs e) => HostWindow?.CancelMediaJob_Click(sender, e);
    private void ChangeInstallRoot_Click(object sender, RoutedEventArgs e) => HostWindow?.ChangeInstallRoot_Click(sender, e);
    private void ChangeMediaRoot_Click(object sender, RoutedEventArgs e) => HostWindow?.ChangeMediaRoot_Click(sender, e);
    private void CheckUpdatesNow_Click(object sender, RoutedEventArgs e) => HostWindow?.CheckUpdatesNow_Click(sender, e);
    private void ClearMediaCache_Click(object sender, RoutedEventArgs e) => HostWindow?.ClearMediaCache_Click(sender, e);
    private void CloseToTrayToggle_Changed(object sender, RoutedEventArgs e) => HostWindow?.CloseToTrayToggle_Changed(sender, e);
    private void ConsoleAccessibilityCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) => HostWindow?.ConsoleAccessibilityCombo_SelectionChanged(sender, e);
    private void ConsoleAccessibilityToggle_Changed(object sender, RoutedEventArgs e) => HostWindow?.ConsoleAccessibilityToggle_Changed(sender, e);
    private void ConsoleStartupToggle_Changed(object sender, RoutedEventArgs e) => HostWindow?.ConsoleStartupToggle_Changed(sender, e);
    private void ControllerMode_Click(object sender, RoutedEventArgs e) => HostWindow?.ControllerMode_Click(sender, e);
    private void ControllerSettingsCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) => HostWindow?.ControllerSettingsCombo_SelectionChanged(sender, e);
    private void CopyExistingMedia_Click(object sender, RoutedEventArgs e) => HostWindow?.CopyExistingMedia_Click(sender, e);
    private void DeleteLibraryPresentation_Click(object sender, RoutedEventArgs e) => HostWindow?.DeleteLibraryPresentation_Click(sender, e);
    private void DesktopAccessibility_Changed(object sender, RoutedEventArgs e) => HostWindow?.DesktopAccessibility_Changed(sender, e);
    private void DesktopHighContrast_Changed(object sender, RoutedEventArgs e) => HostWindow?.DesktopHighContrast_Changed(sender, e);
    private void DiscordPresenceToggle_Changed(object sender, RoutedEventArgs e) => HostWindow?.DiscordPresenceToggle_Changed(sender, e);
    private void DesktopSidebarContentMode_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e) => HostWindow?.DesktopSidebarContentMode_SelectionChanged(sender, e);
    private void ExportBackup_Click(object sender, RoutedEventArgs e) => HostWindow?.ExportBackup_Click(sender, e);
    private void ExportExchangeJson_Click(object sender, RoutedEventArgs e) => HostWindow?.ExportExchangeJson_Click(sender, e);
    private void OpenExternalLibraryImport_Click(object sender, RoutedEventArgs e) => HostWindow?.OpenExternalLibraryImport_Click(sender, e);
    private void ExportDiagnostics_Click(object sender, RoutedEventArgs e) => HostWindow?.ExportDiagnostics_Click(sender, e);
    private void FriendsForget_Click(object sender, RoutedEventArgs e) => HostWindow?.FriendsForget_Click(sender, e);
    private void FriendsNotifications_Changed(object sender, RoutedEventArgs e) => HostWindow?.FriendsNotifications_Changed(sender, e);
    private void FriendsOpenConnections_Click(object sender, RoutedEventArgs e) => HostWindow?.FriendsOpenConnections_Click(sender, e);
    private void FriendsProviderConnect_Click(object sender, RoutedEventArgs e) => HostWindow?.FriendsProviderConnect_Click(sender, e);
    private void FriendsProviderDisconnect_Click(object sender, RoutedEventArgs e) => HostWindow?.FriendsProviderDisconnect_Click(sender, e);
    private void FriendsProviderEnabled_Click(object sender, RoutedEventArgs e) => HostWindow?.FriendsProviderEnabled_Click(sender, e);
    private void FriendsRestoreHidden_Click(object sender, RoutedEventArgs e) => HostWindow?.FriendsRestoreHidden_Click(sender, e);
    private void GameOverlayEnabled_Changed(object sender, RoutedEventArgs e) => HostWindow?.GameOverlayEnabled_Changed(sender, e);
    private void GameOverlayRestoreShortcut_Click(object sender, RoutedEventArgs e) => HostWindow?.GameOverlayRestoreShortcut_Click(sender, e);
    private void GameOverlayShortcut_Click(object sender, RoutedEventArgs e) => HostWindow?.GameOverlayShortcut_Click(sender, e);
    private void GameOverlayShortcut_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) => HostWindow?.GameOverlayShortcut_LostKeyboardFocus(sender, e);
    private void GameOverlayShortcut_PreviewKeyDown(object sender, KeyEventArgs e) => HostWindow?.GameOverlayShortcut_PreviewKeyDown(sender, e);
    private void GameOverlayShortcut_PreviewKeyUp(object sender, KeyEventArgs e) => HostWindow?.GameOverlayShortcut_PreviewKeyUp(sender, e);
    private void GogContentLanguageCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) => HostWindow?.GogContentLanguageCombo_SelectionChanged(sender, e);
    private void ImportBackup_Click(object sender, RoutedEventArgs e) => HostWindow?.ImportBackup_Click(sender, e);
    private void InstallPendingUpdate_Click(object sender, RoutedEventArgs e) => HostWindow?.InstallPendingUpdate_Click(sender, e);
    private void LanguageCombo_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e) => HostWindow?.LanguageCombo_SelectionChanged(sender, e);
    private void LaunchAudioReadinessToggle_Changed(object sender, RoutedEventArgs e) => HostWindow?.LaunchAudioReadinessToggle_Changed(sender, e);
    private void LibraryPersistence_Changed(object sender, RoutedEventArgs e) => HostWindow?.LibraryPersistence_Changed(sender, e);
    private void LibraryPresentationPreset_SelectionChanged(object sender, SelectionChangedEventArgs e) => HostWindow?.LibraryPresentationPreset_SelectionChanged(sender, e);
    private void ManageConnections_Click(object sender, RoutedEventArgs e) => HostWindow?.ManageConnections_Click(sender, e);
    private void NewsFeedAddressInput_PreviewKeyDown(object sender, KeyEventArgs e) => HostWindow?.NewsFeedAddressInput_PreviewKeyDown(sender, e);
    private void NewsFeedAddressInput_TextChanged(object sender, TextChangedEventArgs e) => HostWindow?.NewsFeedAddressInput_TextChanged(sender, e);
    private void NewsFeedRowAction_Click(object sender, RoutedEventArgs e) => HostWindow?.NewsFeedRowAction_Click(sender, e);
    private void NewsFeedSettingsPanel_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e) => HostWindow?.NewsFeedSettingsPanel_IsVisibleChanged(sender, e);
    private void NotificationToggle_Changed(object sender, RoutedEventArgs e) => HostWindow?.NotificationToggle_Changed(sender, e);
    private void OpenDownloads_Click(object sender, RoutedEventArgs e) => HostWindow?.OpenDownloads_Click(sender, e);
    private void OpenMetadata_Click(object sender, RoutedEventArgs e) => HostWindow?.OpenMetadata_Click(sender, e);
    private void OpenSteamKeyPage_Click(object sender, RequestNavigateEventArgs e) => HostWindow?.OpenSteamKeyPage_Click(sender, e);
    private void RefreshMediaUsage_Click(object sender, RoutedEventArgs e) => HostWindow?.RefreshMediaUsage_Click(sender, e);
    private void RefreshNews_Click(object sender, RoutedEventArgs e) => HostWindow?.RefreshNews_Click(sender, e);
    private void RefreshStorage_Click(object sender, RoutedEventArgs e) => HostWindow?.RefreshStorage_Click(sender, e);
    private void RemoveIsThereAnyDealKey_Click(object sender, RoutedEventArgs e) => HostWindow?.RemoveIsThereAnyDealKey_Click(sender, e);
    private void RenameLibraryPresentation_Click(object sender, RoutedEventArgs e) => HostWindow?.RenameLibraryPresentation_Click(sender, e);
    private void ResetSettings_Click(object sender, RoutedEventArgs e) => HostWindow?.ResetSettings_Click(sender, e);
    private void RetryMediaJob_Click(object sender, RoutedEventArgs e) => HostWindow?.RetryMediaJob_Click(sender, e);
    private void SavedFilters_Click(object sender, RoutedEventArgs e) => HostWindow?.SavedFilters_Click(sender, e);
    private void SavedLibraryPresentation_SelectionChanged(object sender, SelectionChangedEventArgs e) => HostWindow?.SavedLibraryPresentation_SelectionChanged(sender, e);
    private void SaveIsThereAnyDealKey_Click(object sender, RoutedEventArgs e) => HostWindow?.SaveIsThereAnyDealKey_Click(sender, e);
    private void SaveLibraryPresentation_Click(object sender, RoutedEventArgs e) => HostWindow?.SaveLibraryPresentation_Click(sender, e);
    private void SettingsCategoryList_SelectionChanged(object sender, SelectionChangedEventArgs e) => HostWindow?.SettingsCategoryList_SelectionChanged(sender, e);
    private void StartInTrayToggle_Changed(object sender, RoutedEventArgs e) => HostWindow?.StartInTrayToggle_Changed(sender, e);
    private void StartWithWindowsToggle_Changed(object sender, RoutedEventArgs e) => HostWindow?.StartWithWindowsToggle_Changed(sender, e);
    private void SyncIntervalCombo_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e) => HostWindow?.SyncIntervalCombo_SelectionChanged(sender, e);
    private void SyncNow_Click(object sender, RoutedEventArgs e) => HostWindow?.SyncNow_Click(sender, e);
    private void SyncPauseToggle_Changed(object sender, RoutedEventArgs e) => HostWindow?.SyncPauseToggle_Changed(sender, e);
    private void UpdateCheckOnStartupToggle_Changed(object sender, RoutedEventArgs e) => HostWindow?.UpdateCheckOnStartupToggle_Changed(sender, e);
    private void YouTubeBrand_Click(object sender, RoutedEventArgs e) => HostWindow?.YouTubeBrand_Click(sender, e);
    private void YouTubeKeyPanel_Loaded(object sender, RoutedEventArgs e) => HostWindow?.YouTubeKeyPanel_Loaded(sender, e);
    private void YouTubeRemoveKey_Click(object sender, RoutedEventArgs e) => HostWindow?.YouTubeRemoveKey_Click(sender, e);
    private void YouTubeReviewConsent_Click(object sender, RoutedEventArgs e) => HostWindow?.YouTubeReviewConsent_Click(sender, e);
    private void YouTubeRevokeConsent_Click(object sender, RoutedEventArgs e) => HostWindow?.YouTubeRevokeConsent_Click(sender, e);
    private void YouTubeSaveKey_Click(object sender, RoutedEventArgs e) => HostWindow?.YouTubeSaveKey_Click(sender, e);
}

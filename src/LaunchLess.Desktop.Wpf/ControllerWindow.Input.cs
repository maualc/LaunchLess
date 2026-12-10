using System.ComponentModel;
using System.Net.Http;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Documents;
using System.Windows.Threading;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Presentation;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Downloads;
using LaunchLess.Desktop.Services.Media;
using LaunchLess.Desktop.ViewModels;
using Forms = System.Windows.Forms;

namespace LaunchLess.Desktop;

public sealed partial class ControllerWindow
{
    private void DismissAllModals()
    {
        while (_modalStack.Count > 0)
        {
            var (stacked, _) = _modalStack.Pop();
            if (stacked.Tag is Action onStackedDismiss) onStackedDismiss();
            _root.Children.Remove(stacked);
        }
        if (_modal?.Tag is ScreenshotViewerTag) CloseScreenshotViewer(immediate: true);
        Dismiss();
    }

    private void Dismiss()
    {
        CloseInlineSearch();
        if (_modal is null)
        {
            if (_modalStack.Count == 0) _shell.IsEnabled = true;
            return;
        }
        if (_modal.Tag is ScreenshotViewerTag) { CloseScreenshotViewer(); return; }
        if (_modal.Tag is "console-quick-menu") CloseQuickMenuPanel();
        var returningFromSelector = string.Equals(_modal.Tag as string, "console-selector", StringComparison.Ordinal);
        if (_modal.Tag is Action onModalDismiss) onModalDismiss();
        _root.Children.Remove(_modal); _modal = null;
        var target = _returnFocus as FrameworkElement;
        if (returningFromSelector && target is not null) _focusSizeSnapTarget = target;
        if (_modalStack.Count > 0)
        {
            var (parentModal, parentReturnFocus) = _modalStack.Pop();
            _modal = parentModal;
            parentModal.IsEnabled = true;
            _shell.IsEnabled = false;
            _returnFocus = parentReturnFocus;
            if (target is { IsVisible: true, IsEnabled: true } && target.IsDescendantOf(_root) && target.Focus()) return;
            FocusFirst(parentModal);
            return;
        }
        _shell.IsEnabled = true;
        if (_screen == "Capturas") UpdateControllerHints();
        ScheduleConsoleAchievementPreparation();
        _returnFocus = null;
        if (target is { IsVisible: true, IsEnabled: true } && target.IsDescendantOf(_root) && target.Focus()) return;
        RestoreScreenFocusFallback();
    }

    private void RestoreScreenFocusFallback()
    {
        if (_screen == "Navegador")
        {
            if (_browserToolbarMode && _browserAddress.IsVisible) _browserAddress.Focus();
            else FocusCurrentSection();
            return;
        }
        if (_screen == "Tiendas" && _storefrontRoot.IsVisible) { FocusFirst(_storefrontRoot); return; }
        if (_screen == "Ofertas" && _storeRoot.IsVisible) { FocusFirst(_storeRoot); return; }
        // (the first control of Settings is now its search button: go back to the remembered row)
        if (_screen == "Ajustes" && _detail is null && !string.IsNullOrWhiteSpace(_settingsFocusId)) { FocusSettingsElement(_settingsFocusId); return; }
        if (_achievementPage && _achievementBackButton is { IsVisible: true } back) { back.Focus(); return; }
        if (_detailPrimaryButton is { IsVisible: true, IsEnabled: true }) { _detailPrimaryButton.Focus(); return; }
        if (FocusHomeRailSelection()) return;
        var selectedCard = _covers.FirstOrDefault(card => card.Tag is long id && id == _focusedGame && card.IsEnabled && card.IsVisible);
        if (selectedCard is not null) { selectedCard.Focus(); return; }
        FocusFirst(_body);
    }
    private void Back()
    {
        PlayConsoleSound(Services.Media.UiSound.Back);
        if (_modal?.Tag is string modalTag && modalTag is "console-quick-menu" or "console-profile-switcher" or "quick-theme-changer")
        { BackQuickMenu(); return; }
        if (_modal?.Tag is "rare-trophy-detail") { CloseRareTrophy(); return; }
        if (_modal?.Tag is OfferCurrencyPicker) { CloseControllerOfferCurrencyPicker(); return; }
        if (HandleConsoleSteamChatBack()) return;
        if (ExitAvatarCropZoomEditing()) return;
        if (_modal is not null) { Dismiss(); return; }
        if (_screen == "Descargas" && _downloadSelectorOpen) { CloseConsoleDownloadSelection(); return; }
        if (_screen == "Ajustes" && BackSettings()) return;
        if (_screen == "Ofertas") { BackControllerStore(); return; }
        if (_achievementPage)
        {
            _achievementPage = false;
            if (_achievementFromHome) { _detail = null; _restoreHomeAchievementFocus = true; }
            else if (_achievementFromTrophyLibrary) { _detail = null; _restoreTrophyFocus = true; }
            else _restoreDetailAchievementFocus = true;
            _achievementFromHome = false; _achievementFromTrophyLibrary = false;
            Render();
            return;
        }
        if (_detail is not null) { CancelSteamTrailerPreview(stopAnyTrailer: true); _detail = null; Render(); return; }
        if (!string.IsNullOrWhiteSpace(_filter.Search)) { _filter = _filter with { Search = "" }; GoWithFilter("Biblioteca"); return; }
        if (IsHomeTileScreen(_screen)) { BackHomeTilePage(); return; }
        if (_screen != "Inicio") Go("Inicio"); else QuickMenu();
    }
    private void KeyInput(object sender, KeyEventArgs e)
    {
        // F10 and Alt combinations arrive as Key.System; the key itself is in SystemKey.
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        _inputMode.ObserveKey(key);
        if (_loadingScreen is not null)
        {
            if (e.Key == Key.F11) { Close(); e.Handled = true; return; }
            if (_loadingRecovery && e.Key is Key.Up or Key.Down or Key.Return or Key.Escape)
                Input(e.Key switch { Key.Up => ControllerAction.Up, Key.Down => ControllerAction.Down, Key.Escape => ControllerAction.Back, _ => ControllerAction.Confirm });
            e.Handled = !_loadingRecovery || e.Key != Key.Tab;
            return;
        }
        if (HandleConsoleSteamChatKey(e)) return;
        if (_entryOverlay is not null) { e.Handled = true; return; }
        if (ShowingHome && _modal is null && !_consoleProfileSigningIn
            && key is Key.Left or Key.Right or Key.Up or Key.Down or Key.Return or Key.Space
            && !HasUsableConsoleFocus(System.Windows.Input.Keyboard.FocusedElement))
            FocusHomeRailSelection();
        if (_launchOverlay is not null)
        {
            if (e.Key == Key.Escape) { DismissLaunchOverlayByUser(); e.Handled = true; }
            else if (e.Key is not (Key.Tab or Key.Return or Key.Space or Key.Left or Key.Right or Key.Up or Key.Down)) e.Handled = true;
            return;
        }
        if (_modal?.Tag is "rare-trophy-detail" && e.Key is Key.Escape or Key.Back or Key.Return or Key.Space)
        {
            CloseRareTrophy();
            e.Handled = true;
            return;
        }
        if (HandleScreenshotViewerKey(e)) return;
        if (key == Key.M && System.Windows.Input.Keyboard.Modifiers == ModifierKeys.None && CanToggleHomeTrailerAudio)
        {
            if (!e.IsRepeat) ToggleHomeTrailerAudio();
            e.Handled = true;
            return;
        }
        if (_screen == SurpriseScreen && _modal is null && e.Key is Key.Return or Key.Space && SkipSurpriseSpin())
        { e.Handled = true; return; }
        if (_modal is ConsoleVirtualKeyboard { Tag: NewsFeedKeyboardTag } && HandleNewsFeedKeyboardKey(e)) return;
        if (_modal is ConsoleVirtualKeyboard { Tag: FriendNicknameKeyboardTag } && HandleFriendNicknameKeyboardKey(e)) return;
        if (_modal is null && e.Key is Key.Return or Key.Space
            && System.Windows.Input.Keyboard.FocusedElement is FrameworkElement shot && OpenScreenshotFromCard(shot))
        { e.Handled = true; return; }
        if (_searchOpen && HandleInlineSearchKey(e)) return;
        if (_achievementPage && _modal is null && e.Key is Key.Return or Key.Space
            && TryOpenAchievementDetail(System.Windows.Input.Keyboard.FocusedElement as FrameworkElement))
        {
            e.Handled = true;
            return;
        }
        if (_achievementPage && _modal is null && e.Key is Key.Up or Key.Down or Key.Left or Key.Right)
        {
            Input(e.Key switch { Key.Up => ControllerAction.Up, Key.Down => ControllerAction.Down,
                Key.Left => ControllerAction.Left, _ => ControllerAction.Right });
            e.Handled = true;
            return;
        }
        if (_screen == "Tiendas" && _modal is null) { if (e.Key == Key.F11) { Close(); e.Handled = true; } return; }
        if (_screen == "Navegador" && _modal is null && HandleBrowserPhysicalKey(e)) return;
        if (HandleQuickMusicPreviewKeyDown(e)) return;
        if (_modal?.Tag is "console-quick-menu" && _quickMenuPanel == QuickMenuPanel.Sound
            && System.Windows.Input.Keyboard.FocusedElement is { } audioControl
            && (ReferenceEquals(audioControl, _quickAudioVolumeSlider)
                || ReferenceEquals(audioControl, _quickAudioOutputSelector) && _quickAudioOutputSelector is { IsDropDownOpen: false })
            && e.Key is Key.Up or Key.Down or Key.Left or Key.Right or Key.Return or Key.Space)
        {
            Input(e.Key switch { Key.Up => ControllerAction.Up, Key.Down => ControllerAction.Down,
                Key.Left => ControllerAction.Left, Key.Right => ControllerAction.Right, _ => ControllerAction.Confirm });
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Up && System.Windows.Input.Keyboard.FocusedElement is FrameworkElement screenshot
            && ReturnHomeScreenshotFocusToActions(screenshot))
        { e.Handled = true; return; }
        if (e.Key is Key.Left or Key.Right && System.Windows.Input.Keyboard.FocusedElement is FrameworkElement screenshotCard
            && MoveHomeScreenshotFocus(screenshotCard, e.Key == Key.Right))
        { e.Handled = true; return; }
        if (_modal is null && e.Key is Key.Up or Key.Down or Key.Left or Key.Right
            && System.Windows.Input.Keyboard.FocusedElement is FrameworkElement pageItem
            && (GamePageActive && _gameBands.Any(band => band.Items.Contains(pageItem)) || IsStoreDetailBandItem(pageItem)))
        {
            Input(e.Key switch { Key.Up => ControllerAction.Up, Key.Down => ControllerAction.Down, Key.Left => ControllerAction.Left, _ => ControllerAction.Right });
            e.Handled = true; return;
        }
        if (System.Windows.Input.Keyboard.FocusedElement is FrameworkElement zoomTarget
            && ReferenceEquals(zoomTarget, _avatarCropZoomSlider)
            && e.Key is Key.Up or Key.Down or Key.Left or Key.Right or Key.Return or Key.Space)
        {
            Input(e.Key switch
            {
                Key.Up => ControllerAction.Up,
                Key.Down => ControllerAction.Down,
                Key.Left => ControllerAction.Left,
                Key.Right => ControllerAction.Right,
                _ => ControllerAction.Confirm
            });
            e.Handled = true;
            return;
        }
        if (System.Windows.Input.Keyboard.FocusedElement is FrameworkElement arrowTarget
            && (arrowTarget is Button || _screen == "Ajustes" && _modal is null && arrowTarget is Slider)
            && e.Key is Key.Up or Key.Down or Key.Left or Key.Right)
        {
            Input(e.Key switch { Key.Up => ControllerAction.Up, Key.Down => ControllerAction.Down, Key.Left => ControllerAction.Left, _ => ControllerAction.Right }); e.Handled = true; return;
        }
        if (key == Key.F11) { Close(); e.Handled = true; return; }
        if (key == Key.Escape) { Back(); e.Handled = true; return; }
        var modifiers = System.Windows.Input.Keyboard.Modifiers;
        if (_modal is null && ConsoleKeyMap.Translate(key, modifiers) is { } mapped
            && !ConsoleKeyMap.BelongsToFocusedSurface(key, System.Windows.Input.Keyboard.FocusedElement is TextBox, _screen == "Navegador"))
        {
            if (mapped == ControllerAction.Back) Back(); else Input(mapped);
            e.Handled = true; return;
        }
        if (key == Key.F10) { QuickMenu(); e.Handled = true; return; }
        if (key == Key.F && modifiers == ModifierKeys.Control) { Search(); e.Handled = true; }
    }
    private void Input(ControllerAction action)
    {
        if (TakeActionForIdleScreen(action)) return;
        if (_modal?.Tag is OfferCurrencyPicker { IsClosing: true }) return;
        if (action is ControllerAction.Up or ControllerAction.Down or ControllerAction.Left or ControllerAction.Right) MarkDirectionalInput();
        else if (action == ControllerAction.Back && _loadingScreen is null) PlayConsoleSound(Services.Media.UiSound.Back);
        if (_loadingScreen is not null)
        {
            if (_loadingRecovery)
            {
                var buttons = Descendants(_loadingScreen).OfType<Button>().ToArray();
                var recoveryFocus = System.Windows.Input.Keyboard.FocusedElement as Button;
                if (action == ControllerAction.Back) { Close(); return; }
                if (action == ControllerAction.Confirm) { recoveryFocus?.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent)); return; }
                if (buttons.Length > 0 && action is ControllerAction.Up or ControllerAction.Down or ControllerAction.Left or ControllerAction.Right)
                {
                    var index = Array.IndexOf(buttons, recoveryFocus);
                    var step = action is ControllerAction.Up or ControllerAction.Left ? -1 : 1;
                    buttons[(index + step + buttons.Length) % buttons.Length].Focus();
                }
            }
            return;
        }
        if (_modal?.Tag is "rare-trophy-detail")
        {
            if (action is ControllerAction.Confirm or ControllerAction.Back or ControllerAction.Context or ControllerAction.Search)
                CloseRareTrophy();
            return;
        }
        if (_modal?.Tag is ScreenshotViewerTag) { HandleScreenshotViewerInput(action); return; }
        if (_gameSaveWindow is { IsVisible: true }) { HandleGameSaveWindowInput(action); return; }
        if (action == ControllerAction.RightStickClick && CanToggleHomeTrailerAudio)
        {
            ToggleHomeTrailerAudio();
            return;
        }
        if (_videoPlayback?.HandleControllerAction(action) == true) return;
        if (_entryOverlay is not null || _consoleProfileSigningIn) return;
        // while the Surprise me wheel turns, Accept makes it settle on its winner
        if (_screen == SurpriseScreen && _modal is null && action == ControllerAction.Confirm && SkipSurpriseSpin()) return;
        if (_launchOverlay is not null)
        {
            if (action == ControllerAction.Back) DismissLaunchOverlayByUser();
            else if (action == ControllerAction.Confirm && System.Windows.Input.Keyboard.FocusedElement is Button launchAction)
                launchAction.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            else if (action is ControllerAction.Left or ControllerAction.Up)
                _launchOverlay.MoveFocus(new TraversalRequest(FocusNavigationDirection.Previous));
            else if (action is ControllerAction.Right or ControllerAction.Down)
                _launchOverlay.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
            return;
        }
        var physicalConfirm = action == ControllerAction.Confirm;
        UpdateControllerHints(browser: _screen is "Navegador" or "Tiendas");
        if (_searchOpen && HandleInlineSearchAction(action)) return;
        if (_modal is ConsoleVirtualKeyboard { Tag: NewsFeedKeyboardTag or FriendNicknameKeyboardTag } feedKeyboard
            && feedKeyboard.HandleAction(action, _input.IsDown(ControllerAction.LeftTrigger), _input.IsDown(ControllerAction.Search))) return;
        if (_modal is null && _screen == "Navegador" && _browserKeyboard.Visibility == Visibility.Visible)
        { HandleControllerBrowserAction(action); return; }
        if (_modal is null && _screen == "Tiendas" && _storefrontView?.KeyboardVisible == true)
        {
            _storefrontView.HandleAction(action, _input.IsDown(ControllerAction.LeftTrigger), _input.IsDown(ControllerAction.Search));
            return;
        }
        if (action is ControllerAction.Next or ControllerAction.Previous && _modal is null)
        {
            if (_achievementPage || IsHomeTileScreen(_screen)) return;
            var screens = _navigationOrder.ToArray();
            var index = Array.IndexOf(screens, _screen);
            var transitionDirection = action == ControllerAction.Next ? 1 : -1;
            var nextIndex = index < 0
                ? (transitionDirection > 0 ? 0 : screens.Length - 1)
                : (index + (transitionDirection > 0 ? 1 : screens.Length - 1)) % screens.Length;
            PlayConsoleSound(Services.Media.UiSound.Section);
            GoInDirection(screens[nextIndex], transitionDirection);
            return;
        }
        if (action is ControllerAction.LeftTrigger or ControllerAction.RightTrigger
            && _modal is null && _detail is null && _screen == "Biblioteca" && !_searchOpen && !_achievementPage)
        {
            if (CycleConsoleLibraryPreset(action == ControllerAction.RightTrigger ? 1 : -1))
                return;
        }
        var currentFocus = System.Windows.Input.Keyboard.FocusedElement ?? FocusManager.GetFocusedElement(this);
        if (ShowingHome && _modal is null
            && action is ControllerAction.Left or ControllerAction.Right or ControllerAction.Up or ControllerAction.Down or ControllerAction.Confirm
            && !HasUsableConsoleFocus(currentFocus) && FocusHomeRailSelection())
            currentFocus = System.Windows.Input.Keyboard.FocusedElement;
        if (_screen == "Tiendas" && _modal is null && _storefrontView is not null
            && !(IsNavigationButton(currentFocus) && _storefrontView.ControllerToolbar))
        { _storefrontView.HandleAction(action, _input.IsDown(ControllerAction.LeftTrigger), _input.IsDown(ControllerAction.Search)); return; }
        if (HandleAchievementDirectionalInput(action, currentFocus as FrameworkElement)) return;
        if (_modal is null && (_screen != "Navegador" || _browserToolbarMode) && IsNavigationButton(currentFocus)
            && action is ControllerAction.Up or ControllerAction.Down or ControllerAction.Left or ControllerAction.Right)
        { MoveNavigationFocus(action); return; }
        if (_screen == "Navegador" && _modal is null && _browserToolbarMode && action == ControllerAction.Up
            && _browserKeyboard.Visibility != Visibility.Visible)
        { FocusCurrentSection(); return; }
        if (_screen == "Navegador" && _modal is null) { HandleControllerBrowserAction(action); return; }
        if (_screen == "Ofertas" && _modal is null && HandleControllerStoreInput(action)) return;
        if (_achievementPage && _modal is null && action == ControllerAction.RightTrigger) return;
        if (action == ControllerAction.Back) { Back(); return; }
        // Menu / Options is the quick menu, as on a console; the options of the thing in focus are on X / square.
        if (action == ControllerAction.Menu)
        {
            if (_modal is not null) Back(); else QuickMenu();
            return;
        }
        // View / Create opens the captures (the pad's own capture button).
        if (action == ControllerAction.View)
        {
            if (_modal is null && _screen != "Capturas") Go("Capturas");
            return;
        }
        if (action == ControllerAction.Context && _quickProfileCreationLayer is not null)
        {
            _profileEntryContextAction?.Invoke(currentFocus as FrameworkElement);
            return;
        }
        if (action == ControllerAction.Menu && _quickProfileCreationLayer is not null && _profileLookBack is null)
        {
            _quickProfileCreateButton?.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            return;
        }
        if (action == ControllerAction.Search && _modal is null) { Search(); return; }
        if (action == ControllerAction.Context && _modal is null)
        {
            if (_screen == "Capturas" && TryShowCaptureOptions()) return;
            if (GamePageActive && _detail is { } pageGame) { ShowGameOptions(pageGame, null); return; }
            if (_screen is ("Inicio" or "Biblioteca") && _focusedGame is { } id && _games.FirstOrDefault(g => g.Id == id) is { } game) Context(game);
            else if (_detail is { } detail) Context(detail);
            return; }
        var focused = currentFocus as FrameworkElement;
        if (HandleOfferCurrencyGridInput(action, focused)) return;
        if (_modal is null && _screen == "Ajustes" && action == ControllerAction.Up
            && focused is Button { Tag: "settings-search" } && FocusCurrentSection()) return;
        if (HandleGamePageInput(action, focused)) return;
        if (_profileLookDirectional?.Invoke(action, focused) == true) return;
        if (HandleQuickMenuDirectionalInput(action, focused)) return;
        if (HandleConsoleProfileSwitcherDirectionalInput(action, focused)) return;
        if (_modal?.Tag is string profileTag && profileTag == "console-profile-switcher"
            && _quickProfileCreationLayer is not null && focused is TextBox && action == ControllerAction.Confirm)
        {
            _quickProfileCreateButton?.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            return;
        }
        if (_modal is null && action == ControllerAction.Up && ReturnHomeAchievementFocusToPlay(focused)) return;
        if (_modal is null && action == ControllerAction.Up && ReturnHomeActionFocusToGame(focused)) return;
        if (_modal is null && action == ControllerAction.Up && ReturnHomeScreenshotFocusToActions(focused)) return;
        if (_modal is null && (HandleHomeTileInput(focused, action) || HandleActivityInput(focused, action) || HandleNewsInput(focused, action)
            || HandleFriendsPageDirection(focused, action))) return;
        if (_modal is null && action == ControllerAction.Down && MoveHomeCoverFocusToActions(focused)) return;
        if (_modal is null && (action is ControllerAction.Left or ControllerAction.Right)
            && MoveHomeScreenshotFocus(focused, action == ControllerAction.Right)) return;
        if (_modal is null && (action is ControllerAction.Left or ControllerAction.Right)
            && MoveHomeCoverFocus(focused, action == ControllerAction.Right)) return;
        if (_modal is null && _screen == "Perfil" && HandleConsoleProfileDirectionalInput(focused, action)) return;
        if (HandleTrophyLibraryPageInput(action, focused)) return;
        if (_modal is null && focused is Button { Tag: long } cover && _screen == "Biblioteca" && action is ControllerAction.Left or ControllerAction.Right)
        {
            var index = _covers.IndexOf(cover);
            if (index >= 0)
            {
                var columns = LibraryColumns;
                var row = index / columns;
                var column = index % columns;
                var pageSize = LibraryPageSize;
                if (action == ControllerAction.Right && (column == columns - 1 || index == _covers.Count - 1)
                    && (_page + 1) * pageSize < _games.Count)
                {
                    _page++;
                    var targetIndex = Math.Min(_games.Count - 1, _page * pageSize + row * columns);
                    _focusedGame = _games[targetIndex].Id;
                    Render();
                    return;
                }
                if (action == ControllerAction.Left && column == 0 && _page > 0)
                {
                    _page--;
                    var targetIndex = Math.Min(_games.Count - 1, _page * pageSize + row * columns + columns - 1);
                    _focusedGame = _games[targetIndex].Id;
                    Render();
                    return;
                }
            }
        }
        if (ReferenceEquals(focused, _quickAudioOutputSelector) && _quickAudioOutputSelector is { } audioSelector && action == ControllerAction.Confirm)
        { audioSelector.IsDropDownOpen = !audioSelector.IsDropDownOpen; return; }
        if (focused is ComboBox selectedCombo && action == ControllerAction.Confirm)
        { selectedCombo.SelectedIndex = (selectedCombo.SelectedIndex + 1) % Math.Max(1, selectedCombo.Items.Count); return; }
        if (HandleConsoleSteamChatAction(action)) return;
        if (HandleAvatarCropZoomInput(action, focused)) return;
        if (focused is Slider slider && action is ControllerAction.Left or ControllerAction.Right)
        {
            slider.SetCurrentValue(Slider.ValueProperty,
                Math.Clamp(slider.Value + (action == ControllerAction.Right ? 1 : -1) * slider.SmallChange, slider.Minimum, slider.Maximum));
            return;
        }
        if (action == ControllerAction.Confirm)
        {
            if (_modal is null && focused is not null && OpenScreenshotFromCard(focused)) return;
            if (_modal is null && TryOpenAchievementDetail(focused)) return;
            if (focused is Button { Tag: "console-play" } && !physicalConfirm) return;
            if (focused is Button button && button.IsEnabled) button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            else if (focused is CheckBox check) { check.IsChecked = !check.IsChecked; check.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)); }
            return;
        }
        if (focused is ComboBox combo && action is ControllerAction.Left or ControllerAction.Right)
        { combo.SelectedIndex = Math.Clamp(combo.SelectedIndex + (action == ControllerAction.Right ? 1 : -1), 0, combo.Items.Count - 1); return; }
        if (ParentList(focused) is { } list && action is ControllerAction.Up or ControllerAction.Down)
        {
            if (action == ControllerAction.Up && list.SelectedIndex <= 0 && _modal is null)
            {
                FocusCurrentSection();
                return;
            }
            list.SelectedIndex = Math.Clamp(list.SelectedIndex + (action == ControllerAction.Down ? 1 : -1), 0, list.Items.Count - 1);
            if (list.SelectedItem is not null) { list.ScrollIntoView(list.SelectedItem); if (_achievementPage && list.ItemContainerGenerator.ContainerFromItem(list.SelectedItem) is FrameworkElement item) { item.Focus(); item.BringIntoView(); } } return;
        }
        if (action is ControllerAction.Up or ControllerAction.Down or ControllerAction.Left or ControllerAction.Right && TryMoveCaptureFocus(action)) return;
        var direction = action switch { ControllerAction.Up => FocusNavigationDirection.Up, ControllerAction.Down => FocusNavigationDirection.Down, ControllerAction.Left => FocusNavigationDirection.Left, _ => FocusNavigationDirection.Right };
        var next = focused?.PredictFocus(direction) as FrameworkElement;
        if (action == ControllerAction.Up && IsNavigationButton(next) && _modal is null) { FocusCurrentSection(); return; }
        if (action == ControllerAction.Up && _modal is null && focused is not null && IsInside(focused, _contentHost)
            && (next is null || !IsInside(next, _contentHost))) { FocusCurrentSection(); return; }
        if (_modal is not null && !Equals(_quickProfileCreationLayer?.Tag, "quick-profile-create")
            && !Equals(_quickProfileCreationLayer?.Tag, "quick-theme-changer")
            && action is ControllerAction.Up or ControllerAction.Down)
        {
            var controls = Descendants(_modal).OfType<Control>().Where(c => c.Focusable && c.IsEnabled && c.IsVisible && c is ButtonBase or ComboBox or TextBox or Slider or ListBox).ToList();
            var index = controls.FindIndex(c => c == focused);
            if (controls.Count > 0) { var target = controls[(index + (action == ControllerAction.Down ? 1 : controls.Count - 1)) % controls.Count]; target.Focus(); BringConsoleFocusIntoView(target); }
            return;
        }
        if (next is not null && (_modal is null || IsInside(next, _modal))) { next.Focus(); BringConsoleFocusIntoView(next); }
    }
    private bool IsNavigationButton(IInputElement? element) => element is Button button && (_navButtons.Values.Contains(button) || _utilities.Children.Contains(button));
    private bool HasUsableConsoleFocus(IInputElement? element) =>
        element is FrameworkElement { Focusable: true, IsVisible: true, IsEnabled: true } active
        && active is not (ScrollViewer or ScrollContentPresenter)
        && active.IsDescendantOf(_root);
    private bool FocusCurrentSection()
    {
        if (_modal is not null) return false;
        if (_achievementPage && _achievementBackButton is { IsVisible: true } back) return back.Focus();
        var button = _screen == "Ajustes" ? _quickMenuButton : _navButtons.GetValueOrDefault(_screen);
        if (button is not { IsEnabled: true, IsVisible: true } || !button.Focus()) return false;
        BringConsoleFocusIntoView(button);
        return true;
    }
    private void MoveNavigationFocus(ControllerAction action)
    {
        if (System.Windows.Input.Keyboard.FocusedElement is not Button focused) return;
        if (action == ControllerAction.Up) return;
        if (action == ControllerAction.Down)
        {
            if (_screen == "Navegador") { _browserToolbarMode = true; FocusBrowserToolbar(); }
            else if (_screen == "Ajustes") FocusSettingsElement(_settingsFocusId);
            else if (_screen == "Inicio" && _detail is null && FocusHomeRailSelection()) { }
            else if (_screen == ActivityScreen && FocusActivityCard()) { }
            else FocusFirst(_screen == "Tiendas" ? _storefrontRoot : _screen == "Ofertas" ? _storeRoot : _body);
            return;
        }
        var navigation = _navigationOrder.Select(name => _navButtons[name]).Concat(_utilities.Children.OfType<Button>()).Where(button => button.IsVisible && button.IsEnabled).ToArray();
        var index = Array.IndexOf(navigation, focused);
        if (index >= 0) navigation[(index + (action == ControllerAction.Left ? navigation.Length - 1 : 1)) % navigation.Length].Focus();
    }

    private int _homeWheelRemainder;

    // The mouse wheel walks the Home rail one game per notch, like Left/Right: down or towards you moves on, up moves back.
    // A finer wheel or touchpad adds up its small steps; the page under the rail does not scroll.
    private void HomeRail_PreviewMouseWheel(object sender, System.Windows.Input.MouseWheelEventArgs e)
    {
        e.Handled = true;
        if (_screen != "Inicio" || _detail is not null || _modal is not null || _homeRailItems.Count == 0) return;
        _homeWheelRemainder += e.Delta;
        var steps = _homeWheelRemainder / System.Windows.Input.Mouse.MouseWheelDeltaForOneLine;
        if (steps == 0) return;
        _homeWheelRemainder -= steps * System.Windows.Input.Mouse.MouseWheelDeltaForOneLine;
        var focused = System.Windows.Input.Keyboard.FocusedElement as Button;
        var index = focused is null ? -1 : _homeRailItems.IndexOf(focused);
        if (index < 0)
        {
            // the focus is elsewhere on Home: start from the game shown above, else from the first cover
            var shown = _focusedGame is { } gameId ? _covers.FirstOrDefault(cover => cover.Tag is long id && id == gameId) : null;
            index = shown is null ? _homeRailItems.IndexOf(_covers.FirstOrDefault()!) : _homeRailItems.IndexOf(shown);
            if (index < 0) index = 0;
            steps -= steps > 0 ? 1 : -1;
        }
        var target = Math.Clamp(index - steps, 0, _homeRailItems.Count - 1);
        if (target == index && focused is not null && _homeRailItems.Contains(focused)) return;
        MarkDirectionalInput();
        if (_homeRailItems[target].Focus()) BringConsoleFocusIntoView(_homeRailItems[target]);
    }

    private bool MoveHomeCoverFocus(FrameworkElement? focused, bool forward)
    {
        if (_screen != "Inicio" || _detail is not null || focused is not Button cover) return false;
        var index = _homeRailItems.IndexOf(cover);
        if (index < 0) return false;

        var nextIndex = index + (forward ? 1 : -1);
        if (nextIndex >= 0 && nextIndex < _homeRailItems.Count && _homeRailItems[nextIndex].Focus())
            BringConsoleFocusIntoView(_homeRailItems[nextIndex]);
        return true;
    }

    private void ApplyNavigationOrder(IReadOnlyList<string> order)
    {
        if (_navigationItems is not Grid panel || _navButtons.Count == 0) return;
        var normalized = ControllerNavigationOrder.Normalize(ControllerNavigationOrder.Serialize(order), NavigationSections);
        _navigationOrder = normalized;
        LayoutNavigationButtons(panel, normalized.Where(_navButtons.ContainsKey).Select(section => _navButtons[section]));
    }

    // Auto columns for the sections with star spacers between them (half
    // spacers at both ends), so every gap between labels is the same.
    private static void LayoutNavigationButtons(Grid panel, IEnumerable<Button> buttons)
    {
        panel.Children.Clear(); panel.ColumnDefinitions.Clear();
        panel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(.5, GridUnitType.Star) });
        var first = true;
        foreach (var button in buttons)
        {
            if (!first) panel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            first = false;
            panel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(button, panel.ColumnDefinitions.Count - 1);
            panel.Children.Add(button);
        }
        panel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(.5, GridUnitType.Star) });
    }
    private bool PlayStationControllerLabels => _labels == "playstation" || _labels == "automatic" && _input.PlayStation;
    private static bool IsInside(DependencyObject element, DependencyObject ancestor)
    { for (var node = element; node is not null; node = VisualTreeHelper.GetParent(node)) if (node == ancestor) return true; return false; }
    private void FocusFirst(DependencyObject panel)
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => { if (_closed) return;
            if (ReferenceEquals(panel, _homeBody) && FocusHomeRailSelection()) return;
            if (ReferenceEquals(panel, _body) && _screen == "Capturas" && _detail is null
                && _captureCards.FirstOrDefault(card => card.Button.IsEnabled && card.Button.IsVisible) is { } firstCapture && firstCapture.Button.Focus()) return;
            var target = Descendants(panel).OfType<Control>().FirstOrDefault(c => c.Focusable && c.IsEnabled && c.IsVisible
            && c is ButtonBase or ComboBox or TextBoxBase or PasswordBox or Slider or ListBox); target?.Focus(); }));
    }
    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    { for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++) { var child = VisualTreeHelper.GetChild(root, i); yield return child; foreach (var nested in Descendants(child)) yield return nested; } }
}

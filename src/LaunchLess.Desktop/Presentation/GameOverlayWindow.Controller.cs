using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace LaunchLess.Desktop.Presentation;

internal enum OverlayKeyboardTarget { None, BrowserAddress, BrowserPage, SteamChat }

internal partial class GameOverlayWindow
{
    private const double RailCollapsedWidth = 46;
    private const double RailExpandedWidth = 228;
    private const double RailItemHeight = 46;

    private sealed class ControllerRailEntry
    {
        public required string Key { get; init; }
        public required Border Root { get; init; }
        public required ContentControl IconHost { get; init; }
        public required TextBlock Label { get; init; }
        public required Border ActiveBar { get; init; }
        public PanelControls? Panel { get; init; }
        public bool IsDanger { get; init; }
        public double TargetWidth { get; set; } = RailCollapsedWidth;
    }

    private readonly List<ControllerRailEntry> _railEntries = [];
    private readonly VirtualPointer _virtualPointer = new();
    private ConsoleVirtualKeyboard? _virtualKeyboard;
    private OverlayKeyboardTarget _keyboardTarget;
    private bool _browserWebFieldFocused;
    private bool _playStationController;
    private OverlayFocusScope _focusScope = OverlayFocusScope.Rail;
    private OverlayFocusScope _scopeBeforeCloseConfirm = OverlayFocusScope.Rail;
    private int _railIndex;
    private HeaderedContentControl? _selectedPanel;
    private int _audioRowIndex;
    private int _timerControlIndex;
    private int _closeConfirmButtonIndex;
    private bool _closeConfirmInProgress;
    private bool _closeConfirmForceOffered;
    private bool _syncingAudioUi;
    private int _audioRefreshTick;
    private OverlayAudioMixerSnapshot _audioSnapshot = new(new(false, 1f, false), new(false, 1f, false), null);
    private Point _virtualPointerPosition;
    private bool _virtualPointerDown;
    private long _lastPointerTick;
    private double _scrollAccumulator;

    internal bool DisableAnimationsForTesting { get; set; }
    internal Action<string>? SendWebTextForTesting { get; set; }
    internal Action<ushort, bool, bool>? SendWebKeyForTesting { get; set; }
    internal OverlayFocusScope FocusScope => _focusScope;
    internal HeaderedContentControl? SelectedPanel => _selectedPanel;
    internal int SelectedRailIndex => _railIndex;
    internal bool PlayStationController => _playStationController;
    internal bool IsCloseConfirmationVisible => CloseGameConfirmOverlay.Visibility == Visibility.Visible;
    internal bool IsVirtualKeyboardVisible => _virtualKeyboard is { Visibility: Visibility.Visible };
    internal OverlayKeyboardTarget ActiveKeyboardTarget => IsVirtualKeyboardVisible ? _keyboardTarget : OverlayKeyboardTarget.None;
    internal ConsoleVirtualKeyboard? VirtualKeyboard => _virtualKeyboard;
    internal int AudioRowIndex => _audioRowIndex;
    internal int ControllerRailCount => _railEntries.Count;

    internal double GetControllerRailTargetWidth(int index) =>
        index >= 0 && index < _railEntries.Count ? _railEntries[index].TargetWidth : 0;

    internal string GetControllerRailLabel(int index) =>
        index >= 0 && index < _railEntries.Count ? _railEntries[index].Label.Text : "";

    internal void SetControllerFamily(bool playStation)
    {
        if (_playStationController == playStation) return;
        _playStationController = playStation;
        if (_virtualKeyboard is not null) _virtualKeyboard.PlayStation = playStation;
        if (PresentationMode == GameOverlayPresentationMode.Controller)
        {
            UpdateControllerGuideBadge();
            UpdateControllerHints();
        }
    }

    private void InitializeControllerPresentation()
    {
        UpdateAudioMuteIcons();
        if (PresentationMode != GameOverlayPresentationMode.Controller) return;

        DesktopHeader.Visibility = Visibility.Collapsed;
        CategoryDock.Visibility = Visibility.Collapsed;
        CategoryHint.Visibility = Visibility.Collapsed;
        PanelArea.Margin = new Thickness(62, 0, 0, 0);
        ControllerRail.Visibility = Visibility.Visible;
        ControllerTopRightCard.Visibility = Visibility.Visible;

        BuildControllerRail();
        InitializeVirtualKeyboard();
        UpdateControllerGuideBadge();
        _focusScope = OverlayFocusScope.Rail;
        _railIndex = 0;
        _selectedPanel = null;
        ApplyControllerFocusVisuals();
    }

    private void BuildControllerRail()
    {
        _railEntries.Clear();
        ControllerRail.Children.Clear();

        void AddEntry(string key, string iconName, string labelText, PanelControls? panel = null, bool isDanger = false)
        {
            var iconHost = new ContentControl
            {
                Content = CreateIcon(iconName, 20),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Focusable = false
            };
            var activeBar = new Border
            {
                Width = 3,
                Height = 20,
                CornerRadius = new CornerRadius(1.5),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(2, 0, 0, 0),
                Visibility = Visibility.Collapsed
            };
            activeBar.SetResourceReference(Border.BackgroundProperty, "AccentBrush");

            var iconCell = new Grid { Width = RailCollapsedWidth, Height = RailItemHeight };
            iconCell.Children.Add(activeBar);
            iconCell.Children.Add(iconHost);

            var label = new TextBlock
            {
                Text = labelText,
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(2, 0, 12, 0),
                TextTrimming = TextTrimming.CharacterEllipsis,
                Opacity = 0
            };
            label.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");

            var rowGrid = new Grid();
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(RailCollapsedWidth) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(iconCell, 0);
            Grid.SetColumn(label, 1);
            rowGrid.Children.Add(iconCell);
            rowGrid.Children.Add(label);

            var root = new Border
            {
                Width = RailCollapsedWidth,
                Height = RailItemHeight,
                HorizontalAlignment = HorizontalAlignment.Left,
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1.5),
                Margin = new Thickness(0, 0, 0, 7),
                ClipToBounds = true,
                Cursor = Cursors.Hand,
                Child = rowGrid
            };
            root.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
            root.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
            AutomationProperties.SetName(root, labelText);

            var entry = new ControllerRailEntry
            {
                Key = key,
                Root = root,
                IconHost = iconHost,
                Label = label,
                ActiveBar = activeBar,
                Panel = panel,
                IsDanger = isDanger
            };
            var entryIndex = _railEntries.Count;
            root.MouseEnter += (_, _) =>
            {
                if (_focusScope == OverlayFocusScope.CloseConfirm) return;
                _railIndex = entryIndex;
                _focusScope = OverlayFocusScope.Rail;
                ApplyControllerFocusVisuals();
            };
            root.MouseLeftButtonUp += (_, e) =>
            {
                e.Handled = true;
                if (_focusScope == OverlayFocusScope.CloseConfirm) return;
                _railIndex = entryIndex;
                ActivateRailEntry(entry);
            };

            _railEntries.Add(entry);
            ControllerRail.Children.Add(root);
        }

        AddEntry(nameof(OverviewPanel), "Actividad", LocalizationService.TranslateKey("GameOverlayOverview"), _panels[0]);
        AddEntry(nameof(AchievementsPanel), "Logros", LocalizationService.TranslateKey("GameOverlayAchievements"), _panels[1]);
        AddEntry(nameof(TimerPanel), "Temporizador", LocalizationService.TranslateKey("GameOverlayTimer"), _panels[2]);
        AddEntry(nameof(FriendsPanel), "Amigos", LocalizationService.TranslateKey("FriendsTitle"), _panels[3]);
        AddEntry(nameof(SteamChatPanel), "SteamChat", LocalizationService.TranslateKey("GameOverlaySteamChat"), _panels[4]);
        AddEntry(nameof(BrowserPanel), "Navegador", LocalizationService.TranslateKey("DesktopBrowserTitle"), _panels[5]);
        AddEntry(nameof(AudioPanel), "Sound", LocalizationService.TranslateKey("GameOverlayAudio"), _panels[6]);
        AddEntry(nameof(NotesPanel), "Checklist", LocalizationService.TranslateKey("GameOverlayNotes"), _panels[7]);
        AddEntry("Minimize", "MinimizarVentanas", LocalizationService.TranslateKey("GameOverlayMinimizeWindows"));
        AddEntry("CloseGame", "Power", LocalizationService.TranslateKey("GameOverlayCloseGame"), isDanger: true);
        if (_railEntries.Count > 0)
            _railEntries[^1].Root.Margin = new Thickness(0);

        SyncControllerRailStates();
    }

    private void SyncControllerRailStates()
    {
        if (_railEntries.Count == 0) return;
        var minimized = _layout.OpenPanels.Count == 0 && _layout.MinimizedPanels.Count > 0;
        foreach (var entry in _railEntries)
        {
            if (entry.Panel is { } panel)
            {
                entry.ActiveBar.Visibility = panel.Panel.Visibility == Visibility.Visible
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }
            else if (entry.Key == "Minimize")
            {
                entry.IconHost.Content = CreateIcon(minimized ? "RestaurarVentanas" : "MinimizarVentanas", 20);
                var label = LocalizationService.TranslateKey(minimized ? "GameOverlayRestoreWindows" : "GameOverlayMinimizeWindows");
                entry.Label.Text = label;
                AutomationProperties.SetName(entry.Root, label);
                entry.ActiveBar.Visibility = minimized ? Visibility.Visible : Visibility.Collapsed;
            }
        }
    }

    private void ApplyControllerFocusVisuals()
    {
        if (PresentationMode != GameOverlayPresentationMode.Controller) return;

        var animate = SystemParameters.ClientAreaAnimation && !DisableAnimationsForTesting;
        var duration = TimeSpan.FromMilliseconds(animate ? 165 : 0);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        for (var i = 0; i < _railEntries.Count; i++)
        {
            var entry = _railEntries[i];
            var expanded = _focusScope == OverlayFocusScope.Rail && i == _railIndex;
            var targetWidth = expanded ? RailExpandedWidth : RailCollapsedWidth;
            entry.TargetWidth = targetWidth;
            if (duration == TimeSpan.Zero)
            {
                entry.Root.BeginAnimation(WidthProperty, null);
                entry.Root.Width = targetWidth;
                entry.Label.BeginAnimation(OpacityProperty, null);
                entry.Label.Opacity = expanded ? 1 : 0;
            }
            else
            {
                entry.Root.BeginAnimation(WidthProperty, new DoubleAnimation(targetWidth, duration) { EasingFunction = ease });
                entry.Label.BeginAnimation(OpacityProperty, new DoubleAnimation(expanded ? 1 : 0, duration) { EasingFunction = ease });
            }

            if (expanded)
            {
                entry.Root.SetResourceReference(Border.BackgroundProperty, "SelectedBrush");
                entry.Root.SetResourceReference(Border.BorderBrushProperty, entry.IsDanger ? "OfferDiscountBrush" : "AccentBrush");
            }
            else
            {
                entry.Root.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
                entry.Root.SetResourceReference(Border.BorderBrushProperty,
                    entry.ActiveBar.Visibility == Visibility.Visible ? "AccentBrush" : "LineBrush");
            }
        }

        foreach (var controls in _panels)
        {
            var state = OverlayPanelFocusState.None;
            if (ReferenceEquals(controls.Panel, _selectedPanel) && controls.Panel.Visibility == Visibility.Visible)
            {
                state = _focusScope switch
                {
                    OverlayFocusScope.PanelSelect => OverlayPanelFocusState.Selected,
                    OverlayFocusScope.PanelContent => OverlayPanelFocusState.Active,
                    _ => OverlayPanelFocusState.None
                };
            }
            OverlayPanelFocus.SetState(controls.Panel, state);
        }

        UpdateAudioRowHighlight();
        UpdateVirtualPointerVisibility();
        UpdateControllerHints();
    }

    private void UpdateControllerGuideBadge()
    {
        var key = _playStationController ? "GameOverlayGuidePs" : "GameOverlayGuideXbox";
        ControllerGuideText.Text = LocalizationService.TranslateKey(key);
    }

    private void UpdateControllerHints()
    {
        if (PresentationMode != GameOverlayPresentationMode.Controller) return;
        ControllerHintsPanel.Children.Clear();
        var family = _playStationController ? ControllerFamily.PlayStation : ControllerFamily.Xbox;

        void AddHint(ConsoleControl control, string labelKey)
        {
            var glyph = ConsoleButtonGlyphs.Create(control, ConsoleInputMode.Gamepad, family, 18);
            if (glyph is null) return;
            var stack = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(0, 2, 12, 2),
                VerticalAlignment = VerticalAlignment.Center
            };
            stack.Children.Add(glyph);
            var text = new TextBlock
            {
                Text = LocalizationService.TranslateKey(labelKey),
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(5, 0, 0, 0)
            };
            text.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
            stack.Children.Add(text);
            ControllerHintsPanel.Children.Add(stack);
        }

        if (IsVirtualKeyboardVisible)
        {
            AddHint(ConsoleControl.Confirm, "GameOverlayHintType");
            AddHint(ConsoleControl.Back, "GameOverlayHintCloseKeyboard");
            return;
        }

        switch (_focusScope)
        {
            case OverlayFocusScope.Rail:
                AddHint(ConsoleControl.Confirm, "GameOverlayHintSelect");
                AddHint(ConsoleControl.Back, "GameOverlayHintCloseOverlay");
                break;
            case OverlayFocusScope.PanelSelect:
                AddHint(ConsoleControl.Confirm, "GameOverlayHintEnter");
                AddHint(ConsoleControl.Context, "GameOverlayHintClosePanel");
                AddHint(ConsoleControl.Back, "GameOverlayHintCloseOverlay");
                break;
            case OverlayFocusScope.PanelContent:
                if (ReferenceEquals(_selectedPanel, AudioPanel))
                    AddHint(ConsoleControl.Confirm, "GameOverlayHintToggleMute");
                else if (IsWebPanel(_selectedPanel))
                {
                    AddHint(ConsoleControl.Confirm, "GameOverlayHintCursorClick");
                    AddHint(ConsoleControl.Search, "GameOverlayHintKeyboard");
                }
                else
                    AddHint(ConsoleControl.Confirm, "GameOverlayHintSelect");
                AddHint(ConsoleControl.Back, "GameOverlayHintExitPanel");
                break;
            case OverlayFocusScope.CloseConfirm:
                AddHint(ConsoleControl.Confirm, "GameOverlayHintSelect");
                AddHint(ConsoleControl.Back, "GameOverlayCloseCancel");
                break;
        }
    }

    private void EnsureControllerSelectionValid()
    {
        if (PresentationMode != GameOverlayPresentationMode.Controller) return;
        if (_selectedPanel is not null && _selectedPanel.Visibility == Visibility.Visible) return;
        _selectedPanel = null;
        if (_focusScope is OverlayFocusScope.PanelSelect or OverlayFocusScope.PanelContent)
        {
            var open = GetVisibleSpatialNodes();
            if (open.Count > 0)
            {
                _selectedPanel = FindPanelByName(open[0].Id);
                _focusScope = OverlayFocusScope.PanelSelect;
            }
            else
            {
                _focusScope = OverlayFocusScope.Rail;
            }
        }
        ApplyControllerFocusVisuals();
    }

    internal void HandleControllerAction(ControllerAction action, bool leftTriggerHeld = false, bool searchButtonHeld = false)
    {
        if (PresentationMode != GameOverlayPresentationMode.Controller && _focusScope != OverlayFocusScope.CloseConfirm)
            return;

        if (_focusScope == OverlayFocusScope.CloseConfirm)
        {
            HandleCloseConfirmControllerAction(action);
            return;
        }

        if (IsVirtualKeyboardVisible && _virtualKeyboard is not null)
        {
            if (_virtualKeyboard.HandleAction(action, leftTriggerHeld, searchButtonHeld))
                UpdateControllerHints();
            return;
        }

        switch (_focusScope)
        {
            case OverlayFocusScope.Rail:
                HandleRailControllerAction(action);
                break;
            case OverlayFocusScope.PanelSelect:
                HandlePanelSelectControllerAction(action);
                break;
            case OverlayFocusScope.PanelContent:
                HandlePanelContentControllerAction(action);
                break;
        }
    }

    private void HandleRailControllerAction(ControllerAction action)
    {
        switch (action)
        {
            case ControllerAction.Up:
                if (_railIndex > 0) _railIndex--;
                ApplyControllerFocusVisuals();
                break;
            case ControllerAction.Down:
                if (_railIndex < _railEntries.Count - 1) _railIndex++;
                ApplyControllerFocusVisuals();
                break;
            case ControllerAction.Right:
                MoveFromRailToPanel();
                break;
            case ControllerAction.Confirm:
                if (_railIndex >= 0 && _railIndex < _railEntries.Count)
                    ActivateRailEntry(_railEntries[_railIndex]);
                break;
            case ControllerAction.Back:
                _returnToGame();
                break;
        }
    }

    private void ActivateRailEntry(ControllerRailEntry entry)
    {
        if (entry.Panel is { } panelControls)
        {
            var nextOpen = panelControls.Panel.Visibility != Visibility.Visible;
            panelControls.Toggle.IsChecked = nextOpen;
            if (nextOpen)
            {
                _selectedPanel = panelControls.Panel;
                BringPanelForward(panelControls.Panel);
            }
            ApplyControllerFocusVisuals();
            return;
        }

        if (entry.Key == "Minimize")
        {
            MinimizeCategory_Click(MinimizeCategory, new RoutedEventArgs(ButtonBase.ClickEvent));
            EnsureControllerSelectionValid();
            ApplyControllerFocusVisuals();
            return;
        }

        if (entry.Key == "CloseGame")
            OpenCloseGameConfirmation();
    }

    private void MoveFromRailToPanel()
    {
        var nodes = GetVisibleSpatialNodes();
        if (nodes.Count == 0) return;
        double railCenterY;
        if (_railIndex >= 0 && _railIndex < _railEntries.Count
            && _railEntries[_railIndex].Root is { ActualHeight: > 0 } entryRoot
            && PanelArea.ActualHeight > 0)
        {
            railCenterY = entryRoot.TranslatePoint(new Point(0, entryRoot.ActualHeight / 2), PanelArea).Y;
        }
        else
        {
            var totalRailHeight = _railEntries.Count * RailItemHeight + Math.Max(0, _railEntries.Count - 1) * 7;
            var railTop = Math.Max(0, (PanelArea.ActualHeight - totalRailHeight) / 2);
            railCenterY = railTop + _railIndex * (RailItemHeight + 7) + RailItemHeight / 2;
        }
        var targetId = GameOverlaySpatialNavigation.FindFromRail(railCenterY, nodes);
        var panel = FindPanelByName(targetId);
        if (panel is null) return;
        _selectedPanel = panel;
        _focusScope = OverlayFocusScope.PanelSelect;
        BringPanelForward(panel);
        ApplyControllerFocusVisuals();
    }

    private void HandlePanelSelectControllerAction(ControllerAction action)
    {
        if (_selectedPanel is null || _selectedPanel.Visibility != Visibility.Visible)
        {
            EnsureControllerSelectionValid();
            return;
        }

        switch (action)
        {
            case ControllerAction.Up:
            case ControllerAction.Down:
            case ControllerAction.Left:
            case ControllerAction.Right:
                var currentBounds = GetPanelRect(_selectedPanel);
                var candidates = GetVisibleSpatialNodes()
                    .Where(node => !string.Equals(node.Id, _selectedPanel.Name, StringComparison.Ordinal))
                    .ToList();
                var nextId = GameOverlaySpatialNavigation.FindNext(currentBounds, candidates, action);
                if (FindPanelByName(nextId) is { } nextPanel)
                {
                    _selectedPanel = nextPanel;
                    BringPanelForward(nextPanel);
                    ApplyControllerFocusVisuals();
                }
                else if (action == ControllerAction.Left)
                {
                    SelectRailForPanel(_selectedPanel);
                    _focusScope = OverlayFocusScope.Rail;
                    ApplyControllerFocusVisuals();
                }
                break;
            case ControllerAction.Confirm:
                EnterSelectedPanelContent();
                break;
            case ControllerAction.Context:
                var closing = _selectedPanel;
                var controls = _panels.FirstOrDefault(item => ReferenceEquals(item.Panel, closing));
                if (controls is not null)
                    controls.Toggle.IsChecked = false;
                break;
            case ControllerAction.Back:
                _returnToGame();
                break;
        }
    }

    private void SelectRailForPanel(HeaderedContentControl panel)
    {
        for (var i = 0; i < _railEntries.Count; i++)
        {
            if (ReferenceEquals(_railEntries[i].Panel?.Panel, panel))
            {
                _railIndex = i;
                return;
            }
        }
    }

    private void EnterSelectedPanelContent()
    {
        if (_selectedPanel is null || _selectedPanel.Visibility != Visibility.Visible) return;
        _focusScope = OverlayFocusScope.PanelContent;
        BringPanelForward(_selectedPanel);

        if (ReferenceEquals(_selectedPanel, AudioPanel))
        {
            RefreshAudioMixer();
            _audioRowIndex = _audioSnapshot.Game.Available ? 0 : 1;
        }
        else if (ReferenceEquals(_selectedPanel, TimerPanel))
        {
            _timerControlIndex = 0;
            FocusCurrentTimerControl();
        }
        else if (ReferenceEquals(_selectedPanel, AchievementsPanel))
        {
            if (AchievementsList.Items.Count > 0 && AchievementsList.SelectedIndex < 0)
                AchievementsList.SelectedIndex = 0;
            AchievementsList.Focus();
        }
        else if (ReferenceEquals(_selectedPanel, FriendsPanel))
        {
            if (FriendsList.Items.Count > 0 && FriendsList.SelectedIndex < 0)
                FriendsList.SelectedIndex = 0;
            FriendsList.Focus();
        }
        else if (IsWebPanel(_selectedPanel))
        {
            CenterVirtualPointerOnPanel(_selectedPanel);
        }

        ApplyControllerFocusVisuals();
    }

    private void HandlePanelContentControllerAction(ControllerAction action)
    {
        if (_selectedPanel is null || _selectedPanel.Visibility != Visibility.Visible)
        {
            EnsureControllerSelectionValid();
            return;
        }

        if (action == ControllerAction.Back)
        {
            _virtualPointer.Reset();
            _virtualPointerDown = false;
            _focusScope = OverlayFocusScope.PanelSelect;
            ApplyControllerFocusVisuals();
            return;
        }

        if (ReferenceEquals(_selectedPanel, AudioPanel))
        {
            HandleAudioPanelControllerAction(action);
            return;
        }
        if (ReferenceEquals(_selectedPanel, TimerPanel))
        {
            HandleTimerPanelControllerAction(action);
            return;
        }
        if (ReferenceEquals(_selectedPanel, AchievementsPanel))
        {
            MoveListSelection(AchievementsList, action);
            return;
        }
        if (ReferenceEquals(_selectedPanel, FriendsPanel))
        {
            MoveListSelection(FriendsList, action);
            return;
        }
        if (ReferenceEquals(_selectedPanel, OverviewPanel))
        {
            if (OverviewPanel.Content is ScrollViewer scroll)
            {
                if (action == ControllerAction.Down) scroll.ScrollToVerticalOffset(scroll.VerticalOffset + 36);
                else if (action == ControllerAction.Up) scroll.ScrollToVerticalOffset(Math.Max(0, scroll.VerticalOffset - 36));
            }
            return;
        }
        if (IsWebPanel(_selectedPanel))
        {
            HandleWebPanelControllerAction(_selectedPanel, action);
        }
    }

    private static void MoveListSelection(ListBox list, ControllerAction action)
    {
        if (list.Items.Count == 0) return;
        var index = list.SelectedIndex;
        if (action == ControllerAction.Down)
            index = index < 0 ? 0 : Math.Min(list.Items.Count - 1, index + 1);
        else if (action == ControllerAction.Up)
            index = index <= 0 ? 0 : index - 1;
        else return;

        list.SelectedIndex = index;
        list.ScrollIntoView(list.SelectedItem);
    }

    private List<FrameworkElement> GetVisibleTimerControls()
    {
        var controls = new List<FrameworkElement> { TimerCountdownMode, TimerStopwatchMode };
        if (TimerCountdownConfig.Visibility == Visibility.Visible)
        {
            if (TimerHoursInput.IsEnabled) controls.Add(TimerHoursInput);
            if (TimerMinutesInput.IsEnabled) controls.Add(TimerMinutesInput);
            if (TimerSecondsInput.IsEnabled) controls.Add(TimerSecondsInput);
            controls.Add(TimerPreset5Button);
            controls.Add(TimerPreset15Button);
            controls.Add(TimerPreset30Button);
            controls.Add(TimerPreset60Button);
        }
        controls.Add(TimerStartPauseButton);
        controls.Add(TimerResetButton);
        return controls;
    }

    private void FocusCurrentTimerControl()
    {
        var controls = GetVisibleTimerControls();
        if (controls.Count == 0) return;
        _timerControlIndex = Math.Clamp(_timerControlIndex, 0, controls.Count - 1);
        controls[_timerControlIndex].Focus();
    }

    private void HandleTimerPanelControllerAction(ControllerAction action)
    {
        var controls = GetVisibleTimerControls();
        if (controls.Count == 0) return;
        _timerControlIndex = Math.Clamp(_timerControlIndex, 0, controls.Count - 1);
        var current = controls[_timerControlIndex];

        if (current is TextBox box && action is ControllerAction.Up or ControllerAction.Down)
        {
            var delta = action == ControllerAction.Up ? 1 : -1;
            StepTimerInput(box, delta);
            return;
        }

        switch (action)
        {
            case ControllerAction.Right:
            case ControllerAction.Down:
                _timerControlIndex = (_timerControlIndex + 1) % controls.Count;
                FocusCurrentTimerControl();
                break;
            case ControllerAction.Left:
            case ControllerAction.Up:
                _timerControlIndex = (_timerControlIndex - 1 + controls.Count) % controls.Count;
                FocusCurrentTimerControl();
                break;
            case ControllerAction.Confirm:
                if (current is RadioButton radio) radio.IsChecked = true;
                else if (current is Button button && button.IsEnabled)
                    button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                FocusCurrentTimerControl();
                break;
        }
    }

    private void StepTimerInput(TextBox box, int delta)
    {
        if (_layout.Timer.IsCountdownRunning) return;
        var current = _layout.Timer.CountdownDuration;
        var hours = Math.Min(99, (int)current.TotalHours);
        var minutes = current.Minutes;
        var seconds = current.Seconds;
        if (ReferenceEquals(box, TimerHoursInput)) hours = (hours + delta + 100) % 100;
        else if (ReferenceEquals(box, TimerMinutesInput)) minutes = (minutes + delta + 60) % 60;
        else if (ReferenceEquals(box, TimerSecondsInput)) seconds = (seconds + delta + 60) % 60;
        _layout.Timer.SetCountdownDuration(new TimeSpan(hours, minutes, seconds));
        SyncTimerControlsFromState();
    }

    // --- Audio Mixer ---

    private void AudioPanel_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true) RefreshAudioMixer();
    }

    internal void RefreshAudioMixer()
    {
        var pid = _launch.Process?.ProcessId ?? 0;
        _audioSnapshot = _audioMixer.Read(pid);
        _syncingAudioUi = true;
        try
        {
            var game = _audioSnapshot.Game;
            AudioGameSlider.IsEnabled = game.Available;
            AudioGameMuteButton.IsEnabled = game.Available;
            var gamePct = (int)Math.Round(game.Volume * 100);
            AudioGameSlider.Value = gamePct;
            AudioGamePercentText.Text = game.Available ? $"{gamePct}%" : "—";
            AudioGameStatusText.Text = game.Available ? "" : LocalizationService.TranslateKey("GameOverlayAudioUnavailable");
            AudioGameStatusText.Visibility = game.Available ? Visibility.Collapsed : Visibility.Visible;

            var system = _audioSnapshot.System;
            AudioSystemSlider.IsEnabled = system.Available;
            AudioSystemMuteButton.IsEnabled = system.Available;
            var sysPct = (int)Math.Round(system.Volume * 100);
            AudioSystemSlider.Value = sysPct;
            AudioSystemPercentText.Text = system.Available ? $"{sysPct}%" : "—";
            AudioSystemDeviceText.Text = system.Available
                ? (_audioSnapshot.OutputDeviceName ?? "")
                : LocalizationService.TranslateKey("GameOverlayAudioSystemUnavailable");
            AudioSystemDeviceText.Visibility = string.IsNullOrWhiteSpace(AudioSystemDeviceText.Text)
                ? Visibility.Collapsed
                : Visibility.Visible;
        }
        finally { _syncingAudioUi = false; }
        UpdateAudioMuteIcons();
    }

    private void UpdateAudioMuteIcons()
    {
        var gameMuted = _audioSnapshot.Game.IsMuted;
        AudioGameMuteButton.Content = CreateIcon(gameMuted ? "Muted" : "Unmuted", 16);
        AutomationProperties.SetName(AudioGameMuteButton,
            LocalizationService.TranslateKey(gameMuted ? "GameOverlayAudioUnmute" : "GameOverlayAudioMute"));

        var sysMuted = _audioSnapshot.System.IsMuted;
        AudioSystemMuteButton.Content = CreateIcon(sysMuted ? "Muted" : "Unmuted", 16);
        AutomationProperties.SetName(AudioSystemMuteButton,
            LocalizationService.TranslateKey(sysMuted ? "GameOverlayAudioUnmute" : "GameOverlayAudioMute"));
    }

    private void UpdateAudioRowHighlight()
    {
        var active = PresentationMode == GameOverlayPresentationMode.Controller
            && _focusScope == OverlayFocusScope.PanelContent
            && ReferenceEquals(_selectedPanel, AudioPanel);
        AudioGameRow.SetResourceReference(Border.BorderBrushProperty, active && _audioRowIndex == 0 ? "AccentBrush" : "LineBrush");
        AudioSystemRow.SetResourceReference(Border.BorderBrushProperty, active && _audioRowIndex == 1 ? "AccentBrush" : "LineBrush");
    }

    private void HandleAudioPanelControllerAction(ControllerAction action)
    {
        switch (action)
        {
            case ControllerAction.Up:
                _audioRowIndex = 0;
                UpdateAudioRowHighlight();
                break;
            case ControllerAction.Down:
                _audioRowIndex = 1;
                UpdateAudioRowHighlight();
                break;
            case ControllerAction.Left:
                StepAudioRow(_audioRowIndex, -5);
                break;
            case ControllerAction.Right:
                StepAudioRow(_audioRowIndex, +5);
                break;
            case ControllerAction.Confirm:
                ToggleMuteAudioRow(_audioRowIndex);
                break;
        }
    }

    private void StepAudioRow(int row, int deltaPercent)
    {
        var pid = _launch.Process?.ProcessId ?? 0;
        if (row == 0)
        {
            if (!_audioSnapshot.Game.Available) return;
            var next = Math.Clamp((int)Math.Round(_audioSnapshot.Game.Volume * 100) + deltaPercent, 0, 100);
            var scalar = next / 100f;
            if (deltaPercent > 0 && _audioSnapshot.Game.IsMuted) _ = _audioMixer.SetGameMute(pid, false);
            _ = _audioMixer.SetGameVolume(pid, scalar);
        }
        else
        {
            if (!_audioSnapshot.System.Available) return;
            var next = Math.Clamp((int)Math.Round(_audioSnapshot.System.Volume * 100) + deltaPercent, 0, 100);
            var scalar = next / 100f;
            if (deltaPercent > 0 && _audioSnapshot.System.IsMuted) _ = _audioMixer.SetSystemMute(false);
            _ = _audioMixer.SetSystemVolume(scalar);
        }
        RefreshAudioMixer();
    }

    private void ToggleMuteAudioRow(int row)
    {
        var pid = _launch.Process?.ProcessId ?? 0;
        if (row == 0)
        {
            if (!_audioSnapshot.Game.Available) return;
            _ = _audioMixer.SetGameMute(pid, !_audioSnapshot.Game.IsMuted);
        }
        else
        {
            if (!_audioSnapshot.System.Available) return;
            _ = _audioMixer.SetSystemMute(!_audioSnapshot.System.IsMuted);
        }
        RefreshAudioMixer();
    }

    private void AudioGameSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_syncingAudioUi || !_audioSnapshot.Game.Available) return;
        var pid = _launch.Process?.ProcessId ?? 0;
        var pct = (int)Math.Round(e.NewValue);
        _ = _audioMixer.SetGameVolume(pid, pct / 100f);
        if (pct > 0 && _audioSnapshot.Game.IsMuted) _ = _audioMixer.SetGameMute(pid, false);
        _audioSnapshot = _audioSnapshot with { Game = _audioSnapshot.Game with { Volume = pct / 100f, IsMuted = pct > 0 ? false : _audioSnapshot.Game.IsMuted } };
        AudioGamePercentText.Text = $"{pct}%";
        UpdateAudioMuteIcons();
    }

    private void AudioSystemSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_syncingAudioUi || !_audioSnapshot.System.Available) return;
        var pct = (int)Math.Round(e.NewValue);
        _ = _audioMixer.SetSystemVolume(pct / 100f);
        if (pct > 0 && _audioSnapshot.System.IsMuted) _ = _audioMixer.SetSystemMute(false);
        _audioSnapshot = _audioSnapshot with { System = _audioSnapshot.System with { Volume = pct / 100f, IsMuted = pct > 0 ? false : _audioSnapshot.System.IsMuted } };
        AudioSystemPercentText.Text = $"{pct}%";
        UpdateAudioMuteIcons();
    }

    private void AudioGameMute_Click(object sender, RoutedEventArgs e) => ToggleMuteAudioRow(0);
    private void AudioSystemMute_Click(object sender, RoutedEventArgs e) => ToggleMuteAudioRow(1);

    // --- Close Game Confirmation ---

    private void CloseGameCategory_Click(object sender, RoutedEventArgs e)
    {
        CloseGameCategory.IsChecked = false;
        OpenCloseGameConfirmation();
    }

    internal void OpenCloseGameConfirmation()
    {
        if (CloseGameConfirmOverlay.Visibility == Visibility.Visible) return;
        HideVirtualKeyboard();
        _scopeBeforeCloseConfirm = _focusScope;
        _focusScope = OverlayFocusScope.CloseConfirm;
        _closeConfirmInProgress = false;
        _closeConfirmForceOffered = false;
        _closeConfirmButtonIndex = 0;

        CloseGameConfirmTitleText.Text = LocalizationService.FormatKey("GameOverlayCloseConfirmTitle", _launch.GameTitle);
        CloseGameConfirmBodyText.Text = LocalizationService.TranslateKey("GameOverlayCloseConfirmBody");
        CloseGameConfirmStatusText.Text = "";
        CloseGameConfirmStatusText.Visibility = Visibility.Collapsed;
        CloseGameCancelButton.IsEnabled = true;
        CloseGameConfirmButton.IsEnabled = true;
        CloseGameConfirmButton.Visibility = Visibility.Visible;
        CloseGameForceButton.Visibility = Visibility.Collapsed;
        CloseGameForceButton.IsEnabled = true;
        CloseGameConfirmOverlay.Visibility = Visibility.Visible;
        ApplyCloseConfirmButtonFocus();
        UpdateControllerHints();
    }

    private void DismissCloseGameConfirmation()
    {
        if (_closeConfirmInProgress) return;
        CloseGameConfirmOverlay.Visibility = Visibility.Collapsed;
        _focusScope = _scopeBeforeCloseConfirm;
        ApplyControllerFocusVisuals();
    }

    private void ApplyCloseConfirmButtonFocus()
    {
        var primary = _closeConfirmForceOffered ? CloseGameForceButton : CloseGameConfirmButton;
        if (_closeConfirmButtonIndex == 0) CloseGameCancelButton.Focus();
        else primary.Focus();
    }

    private void HandleCloseConfirmControllerAction(ControllerAction action)
    {
        if (_closeConfirmInProgress) return;
        switch (action)
        {
            case ControllerAction.Left:
                _closeConfirmButtonIndex = 0;
                ApplyCloseConfirmButtonFocus();
                break;
            case ControllerAction.Right:
                _closeConfirmButtonIndex = 1;
                ApplyCloseConfirmButtonFocus();
                break;
            case ControllerAction.Confirm:
                if (_closeConfirmButtonIndex == 0) DismissCloseGameConfirmation();
                else if (_closeConfirmForceOffered) CloseGameForce_Click(CloseGameForceButton, new RoutedEventArgs(ButtonBase.ClickEvent));
                else CloseGameConfirm_Click(CloseGameConfirmButton, new RoutedEventArgs(ButtonBase.ClickEvent));
                break;
            case ControllerAction.Back:
                DismissCloseGameConfirmation();
                break;
        }
    }

    private void CloseGameCancel_Click(object sender, RoutedEventArgs e) => DismissCloseGameConfirmation();

    private async void CloseGameConfirm_Click(object sender, RoutedEventArgs e)
    {
        if (_closeConfirmInProgress) return;
        if (_requestNormalClose is null)
        {
            ShowCloseGameError(GameCloseResult.Failed);
            return;
        }
        _closeConfirmInProgress = true;
        CloseGameCancelButton.IsEnabled = false;
        CloseGameConfirmButton.IsEnabled = false;
        CloseGameConfirmStatusText.Text = LocalizationService.TranslateKey("GameOverlayCloseClosing");
        CloseGameConfirmStatusText.Visibility = Visibility.Visible;
        try
        {
            var result = await _requestNormalClose(_lifetime.Token);
            if (_lifetime.IsCancellationRequested) return;
            _closeConfirmInProgress = false;
            CloseGameCancelButton.IsEnabled = true;
            if (result == GameCloseResult.Closed)
            {
                CloseGameConfirmOverlay.Visibility = Visibility.Collapsed;
                Close();
                return;
            }
            if (result == GameCloseResult.StillRunning)
            {
                _closeConfirmForceOffered = true;
                CloseGameConfirmButton.Visibility = Visibility.Collapsed;
                CloseGameForceButton.Visibility = Visibility.Visible;
                CloseGameForceButton.IsEnabled = true;
                CloseGameConfirmStatusText.Text = LocalizationService.TranslateKey("GameOverlayCloseStillRunning");
                CloseGameConfirmStatusText.Visibility = Visibility.Visible;
                _closeConfirmButtonIndex = 1;
                ApplyCloseConfirmButtonFocus();
                return;
            }
            ShowCloseGameError(result);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
    }

    private void CloseGameForce_Click(object sender, RoutedEventArgs e)
    {
        if (_closeConfirmInProgress) return;
        var result = _forceClose?.Invoke() ?? GameCloseResult.Failed;
        if (result == GameCloseResult.Closed)
        {
            CloseGameConfirmOverlay.Visibility = Visibility.Collapsed;
            Close();
            return;
        }
        ShowCloseGameError(result);
    }

    private void ShowCloseGameError(GameCloseResult result)
    {
        CloseGameConfirmButton.IsEnabled = true;
        CloseGameForceButton.IsEnabled = true;
        CloseGameCancelButton.IsEnabled = true;
        CloseGameConfirmStatusText.Text = LocalizationService.TranslateKey(
            result == GameCloseResult.Elevated ? "GameOverlayCloseFailedElevated" : "GameOverlayCloseFailedGeneric");
        CloseGameConfirmStatusText.Visibility = Visibility.Visible;
        _closeConfirmButtonIndex = 0;
        ApplyCloseConfirmButtonFocus();
    }

    // --- Virtual Pointer for WebView Panels (Browser / Steam Chat) ---

    private bool IsWebPanel(HeaderedContentControl? panel) =>
        ReferenceEquals(panel, BrowserPanel) || ReferenceEquals(panel, SteamChatPanel);

    private void UpdateVirtualPointerVisibility()
    {
        var show = PresentationMode == GameOverlayPresentationMode.Controller
            && _focusScope == OverlayFocusScope.PanelContent
            && !IsVirtualKeyboardVisible
            && IsWebPanel(_selectedPanel)
            && _selectedPanel is { Visibility: Visibility.Visible };
        ControllerPointerCanvas.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (show && _selectedPanel is not null) PositionVirtualPointerVisual();
    }

    private void CenterVirtualPointerOnPanel(HeaderedContentControl panel)
    {
        var rect = GetPanelBoundsInRoot(panel);
        _virtualPointerPosition = new Point(rect.Left + rect.Width / 2, rect.Top + Math.Min(rect.Height / 2, 120));
        _lastPointerTick = Environment.TickCount64;
        PositionVirtualPointerVisual();
    }

    private void PositionVirtualPointerVisual()
    {
        Canvas.SetLeft(ControllerPointerVisual, _virtualPointerPosition.X - ControllerPointerVisual.Width / 2);
        Canvas.SetTop(ControllerPointerVisual, _virtualPointerPosition.Y - ControllerPointerVisual.Height / 2);
    }

    private void HandleWebPanelControllerAction(HeaderedContentControl panel, ControllerAction action)
    {
        var bounds = GetPanelBoundsInRoot(panel);
        const double step = 24;
        switch (action)
        {
            case ControllerAction.Left:
                _virtualPointerPosition = ClampToRect(new Point(_virtualPointerPosition.X - step, _virtualPointerPosition.Y), bounds);
                PositionVirtualPointerVisual();
                SendWebPointerMove(panel);
                break;
            case ControllerAction.Right:
                _virtualPointerPosition = ClampToRect(new Point(_virtualPointerPosition.X + step, _virtualPointerPosition.Y), bounds);
                PositionVirtualPointerVisual();
                SendWebPointerMove(panel);
                break;
            case ControllerAction.Up:
                _virtualPointerPosition = ClampToRect(new Point(_virtualPointerPosition.X, _virtualPointerPosition.Y - step), bounds);
                PositionVirtualPointerVisual();
                SendWebPointerMove(panel);
                break;
            case ControllerAction.Down:
                _virtualPointerPosition = ClampToRect(new Point(_virtualPointerPosition.X, _virtualPointerPosition.Y + step), bounds);
                PositionVirtualPointerVisual();
                SendWebPointerMove(panel);
                break;
            case ControllerAction.Confirm:
                ClickVirtualPointer(panel);
                break;
            case ControllerAction.Search:
                if (ReferenceEquals(panel, BrowserPanel))
                {
                    if (_browserWebFieldFocused)
                        OpenVirtualKeyboard(OverlayKeyboardTarget.BrowserPage);
                    else
                    {
                        _browser?.FocusAddressBarForVirtualKeyboard();
                        OpenVirtualKeyboard(OverlayKeyboardTarget.BrowserAddress);
                    }
                }
                else if (ReferenceEquals(panel, SteamChatPanel))
                {
                    _steamChat?.FocusChatWebView();
                    OpenVirtualKeyboard(OverlayKeyboardTarget.SteamChat);
                }
                break;
        }
    }

    internal void HandleControllerSample(ControllerSample sample)
    {
        if (PresentationMode != GameOverlayPresentationMode.Controller
            || _focusScope != OverlayFocusScope.PanelContent
            || IsVirtualKeyboardVisible
            || !IsWebPanel(_selectedPanel)
            || _selectedPanel is null)
        {
            _virtualPointerDown = false;
            return;
        }

        var now = Environment.TickCount64;
        var dt = _lastPointerTick == 0 ? 0.016 : Math.Clamp((now - _lastPointerTick) / 1000.0, 0.004, 0.05);
        _lastPointerTick = now;

        var dx = WebViewInput.Axis(sample.LeftX);
        var dy = WebViewInput.Axis(sample.LeftY);
        var bounds = GetPanelBoundsInRoot(_selectedPanel);
        if (dx != 0 || dy != 0)
        {
            const double speed = 640;
            _virtualPointerPosition = ClampToRect(
                new Point(_virtualPointerPosition.X + dx * speed * dt, _virtualPointerPosition.Y + dy * speed * dt),
                bounds);
            PositionVirtualPointerVisual();
            SendWebPointerMove(_selectedPanel);
        }

        var scrollAxis = WebViewInput.Axis(sample.RightY);
        if (scrollAxis != 0)
        {
            _scrollAccumulator += -scrollAxis * 480 * dt;
            var delta = (int)_scrollAccumulator;
            if (Math.Abs(delta) >= 20)
            {
                _scrollAccumulator -= delta;
                SendWebWheel(_selectedPanel, delta);
            }
        }
        else _scrollAccumulator = 0;
    }

    private void ClickVirtualPointer(HeaderedContentControl panel)
    {
        DispatchVirtualPointerPress(panel, down: true);
        DispatchVirtualPointerPress(panel, down: false);
        if (ReferenceEquals(panel, BrowserPanel) && _browser is { IsAddressFocused: true } && !IsVirtualKeyboardVisible)
            OpenVirtualKeyboard(OverlayKeyboardTarget.BrowserAddress);
    }

    private void DispatchVirtualPointerPress(HeaderedContentControl panel, bool down)
    {
        if (panel.Content is not FrameworkElement content) return;
        var localInContent = ControllerPointerCanvas.TranslatePoint(_virtualPointerPosition, content);
        if (_virtualPointer.Update(content, localInContent, down)) return;
        if (FindVisibleWebView(panel) is { CoreWebView2: not null } webView)
        {
            var localInWeb = ControllerPointerCanvas.TranslatePoint(_virtualPointerPosition, webView);
            if (localInWeb.X >= 0 && localInWeb.Y >= 0 && localInWeb.X <= webView.ActualWidth && localInWeb.Y <= webView.ActualHeight)
            {
                try
                {
                    webView.Focus();
                    WebViewInput.Mouse(webView,
                        down ? CoreWebView2MouseEventKind.LeftButtonDown : CoreWebView2MouseEventKind.LeftButtonUp,
                        down ? CoreWebView2MouseEventVirtualKeys.LeftButton : CoreWebView2MouseEventVirtualKeys.None,
                        0, localInWeb);
                }
                catch (NotSupportedException) { }
            }
        }
    }

    private void SendWebPointerMove(HeaderedContentControl panel)
    {
        if (FindVisibleWebView(panel) is not { CoreWebView2: not null } webView) return;
        var localInWeb = ControllerPointerCanvas.TranslatePoint(_virtualPointerPosition, webView);
        if (localInWeb.X < 0 || localInWeb.Y < 0 || localInWeb.X > webView.ActualWidth || localInWeb.Y > webView.ActualHeight) return;
        try
        {
            WebViewInput.Mouse(webView, CoreWebView2MouseEventKind.Move,
                _virtualPointerDown ? CoreWebView2MouseEventVirtualKeys.LeftButton : CoreWebView2MouseEventVirtualKeys.None,
                0, localInWeb);
        }
        catch (NotSupportedException) { }
    }

    private void SendWebWheel(HeaderedContentControl panel, int wheelDelta)
    {
        if (FindVisibleWebView(panel) is not { CoreWebView2: not null } webView) return;
        var localInWeb = ControllerPointerCanvas.TranslatePoint(_virtualPointerPosition, webView);
        if (localInWeb.X < 0 || localInWeb.Y < 0 || localInWeb.X > webView.ActualWidth || localInWeb.Y > webView.ActualHeight) return;
        try
        {
            WebViewInput.Mouse(webView, CoreWebView2MouseEventKind.Wheel,
                CoreWebView2MouseEventVirtualKeys.None, unchecked((uint)wheelDelta), localInWeb);
        }
        catch (NotSupportedException) { }
    }

    private static WebView2CompositionControl? FindVisibleWebView(DependencyObject root)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is WebView2CompositionControl webView && webView.Visibility == Visibility.Visible)
                return webView;
            if (FindVisibleWebView(child) is { } nested) return nested;
        }
        return null;
    }

    // --- Spatial Helpers ---

    private List<OverlaySpatialNode> GetVisibleSpatialNodes()
    {
        var nodes = new List<OverlaySpatialNode>();
        foreach (var controls in _panels)
        {
            if (controls.Panel.Visibility != Visibility.Visible) continue;
            nodes.Add(new OverlaySpatialNode(controls.Panel.Name, GetPanelRect(controls.Panel)));
        }
        return nodes;
    }

    private static Rect GetPanelRect(HeaderedContentControl panel)
    {
        var left = Canvas.GetLeft(panel);
        var top = Canvas.GetTop(panel);
        if (double.IsNaN(left)) left = 0;
        if (double.IsNaN(top)) top = 0;
        var width = double.IsNaN(panel.Width) || panel.Width <= 0 ? panel.ActualWidth : panel.Width;
        var height = double.IsNaN(panel.Height) || panel.Height <= 0 ? panel.ActualHeight : panel.Height;
        return new Rect(left, top, Math.Max(1, width), Math.Max(1, height));
    }

    private Rect GetPanelBoundsInRoot(HeaderedContentControl panel)
    {
        var rect = GetPanelRect(panel);
        var origin = PanelArea.TranslatePoint(new Point(rect.Left, rect.Top), ControllerPointerCanvas);
        return new Rect(origin.X, origin.Y, rect.Width, rect.Height);
    }

    private static Point ClampToRect(Point point, Rect bounds) =>
        new(Math.Clamp(point.X, bounds.Left + 6, Math.Max(bounds.Left + 6, bounds.Right - 6)),
            Math.Clamp(point.Y, bounds.Top + 6, Math.Max(bounds.Top + 6, bounds.Bottom - 6)));

    private HeaderedContentControl? FindPanelByName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        return _panels.FirstOrDefault(item => string.Equals(item.Panel.Name, name, StringComparison.Ordinal))?.Panel;
    }

    // --- Compact Console Virtual Keyboard (Browser & Steam Chat) ---

    private void InitializeVirtualKeyboard()
    {
        if (_virtualKeyboard is not null) return;
        _virtualKeyboard = new ConsoleVirtualKeyboard
        {
            Visibility = Visibility.Collapsed,
            PlayStation = _playStationController,
            ShowBadges = true
        };
        _virtualKeyboard.ClearValue(StyleProperty);
        _virtualKeyboard.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
        _virtualKeyboard.SetResourceReference(Border.BorderBrushProperty, "AccentBrush");
        if (TryFindResource("AccentBrush") is Brush accent)
            _virtualKeyboard.SetFocusBrush(accent);
        _virtualKeyboard.Effect = new System.Windows.Media.Effects.DropShadowEffect
        {
            Color = Colors.Black,
            BlurRadius = 18,
            ShadowDepth = 4,
            Opacity = 0.65
        };
        _virtualKeyboard.TextEntered += VirtualKeyboard_TextEntered;
        _virtualKeyboard.BackspaceRequested += VirtualKeyboard_BackspaceRequested;
        _virtualKeyboard.CursorLeftRequested += VirtualKeyboard_CursorLeftRequested;
        _virtualKeyboard.CursorRightRequested += VirtualKeyboard_CursorRightRequested;
        _virtualKeyboard.ClearRequested += VirtualKeyboard_ClearRequested;
        _virtualKeyboard.SubmitRequested += VirtualKeyboard_SubmitRequested;
        _virtualKeyboard.DismissRequested += HideVirtualKeyboard;
        ControllerKeyboardHost.Children.Add(_virtualKeyboard);
        if (_browser is not null) _browser.AttachVirtualKeyboardPhysicalTyping(_virtualKeyboard);
        UpdateVirtualKeyboardLayout();
    }

    private void AttachBrowserKeyboardHooks(DesktopBrowserView browser)
    {
        browser.AddressFocusChanged += OnBrowserAddressFocusChanged;
        browser.WebTextFieldFocusChanged += OnBrowserWebTextFieldFocusChanged;
        browser.WebTextFieldTyping += OnWebTextFieldTyping;
        if (_virtualKeyboard is not null) browser.AttachVirtualKeyboardPhysicalTyping(_virtualKeyboard);
    }

    private void DetachBrowserKeyboardHooks(DesktopBrowserView browser)
    {
        browser.AddressFocusChanged -= OnBrowserAddressFocusChanged;
        browser.WebTextFieldFocusChanged -= OnBrowserWebTextFieldFocusChanged;
        browser.WebTextFieldTyping -= OnWebTextFieldTyping;
    }

    private void AttachSteamChatKeyboardHooks(GameOverlaySteamChatView steamChat)
    {
        steamChat.WebTextFieldFocusChanged += OnSteamChatWebTextFieldFocusChanged;
        steamChat.WebTextFieldTyping += OnWebTextFieldTyping;
    }

    private void DetachSteamChatKeyboardHooks(GameOverlaySteamChatView steamChat)
    {
        steamChat.WebTextFieldFocusChanged -= OnSteamChatWebTextFieldFocusChanged;
        steamChat.WebTextFieldTyping -= OnWebTextFieldTyping;
    }

    private void OnBrowserAddressFocusChanged(bool focused)
    {
        if (PresentationMode != GameOverlayPresentationMode.Controller
            || CloseGameConfirmOverlay.Visibility == Visibility.Visible) return;

        if (focused)
        {
            if (BrowserPanel.Visibility != Visibility.Visible) return;
            _selectedPanel = BrowserPanel;
            _focusScope = OverlayFocusScope.PanelContent;
            BringPanelForward(BrowserPanel);
            OpenVirtualKeyboard(OverlayKeyboardTarget.BrowserAddress);
        }
        else if (_keyboardTarget == OverlayKeyboardTarget.BrowserAddress)
        {
            HideVirtualKeyboard();
        }
    }

    private void OnBrowserWebTextFieldFocusChanged(bool focused)
    {
        _browserWebFieldFocused = focused;
        if (PresentationMode != GameOverlayPresentationMode.Controller
            || CloseGameConfirmOverlay.Visibility == Visibility.Visible) return;

        if (focused)
        {
            if (BrowserPanel.Visibility != Visibility.Visible) return;
            _selectedPanel = BrowserPanel;
            _focusScope = OverlayFocusScope.PanelContent;
            BringPanelForward(BrowserPanel);
            OpenVirtualKeyboard(OverlayKeyboardTarget.BrowserPage);
        }
        else if (_keyboardTarget == OverlayKeyboardTarget.BrowserPage)
        {
            HideVirtualKeyboard();
        }
    }

    private void OnSteamChatWebTextFieldFocusChanged(bool focused)
    {
        if (PresentationMode != GameOverlayPresentationMode.Controller
            || CloseGameConfirmOverlay.Visibility == Visibility.Visible) return;

        if (focused)
        {
            if (SteamChatPanel.Visibility != Visibility.Visible) return;
            _selectedPanel = SteamChatPanel;
            _focusScope = OverlayFocusScope.PanelContent;
            BringPanelForward(SteamChatPanel);
            OpenVirtualKeyboard(OverlayKeyboardTarget.SteamChat);
        }
        else if (_keyboardTarget == OverlayKeyboardTarget.SteamChat)
        {
            HideVirtualKeyboard();
        }
    }

    private void OnWebTextFieldTyping() => _virtualKeyboard?.UsePhysicalTyping();

    internal void OpenVirtualKeyboard(OverlayKeyboardTarget target)
    {
        if (PresentationMode != GameOverlayPresentationMode.Controller || target == OverlayKeyboardTarget.None) return;
        InitializeVirtualKeyboard();
        if (_virtualKeyboard is null) return;
        if (IsVirtualKeyboardVisible && _keyboardTarget == target) return;

        _keyboardTarget = target;
        UpdateVirtualKeyboardLayout();
        if (TryFindResource("AccentBrush") is Brush accent)
            _virtualKeyboard.SetFocusBrush(accent);
        var (contextKey, submitKey) = target switch
        {
            OverlayKeyboardTarget.BrowserAddress => ("GameOverlayKeyboardAddress", "GameOverlayKeyboardGo"),
            OverlayKeyboardTarget.SteamChat => ("GameOverlayKeyboardSteamChat", "GameOverlayKeyboardSend"),
            _ => ("GameOverlayKeyboardBrowser", "GameOverlayKeyboardEnter")
        };
        _virtualKeyboard.Open(
            LocalizationService.TranslateKey(contextKey),
            LocalizationService.TranslateKey(submitKey),
            _playStationController);
        ControllerKeyboardHost.Visibility = Visibility.Visible;
        ApplyControllerFocusVisuals();
    }

    internal void HideVirtualKeyboard()
    {
        if (_keyboardTarget == OverlayKeyboardTarget.None && !IsVirtualKeyboardVisible) return;
        _keyboardTarget = OverlayKeyboardTarget.None;
        if (_virtualKeyboard is not null) _virtualKeyboard.Visibility = Visibility.Collapsed;
        ControllerKeyboardHost.Visibility = Visibility.Collapsed;
        if (PresentationMode == GameOverlayPresentationMode.Controller)
            ApplyControllerFocusVisuals();
    }

    private void HideVirtualKeyboardForPanel(HeaderedContentControl panel)
    {
        if (ReferenceEquals(panel, BrowserPanel))
        {
            _browserWebFieldFocused = false;
            if (_keyboardTarget is OverlayKeyboardTarget.BrowserAddress or OverlayKeyboardTarget.BrowserPage)
                HideVirtualKeyboard();
        }
        else if (ReferenceEquals(panel, SteamChatPanel))
        {
            if (_keyboardTarget == OverlayKeyboardTarget.SteamChat)
                HideVirtualKeyboard();
        }
    }

    private void UpdateVirtualKeyboardLayout()
    {
        if (_virtualKeyboard is null) return;
        var available = PanelArea.ActualWidth > 0 ? PanelArea.ActualWidth : (ActualWidth > 0 ? ActualWidth : 1280);
        var compactWidth = Math.Min(Math.Clamp(available * 0.44, 300, 470), Math.Max(220, available - 24));
        _virtualKeyboard.SetCompactLayout(compactWidth);
    }

    private bool HandleVirtualKeyboardPhysicalKey(KeyEventArgs e)
    {
        if (!IsVirtualKeyboardVisible || _virtualKeyboard is null) return false;
        if (e.Key == Key.CapsLock)
        {
            _virtualKeyboard.ToggleShift();
            e.Handled = true;
            return true;
        }
        return _virtualKeyboard.HandleNavigationKey(e, submitInHost: _keyboardTarget == OverlayKeyboardTarget.BrowserAddress);
    }

    private void VirtualKeyboard_TextEntered(string value)
    {
        if (string.IsNullOrEmpty(value)) return;
        switch (_keyboardTarget)
        {
            case OverlayKeyboardTarget.BrowserAddress:
                _browser?.InsertAddressText(value);
                break;
            case OverlayKeyboardTarget.BrowserPage:
                _browser?.FocusActiveWebView();
                DispatchWebText(value);
                break;
            case OverlayKeyboardTarget.SteamChat:
                _steamChat?.FocusChatWebView();
                DispatchWebText(value);
                break;
        }
    }

    private void VirtualKeyboard_BackspaceRequested()
    {
        switch (_keyboardTarget)
        {
            case OverlayKeyboardTarget.BrowserAddress:
                _browser?.BackspaceAddressText();
                break;
            case OverlayKeyboardTarget.BrowserPage:
                _browser?.FocusActiveWebView();
                DispatchWebKey(0x08);
                break;
            case OverlayKeyboardTarget.SteamChat:
                _steamChat?.FocusChatWebView();
                DispatchWebKey(0x08);
                break;
        }
    }

    private void VirtualKeyboard_CursorLeftRequested()
    {
        switch (_keyboardTarget)
        {
            case OverlayKeyboardTarget.BrowserAddress:
                _browser?.MoveAddressCaret(-1);
                break;
            case OverlayKeyboardTarget.BrowserPage:
                _browser?.FocusActiveWebView();
                DispatchWebKey(0x25);
                break;
            case OverlayKeyboardTarget.SteamChat:
                _steamChat?.FocusChatWebView();
                DispatchWebKey(0x25);
                break;
        }
    }

    private void VirtualKeyboard_CursorRightRequested()
    {
        switch (_keyboardTarget)
        {
            case OverlayKeyboardTarget.BrowserAddress:
                _browser?.MoveAddressCaret(+1);
                break;
            case OverlayKeyboardTarget.BrowserPage:
                _browser?.FocusActiveWebView();
                DispatchWebKey(0x27);
                break;
            case OverlayKeyboardTarget.SteamChat:
                _steamChat?.FocusChatWebView();
                DispatchWebKey(0x27);
                break;
        }
    }

    private void VirtualKeyboard_ClearRequested()
    {
        switch (_keyboardTarget)
        {
            case OverlayKeyboardTarget.BrowserAddress:
                _browser?.ClearAddressText();
                break;
            case OverlayKeyboardTarget.BrowserPage:
                _browser?.FocusActiveWebView();
                DispatchWebKey(0x41, control: true);
                DispatchWebKey(0x08);
                break;
            case OverlayKeyboardTarget.SteamChat:
                _steamChat?.FocusChatWebView();
                DispatchWebKey(0x41, control: true);
                DispatchWebKey(0x08);
                break;
        }
    }

    private void VirtualKeyboard_SubmitRequested()
    {
        var target = _keyboardTarget;
        HideVirtualKeyboard();
        switch (target)
        {
            case OverlayKeyboardTarget.BrowserAddress:
                _browser?.SubmitAddressFromVirtualKeyboard();
                break;
            case OverlayKeyboardTarget.BrowserPage:
                _browser?.FocusActiveWebView();
                DispatchWebKey(0x0D);
                break;
            case OverlayKeyboardTarget.SteamChat:
                _steamChat?.FocusChatWebView();
                DispatchWebKey(0x0D);
                break;
        }
    }

    private void DispatchWebText(string value)
    {
        if (SendWebTextForTesting is { } hook) hook(value);
        else WebViewInput.SendText(value);
    }

    private void DispatchWebKey(ushort key, bool shift = false, bool control = false)
    {
        if (SendWebKeyForTesting is { } hook) hook(key, shift, control);
        else WebViewInput.SendKey(key, shift, control);
    }
}

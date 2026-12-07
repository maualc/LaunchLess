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
        if (_emulationContext is not null && _panels.Length > 8)
            AddEntry(nameof(EmulationPanel), "Mando", "Emulación", _panels[8]);
        if (_quickResumeAction is not null)
            AddEntry("QuickResume", "Jugar", QuickResumeOverlayButton.Content?.ToString() ?? "");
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
                AddHint(ConsoleControl.Previous, "GameOverlayHintResizeWidth");
                AddHint(ConsoleControl.LeftTrigger, "GameOverlayHintResizeHeight");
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
        if (entry.Key == "QuickResume")
            QuickResumeOverlay_Click(QuickResumeOverlayButton, new RoutedEventArgs(ButtonBase.ClickEvent));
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
            case ControllerAction.Previous:
                ResizePanelBy(_selectedPanel, -60, 0);
                break;
            case ControllerAction.Next:
                ResizePanelBy(_selectedPanel, 60, 0);
                break;
            case ControllerAction.LeftTrigger:
                ResizePanelBy(_selectedPanel, 0, -50);
                break;
            case ControllerAction.RightTrigger:
                ResizePanelBy(_selectedPanel, 0, 50);
                break;
            case ControllerAction.RightStickClick:
                ResetPanelSize(_selectedPanel);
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
        if (ReferenceEquals(_selectedPanel, EmulationPanel))
        {
            HandleEmulationPanelControllerAction(action);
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

}

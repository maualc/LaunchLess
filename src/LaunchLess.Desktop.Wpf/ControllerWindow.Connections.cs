using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using LaunchLess.Desktop.Presentation;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.ViewModels;

namespace LaunchLess.Desktop;

internal sealed record ConsoleConnectionCallbacks(
    Action<string> RunPrimaryAction,
    Action<string> ChangeAccount,
    Action<string> Disconnect,
    Action<string> RemoveImported,
    Func<Task> SyncAllConnectedAsync,
    Func<Task> SyncRetroAchievementsAsync,
    Func<Task> DisconnectRetroAchievementsAsync,
    Func<PerformanceHudSettings> GetHudSettings,
    Func<PerformanceHudSettings, Task> SaveHudSettingsAsync);

public sealed partial class ControllerWindow
{
    private const string ConnectionsScreen = "Conexiones";

    private static readonly string[] ConsoleConnectionOrder =
        ["Steam", "Epic", "GOG", "Amazon", "BattleNet", "Xbox", "EA", "Ubisoft", "Rockstar", "Itch"];

    internal ConsoleConnectionCallbacks? ConnectionCallbacks { get; set; }

    private void RenderConnectionsPage()
    {
        var page = new StackPanel
        {
            Width = Math.Max(240, Math.Min(1280, Width - 104)),
            HorizontalAlignment = HorizontalAlignment.Center
        };

        var headerDock = new DockPanel { Margin = new Thickness(0, 6, 0, 14) };
        var syncAllBtn = Button(LocalizationService.TranslateKey("ConsoleConnectionsSyncAll"), () =>
        {
            if (ConnectionCallbacks is { } cb) _ = Safe(cb.SyncAllConnectedAsync);
        }, translate: false);
        syncAllBtn.MinHeight = 52;
        syncAllBtn.Padding = new Thickness(18, 8, 18, 8);
        syncAllBtn.Margin = new Thickness(12, 0, 0, 0);
        DockPanel.SetDock(syncAllBtn, Dock.Right);
        headerDock.Children.Add(syncAllBtn);

        var titleStack = new StackPanel();
        var heading = Text(LocalizationService.TranslateKey("ConsoleConnectionsTitle"), 36);
        heading.Margin = new Thickness(0, 0, 0, 4);
        var subtitle = Text(LocalizationService.TranslateKey("ConsoleConnectionsSubtitle"), 18);
        subtitle.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        subtitle.Margin = new Thickness(0);
        titleStack.Children.Add(heading);
        titleStack.Children.Add(subtitle);
        headerDock.Children.Add(titleStack);
        page.Children.Add(headerDock);

        // Platforms section (10 built-in in stable order + any plugin providers)
        var platformsHeader = Text(LocalizationService.TranslateKey("ConsoleConnectionsPlatformsHeading"), 22);
        platformsHeader.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        platformsHeader.Margin = new Thickness(0, 8, 0, 10);
        page.Children.Add(platformsHeader);

        var orderedCards = OrderConsoleConnectionCards(_vm.ConnectionCards);
        Button? firstFocus = null;
        foreach (var card in orderedCards)
        {
            var (rowControl, primaryBtn) = BuildConsoleConnectionRow(card);
            firstFocus ??= primaryBtn;
            page.Children.Add(rowControl);
        }

        // Emulation achievements section: RetroAchievements + Console Emulation hub
        var raHeader = Text(LocalizationService.TranslateKey("ConsoleConnectionsEmulationHeading"), 22);
        raHeader.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        raHeader.Margin = new Thickness(0, 22, 0, 10);
        page.Children.Add(raHeader);
        page.Children.Add(BuildConsoleRetroAchievementsCard());
        var openEmulationHubBtn = RawButton("Abrir Consolas y Emulación", () => Go(EmulationScreen));
        openEmulationHubBtn.MinHeight = 48;
        openEmulationHubBtn.Padding = new Thickness(18, 8, 18, 8);
        openEmulationHubBtn.Margin = new Thickness(0, 10, 0, 0);
        openEmulationHubBtn.HorizontalAlignment = HorizontalAlignment.Left;
        page.Children.Add(openEmulationHubBtn);

        _body.Children.Add(new Border
        {
            MaxWidth = 1320,
            HorizontalAlignment = HorizontalAlignment.Center,
            Padding = new Thickness(12, 0, 12, 32),
            Child = page
        });

        var focusTarget = firstFocus ?? syncAllBtn;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
        {
            if (_closed || _screen != ConnectionsScreen || _modal is not null) return;
            focusTarget.Focus();
            MoveConsoleFocus(focusTarget);
        }));
    }

    private static IReadOnlyList<ConnectionCardViewModel> OrderConsoleConnectionCards(
        IEnumerable<ConnectionCardViewModel> cards)
    {
        var orderMap = ConsoleConnectionOrder
            .Select((id, index) => (id, index))
            .ToDictionary(pair => pair.id, pair => pair.index, StringComparer.OrdinalIgnoreCase);

        return cards
            .OrderBy(c => orderMap.TryGetValue(c.Provider, out var idx) ? idx : 1000)
            .ThenBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
    }

    private (FrameworkElement Container, Button PrimaryButton) BuildConsoleConnectionRow(ConnectionCardViewModel card)
    {
        var container = new Border
        {
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(18, 14, 18, 14),
            Margin = new Thickness(0, 0, 0, 10)
        };
        container.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
        container.SetResourceReference(Border.BorderBrushProperty, "LineBrush");

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(52) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // Provider brand emblem (same SVG/PNG logos as Desktop Connections)
        var badge = new Border
        {
            Width = 44,
            Height = 44,
            CornerRadius = new CornerRadius(8),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        badge.SetResourceReference(Border.BackgroundProperty, "RaisedBrush");
        badge.Child = CreateConnectionBrandLogo(card);
        Grid.SetColumn(badge, 0);
        grid.Children.Add(badge);

        // Info stack
        var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 16, 0) };
        var topLine = new WrapPanel { Orientation = Orientation.Horizontal };
        var nameText = RawText(card.Name, 22);
        nameText.FontWeight = FontWeights.SemiBold;
        nameText.Margin = new Thickness(0, 0, 10, 0);
        topLine.Children.Add(nameText);

        var healthChip = new Border
        {
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(8, 2, 8, 2),
            VerticalAlignment = VerticalAlignment.Center
        };
        healthChip.SetResourceReference(Border.BackgroundProperty, "RaisedBrush");
        var healthText = new TextBlock { FontSize = 13, FontWeight = FontWeights.SemiBold };
        healthChip.Child = healthText;
        topLine.Children.Add(healthChip);
        info.Children.Add(topLine);

        var detailText = RawText("", 16);
        detailText.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        detailText.Margin = new Thickness(0, 4, 0, 0);
        info.Children.Add(detailText);

        var opStatusText = RawText("", 15);
        opStatusText.Margin = new Thickness(0, 4, 0, 0);
        opStatusText.Visibility = Visibility.Collapsed;
        info.Children.Add(opStatusText);

        Grid.SetColumn(info, 1);
        grid.Children.Add(info);

        // Actions
        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var primaryButton = RawButton(card.ActionLabel, () => ConnectionCallbacks?.RunPrimaryAction(card.Provider));
        primaryButton.Tag = "console-conn-primary-" + card.Provider;
        primaryButton.MinHeight = 48;
        primaryButton.MinWidth = 140;
        primaryButton.Padding = new Thickness(16, 8, 16, 8);
        primaryButton.Margin = new Thickness(0, 0, 8, 0);
        actions.Children.Add(primaryButton);

        Button? optionsButton = null;
        optionsButton = RawButton("···", () => OpenConsoleConnectionOptions(card, optionsButton!));
        optionsButton.Tag = "console-conn-options-" + card.Provider;
        optionsButton.MinHeight = 48;
        optionsButton.MinWidth = 54;
        optionsButton.Padding = new Thickness(12, 8, 12, 8);
        optionsButton.Margin = new Thickness(0);
        AutomationProperties.SetName(optionsButton, LocalizationService.FormatKey("ConsoleConnectionsOptionsFor", card.Name));
        actions.Children.Add(optionsButton);

        Grid.SetColumn(actions, 2);
        grid.Children.Add(actions);
        container.Child = grid;

        void SyncCardState()
        {
            healthText.Text = string.IsNullOrWhiteSpace(card.HealthBadgeText)
                ? LocalizationService.Translate(card.IsConnected ? "Connected" : "Not configured")
                : card.HealthBadgeText;
            healthText.SetResourceReference(TextBlock.ForegroundProperty,
                card.NeedsReconnect || card.HasOperationError ? "ErrorBrush"
                : card.IsConnected ? "AccentBrush" : "MutedBrush");

            var parts = new List<string>(3);
            if (!string.IsNullOrWhiteSpace(card.Account)) parts.Add(card.Account);
            if (!string.IsNullOrWhiteSpace(card.Summary)) parts.Add(card.Summary);
            if (!string.IsNullOrWhiteSpace(card.LastSync)) parts.Add(card.LastSync);
            detailText.Text = string.Join(" · ", parts);

            if (!string.IsNullOrWhiteSpace(card.OperationStatus))
            {
                opStatusText.Text = card.OperationStatus;
                opStatusText.SetResourceReference(TextBlock.ForegroundProperty,
                    card.HasOperationError ? "ErrorBrush" : "TextBrush");
                opStatusText.Visibility = Visibility.Visible;
            }
            else
            {
                opStatusText.Visibility = Visibility.Collapsed;
            }

            primaryButton.Content = card.IsBusy
                ? LocalizationService.Translate("Sincronizando…")
                : (string.IsNullOrWhiteSpace(card.ActionLabel) ? LocalizationService.Translate("Connect") : card.ActionLabel);
            primaryButton.IsEnabled = card.CanRunAction && ConnectionCallbacks is not null;
            AutomationProperties.SetName(primaryButton, $"{card.Name}: {primaryButton.Content}");

            var hasOptions = card.CanChangeAccount || card.CanDisconnect || card.HasImportedLibrary;
            optionsButton!.Visibility = hasOptions ? Visibility.Visible : Visibility.Collapsed;
            optionsButton.IsEnabled = !card.IsBusy && ConnectionCallbacks is not null;
        }

        SyncCardState();
        PropertyChangedEventHandler handler = (_, _) =>
        {
            if (_closed || _screen != ConnectionsScreen) return;
            Dispatcher.BeginInvoke(new Action(SyncCardState));
        };
        card.PropertyChanged += handler;
        _unwire.Add(() => card.PropertyChanged -= handler);

        return (container, primaryButton);
    }

    private void OpenConsoleConnectionOptions(ConnectionCardViewModel card, FrameworkElement anchor)
    {
        var panel = new StackPanel();
        panel.Children.Add(RawText(card.Name, 28));

        Button? first = null;
        if (card.CanChangeAccount)
        {
            var btn = Button(LocalizationService.Translate("Change account"), () =>
            {
                Dismiss();
                ConnectionCallbacks?.ChangeAccount(card.Provider);
            }, translate: false);
            btn.MinHeight = 58;
            first ??= btn;
            panel.Children.Add(btn);
        }

        if (card.CanDisconnect)
        {
            var btn = Button(LocalizationService.Translate("Disconnect"), () =>
            {
                Dismiss();
                ConnectionCallbacks?.Disconnect(card.Provider);
            }, translate: false);
            btn.MinHeight = 58;
            first ??= btn;
            panel.Children.Add(btn);
        }

        if (card.HasImportedLibrary)
        {
            var btn = Button(LocalizationService.TranslateKey("ConsoleConnectionsRemoveImported"), () =>
            {
                Dismiss();
                ConfirmConsoleRemoveImported(card);
            }, translate: false);
            btn.MinHeight = 58;
            first ??= btn;
            panel.Children.Add(btn);
        }

        ShowSelectorPopup(panel, anchor, first);
    }

    private void ConfirmConsoleRemoveImported(ConnectionCardViewModel card)
    {
        var panel = new StackPanel();
        panel.Children.Add(RawText(card.Name, 28));
        var prompt = RawText(card.RemovalPrompt, 20);
        prompt.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        panel.Children.Add(prompt);

        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 0) };
        var cancel = Button(LocalizationService.Translate("Cancelar"), Dismiss, translate: false);
        var confirm = Button(LocalizationService.TranslateKey("ConsoleConnectionsConfirmRemove"), () =>
        {
            Dismiss();
            ConnectionCallbacks?.RemoveImported(card.Provider);
        }, translate: false);
        row.Children.Add(cancel);
        row.Children.Add(confirm);
        panel.Children.Add(row);

        ShowModal(panel);
        Dispatcher.BeginInvoke(() => cancel.Focus());
    }

    private FrameworkElement BuildConsoleRetroAchievementsCard()
    {
        var container = new Border
        {
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(18, 14, 18, 14),
            Margin = new Thickness(0, 0, 0, 12)
        };
        container.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
        container.SetResourceReference(Border.BorderBrushProperty, "LineBrush");

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(52) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var badge = new Border
        {
            Width = 42,
            Height = 42,
            CornerRadius = new CornerRadius(8),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        badge.SetResourceReference(Border.BackgroundProperty, "RaisedBrush");
        var icon = ControllerIcons.Create("Logros", 22);
        icon.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "TextBrush");
        badge.Child = icon;
        Grid.SetColumn(badge, 0);
        grid.Children.Add(badge);

        var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 16, 0) };
        var title = RawText("RetroAchievements", 22);
        title.FontWeight = FontWeights.SemiBold;
        title.Margin = new Thickness(0, 0, 0, 2);
        info.Children.Add(title);

        var statusText = RawText("", 16);
        statusText.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        statusText.Margin = new Thickness(0);
        info.Children.Add(statusText);
        Grid.SetColumn(info, 1);
        grid.Children.Add(info);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var syncBtn = RawButton(LocalizationService.Translate("Sync"), () =>
        {
            if (ConnectionCallbacks is { } cb) _ = Safe(cb.SyncRetroAchievementsAsync);
        });
        syncBtn.MinHeight = 48;
        syncBtn.Padding = new Thickness(16, 8, 16, 8);
        syncBtn.Margin = new Thickness(0, 0, 8, 0);

        var connectBtn = RawButton(LocalizationService.Translate("Connect"), OpenConsoleRetroAchievementsDialog);
        connectBtn.MinHeight = 48;
        connectBtn.Padding = new Thickness(16, 8, 16, 8);
        connectBtn.Margin = new Thickness(0, 0, 8, 0);

        var disconnectBtn = RawButton(LocalizationService.Translate("Disconnect"), () =>
        {
            if (ConnectionCallbacks is { } cb) _ = Safe(cb.DisconnectRetroAchievementsAsync);
        });
        disconnectBtn.MinHeight = 48;
        disconnectBtn.Padding = new Thickness(16, 8, 16, 8);
        disconnectBtn.Margin = new Thickness(0);

        actions.Children.Add(syncBtn);
        actions.Children.Add(connectBtn);
        actions.Children.Add(disconnectBtn);
        Grid.SetColumn(actions, 2);
        grid.Children.Add(actions);
        container.Child = grid;

        void SyncRaState()
        {
            var connected = _vm.IsRetroAchievementsConnected;
            statusText.Text = connected
                ? LocalizationService.FormatKey("RetroAchievementsConnectedAs", _vm.RetroAchievementsUserName)
                : LocalizationService.TranslateKey("ConsoleConnectionsRaDisconnected");
            syncBtn.Visibility = connected ? Visibility.Visible : Visibility.Collapsed;
            disconnectBtn.Visibility = connected ? Visibility.Visible : Visibility.Collapsed;
            connectBtn.Visibility = connected ? Visibility.Collapsed : Visibility.Visible;
        }

        SyncRaState();
        PropertyChangedEventHandler vmHandler = (_, e) =>
        {
            if (_closed || _screen != ConnectionsScreen) return;
            if (e.PropertyName is nameof(MainViewModel.IsRetroAchievementsConnected)
                or nameof(MainViewModel.RetroAchievementsUserName)
                or nameof(MainViewModel.RetroAchievementsStatus))
                Dispatcher.BeginInvoke(new Action(SyncRaState));
        };
        _vm.PropertyChanged += vmHandler;
        _unwire.Add(() => _vm.PropertyChanged -= vmHandler);

        return container;
    }

    private void OpenConsoleRetroAchievementsDialog()
    {
        var panel = new StackPanel { MinWidth = 460 };
        panel.Children.Add(RawText("RetroAchievements", 28));
        var hint = Text(LocalizationService.TranslateKey("ConsoleConnectionsRaPrompt"), 18);
        hint.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        panel.Children.Add(hint);

        var userLabel = Text(LocalizationService.TranslateKey("ConsoleConnectionsRaUserLabel"), 16);
        userLabel.Margin = new Thickness(0, 8, 0, 4);
        var userBox = new TextBox
        {
            Text = _vm.RetroAchievementsUserName ?? "",
            FontSize = 20,
            MinHeight = 46,
            Padding = new Thickness(10, 8, 10, 8)
        };
        panel.Children.Add(userLabel);
        panel.Children.Add(userBox);

        var keyLabel = Text(LocalizationService.TranslateKey("ConsoleConnectionsRaKeyLabel"), 16);
        keyLabel.Margin = new Thickness(0, 12, 0, 4);
        var keyBox = new PasswordBox
        {
            FontSize = 20,
            MinHeight = 46,
            Padding = new Thickness(10, 8, 10, 8)
        };
        panel.Children.Add(keyLabel);
        panel.Children.Add(keyBox);

        var errorText = RawText("", 16);
        errorText.SetResourceReference(TextBlock.ForegroundProperty, "ErrorBrush");
        errorText.Visibility = Visibility.Collapsed;
        panel.Children.Add(errorText);

        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 14, 0, 0) };
        var cancel = Button(LocalizationService.Translate("Cancelar"), Dismiss, translate: false);
        var submit = RawAsyncButton(LocalizationService.Translate("Connect"), async () =>
        {
            errorText.Visibility = Visibility.Collapsed;
            var ok = await _vm.ConnectRetroAchievementsAsync(userBox.Text, keyBox.Password);
            if (ok)
            {
                keyBox.Clear();
                Dismiss();
            }
            else
            {
                errorText.Text = LocalizationService.Translate(_vm.RetroAchievementsStatus);
                errorText.Visibility = Visibility.Visible;
            }
        });
        row.Children.Add(cancel);
        row.Children.Add(submit);
        panel.Children.Add(row);

        ShowModal(panel);
        Dispatcher.BeginInvoke(() => userBox.Focus());
    }

    private static readonly ConnectionLogoGeometryConverter ConnectionLogoConverter = new();

    private static FrameworkElement CreateConnectionBrandLogo(ConnectionCardViewModel card)
    {
        if (string.Equals(card.LogoAsset, "amazon", StringComparison.OrdinalIgnoreCase))
        {
            return new Image
            {
                Source = new System.Windows.Media.Imaging.BitmapImage(new Uri("pack://application:,,,/LaunchLess;component/Assets/Connections/amazon-games.png")),
                Width = 34,
                Height = 26,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
        }

        if (ConnectionLogoConverter.Convert(card.LogoAsset, typeof(Geometry), null!, System.Globalization.CultureInfo.InvariantCulture) is Geometry geometry
            && !geometry.IsEmpty())
        {
            var path = new System.Windows.Shapes.Path
            {
                Data = geometry,
                Width = 28,
                Height = 28,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            path.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "TextBrush");
            return path;
        }

        var initials = new TextBlock
        {
            Text = card.BrandInitials,
            FontSize = card.BrandInitials.Length > 2 ? 12 : 16,
            FontWeight = FontWeights.Bold,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        initials.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        return initials;
    }
}

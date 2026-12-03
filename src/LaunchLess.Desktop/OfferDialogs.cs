using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Offers;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Services.Offers;
using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;

namespace LaunchLess.Desktop;

public sealed class OfferGameLinkWindow : Window
{
    private readonly ICollectionView _gamesView;
    private readonly ListBox _games;
    private readonly Button _confirm;
    private Game? _lastVisibleSelection;

    public OfferGameLinkWindow(IReadOnlyList<Game> games, bool hasExistingLink)
    {
        Title = LocalizationService.Translate("Vincular oferta a un juego");
        var workArea = SystemParameters.WorkArea;
        MaxWidth = Math.Max(1, workArea.Width);
        MaxHeight = Math.Max(1, workArea.Height);
        Width = Math.Min(680, MaxWidth);
        Height = Math.Min(620, MaxHeight);
        MinWidth = Math.Min(560, Width);
        MinHeight = Math.Min(480, Height);
        ResizeMode = ResizeMode.CanResizeWithGrip;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SetResourceReference(BackgroundProperty, "CanvasBrush");
        SetResourceReference(ForegroundProperty, "TextBrush");
        var gamesView = CollectionViewSource.GetDefaultView(games);
        var gamesList = new ListBox
        {
            ItemsSource = gamesView,
            DisplayMemberPath = nameof(Game.Title),
            Margin = new Thickness(0, 12, 0, 0),
            SelectionMode = SelectionMode.Single
        };
        VirtualizingPanel.SetIsVirtualizing(gamesList, true);
        VirtualizingPanel.SetVirtualizationMode(gamesList, VirtualizationMode.Recycling);
        gamesList.SetValue(ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Auto);
        gamesList.SetValue(ScrollViewer.HorizontalScrollBarVisibilityProperty, ScrollBarVisibility.Disabled);
        gamesList.SetValue(ScrollViewer.CanContentScrollProperty, true);
        _games = gamesList;
        _gamesView = gamesView;

        var root = new DockPanel { Margin = new Thickness(24) };
        var footer = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        DockPanel.SetDock(footer, Dock.Bottom);
        if (hasExistingLink)
        {
            var unlink = CreateButton("Desvincular", "SecondaryButton");
            unlink.Margin = new Thickness(0, 0, 8, 0);
            unlink.Click += (_, _) => { IsUnlinkRequested = true; DialogResult = true; };
            footer.Children.Add(unlink);
        }
        var cancel = CreateButton("Cancelar", "SecondaryButton");
        cancel.Margin = new Thickness(0, 0, 8, 0);
        cancel.IsCancel = true;
        cancel.Click += (_, _) => DialogResult = false;
        _confirm = CreateButton("Vincular selección", "PrimaryButton");
        _confirm.IsDefault = true;
        _confirm.IsEnabled = false;
        _confirm.Click += (_, _) =>
        {
            if (!UpdateConfirmationState())
            {
                SelectedGame = null;
                DialogResult = false;
                return;
            }
            SelectedGame = gamesList.SelectedItem as Game;
            DialogResult = SelectedGame is not null;
        };
        footer.Children.Add(cancel);
        footer.Children.Add(_confirm);
        root.Children.Add(footer);

        var content = new Grid();
        content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        content.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var heading = new TextBlock { Text = LocalizationService.Translate("Vincular oferta a un juego"), FontSize = 24, FontWeight = FontWeights.SemiBold };
        content.Children.Add(heading);
        var description = new TextBlock
        {
            Text = LocalizationService.Translate("El vínculo es manual y solo se usa para mostrar esta oferta junto al juego seleccionado. No cambia la propiedad ni las copias de la biblioteca."),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 7, 0, 14)
        };
        Grid.SetRow(description, 1);
        content.Children.Add(description);
        var search = new TextBox { MinHeight = 36, Padding = new Thickness(9, 5, 9, 5), ToolTip = LocalizationService.Translate("Filtrar juegos por título") };
        Presentation.SearchBoxFocus.SetClearFocusOnOutsideClick(search, true);
        Grid.SetRow(search, 2);
        content.Children.Add(search);
        gamesView.Filter = item => item is Game game && game.Title.Contains(search.Text.Trim(), StringComparison.CurrentCultureIgnoreCase);
        search.TextChanged += (_, _) => RefreshFilteredGames();
        gamesList.SelectionChanged += (_, _) =>
        {
            if (gamesList.SelectedItem is Game selected) _lastVisibleSelection = selected;
            UpdateConfirmationState();
        };
        gamesList.MouseDoubleClick += (_, _) => _confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Grid.SetRow(gamesList, 3);
        content.Children.Add(gamesList);
        root.Children.Add(content);
        Content = root;
        DialogWindowAppearance.UseTitleBar(this);
        Loaded += (_, _) => search.Focus();
    }

    public Game? SelectedGame { get; private set; }
    public bool IsUnlinkRequested { get; private set; }

    private void RefreshFilteredGames()
    {
        var selected = _games.SelectedItem as Game ?? _lastVisibleSelection;
        _gamesView.Refresh();
        if (selected is not null && _gamesView.Contains(selected))
            _games.SelectedItem = selected;
        else
            _games.SelectedItem = null;
        UpdateConfirmationState();
    }

    private bool UpdateConfirmationState()
    {
        _confirm.IsEnabled = _games.SelectedItem is Game selected && _games.Items.Contains(selected);
        return _confirm.IsEnabled;
    }

    private Button CreateButton(string label, string style)
    {
        var button = new Button { Content = LocalizationService.Translate(label), MinHeight = 38, Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(0, 0, 0, 8) };
        button.SetResourceReference(StyleProperty, style);
        return button;
    }
}

public sealed class OfferWatchSettingsWindow : Window
{
    private readonly TextBox _target;
    private readonly TextBlock _validationError;
    private readonly CheckBox _notifications;
    private readonly OfferMoney _currencyReference;

    public OfferWatchSettingsWindow(GameOffer offer, OfferWatchRule? existingRule)
    {
        _currencyReference = offer.CurrentPrice ?? throw new InvalidOperationException("Esta oferta no tiene un precio verificable.");
        Title = LocalizationService.Translate("Alerta de precio");
        var workArea = SystemParameters.WorkArea;
        MaxWidth = Math.Max(1, workArea.Width);
        MaxHeight = Math.Max(1, workArea.Height);
        Width = Math.Min(540, MaxWidth);
        Height = Math.Min(430, MaxHeight);
        MinWidth = Math.Min(400, Width);
        MinHeight = Math.Min(320, Height);
        ResizeMode = ResizeMode.CanResizeWithGrip;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SetResourceReference(BackgroundProperty, "CanvasBrush");
        SetResourceReference(ForegroundProperty, "TextBrush");

        var root = new Grid { Margin = new Thickness(24) };
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var footer = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        Grid.SetRow(footer, 1);
        var cancel = new Button { Content = LocalizationService.Translate("Cancelar"), MinHeight = 38, Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(0, 0, 8, 0), IsCancel = true };
        cancel.SetResourceReference(StyleProperty, "SecondaryButton");
        cancel.Click += (_, _) => DialogResult = false;
        var save = new Button { Content = LocalizationService.Translate("Guardar alerta"), MinHeight = 38, Padding = new Thickness(12, 6, 12, 6), IsDefault = true };
        save.SetResourceReference(StyleProperty, "PrimaryButton");
        save.Click += Save_Click;
        footer.Children.Add(cancel);
        footer.Children.Add(save);
        root.Children.Add(footer);

        var content = new StackPanel();
        content.Children.Add(new TextBlock { Text = LocalizationService.Translate("Avisarme cuando baje"), FontSize = 24, FontWeight = FontWeights.SemiBold });
        content.Children.Add(new TextBlock { Text = offer.Title, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 12) });
        content.Children.Add(new TextBlock { Text = LocalizationService.Format("Precio de referencia: {0} · {1}", _currencyReference.ToDisplayString(), offer.Store), Opacity = .78, TextWrapping = TextWrapping.Wrap });
        if (offer.HistoricalLow is { } historicalLow)
        {
            var lowText = historicalLow.FormatContextLabel(CultureInfo.CurrentCulture);
            if (offer.IsAtOrBelowHistoricalLow)
                lowText += " · " + LocalizationService.TranslateKey("OfferHistoricalLowBadge");
            var lowBlock = new TextBlock
            {
                Text = lowText,
                TextWrapping = TextWrapping.Wrap,
                Opacity = .88,
                Margin = new Thickness(0, 4, 0, 0)
            };
            if (offer.IsAtOrBelowHistoricalLow)
                lowBlock.SetResourceReference(TextBlock.ForegroundProperty, "OfferDiscountBrush");
            content.Children.Add(lowBlock);
        }
        content.Children.Add(new TextBlock { Text = LocalizationService.Format("Precio máximo ({0})", _currencyReference.Currency), Margin = new Thickness(0, 16, 0, 5) });
        var amount = existingRule?.TargetPrice is { } previous && previous.Currency == _currencyReference.Currency
            ? previous.Amount : _currencyReference.Amount;
        _target = new TextBox { Text = amount.ToString($"F{_currencyReference.FractionDigits}", CultureInfo.CurrentCulture), MinHeight = 38, Padding = new Thickness(9, 5, 9, 5) };
        content.Children.Add(_target);
        _validationError = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
            Margin = new Thickness(0, 5, 0, 0)
        };
        _validationError.SetResourceReference(TextBlock.ForegroundProperty, "ErrorBrush");
        System.Windows.Automation.AutomationProperties.SetLiveSetting(_validationError, System.Windows.Automation.AutomationLiveSetting.Assertive);
        content.Children.Add(_validationError);
        _target.TextChanged += (_, _) => _validationError.Visibility = Visibility.Collapsed;
        _notifications = new CheckBox
        {
            Content = new TextBlock
            {
                Text = LocalizationService.Translate("Mostrar una notificación de Windows al cruzar el precio"),
                TextWrapping = TextWrapping.Wrap
            },
            IsChecked = existingRule?.NotificationsEnabled ?? false,
            Margin = new Thickness(0, 14, 0, 0)
        };
        content.Children.Add(_notifications);
        content.Children.Add(new TextBlock
        {
            Text = LocalizationService.Translate("El primer precio consultado solo establece la referencia. La alerta se activa al pasar de estar por encima del objetivo a igualarlo o quedar por debajo. No se convierten monedas."),
            TextWrapping = TextWrapping.Wrap,
            Opacity = .78,
            Margin = new Thickness(0, 13, 0, 0)
        });
        var scroll = new ScrollViewer
        {
            Content = content,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            CanContentScroll = false
        };
        root.Children.Add(scroll);
        Content = root;
        DialogWindowAppearance.UseTitleBar(this);
        Loaded += (_, _) => { _target.Focus(); _target.SelectAll(); };
    }

    public OfferMoney TargetPrice { get; private set; } = null!;
    public bool NotificationsEnabled => _notifications.IsChecked == true;

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (!OfferTargetPriceParser.TryParse(_target.Text, _currencyReference, CultureInfo.CurrentCulture,
                out var targetPrice, out var errorMessage))
        {
            _validationError.Text = LocalizationService.Translate(errorMessage);
            _validationError.Visibility = Visibility.Visible;
            return;
        }
        _validationError.Visibility = Visibility.Collapsed;
        TargetPrice = targetPrice!;
        DialogResult = true;
    }
}

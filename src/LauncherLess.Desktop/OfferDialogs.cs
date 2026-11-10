using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Models.Offers;
using LauncherLess.Desktop.Infrastructure;
using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;

namespace LauncherLess.Desktop;

public sealed class OfferGameLinkWindow : Window
{
    private readonly ICollectionView _gamesView;
    private readonly ListBox _games;
    private readonly Button _confirm;

    public OfferGameLinkWindow(IReadOnlyList<Game> games, bool hasExistingLink)
    {
        Title = LocalizationService.Translate("Vincular oferta a un juego");
        Width = 680;
        Height = 620;
        MinWidth = 560;
        MinHeight = 480;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SetResourceReference(BackgroundProperty, "CanvasBrush");
        SetResourceReference(ForegroundProperty, "TextBrush");
        var gamesView = CollectionViewSource.GetDefaultView(games);
        var gamesList = new ListBox { ItemsSource = gamesView, DisplayMemberPath = nameof(Game.Title), Margin = new Thickness(0, 12, 0, 0) };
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
        cancel.Click += (_, _) => DialogResult = false;
        _confirm = CreateButton("Vincular selección", "PrimaryButton");
        _confirm.IsEnabled = false;
        _confirm.Click += (_, _) =>
        {
            SelectedGame = gamesList.SelectedItem as Game;
            DialogResult = SelectedGame is not null;
        };
        footer.Children.Add(cancel);
        footer.Children.Add(_confirm);
        root.Children.Add(footer);

        var content = new StackPanel();
        content.Children.Add(new TextBlock { Text = LocalizationService.Translate("Vincular oferta a un juego"), FontSize = 24, FontWeight = FontWeights.SemiBold });
        content.Children.Add(new TextBlock
        {
            Text = LocalizationService.Translate("El vínculo es manual y solo se usa para mostrar esta oferta junto al juego seleccionado. No cambia la propiedad ni las copias de la biblioteca."),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 7, 0, 14)
        });
        var search = new TextBox { MinHeight = 36, Padding = new Thickness(9, 5, 9, 5), ToolTip = LocalizationService.Translate("Filtrar juegos por título") };
        search.TextChanged += (_, _) => gamesView.Refresh();
        content.Children.Add(search);
        gamesView.Filter = item => item is Game game && game.Title.Contains(search.Text.Trim(), StringComparison.CurrentCultureIgnoreCase);
        gamesList.SelectionChanged += (_, _) => _confirm.IsEnabled = gamesList.SelectedItem is Game;
        gamesList.MouseDoubleClick += (_, _) => _confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        content.Children.Add(gamesList);
        root.Children.Add(content);
        Content = root;
    }

    public Game? SelectedGame { get; private set; }
    public bool IsUnlinkRequested { get; private set; }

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
    private readonly CheckBox _notifications;
    private readonly OfferMoney _currencyReference;

    public OfferWatchSettingsWindow(GameOffer offer, OfferWatchRule? existingRule)
    {
        _currencyReference = offer.CurrentPrice ?? throw new InvalidOperationException("Esta oferta no tiene un precio verificable.");
        Title = LocalizationService.Translate("Alerta de precio");
        Width = 500;
        Height = 350;
        MinWidth = 440;
        MinHeight = 320;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SetResourceReference(BackgroundProperty, "CanvasBrush");
        SetResourceReference(ForegroundProperty, "TextBrush");

        var root = new DockPanel { Margin = new Thickness(24) };
        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
        DockPanel.SetDock(footer, Dock.Bottom);
        var cancel = new Button { Content = LocalizationService.Translate("Cancelar"), MinHeight = 38, Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(0, 0, 8, 0) };
        cancel.SetResourceReference(StyleProperty, "SecondaryButton");
        cancel.Click += (_, _) => DialogResult = false;
        var save = new Button { Content = LocalizationService.Translate("Guardar alerta"), MinHeight = 38, Padding = new Thickness(12, 6, 12, 6) };
        save.SetResourceReference(StyleProperty, "PrimaryButton");
        save.Click += Save_Click;
        footer.Children.Add(cancel);
        footer.Children.Add(save);
        root.Children.Add(footer);

        var content = new StackPanel();
        content.Children.Add(new TextBlock { Text = LocalizationService.Translate("Avisarme cuando baje"), FontSize = 24, FontWeight = FontWeights.SemiBold });
        content.Children.Add(new TextBlock { Text = offer.Title, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 12) });
        content.Children.Add(new TextBlock { Text = LocalizationService.Format("Precio de referencia: {0} · {1}", _currencyReference.ToDisplayString(), offer.Store), Opacity = .78, TextWrapping = TextWrapping.Wrap });
        content.Children.Add(new TextBlock { Text = LocalizationService.Format("Precio máximo ({0})", _currencyReference.Currency), Margin = new Thickness(0, 16, 0, 5) });
        var amount = existingRule?.TargetPrice is { } previous && previous.Currency == _currencyReference.Currency
            ? previous.Amount : _currencyReference.Amount;
        _target = new TextBox { Text = amount.ToString($"F{_currencyReference.FractionDigits}", CultureInfo.CurrentCulture), MinHeight = 38, Padding = new Thickness(9, 5, 9, 5) };
        content.Children.Add(_target);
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
        root.Children.Add(content);
        Content = root;
    }

    public OfferMoney TargetPrice { get; private set; } = null!;
    public bool NotificationsEnabled => _notifications.IsChecked == true;

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (!decimal.TryParse(_target.Text.Trim(), NumberStyles.Number, CultureInfo.CurrentCulture, out var amount)
            && !decimal.TryParse(_target.Text.Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out amount))
        {
            MessageBox.Show(this, LocalizationService.Translate("Escribe un precio válido con los decimales de esta moneda."), LocalizationService.Translate("Precio objetivo"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (amount < 0)
        {
            MessageBox.Show(this, LocalizationService.Translate("El precio objetivo no puede ser negativo."), LocalizationService.Translate("Precio objetivo"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var scale = _currencyReference.FractionDigits switch { 0 => 1m, 1 => 10m, 2 => 100m, 3 => 1000m, _ => throw new InvalidOperationException("La moneda no tiene una precisión compatible.") };
        var scaled = amount <= long.MaxValue / scale ? amount * scale : -1m;
        if (scaled < 0 || scaled != decimal.Truncate(scaled) || scaled > long.MaxValue)
        {
            MessageBox.Show(this, LocalizationService.Translate("Ese precio tiene más decimales de los permitidos para esta moneda."), LocalizationService.Translate("Precio objetivo"), MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        TargetPrice = new OfferMoney(decimal.ToInt64(scaled), _currencyReference.Currency, _currencyReference.FractionDigits);
        DialogResult = true;
    }
}

using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Models.Achievements;
using LauncherLess.Desktop.Presentation;
using LauncherLess.Desktop.Services;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Shapes;

namespace LauncherLess.Desktop;

public sealed partial class ControllerWindow
{
    private readonly GameInstallService _gameInstall;
    private CancellationTokenSource? _achievementSummaryCancellation;
    private long? _detailPlayCopyId;
    private long? _achievementCopyId;
    private int _achievementSummaryGeneration;
    private int _detailsRenderGeneration;
    private bool _achievementFromHome;
    private bool _restoreHomeAchievementFocus;
    private bool _restoreDetailAchievementFocus;
    private Button? _detailPrimaryButton;
    private string[] _previewArtworkCandidates = [];
    private int _previewArtworkCandidateIndex = -1;

    private void PreviewGame(Game game)
    {
        _focusedGame = game.Id;
        _background.Source = null;
        _previewArtworkCandidates = game.HeroArtworkCandidates.Append(game.ArtworkSource)
            .Where(source => !string.IsNullOrWhiteSpace(source)).Select(source => source!)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        _previewArtworkCandidateIndex = -1;
        SetNextPreviewArtwork();
        var isDetail = _detail is not null;
        var home = _screen == "Inicio" && !isDetail;
        _background.Opacity = isDetail ? .84 : home ? 1 : .12;
        _scrim.Opacity = isDetail ? .91 : home ? 1 : 0;
        AnimateGamePreview();
        _notice.Text = "";

        if (!home) return;
        _homeInfo.Children.Clear();
        _homeInfo.Children.Add(RawText(game.Title, 42));
        _homeInfo.Children.Add(RawText(game.SourcesLabel + " · " + game.PlaytimeLabel, 20));

        var playCopy = ChoosePlayCopy(game);
        if (playCopy is not null)
        {
            var play = AsyncButton(InitialActionLabel(playCopy), () => RunPrimaryActionAsync(game, playCopy));
            play.SetResourceReference(StyleProperty, "PrimaryButton");
            play.SetResourceReference(ForegroundProperty, "AccentTextBrush");
            play.MinWidth = 190;
            play.MinHeight = 58;
            if (!playCopy.IsInstalled && (playCopy.Store is "Steam" or "Epic"))
                _ = RefreshHomeActionAsync(game, playCopy, play);
            var actions = new WrapPanel();
            actions.Children.Add(play);
            actions.Children.Add(Button("Más acciones", () => Context(game)));
            _homeInfo.Children.Add(actions);
        }

        var summary = CreateAchievementSummary(game, true);
        _homeInfo.Children.Add(summary);
        _homeInfo.Margin = new Thickness(22, Math.Clamp(Height * .15, 60, 170), 0, 0);
        _homeInfo.MaxWidth = Math.Max(400, Width * .48);
        _homeInfo.HorizontalAlignment = HorizontalAlignment.Left;
        _homeInfo.SetValue(TextElement.ForegroundProperty, Brushes.White);
        if (_restoreHomeAchievementFocus)
        {
            _restoreHomeAchievementFocus = false;
            FocusFirst(summary);
        }
    }

    private void BackgroundImageFailed(object? sender, ExceptionRoutedEventArgs e) => SetNextPreviewArtwork();

    private void SetNextPreviewArtwork()
    {
        while (++_previewArtworkCandidateIndex < _previewArtworkCandidates.Length)
        {
            var source = ResolveArtwork(_previewArtworkCandidates[_previewArtworkCandidateIndex]);
            if (source is null) continue;
            _background.Source = source;
            return;
        }
        _background.Source = null;
    }

    private static ImageSource? ResolveArtwork(string? source)
    {
        if (string.IsNullOrWhiteSpace(source)) return null;
        try
        {
            return new FileImageConverter().Convert(source, typeof(ImageSource), 1600, CultureInfo.CurrentCulture) as ImageSource;
        }
        catch (Exception error) when (error is IOException or UriFormatException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    private void RenderGameDetails(Game game)
    {
        PreviewGame(game);
        var generation = ++_detailsRenderGeneration;
        _detailPrimaryButton = null;
        if (_detailPlayCopyId is null || game.Copies.All(copy => copy.Id != _detailPlayCopyId))
            _detailPlayCopyId = ChoosePlayCopy(game)?.Id;

        var layout = new Grid { Margin = new Thickness(16, Math.Max(24, Height * .06), 16, 20), MinHeight = Math.Max(430, Height * .62) };
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.2, GridUnitType.Star) });
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(34) });
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var information = new StackPanel { VerticalAlignment = VerticalAlignment.Center, MaxWidth = Width * .57 };
        information.Children.Add(RawText(game.Title, 46));
        information.Children.Add(RawText(game.CopiesLabel + " · " + game.PlaytimeLabel, 20));
        var description = new TextBlock
        {
            Text = LocalizationService.Translate("Cargando descripción…"), FontSize = 22, TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis, MaxHeight = 118, Margin = new Thickness(0, 18, 0, 10)
        };
        information.Children.Add(description);
        var fullDescription = Button("Ver descripción", () => ShowFullDescription(game.Title, description.Text));
        fullDescription.Visibility = Visibility.Collapsed;
        information.Children.Add(fullDescription);
        if (_partial) information.Children.Add(Text("Esta copia puede requerir teclado o ratón.", 18));
        Grid.SetColumn(information, 0); layout.Children.Add(information);

        var actions = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        if (game.Copies.Count > 1)
        {
            actions.Children.Add(Text("Copia", 17));
            var copies = new ComboBox
            {
                ItemsSource = game.Copies, DisplayMemberPath = "DisplayLabel", MinHeight = 56,
                FontSize = 22, Margin = new Thickness(0, 0, 0, 18),
                SelectedItem = game.Copies.FirstOrDefault(copy => copy.Id == _detailPlayCopyId)
            };
            copies.SelectionChanged += (_, _) =>
            {
                if (copies.SelectedItem is not GameCopy selected) return;
                _detailPlayCopyId = selected.Id;
                _ = RefreshDetailActionAsync(game, selected, generation);
            };
            actions.Children.Add(copies);
        }

        var actionRow = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
        var selectedCopy = game.Copies.FirstOrDefault(copy => copy.Id == _detailPlayCopyId);
        if (selectedCopy is not null)
        {
            _detailPrimaryButton = AsyncButton(InitialActionLabel(selectedCopy), () => RunDetailPrimaryActionAsync(game, generation));
            _detailPrimaryButton.SetResourceReference(StyleProperty, "PrimaryButton");
            _detailPrimaryButton.SetResourceReference(ForegroundProperty, "AccentTextBrush");
            _detailPrimaryButton.FontSize = 25;
            _detailPrimaryButton.MinWidth = 220;
            _detailPrimaryButton.MinHeight = 64;
            _detailPrimaryButton.Margin = new Thickness(0, 0, 12, 12);
            actionRow.Children.Add(_detailPrimaryButton);
            _ = RefreshDetailActionAsync(game, selectedCopy, generation);
        }
        var more = Button("Más acciones", () => Context(game));
        var dots = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        for (var index = 0; index < 3; index++) dots.Children.Add(new Ellipse { Width = 6, Height = 6, Margin = new Thickness(3), Fill = Brushes.White });
        more.Content = dots;
        AutomationProperties.SetName(more, "Más acciones");
        more.MinWidth = 68; more.MinHeight = 64; more.Margin = new Thickness(0, 0, 12, 12);
        actionRow.Children.Add(more);
        actions.Children.Add(actionRow);

        var favorite = AsyncButton(game.IsFavorite ? "Quitar de favoritos" : "Añadir a favoritos", () => ToggleDetailFavoriteAsync(game, generation));
        favorite.MinHeight = 58; favorite.HorizontalAlignment = HorizontalAlignment.Left;
        favorite.SetResourceReference(StyleProperty, "SecondaryButton");
        actions.Children.Add(favorite);
        var achievementSummary = CreateAchievementSummary(game, false);
        actions.Children.Add(achievementSummary);
        Grid.SetColumn(actions, 2); layout.Children.Add(actions);
        _body.Children.Add(layout);

        _ = LoadGameDescriptionAsync(game.Id, description, fullDescription, generation);
        if (_restoreDetailAchievementFocus)
        {
            _restoreDetailAchievementFocus = false;
            FocusFirst(achievementSummary);
        }
        else if (_detailPrimaryButton is not null) FocusFirst(_detailPrimaryButton);
        else FocusFirst(actions);
    }

    private async Task LoadGameDescriptionAsync(long gameId, TextBlock target, Button fullDescription, int generation)
    {
        try
        {
            var metadata = await Task.Run(() => _store.GetMetadataSnapshotAsync(gameId));
            if (_closed || _detail?.Id != gameId || generation != _detailsRenderGeneration) return;
            var value = metadata.GetDisplayValue(GameMetadataField.Description);
            target.Text = value.Length > 0 ? value : "Descripción no disponible.";
            fullDescription.Visibility = value.Length > 160 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            if (!_closed && _detail?.Id == gameId && generation == _detailsRenderGeneration)
                target.Text = LocalizationService.Translate("No se pudo cargar la descripción guardada.");
        }
    }

    private void ShowFullDescription(string title, string description)
    {
        var panel = new StackPanel();
        panel.Children.Add(RawText(title + " · " + LocalizationService.Translate("Descripción"), 30));
        panel.Children.Add(new TextBlock { Text = description, FontSize = 22, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 20) });
        panel.Children.Add(Button("Volver a la ficha", Dismiss));
        ShowModal(panel);
    }

    private async Task RefreshDetailActionAsync(Game game, GameCopy copy, int generation)
    {
        var capability = await _gameInstall.GetCapabilityAsync(copy);
        if (_closed || _detail?.Id != game.Id || generation != _detailsRenderGeneration
            || _detailPlayCopyId != copy.Id || _detailPrimaryButton is null) return;
        _detailPrimaryButton.Content = LocalizationService.Translate(capability.Label);
        AutomationProperties.SetName(_detailPrimaryButton, LocalizationService.Translate(capability.Label));
    }

    private async Task RefreshHomeActionAsync(Game game, GameCopy copy, Button button)
    {
        var capability = await _gameInstall.GetCapabilityAsync(copy);
        if (_closed || _screen != "Inicio" || _detail is not null || _focusedGame != game.Id || !button.IsVisible) return;
        button.Content = capability.Label;
        AutomationProperties.SetName(button, capability.Label);
    }

    private async Task ToggleDetailFavoriteAsync(Game game, int generation)
    {
        _vm.SelectedGame = game;
        await _vm.ToggleFavoriteCommand.ExecuteAsync();
        if (_closed || generation != _detailsRenderGeneration) return;
        await ReloadAsync();
    }

    private GameCopy? ChoosePlayCopy(Game game) => game.Copies.FirstOrDefault(copy => copy.IsInstalled)
        ?? game.Copies.FirstOrDefault(copy => copy.Store == "Steam")
        ?? game.Copies.FirstOrDefault(copy => copy.Store == "Epic")
        ?? game.Copies.FirstOrDefault();

    private static string InitialActionLabel(GameCopy copy)
    {
        if (copy.IsInstalled) return "Jugar";
        if ((copy.Store == "Epic" && copy.OwnershipStatus != "CurrentAccount")
            || (copy.Store == "Steam" && (copy.OwnershipStatus is "Missing" or "OtherAccount" or "Disconnected"))) return "Abrir tienda";
        return copy.Store switch
        {
            "Steam" => "Instalar en Steam",
            "Epic" => "Instalar en Epic",
            "GOG" => "Abrir GOG",
            _ => "Jugar"
        };
    }

    private async Task RunPrimaryActionAsync(Game game, GameCopy copy)
    {
        var fallbackReason = "";
        if (!copy.IsInstalled && (copy.Store is "Steam" or "Epic" or "GOG"))
        {
            var capability = await _gameInstall.GetCapabilityAsync(copy);
            if (!capability.Available) throw new InvalidOperationException(capability.Reason);
            if (capability.IsInstallRequest)
            {
                if (copy.Store is "Epic" or "GOG")
                    _vm.RequestDownload(game, copy, "Install");
                else
                    await _gameInstall.RequestInstallAsync(copy);
                if (copy.Store is "Epic" or "GOG") return;
                _notice.Text = LocalizationService.Translate("Instalación solicitada en ") + copy.Store + ". Vuelve a LauncherLess al terminar para actualizar el estado.";
                return;
            }
            if (capability.OpensStorePage)
            {
                await _gameInstall.OpenStorePageAsync(copy);
                _notice.Text = capability.Reason;
                return;
            }
            fallbackReason = capability.Reason;
        }
        await LaunchAsync(game, copy);
        if (fallbackReason.Length > 0) _notice.Text = fallbackReason + " " + _vm.StatusMessage;
    }

    private async Task RunDetailPrimaryActionAsync(Game game, int generation)
    {
        if (_closed || generation != _detailsRenderGeneration || _detail?.Id != game.Id) return;
        var copy = game.Copies.FirstOrDefault(item => item.Id == _detailPlayCopyId);
        if (copy is null) throw new InvalidOperationException("Selecciona una copia disponible para este juego.");
        await RunPrimaryActionAsync(game, copy);
    }

    private StackPanel CreateAchievementSummary(Game game, bool fromHome)
    {
        var panel = new StackPanel { Margin = new Thickness(0, 18, 0, 4), MaxWidth = fromHome ? 620 : double.PositiveInfinity };
        panel.Children.Add(Text("Logros del juego", 18));
        var achievementCopies = game.Copies.Where(copy => copy.Store is "Steam" or "Epic").ToArray();
        var selector = new ComboBox
        {
            ItemsSource = achievementCopies, DisplayMemberPath = "DisplayLabel", FontSize = 19,
            MinHeight = 48, Margin = new Thickness(0, 0, 0, 8), Visibility = achievementCopies.Length > 1 ? Visibility.Visible : Visibility.Collapsed
        };
        panel.Children.Add(selector);

        var card = Button(achievementCopies.Length == 0 ? "Este origen no ofrece logros" : "Cargando logros…", () =>
        {
            if (selector.SelectedItem is GameCopy copy) OpenGameAchievements(game, copy, fromHome);
        });
        AutomationProperties.SetName(card, LocalizationService.Format("Abrir logros de {0}", game.Title));
        card.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        card.MinHeight = fromHome ? 100 : 128;
        card.Padding = new Thickness(14);
        card.SetResourceReference(StyleProperty, "NavigationButton");
        panel.Children.Add(card);
        if (achievementCopies.Length == 0)
        {
            card.IsEnabled = false;
            return panel;
        }

        var content = new StackPanel();
        var heading = new StackPanel { Orientation = Orientation.Horizontal };
        heading.Children.Add(ControllerIcons.Create("Logros", 24));
        heading.Children.Add(new TextBlock { Text = LocalizationService.Translate("  Tus logros"), FontSize = 21, FontWeight = FontWeights.SemiBold });
        content.Children.Add(heading);
        var count = new TextBlock { Text = LocalizationService.Translate("Cargando progreso guardado…"), FontSize = 18, Margin = new Thickness(0, 8, 0, 2), TextWrapping = TextWrapping.Wrap };
        var progress = new ProgressBar { Maximum = 1, Height = 6, Margin = new Thickness(0, 7, 0, 4), Visibility = Visibility.Collapsed };
        var tiers = new TextBlock { FontSize = 16, Margin = new Thickness(0, 3, 0, 0), TextWrapping = TextWrapping.Wrap };
        content.Children.Add(count); content.Children.Add(progress); content.Children.Add(tiers);
        card.Content = content;

        var gameId = game.Id;
        var generation = ++_achievementSummaryGeneration;
        _achievementSummaryCancellation?.Cancel();
        _achievementSummaryCancellation?.Dispose();
        _achievementSummaryCancellation = new CancellationTokenSource();
        var cancellationToken = _achievementSummaryCancellation.Token;
        var selectionGeneration = 0;

        async Task SelectCopyAsync(GameCopy copy, bool persist)
        {
            var request = ++selectionGeneration;
            card.Content = content;
            card.IsEnabled = true;
            count.Text = LocalizationService.Translate($"Cargando logros de {copy.Store}…");
            count.Visibility = Visibility.Visible;
            AutomationProperties.SetName(card, LocalizationService.Format("Abrir logros de {0}: {1}", game.Title, count.Text));
            progress.Visibility = Visibility.Collapsed;
            tiers.Text = "";
            try
            {
                if (persist) await _store.SetPreferenceAsync(AchievementCopyPreference(gameId), copy.Id.ToString(CultureInfo.InvariantCulture), cancellationToken);
                await LoadAchievementSummaryAsync(game, copy, card, count, progress, tiers,
                    () => request == selectionGeneration && generation == _achievementSummaryGeneration && (fromHome
                        ? _screen == "Inicio" && _detail is null && _focusedGame == gameId
                        : _detail?.Id == gameId), cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        }

        var initializing = true;
        selector.SelectionChanged += (_, _) =>
        {
            if (!initializing && selector.SelectedItem is GameCopy copy)
                _ = Safe(() => SelectCopyAsync(copy, true));
        };
        _ = Safe(async () =>
        {
            try
            {
                var preferred = await _store.GetPreferenceAsync(AchievementCopyPreference(gameId), cancellationToken);
                var selectedCopy = achievementCopies.FirstOrDefault(copy => copy.Id.ToString(CultureInfo.InvariantCulture) == preferred)
                    ?? achievementCopies.FirstOrDefault(copy => copy.Store == "Steam")
                    ?? achievementCopies.First(copy => copy.Store == "Epic");
                selector.SelectedItem = selectedCopy;
                initializing = false;
                if (preferred != selectedCopy.Id.ToString(CultureInfo.InvariantCulture))
                    await _store.SetPreferenceAsync(AchievementCopyPreference(gameId), selectedCopy.Id.ToString(CultureInfo.InvariantCulture), cancellationToken);
                await SelectCopyAsync(selectedCopy, false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        });
        return panel;
    }

    private static string AchievementCopyPreference(long gameId) => $"controller.achievements.copy.{gameId}";

    private async Task LoadAchievementSummaryAsync(Game game, GameCopy copy, Button card, TextBlock count,
        ProgressBar progress, TextBlock tiers, Func<bool> isCurrent, CancellationToken cancellationToken)
    {
        var view = await Task.Run(() => _store.GetAchievementViewAsync(copy.Id, cancellationToken), cancellationToken);
        if (_closed || cancellationToken.IsCancellationRequested || !isCurrent()) return;
        count.Visibility = Visibility.Visible;
        var verified = view.Achievements.Where(item => item.IsVerified).ToArray();
        var unlocked = verified.Count(item => item.IsUnlocked);
        var known = verified.Count(item => item.State != AchievementState.Unknown);
        var complete = view.CatalogComplete && view.ProgressComplete && verified.Length == view.Achievements.Count
            && verified.Length > 0 && verified.All(item => item.State != AchievementState.Unknown);

        if (view.CatalogComplete && verified.Length == 0)
            count.Text = LocalizationService.Translate("Este juego no tiene logros publicados.");
        else if (verified.Length > 0)
            count.Text = complete
                ? (unlocked == verified.Length
                    ? LocalizationService.Translate($"{unlocked} de {verified.Length} · Completado al 100 %")
                    : LocalizationService.Format("{0} de {1} · {2} completado", unlocked, verified.Length,
                        ((double)unlocked / verified.Length).ToString("P0", CultureInfo.CurrentCulture)))
                : (known == 0
                    ? LocalizationService.Translate($"{verified.Length} logros en el catálogo · progreso desconocido")
                    : LocalizationService.Translate($"{unlocked} de {verified.Length} desbloqueados · progreso incompleto"));
        else
        {
            var synchronizedStatus = view.Status.Contains("Progreso sincronizado", StringComparison.OrdinalIgnoreCase);
            count.Text = synchronizedStatus ? "" : view.Status;
            count.Visibility = synchronizedStatus ? Visibility.Collapsed : Visibility.Visible;
        }

        progress.Visibility = complete ? Visibility.Visible : Visibility.Collapsed;
        progress.Value = complete ? (double)unlocked / verified.Length : 0;
        var tierRows = new List<string>();
        foreach (var tier in new[] { ("Bronze", "Bronce"), ("Silver", "Plata"), ("Gold", "Oro"), ("Platinum", "Platino") })
        {
            var items = verified.Where(item => string.Equals(item.Tier, tier.Item1, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (items.Length > 0) tierRows.Add($"{LocalizationService.Translate(tier.Item2)}: {items.Count(item => item.IsUnlocked)}/{items.Length}");
        }
        var awards = (view.Awards ?? []).GroupBy(award => award.AwardType, StringComparer.OrdinalIgnoreCase)
            .Select(group => $"{LocalizationService.Translate(TranslateAward(group.Key))} × {group.Count()}").ToArray();
        var extras = new List<string>();
        if (tierRows.Count > 0) extras.AddRange(tierRows);
        if (awards.Length > 0) extras.Add(LocalizationService.Translate($"Premios oficiales de Epic: {string.Join(", ", awards)}"));
        tiers.Text = string.Join(" · ", extras);
        var timestamp = view.LastSyncedAtUtc is { } synced ? " · " + LocalizationService.Translate("Actualizado ") + synced.ToLocalTime().ToString("d MMM yyyy", CultureInfo.CurrentCulture) : "";
        AutomationProperties.SetName(card, LocalizationService.Format("Abrir logros de {0}: {1}{2}{3}", game.Title, count.Text,
            string.IsNullOrWhiteSpace(view.AccountName) ? "" : " · " + view.AccountName, timestamp));
    }

    private static string TranslateAward(string awardType) => awardType.ToUpperInvariant() switch
    {
        "PLATINUM" => "Platino",
        "GOLD" => "Oro",
        "SILVER" => "Plata",
        "BRONZE" => "Bronce",
        _ => awardType
    };

    private void OpenGameAchievements(Game game, GameCopy copy, bool fromHome)
    {
        _detail = game;
        _achievementCopyId = copy.Id;
        _achievementFromHome = fromHome;
        _achievementPage = true;
        _vm.SelectLibraryGameCommand.Execute(game);
        _vm.SelectedGameCopy = copy;
        Render();
    }

    private void RenderGameAchievements()
    {
        _achievementPage = true;
        ClearBindings();
        _consoleFocus.Visibility = Visibility.Collapsed;
        _body.Children.Clear();
        var game = _detail!;
        _vm.SelectedGame = game;
        var available = game.Copies.Where(copy => copy.Store is "Steam" or "Epic").ToArray();
        var chosen = available.FirstOrDefault(copy => copy.Id == _achievementCopyId)
            ?? available.FirstOrDefault(copy => copy.Store == "Steam")
            ?? available.FirstOrDefault(copy => copy.Store == "Epic")
            ?? game.Copies.FirstOrDefault();
        if (chosen is not null)
        {
            _achievementCopyId = chosen.Id;
            _vm.SelectedGameCopy = chosen;
        }

        var panel = new StackPanel();
        panel.Children.Add(Button(_achievementFromHome ? "Volver a Inicio" : "Volver al juego", Back));
        panel.Children.Add(RawText(game.Title + " · " + LocalizationService.Translate("Logros"), 32));
        AddTrophySummary(panel);
        var controls = new WrapPanel();
        panel.Children.Add(controls);
        if (available.Length > 1)
        {
            var copySelector = new ComboBox
            {
                ItemsSource = available, DisplayMemberPath = "DisplayLabel", SelectedItem = chosen,
                Width = 300, MinHeight = 56, FontSize = 24, Margin = new Thickness(0, 0, 12, 12)
            };
            copySelector.SelectionChanged += async (_, _) =>
            {
                if (copySelector.SelectedItem is not GameCopy selected) return;
                _achievementCopyId = selected.Id;
                _vm.SelectedGameCopy = selected;
                await Safe(() => _store.SetPreferenceAsync(AchievementCopyPreference(game.Id), selected.Id.ToString(CultureInfo.InvariantCulture)));
            };
            controls.Children.Add(copySelector);
        }
        var sync = AsyncButton("Sincronizar logros", () => _vm.SyncAchievementsCommand.ExecuteAsync());
        sync.SetBinding(IsEnabledProperty, new System.Windows.Data.Binding("CanSyncSelectedCopy")); controls.Children.Add(sync);
        var filter = new ComboBox { ItemsSource = _vm.AchievementFilters, DisplayMemberPath = nameof(LocalizedOption.Label), SelectedValuePath = nameof(LocalizedOption.Id), Width = 190, MinHeight = 56, FontSize = 24, Margin = new Thickness(0, 0, 12, 12) };
        filter.SetBinding(ComboBox.SelectedValueProperty, new System.Windows.Data.Binding("SelectedAchievementFilter") { Mode = System.Windows.Data.BindingMode.TwoWay }); controls.Children.Add(filter);
        var order = new ComboBox { ItemsSource = _vm.AchievementSortOptions, DisplayMemberPath = nameof(LocalizedOption.Label), SelectedValuePath = nameof(LocalizedOption.Id), Width = 230, FontSize = 24, MinHeight = 56, Margin = new Thickness(0, 0, 12, 12) };
        order.SetBinding(ComboBox.SelectedValueProperty, new System.Windows.Data.Binding("SelectedAchievementSort") { Mode = System.Windows.Data.BindingMode.TwoWay }); controls.Children.Add(order);
        controls.Children.Add(Button("Buscar logros", () => Keyboard("Buscar logros", _vm.SelectedAchievementSearchText, value => { _vm.SelectedAchievementSearchText = value; RenderGameAchievements(); })));
        var list = new ListBox { MaxHeight = Math.Max(200, Height * .48), FontSize = 22, ItemsSource = _vm.VisibleAchievements, ItemTemplate = AchievementRowTemplate() };
        panel.Children.Add(list);
        _body.Children.Add(panel);
        FocusFirst(panel);
    }
}

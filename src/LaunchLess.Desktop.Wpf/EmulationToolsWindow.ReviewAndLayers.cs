using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Emulation;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Emulation;
using Microsoft.Win32;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace LaunchLess.Desktop;

public sealed partial class EmulationToolsWindow
{
    private readonly ListBox _retroReviewList = new() { Height = 320 };
    private readonly ComboBox _retroReviewFilterCombo = new() { Height = 32, Width = 220 };
    private IReadOnlyList<RetroScrapingReviewItem> _retroReviewAll = [];
    private IReadOnlyList<RetroScrapingReviewItem> _retroReviewFiltered = [];

    private readonly ComboBox _layerScopeCombo = new() { Height = 32, Width = 170 };
    private readonly TextBox _layerScopeKeyBox = new() { Height = 32, Width = 210 };
    private readonly ComboBox _layerAspectCombo = new() { Height = 32, Width = 150 };
    private readonly CheckBox _layerFullscreenCheck = new() { Content = "Pantalla completa", IsThreeState = true, IsChecked = null, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBox _layerShaderBox = new() { Height = 32, Width = 260 };
    private readonly ListBox _layerResolvedList = new() { Height = 260 };

    private TabItem BuildRetroReviewTab()
    {
        var panel = new StackPanel { Margin = new Thickness(10) };
        var bar = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };

        _retroReviewFilterCombo.ItemsSource = new[]
        {
            "Todos",
            "Sin coincidencia",
            "Varias ediciones",
            "Medios sin descargar",
            "Pendientes de reintento"
        };
        _retroReviewFilterCombo.SelectedIndex = 0;
        _retroReviewFilterCombo.SelectionChanged += (_, _) => ApplyRetroReviewFilter();

        bar.Children.Add(_retroReviewFilterCombo);
        bar.Children.Add(MakeButton("Actualizar revisión retro", async () => await RefreshRetroReviewAsync(), primary: true));
        bar.Children.Add(MakeButton("Vincular manual PDF local", async () => await LinkLocalManualAsync()));
        bar.Children.Add(MakeButton("Vincular snap / vídeo local", async () => await LinkLocalSnapAsync()));
        panel.Children.Add(bar);

        var note = new TextBlock
        {
            Text = "Revisa región, variante, disco y relación padre/clon arcade antes de aplicar metadatos. Los vínculos manuales de PDF y snap se conservan al reescanear.",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Margin = new Thickness(0, 0, 0, 8)
        };
        note.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        panel.Children.Add(note);
        panel.Children.Add(_retroReviewList);

        var tab = new TabItem { Header = "Revisión retro", Content = panel };
        tab.GotFocus += (_, _) => { if (_retroReviewAll.Count == 0) _ = RefreshRetroReviewAsync(); };
        return tab;
    }

    private async Task RefreshRetroReviewAsync()
    {
        var ct = _cts.Token;
        var games = await _store.GetGamesAsync("", "includingHidden", Infrastructure.LibraryStore.AllCollectionsId, ct);
        var links = await RetroScrapingReviewService.LoadLocalMediaLinksAsync(_store, ct);
        var snapshots = await _store.GetMetadataSnapshotsAsync(games.Select(g => g.Id), ct);

        var items = new List<RetroScrapingReviewItem>();
        foreach (var game in games)
        {
            var emuCopy = game.SourceCopies.FirstOrDefault(c => !c.IsRetired && c.Store == "Emulador");
            if (emuCopy is null) continue;
            var romPath = emuCopy.ExternalId;
            var edition = RetroScrapingReviewService.ParseEditionFromFileName(romPath);
            var snapshot = snapshots.GetValueOrDefault(game.Id);

            var missingMedia = new List<MetadataImageRole>();
            if (string.IsNullOrWhiteSpace(game.CoverPath) && snapshot?.Images.ContainsKey(MetadataImageRole.Cover) != true)
                missingMedia.Add(MetadataImageRole.Cover);
            if (snapshot?.Images.ContainsKey(MetadataImageRole.Background) != true)
                missingMedia.Add(MetadataImageRole.Background);

            var confirmed = snapshot?.Associations.FirstOrDefault();
            var isManual = snapshot?.Fields.Values.Any(f => f.IsManualOverride) == true;
            links.TryGetValue(romPath, out var localMedia);

            items.Add(new RetroScrapingReviewItem(
                game.Id,
                romPath,
                game.Platform,
                edition,
                RetroArcadeRelation.Standalone,
                null,
                confirmed is { Key: not null } ? 1 : 0,
                confirmed?.Key,
                confirmed?.Value.ExternalId,
                missingMedia,
                null,
                localMedia,
                isManual));
        }

        _retroReviewAll = items;
        ApplyRetroReviewFilter();
        SetStatus($"Revisión retro actualizada: {items.Count} ROMs inspeccionadas.");
    }

    private void ApplyRetroReviewFilter()
    {
        var filter = _retroReviewFilterCombo.SelectedIndex switch
        {
            1 => RetroScrapingReviewFilter.NoMatch,
            2 => RetroScrapingReviewFilter.MultipleEditions,
            3 => RetroScrapingReviewFilter.MissingMedia,
            4 => RetroScrapingReviewFilter.PendingRetry,
            _ => RetroScrapingReviewFilter.All
        };
        _retroReviewFiltered = RetroScrapingReviewService.FilterItems(_retroReviewAll, filter);
        _retroReviewList.ItemsSource = _retroReviewFiltered.Select(item =>
        {
            var region = string.IsNullOrEmpty(item.Edition.Region) ? "" : $" [{item.Edition.Region}]";
            var variant = string.IsNullOrEmpty(item.Edition.Variant) ? "" : $" · {item.Edition.Variant}";
            var disc = string.IsNullOrEmpty(item.Edition.DiscLabel) ? "" : $" · {item.Edition.DiscLabel}";
            var source = item.ConfirmedProviderId is not null ? $" · {item.ConfirmedProviderId}" : " · Sin coincidencia";
            var media = item.MissingMediaRoles.Count > 0 ? $" · Faltan {item.MissingMediaRoles.Count} medios" : "";
            var local = item.LocalMedia is not null ? " · Medios locales vinculados" : "";
            return $"{item.Edition.CleanTitle}{region}{variant}{disc} ({item.SystemKey}){source}{media}{local}";
        }).ToArray();
    }

    private async Task LinkLocalManualAsync()
    {
        if (_retroReviewList.SelectedIndex < 0 || _retroReviewList.SelectedIndex >= _retroReviewFiltered.Count)
        {
            SetStatus("Selecciona primero una ROM en la lista de revisión retro.");
            return;
        }
        var picker = new OpenFileDialog { Filter = "Manuales PDF (*.pdf)|*.pdf", CheckFileExists = true };
        if (picker.ShowDialog(this) != true) return;
        var item = _retroReviewFiltered[_retroReviewList.SelectedIndex];
        await RetroScrapingReviewService.SaveLocalMediaLinkAsync(_store, item.RomPath, picker.FileName, item.LocalMedia?.LocalSnapMediaPath, _cts.Token);
        await RefreshRetroReviewAsync();
        SetStatus($"Manual local vinculado a {item.Edition.CleanTitle}.");
    }

    private async Task LinkLocalSnapAsync()
    {
        if (_retroReviewList.SelectedIndex < 0 || _retroReviewList.SelectedIndex >= _retroReviewFiltered.Count)
        {
            SetStatus("Selecciona primero una ROM en la lista de revisión retro.");
            return;
        }
        var picker = new OpenFileDialog { Filter = "Snaps (*.mp4;*.webm;*.png;*.jpg;*.gif)|*.mp4;*.webm;*.png;*.jpg;*.gif", CheckFileExists = true };
        if (picker.ShowDialog(this) != true) return;
        var item = _retroReviewFiltered[_retroReviewList.SelectedIndex];
        await RetroScrapingReviewService.SaveLocalMediaLinkAsync(_store, item.RomPath, item.LocalMedia?.LocalManualPdfPath, picker.FileName, _cts.Token);
        await RefreshRetroReviewAsync();
        SetStatus($"Snap local vinculado a {item.Edition.CleanTitle}.");
    }

    private TabItem BuildLayeredConfigTab()
    {
        var panel = new StackPanel { Margin = new Thickness(10) };
        var note = new TextBlock
        {
            Text = "Configuración reversible por niveles (Perfil → Sistema → Juego). Un nivel más específico sobrescribe al superior y puede revertirse sin tocar otros ajustes.",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Margin = new Thickness(0, 0, 0, 8)
        };
        note.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        panel.Children.Add(note);

        _layerScopeCombo.ItemsSource = new[] { "Perfil", "Sistema", "Juego" };
        _layerScopeCombo.SelectedIndex = 0;
        _layerScopeKeyBox.Text = "retroarch";
        _layerAspectCombo.ItemsSource = new[] { "(Heredar)", "4:3", "16:9", "core" };
        _layerAspectCombo.SelectedIndex = 0;

        var row1 = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        row1.Children.Add(_layerScopeCombo);
        row1.Children.Add(_layerScopeKeyBox);
        row1.Children.Add(_layerAspectCombo);
        row1.Children.Add(_layerFullscreenCheck);
        panel.Children.Add(row1);

        var row2 = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        row2.Children.Add(new TextBlock { Text = "Shader opcional: ", VerticalAlignment = VerticalAlignment.Center });
        row2.Children.Add(_layerShaderBox);
        row2.Children.Add(MakeButton("Guardar nivel", async () => await SaveCurrentLayerAsync(), primary: true));
        row2.Children.Add(MakeButton("Revertir nivel", async () => await RevertCurrentLayerAsync()));
        row2.Children.Add(MakeButton("Ver herencia efectiva", async () => await RefreshLayeredViewAsync()));
        panel.Children.Add(row2);
        panel.Children.Add(_layerResolvedList);

        var tab = new TabItem { Header = "Herencia (Perfil/Sistema/Juego)", Content = panel };
        tab.GotFocus += (_, _) => _ = RefreshLayeredViewAsync();
        return tab;
    }

    private EmulatorConfigLayerScope SelectedLayerScope => _layerScopeCombo.SelectedIndex switch
    {
        1 => EmulatorConfigLayerScope.System,
        2 => EmulatorConfigLayerScope.Game,
        _ => EmulatorConfigLayerScope.Profile
    };

    private async Task SaveCurrentLayerAsync()
    {
        var key = _layerScopeKeyBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(key))
        {
            SetStatus("Indica una clave de perfil, sistema o juego (ej. retroarch, snes, game:1).");
            return;
        }
        var aspect = _layerAspectCombo.SelectedIndex <= 0 ? null : _layerAspectCombo.SelectedItem?.ToString();
        var shader = string.IsNullOrWhiteSpace(_layerShaderBox.Text) ? null : _layerShaderBox.Text.Trim();
        var doc = await EmulatorLayeredConfigService.LoadAsync(_store, _cts.Token);
        var updated = EmulatorLayeredConfigService.SetLayer(doc, SelectedLayerScope, key,
            new EmulatorLayerValues(null, aspect, _layerFullscreenCheck.IsChecked, null, shader));
        await EmulatorLayeredConfigService.SaveAsync(_store, updated, _cts.Token);
        await RefreshLayeredViewAsync();
        SetStatus($"Nivel {SelectedLayerScope} ({key}) guardado.");
    }

    private async Task RevertCurrentLayerAsync()
    {
        var key = _layerScopeKeyBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(key)) return;
        var doc = await EmulatorLayeredConfigService.LoadAsync(_store, _cts.Token);
        var updated = EmulatorLayeredConfigService.RevertLayer(doc, SelectedLayerScope, key);
        await EmulatorLayeredConfigService.SaveAsync(_store, updated, _cts.Token);
        await RefreshLayeredViewAsync();
        SetStatus($"Nivel {SelectedLayerScope} ({key}) revertido a herencia superior.");
    }

    private async Task RefreshLayeredViewAsync()
    {
        var doc = await EmulatorLayeredConfigService.LoadAsync(_store, _cts.Token);
        var profileKey = SelectedLayerScope == EmulatorConfigLayerScope.Profile ? _layerScopeKeyBox.Text.Trim() : "retroarch";
        var sysKey = SelectedLayerScope == EmulatorConfigLayerScope.System ? _layerScopeKeyBox.Text.Trim() : "snes";
        var gameKey = SelectedLayerScope == EmulatorConfigLayerScope.Game ? _layerScopeKeyBox.Text.Trim() : "";
        var resolved = EmulatorLayeredConfigService.Resolve(doc, profileKey, sysKey, gameKey);
        _layerResolvedList.ItemsSource = resolved.Settings
            .Select(s => $"{s.DisplayName}: {s.EffectiveValue ?? "(predeterminado)"}  ·  {s.InheritanceLabel}")
            .ToArray();
    }
}

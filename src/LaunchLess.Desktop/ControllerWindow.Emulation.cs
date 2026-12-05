using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Emulation;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Emulation;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace LaunchLess.Desktop;

public sealed partial class ControllerWindow
{
    internal const string EmulationScreen = "Emulación";
    private string? _consoleEmulationSelectedSystemKey;
    private string _consoleEmulationFilter = "all"; // all, ra, multidisc, unplayed

    internal async Task<IReadOnlyList<ConsoleSystemSummary>> BuildConsoleSystemSummariesAsync(CancellationToken ct = default)
    {
        var meta = await _store.GetAllRomCopyMetadataAsync(ct);
        var discsByCopy = await _store.GetAllRomDiscEntriesAsync(ct);
        var metaByCopy = meta.ToDictionary(m => m.GameCopyId);

        var groups = new Dictionary<string, (EmulationSystemDefinition Def, int Count, int RaCount, int MultiCount, DateTimeOffset? LastPlayed, string? Cover)>(StringComparer.OrdinalIgnoreCase);

        foreach (var game in _games.Where(g => !g.IsHidden))
        {
            var copy = game.Copies.FirstOrDefault(c => c.Store == "Emulador" && !c.IsRetired);
            if (copy is null) continue;
            var romMeta = metaByCopy.GetValueOrDefault(copy.Id);
            var def = EmulationSystemCatalog.FindByKey(romMeta?.SystemKey)
                ?? (romMeta?.RaConsoleId > 0 ? EmulationSystemCatalog.FindByRaConsoleId(romMeta.RaConsoleId) : null)
                ?? EmulationSystemCatalog.All.FirstOrDefault(s => string.Equals(s.DisplayName, game.Platform, StringComparison.OrdinalIgnoreCase))
                ?? new EmulationSystemDefinition(
                    (game.Platform ?? "retro").Trim().ToLowerInvariant(),
                    string.IsNullOrWhiteSpace(game.Platform) ? "Retro" : game.Platform,
                    "RETRO", 0, [], [], Family: EmulationSystemFamily.CartridgeConsole);

            var hasRa = romMeta is not null && !string.IsNullOrWhiteSpace(romMeta.RaGameId);
            var isMulti = discsByCopy.TryGetValue(copy.Id, out var discs) && discs.Count > 1;
            var cover = game.CoverPath ?? GameArtworkResolver.StoreCover(copy);

            if (!groups.TryGetValue(def.Key, out var cur))
            {
                groups[def.Key] = (def, 1, hasRa ? 1 : 0, isMulti ? 1 : 0, game.LastPlayedAtUtc, cover);
            }
            else
            {
                var latest = cur.LastPlayed is null || (game.LastPlayedAtUtc is not null && game.LastPlayedAtUtc > cur.LastPlayed)
                    ? game.LastPlayedAtUtc : cur.LastPlayed;
                groups[def.Key] = (def, cur.Count + 1, cur.RaCount + (hasRa ? 1 : 0), cur.MultiCount + (isMulti ? 1 : 0), latest, cur.Cover ?? cover);
            }
        }

        return groups.Values
            .OrderByDescending(g => g.Count)
            .ThenBy(g => g.Def.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .Select(g => new ConsoleSystemSummary(
                g.Def.Key,
                g.Def.DisplayName,
                g.Def.ShortName,
                g.Def.Family,
                g.Count,
                g.RaCount,
                g.MultiCount,
                g.LastPlayed,
                g.Cover))
            .ToArray();
    }

    private void RenderEmulationPage()
    {
        var generation = _generation;
        var page = new StackPanel { Margin = new Thickness(0, 6, 0, 24) };

        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 14) };
        var titleBlock = new StackPanel();
        titleBlock.Children.Add(RawText("Consolas y Emulación", 34));
        var subtitle = RawText("Explora tus consolas con mando, re-escanea carpetas y comprueba el estado local de BIOS.", 17);
        subtitle.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        titleBlock.Children.Add(subtitle);
        header.Children.Add(titleBlock);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var rescanBtn = RawButton("Re-escanear ROMs", () => _ = Safe(RunConsoleRomRescanAsync));
        rescanBtn.MinHeight = 46;
        rescanBtn.Padding = new Thickness(16, 8, 16, 8);
        rescanBtn.Margin = new Thickness(0, 0, 10, 0);
        actions.Children.Add(rescanBtn);

        var biosBtn = RawButton("Estado BIOS", () => _ = Safe(ShowConsoleBiosStatusModalAsync));
        biosBtn.MinHeight = 46;
        biosBtn.Padding = new Thickness(16, 8, 16, 8);
        actions.Children.Add(biosBtn);
        DockPanel.SetDock(actions, Dock.Right);
        header.Children.Insert(0, actions);
        page.Children.Add(header);

        var filterBar = new WrapPanel { Margin = new Thickness(0, 0, 0, 14) };
        AddConsoleEmulationFilterChip(filterBar, "all", "Todos");
        AddConsoleEmulationFilterChip(filterBar, "ra", "Con RetroAchievements");
        AddConsoleEmulationFilterChip(filterBar, "multidisc", "Multidisco");
        AddConsoleEmulationFilterChip(filterBar, "unplayed", "Sin jugar");
        page.Children.Add(filterBar);

        var systemsHost = new StackPanel();
        var gamesHost = new WrapPanel();
        page.Children.Add(systemsHost);
        page.Children.Add(gamesHost);
        _body.Children.Add(page);

        _ = Safe(async () =>
        {
            var summaries = await BuildConsoleSystemSummariesAsync(_discoveryCancellation.Token);
            var meta = (await _store.GetAllRomCopyMetadataAsync(_discoveryCancellation.Token)).ToDictionary(m => m.GameCopyId);
            var discsByCopy = await _store.GetAllRomDiscEntriesAsync(_discoveryCancellation.Token);
            if (_closed || generation != _generation || _screen != EmulationScreen) return;

            systemsHost.Children.Clear();
            gamesHost.Children.Clear();

            if (summaries.Count == 0)
            {
                var empty = RawText("Aún no tienes juegos emulados importados. Configura carpetas en Escritorio → Emulación o conecta RetroAchievements en Conexiones.", 19);
                empty.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
                empty.TextWrapping = TextWrapping.Wrap;
                empty.Margin = new Thickness(0, 12, 0, 0);
                systemsHost.Children.Add(empty);
                FocusFirst(_body);
                return;
            }

            // Horizontal 10-foot system carousel
            var rail = new WrapPanel { Margin = new Thickness(0, 0, 0, 16) };
            var allBtn = BuildConsoleSystemTile("Todas las consolas", summaries.Sum(s => s.GameCount), null, _consoleEmulationSelectedSystemKey is null);
            rail.Children.Add(allBtn);
            foreach (var sys in summaries)
            {
                var selected = string.Equals(_consoleEmulationSelectedSystemKey, sys.SystemKey, StringComparison.OrdinalIgnoreCase);
                rail.Children.Add(BuildConsoleSystemTile($"{sys.DisplayName} ({sys.ShortName})", sys.GameCount, sys.SystemKey, selected, sys.RaLinkedCount));
            }
            systemsHost.Children.Add(rail);

            var filteredGames = _games.Where(g => !g.IsHidden).Where(g =>
            {
                var copy = g.Copies.FirstOrDefault(c => c.Store == "Emulador" && !c.IsRetired);
                if (copy is null) return false;
                var m = meta.GetValueOrDefault(copy.Id);
                if (!string.IsNullOrWhiteSpace(_consoleEmulationSelectedSystemKey))
                {
                    var key = m?.SystemKey ?? g.Platform;
                    if (!string.Equals(key, _consoleEmulationSelectedSystemKey, StringComparison.OrdinalIgnoreCase))
                        return false;
                }
                return _consoleEmulationFilter switch
                {
                    "ra" => m is not null && !string.IsNullOrWhiteSpace(m.RaGameId),
                    "multidisc" => discsByCopy.TryGetValue(copy.Id, out var d) && d.Count > 1,
                    "unplayed" => g.PlaytimeSeconds == 0,
                    _ => true
                };
            }).OrderBy(g => g.Title, StringComparer.CurrentCultureIgnoreCase).ToArray();

            foreach (var game in filteredGames.Take(60))
            {
                var copy = game.Copies.First(c => c.Store == "Emulador" && !c.IsRetired);
                var discCount = discsByCopy.TryGetValue(copy.Id, out var d) ? d.Count : 0;
                var label = discCount > 1 ? $"{game.Title} · {discCount} discos" : game.Title;
                var tile = RawButton(label, () =>
                {
                    _detail = game;
                    Render();
                });
                tile.Width = 280;
                tile.MinHeight = 72;
                tile.Margin = new Thickness(0, 0, 12, 12);
                tile.Padding = new Thickness(14, 10, 14, 10);
                gamesHost.Children.Add(tile);
            }

            FocusFirst(_body);
        });
    }

    private void AddConsoleEmulationFilterChip(Panel host, string key, string label)
    {
        var active = string.Equals(_consoleEmulationFilter, key, StringComparison.OrdinalIgnoreCase);
        var btn = RawButton(active ? $"● {label}" : label, () =>
        {
            _consoleEmulationFilter = key;
            Render();
        });
        btn.MinHeight = 42;
        btn.Padding = new Thickness(14, 6, 14, 6);
        btn.Margin = new Thickness(0, 0, 8, 6);
        host.Children.Add(btn);
    }

    private Button BuildConsoleSystemTile(string title, int count, string? systemKey, bool selected, int raCount = 0)
    {
        var extra = raCount > 0 ? $" · {raCount} RA" : "";
        var btn = RawButton($"{(selected ? "▸ " : "")}{title}\n{count} juegos{extra}", () =>
        {
            _consoleEmulationSelectedSystemKey = systemKey;
            Render();
        });
        btn.MinWidth = 200;
        btn.MinHeight = 66;
        btn.Margin = new Thickness(0, 0, 10, 10);
        btn.Padding = new Thickness(14, 8, 14, 8);
        return btn;
    }

    private async Task RunConsoleRomRescanAsync()
    {
        _notice.Text = "Escaneando carpetas de ROMs…";
        var report = await Task.Run(() => _vm.RomScanner.ScanAndImportAllEnabledFoldersAsync(false, ct: _discoveryCancellation.Token));
        await _vm.RefreshAsync(_discoveryCancellation.Token, preserveGallery: true);
        _games = _vm.AllLibraryGames.ToList();
        _notice.Text = $"Escaneo completado: +{report.Added} nuevas · {report.Updated} actualizadas · {report.MultiDiscGrouped} multidisco.";
        Render();
    }

    private async Task ShowConsoleBiosStatusModalAsync()
    {
        var profiles = await _store.GetEmulatorProfilesAsync(_discoveryCancellation.Token);
        var dirs = BiosVerificationService.DiscoverBiosSearchDirectories(profiles);
        var results = await new BiosVerificationService().VerifyLocalBiosAsync(dirs, ct: _discoveryCancellation.Token);
        var verified = results.Count(r => r.Status == BiosVerificationStatus.Verified);
        var mismatch = results.Count(r => r.Status == BiosVerificationStatus.HashMismatch);
        var missing = results.Count(r => r.Status == BiosVerificationStatus.Missing);
        _notice.Text = $"BIOS locales: {verified} verificadas · {mismatch} hash distinto · {missing} ausentes (comprobación offline por MD5).";
    }
}

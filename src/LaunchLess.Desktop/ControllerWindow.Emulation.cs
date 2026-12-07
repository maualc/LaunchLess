using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Emulation;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Emulation;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace LaunchLess.Desktop;

public sealed partial class ControllerWindow
{
    internal const string EmulationScreen = "Emulación";
    private string? _consoleEmulationSelectedSystemKey;
    private string _consoleEmulationFilter = "all"; // all, recent, ra, multidisc, short, unplayed
    private RomFolderWatchService? _consoleRomWatcher;

    private void EnsureConsoleRomWatcher(IReadOnlyList<RomScanFolder> folders)
    {
        if (_consoleRomWatcher is null)
        {
            _consoleRomWatcher = new RomFolderWatchService(() => _vm.GameLauncher.HasActiveGameSession);
            _consoleRomWatcher.DirtyFoldersChanged += () =>
            {
                _ = Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (!_closed && _screen == EmulationScreen) Render();
                }));
            };
            Closed += (_, _) => _consoleRomWatcher?.Dispose();
        }
        _consoleRomWatcher.UpdateWatchedFolders(folders);
    }

    internal async Task<IReadOnlyList<ConsoleSystemSummary>> BuildConsoleSystemSummariesAsync(CancellationToken ct = default)
    {
        var meta = await _store.GetAllRomCopyMetadataAsync(ct);
        var discsByCopy = await _store.GetAllRomDiscEntriesAsync(ct);
        var profiles = await _store.GetEmulatorProfilesAsync(ct);
        var biosVerifier = new BiosVerificationService();
        var metaByCopy = meta.ToDictionary(m => m.GameCopyId);

        var groups = new Dictionary<string, (EmulationSystemDefinition Def, int Count, int RaCount, int MultiCount, DateTimeOffset? LastPlayed, string? LastPlayedTitle, string? Cover, List<long> RaCopyIds)>(StringComparer.OrdinalIgnoreCase);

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
                var raIds = new List<long>();
                if (hasRa) raIds.Add(copy.Id);
                groups[def.Key] = (def, 1, hasRa ? 1 : 0, isMulti ? 1 : 0, game.LastPlayedAtUtc, game.LastPlayedAtUtc is not null ? game.Title : null, cover, raIds);
            }
            else
            {
                var isNewer = game.LastPlayedAtUtc is not null && (cur.LastPlayed is null || game.LastPlayedAtUtc > cur.LastPlayed);
                var latest = isNewer ? game.LastPlayedAtUtc : cur.LastPlayed;
                var latestTitle = isNewer ? game.Title : cur.LastPlayedTitle;
                if (hasRa) cur.RaCopyIds.Add(copy.Id);
                groups[def.Key] = (def, cur.Count + 1, cur.RaCount + (hasRa ? 1 : 0), cur.MultiCount + (isMulti ? 1 : 0), latest, latestTitle, cur.Cover ?? cover, cur.RaCopyIds);
            }
        }

        var result = new List<ConsoleSystemSummary>(groups.Count);
        foreach (var g in groups.Values.OrderByDescending(x => x.Count).ThenBy(x => x.Def.DisplayName, StringComparer.CurrentCultureIgnoreCase))
        {
            double? raPercent = null;
            if (g.RaCopyIds.Count > 0)
            {
                var totalAch = 0;
                var unlockedAch = 0;
                foreach (var cid in g.RaCopyIds.Take(40))
                {
                    var view = await _store.GetAchievementViewAsync(cid, ct);
                    totalAch += view.Achievements.Count;
                    unlockedAch += view.Achievements.Count(a => a.IsUnlocked);
                }
                if (totalAch > 0) raPercent = Math.Round(unlockedAch * 100.0 / totalAch, 1);
            }

            var hasReadyEmu = EmulatorDetectorService.FindBestEmulatorForSystem(profiles, g.Def.Key) is { } emu
                && File.Exists(emu.ExecutablePath);
            var biosResults = biosVerifier.VerifySystem(g.Def.Key, profiles);
            var missingRequiredBios = biosResults.Count(b => !b.Requirement.IsOptional && b.Status != BiosVerificationStatus.Verified);

            result.Add(new ConsoleSystemSummary(
                g.Def.Key,
                g.Def.DisplayName,
                g.Def.ShortName,
                g.Def.Family,
                g.Count,
                g.RaCount,
                g.MultiCount,
                g.LastPlayed,
                g.Cover,
                g.LastPlayedTitle,
                raPercent,
                hasReadyEmu,
                missingRequiredBios));
        }

        return result;
    }

    private void RenderEmulationPage()
    {
        var generation = _generation;
        var page = new StackPanel { Margin = new Thickness(0, 6, 0, 24) };

        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 14) };
        var titleBlock = new StackPanel();
        titleBlock.Children.Add(RawText("Consolas y Emulación", 34));
        var subtitle = RawText("Carrusel de sistemas retro con mando, colecciones inteligentes, re-escaneo y verificación local de BIOS.", 17);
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

        var dirtyBannerHost = new StackPanel();
        page.Children.Add(dirtyBannerHost);

        var filterBar = new WrapPanel { Margin = new Thickness(0, 0, 0, 14) };
        AddConsoleEmulationFilterChip(filterBar, "all", "Todos");
        AddConsoleEmulationFilterChip(filterBar, "recent", "Recientes retro");
        AddConsoleEmulationFilterChip(filterBar, "ra", "Con RetroAchievements");
        AddConsoleEmulationFilterChip(filterBar, "multidisc", "Multidisco");
        AddConsoleEmulationFilterChip(filterBar, "short", "Partidas cortas (<6h)");
        AddConsoleEmulationFilterChip(filterBar, "unplayed", "Sin jugar");
        page.Children.Add(filterBar);

        var systemsHost = new StackPanel();
        var gamesHost = new WrapPanel();
        page.Children.Add(systemsHost);
        page.Children.Add(gamesHost);
        _body.Children.Add(page);

        _ = Safe(async () =>
        {
            var ct = _discoveryCancellation.Token;
            var folders = await _store.GetRomScanFoldersAsync(ct);
            EnsureConsoleRomWatcher(folders);
            var summaries = await BuildConsoleSystemSummariesAsync(ct);
            var meta = (await _store.GetAllRomCopyMetadataAsync(ct)).ToDictionary(m => m.GameCopyId);
            var discsByCopy = await _store.GetAllRomDiscEntriesAsync(ct);
            if (_closed || generation != _generation || _screen != EmulationScreen) return;

            dirtyBannerHost.Children.Clear();
            var dirtyCount = _consoleRomWatcher?.DirtyFolderIds.Count ?? 0;
            if (dirtyCount > 0)
            {
                var banner = new Border
                {
                    CornerRadius = new CornerRadius(10),
                    BorderThickness = new Thickness(1),
                    Padding = new Thickness(14, 10, 14, 10),
                    Margin = new Thickness(0, 0, 0, 12)
                };
                banner.SetResourceReference(Border.BackgroundProperty, "RaisedBrush");
                banner.SetResourceReference(Border.BorderBrushProperty, "AccentBrush");
                var row = new DockPanel();
                var scanNow = RawButton("Re-escanear ahora", () => _ = Safe(RunConsoleRomRescanAsync));
                scanNow.Padding = new Thickness(14, 6, 14, 6);
                DockPanel.SetDock(scanNow, Dock.Right);
                row.Children.Add(scanNow);
                row.Children.Add(RawText($"Cambios detectados en {dirtyCount} carpeta(s) de ROMs.", 16));
                banner.Child = row;
                dirtyBannerHost.Children.Add(banner);
            }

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

            // Horizontal 10-foot system carousel (clean neutral LaunchLess geometric family icons)
            var carousel = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 16) };
            carousel.Children.Add(BuildConsoleSystemCard(
                title: "Todas las consolas",
                shortCode: "ALL",
                family: EmulationSystemFamily.CartridgeConsole,
                count: summaries.Sum(s => s.GameCount),
                systemKey: null,
                selected: _consoleEmulationSelectedSystemKey is null,
                raCount: summaries.Sum(s => s.RaLinkedCount),
                raPercent: null,
                lastPlayedTitle: null,
                healthBadge: $"{summaries.Count} sistemas"));

            foreach (var sys in summaries)
            {
                var selected = string.Equals(_consoleEmulationSelectedSystemKey, sys.SystemKey, StringComparison.OrdinalIgnoreCase);
                var health = !sys.HasReadyEmulator
                    ? "⚠ Sin emulador listo"
                    : sys.MissingRequiredBiosCount > 0
                        ? $"⚠ {sys.MissingRequiredBiosCount} BIOS pendiente(s)"
                        : "✓ Listo";
                carousel.Children.Add(BuildConsoleSystemCard(
                    title: sys.DisplayName,
                    shortCode: sys.ShortName,
                    family: sys.Family,
                    count: sys.GameCount,
                    systemKey: sys.SystemKey,
                    selected: selected,
                    raCount: sys.RaLinkedCount,
                    raPercent: sys.RaCompletionPercent,
                    lastPlayedTitle: sys.LastPlayedGameTitle,
                    healthBadge: health));
            }
            var carouselScroller = new ScrollViewer
            {
                Content = carousel,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Margin = new Thickness(0, 0, 0, 10)
            };
            systemsHost.Children.Add(carouselScroller);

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
                    "recent" => g.LastPlayedAtUtc is not null,
                    "ra" => m is not null && !string.IsNullOrWhiteSpace(m.RaGameId),
                    "multidisc" => discsByCopy.TryGetValue(copy.Id, out var d) && d.Count > 1,
                    "short" => g.HltbMainMinutes is > 0 and <= 360,
                    "unplayed" => g.PlaytimeSeconds == 0,
                    _ => true
                };
            });

            var orderedGames = _consoleEmulationFilter == "recent"
                ? filteredGames.OrderByDescending(g => g.LastPlayedAtUtc).ThenBy(g => g.Title, StringComparer.CurrentCultureIgnoreCase).ToArray()
                : filteredGames.OrderBy(g => g.Title, StringComparer.CurrentCultureIgnoreCase).ToArray();

            foreach (var game in orderedGames.Take(60))
            {
                var copy = game.Copies.First(c => c.Store == "Emulador" && !c.IsRetired);
                var discCount = discsByCopy.TryGetValue(copy.Id, out var d) ? d.Count : 0;
                var raLinked = meta.TryGetValue(copy.Id, out var m) && !string.IsNullOrWhiteSpace(m.RaGameId);
                var subBits = new List<string>();
                if (discCount > 1) subBits.Add($"{discCount} discos");
                if (raLinked) subBits.Add("RA");
                if (game.HltbMainMinutes is > 0) subBits.Add($"~{game.HltbMainMinutes.Value / 60.0:0.#}h");
                var label = subBits.Count > 0 ? $"{game.Title}\n{string.Join(" · ", subBits)}" : game.Title;
                var tile = RawButton(label, () =>
                {
                    _detail = game;
                    Render();
                });
                tile.Width = 280;
                tile.MinHeight = 76;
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

    private Button BuildConsoleSystemCard(
        string title,
        string shortCode,
        EmulationSystemFamily family,
        int count,
        string? systemKey,
        bool selected,
        int raCount,
        double? raPercent,
        string? lastPlayedTitle,
        string healthBadge)
    {
        var accentHex = family switch
        {
            EmulationSystemFamily.OpticalConsole => "#60A5FA",
            EmulationSystemFamily.Handheld => "#34D399",
            EmulationSystemFamily.Arcade => "#F59E0B",
            EmulationSystemFamily.HomeComputer => "#A78BFA",
            EmulationSystemFamily.FantasyConsole => "#F472B6",
            _ => "#38BDF8"
        };
        var iconGeometry = family switch
        {
            EmulationSystemFamily.OpticalConsole => "M 12,2 A 10,10 0 1 1 11.99,2 Z M 12,8 A 4,4 0 1 0 12.01,8 Z",
            EmulationSystemFamily.Handheld => "M 3,5 H 21 V 19 H 3 Z M 7,8 H 17 V 15 H 7 Z",
            EmulationSystemFamily.Arcade => "M 6,2 H 18 L 19,11 H 5 Z M 5,11 H 19 V 22 H 5 Z",
            EmulationSystemFamily.HomeComputer => "M 3,4 H 21 V 15 H 3 Z M 2,17 H 22 V 20 H 2 Z",
            EmulationSystemFamily.FantasyConsole => "M 4,4 H 20 V 20 H 4 Z M 8,8 H 12 V 12 H 8 Z M 12,12 H 16 V 16 H 12 Z",
            _ => "M 5,3 H 19 V 21 H 5 Z M 8,6 H 16 V 12 H 8 Z"
        };

        var card = new StackPanel { Width = 248 };
        var topRow = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        var badge = new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(7, 2, 7, 2),
            Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(accentHex)) { Opacity = 0.22 },
            Child = new TextBlock
            {
                Text = shortCode,
                FontSize = 11.5,
                FontWeight = FontWeights.Bold,
                Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(accentHex))
            }
        };
        DockPanel.SetDock(badge, Dock.Right);
        topRow.Children.Add(badge);

        var iconPath = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse(iconGeometry),
            Width = 22,
            Height = 22,
            Stretch = Stretch.Uniform,
            Stroke = new SolidColorBrush((Color)ColorConverter.ConvertFromString(accentHex)),
            StrokeThickness = 1.6,
            Margin = new Thickness(0, 0, 8, 0)
        };
        topRow.Children.Add(iconPath);
        card.Children.Add(topRow);

        card.Children.Add(new TextBlock
        {
            Text = (selected ? "▸ " : "") + title,
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis
        });

        var statsText = $"{count} juegos" + (raCount > 0 ? $" · {raCount} RA" : "") + (raPercent is { } pct ? $" ({pct:0.#}%)" : "");
        var stats = new TextBlock { Text = statsText, FontSize = 12.5, Margin = new Thickness(0, 3, 0, 2) };
        stats.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        card.Children.Add(stats);

        if (!string.IsNullOrWhiteSpace(lastPlayedTitle))
        {
            var last = new TextBlock
            {
                Text = $"Último: {lastPlayedTitle}",
                FontSize = 11.5,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            last.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            card.Children.Add(last);
        }

        var healthText = new TextBlock { Text = healthBadge, FontSize = 11.5, Margin = new Thickness(0, 4, 0, 0) };
        healthText.SetResourceReference(TextBlock.ForegroundProperty, healthBadge.StartsWith("⚠") ? "ErrorBrush" : "AccentBrush");
        card.Children.Add(healthText);

        var btn = new Button
        {
            Content = card,
            Width = 276,
            MinHeight = 132,
            Margin = new Thickness(0, 0, 12, 8),
            Padding = new Thickness(14, 10, 14, 10),
            HorizontalContentAlignment = HorizontalAlignment.Left,
            VerticalContentAlignment = VerticalAlignment.Top
        };
        btn.SetResourceReference(StyleProperty, selected ? "ConsolePrimaryButton" : "ConsoleActionRow");
        btn.Click += (_, _) =>
        {
            _consoleEmulationSelectedSystemKey = systemKey;
            Render();
        };
        return btn;
    }

    private async Task RunConsoleRomRescanAsync()
    {
        _notice.Text = "Escaneando carpetas de ROMs…";
        var report = await Task.Run(() => _vm.RomScanner.ScanAndImportAllEnabledFoldersAsync(false, ct: _discoveryCancellation.Token));
        _consoleRomWatcher?.ClearAllDirty();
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

        var panel = new StackPanel();
        panel.Children.Add(Text("Estado local de BIOS (verificación offline MD5 / SHA-1)", 24));
        var summary = RawText($"{verified} verificadas · {mismatch} con hash distinto · {missing} ausentes · {dirs.Count} carpeta(s) escaneadas", 15);
        summary.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        summary.Margin = new Thickness(0, 4, 0, 10);
        panel.Children.Add(summary);

        var listStack = new StackPanel();
        foreach (var r in results)
        {
            var icon = r.Status switch
            {
                BiosVerificationStatus.Verified => "✔",
                BiosVerificationStatus.HashMismatch => "⚠",
                _ => "✕"
            };
            var row = RawText($"{icon} [{r.Requirement.SystemDisplayName}] {r.Requirement.FileName} — {r.Requirement.Description}", 15);
            row.Margin = new Thickness(0, 2, 0, 2);
            row.SetResourceReference(TextBlock.ForegroundProperty, r.Status == BiosVerificationStatus.Verified ? "TextBrush" : "MutedBrush");
            listStack.Children.Add(row);
        }
        panel.Children.Add(new ScrollViewer { Content = listStack, MaxHeight = 320, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 0, 0, 12) });
        panel.Children.Add(CreateConsoleActionButton("console-bios-close", "Cerrar", "Atrás", Dismiss));
        ShowSelectorPopup(panel, null);
    }
}

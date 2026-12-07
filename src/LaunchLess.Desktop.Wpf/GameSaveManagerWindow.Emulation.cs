using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Emulation;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Emulation;
using Microsoft.Win32;
using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media.Imaging;

namespace LaunchLess.Desktop;

public sealed partial class GameSaveManagerWindow
{
    private sealed record RetroStateRow(
        EmulatorSaveStateEntry Entry,
        SaveStateCompatibilityReport Compatibility,
        EmulatorProfile Profile,
        string RomPath,
        string Label);

    private UIElement BuildRetroSavePanel()
    {
        var copies = _game.Copies.Where(copy => copy.Store == "Emulador" && !copy.IsRetired).ToArray();
        var panel = new StackPanel { Margin = new Thickness(0, 6, 0, 10) };
        var selector = new ComboBox
        {
            ItemsSource = copies.Select(copy => $"{Path.GetFileName(copy.ExternalId)} · {Path.GetFileNameWithoutExtension(copy.LaunchTarget)}").ToArray(),
            SelectedIndex = 0
        };
        AutomationProperties.SetName(selector, LocalizationService.Translate("Copia emulada"));
        panel.Children.Add(selector);
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 4) };
        status.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        panel.Children.Add(status);
        var sharedNotice = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 11.5, Margin = new Thickness(0, 0, 0, 4), Visibility = Visibility.Collapsed };
        sharedNotice.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
        panel.Children.Add(sharedNotice);
        var states = new ListBox { DisplayMemberPath = nameof(RetroStateRow.Label), MaxHeight = 140 };
        AutomationProperties.SetName(states, LocalizationService.Translate("Estados locales del emulador"));
        panel.Children.Add(states);
        var unassignedText = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 11.5, Margin = new Thickness(0, 4, 0, 0), Visibility = Visibility.Collapsed };
        unassignedText.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        panel.Children.Add(unassignedText);
        var thumbnail = new Image { MaxHeight = 100, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 6, 0, 0) };
        panel.Children.Add(thumbnail);
        var actionsRow = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        var resumeButton = new Button
        {
            Content = LocalizationService.Translate("Reanudar desde estado"), Margin = new Thickness(0, 0, 8, 4), IsEnabled = false
        };
        resumeButton.SetResourceReference(StyleProperty, "PrimaryButton");
        var snapshotFirstButton = new Button
        {
            Content = LocalizationService.Translate("Crear snapshot previo de partidas"), Margin = new Thickness(0, 0, 8, 4)
        };
        snapshotFirstButton.SetResourceReference(StyleProperty, "SecondaryButton");
        var copyButton = new Button
        {
            Content = LocalizationService.Translate("Guardar una copia del estado"), Margin = new Thickness(0, 0, 8, 4), IsEnabled = false
        };
        copyButton.SetResourceReference(StyleProperty, "SecondaryButton");
        actionsRow.Children.Add(resumeButton);
        actionsRow.Children.Add(snapshotFirstButton);
        actionsRow.Children.Add(copyButton);
        panel.Children.Add(actionsRow);
        states.SelectionChanged += (_, _) =>
        {
            thumbnail.Source = null;
            var row = states.SelectedItem as RetroStateRow;
            copyButton.IsEnabled = row is not null;
            resumeButton.IsEnabled = row is { Compatibility.CanDirectResume: true };
            if (row is not null)
                status.Text = LocalizationService.Translate(row.Compatibility.Reason);
            if (row is { Entry.ThumbnailPath: { } path })
            {
                try
                {
                    if (new FileInfo(path).Length <= 4 * 1024 * 1024)
                    {
                        using var image = File.OpenRead(path);
                        var bitmap = new BitmapImage();
                        bitmap.BeginInit();
                        bitmap.CacheOption = BitmapCacheOption.OnLoad;
                        bitmap.DecodePixelWidth = 340;
                        bitmap.StreamSource = image;
                        bitmap.EndInit();
                        thumbnail.Source = bitmap;
                    }
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
                {
                    AppDiagnosticsLog.Warning("RetroSaves", "The state thumbnail could not be opened.", exception);
                }
            }
        };
        var expander = new Expander
        {
            Header = LocalizationService.Translate("Estados del emulador"), Content = panel, Margin = new Thickness(0, 8, 0, 4)
        };
        var generation = 0;
        void Refresh()
        {
            var current = ++generation;
            states.ItemsSource = null;
            sharedNotice.Visibility = Visibility.Collapsed;
            unassignedText.Visibility = Visibility.Collapsed;
            resumeButton.IsEnabled = false;
            copyButton.IsEnabled = false;
            if (selector.SelectedIndex < 0) return;
            var copy = copies[selector.SelectedIndex];
            var ct = _operationCancellation.Token;
            _ = AppDiagnosticsLog.RunSafelyAsync(async () =>
            {
                var (emulated, profile, _) = await _store.ResolveEmulatedCopyAsync(copy, ct);
                if (profile is null || current != generation)
                {
                    if (current == generation) status.Text = LocalizationService.Translate("La copia no tiene un perfil de emulador identificado.");
                    return;
                }
                var detailed = await Task.Run(() => EmulatorSaveManagerService.ScanSaveStatesDetailed(profile, emulated.ExternalId), ct);
                var cfgPath = EmulatorConfigSyncService.ResolveConfigFilePath(profile);
                var hardcore = profile.PresetKey.Equals("retroarch", StringComparison.OrdinalIgnoreCase)
                    ? RetroArchUdpClient.ReadHardcoreModeFromConfig(cfgPath)
                    : RetroArchHardcoreMode.Disabled;
                if (_isClosed || current != generation) return;
                var core = string.IsNullOrEmpty(profile.RetroArchCorePath) ? "" : $" · {Path.GetFileNameWithoutExtension(profile.RetroArchCorePath)}";
                status.Text = $"{profile.Name}{core} · " + LocalizationService.Translate(detailed.Assigned.Count == 0
                    ? "Sin estados con el nombre exacto de esta ROM."
                    : "Selecciona un estado para ver compatibilidad, copiarlo o reanudar.");
                if (detailed.SharedTargets.Count > 0)
                {
                    sharedNotice.Text = string.Join(" · ", detailed.SharedTargets.Select(s => s.Description));
                    sharedNotice.Visibility = Visibility.Visible;
                }
                if (detailed.UnassignedOrAmbiguous.Count > 0)
                {
                    unassignedText.Text = LocalizationService.Format("Estados ambiguos sin asignar ({0}): {1}",
                        detailed.UnassignedOrAmbiguous.Count,
                        string.Join(", ", detailed.UnassignedOrAmbiguous.Take(3).Select(s => s.FileName)));
                    unassignedText.Visibility = Visibility.Visible;
                }
                states.ItemsSource = detailed.Assigned.Select(item =>
                {
                    var compat = EmulatorSaveManagerService.EvaluateCompatibility(item, profile, emulated.ExternalId, hardcore);
                    var badge = compat.Status switch
                    {
                        SaveStateCompatibilityStatus.Compatible => "✓ Compatible",
                        SaveStateCompatibilityStatus.BlockedByHardcore => "Hardcore",
                        SaveStateCompatibilityStatus.Incompatible => "Incompatible",
                        _ => "Sin verificar"
                    };
                    return new RetroStateRow(item, compat, profile, emulated.ExternalId,
                        $"{item.FileName} · {(item.SlotNumber is { } slot ? $"slot {slot}" : "—")} · {badge} · {item.ModifiedAtUtc.ToLocalTime():g}");
                }).ToArray();
            }, "RetroSaves", message => { if (current == generation) status.Text = message; }, ct);
        }
        expander.Expanded += (_, _) => Refresh();
        selector.SelectionChanged += (_, _) => { if (expander.IsExpanded) Refresh(); };
        resumeButton.Click += (_, _) =>
        {
            if (states.SelectedItem is not RetroStateRow row) return;
            if (_isGameActive())
            {
                status.Text = LocalizationService.Translate("Cierra el juego antes de reanudar desde un estado.");
                return;
            }
            var tempDir = Path.Combine(Path.GetTempPath(), "LaunchLess", "ResumeStates");
            var args = EmulatorSaveManagerService.BuildResumeLaunchArguments(row.Profile, row.RomPath, row.Entry, tempDir);
            if (args is null)
            {
                status.Text = LocalizationService.Translate(row.Compatibility.Reason);
                return;
            }
            try
            {
                var psi = new ProcessStartInfo(row.Profile.ExecutablePath)
                {
                    WorkingDirectory = Path.GetDirectoryName(row.Profile.ExecutablePath) ?? "",
                    UseShellExecute = false
                };
                foreach (var arg in args) psi.ArgumentList.Add(arg);
                Process.Start(psi);
                status.Text = LocalizationService.Translate("Lanzando emulador para reanudar el estado seleccionado.");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                status.Text = LocalizationService.Translate("No se pudo abrir el estado en el emulador: ") + error.Message;
            }
        };
        snapshotFirstButton.Click += (_, _) =>
        {
            if (_isGameActive())
            {
                status.Text = LocalizationService.Translate("Cierra el juego antes de crear un snapshot de seguridad.");
                return;
            }
            if (selector.SelectedIndex < 0) return;
            var selectedCopy = copies[selector.SelectedIndex];
            _ = AppDiagnosticsLog.RunSafelyAsync(async () =>
            {
                var ct = _operationCancellation.Token;
                var (_, profile, _) = await _store.ResolveEmulatedCopyAsync(selectedCopy, ct);
                if (profile is not null)
                    await EmulatorSaveManagerService.RegisterEmulatorSaveTargetsForGameAsync(_store, _game.Id, profile, ct);
                var result = await Task.Run(() => _snapshots.CreateAsync(_game.Id, cancellationToken: ct), ct);
                status.Text = LocalizationService.Format("Snapshot previo creado: {0}", result.SnapshotId);
            }, "RetroSaves", message => status.Text = message, _operationCancellation.Token);
        };
        copyButton.Click += (_, _) =>
        {
            if (states.SelectedItem is not RetroStateRow row) return;
            if (_isGameActive())
            {
                status.Text = LocalizationService.Translate("Cierra el juego antes de copiar un estado.");
                return;
            }
            var dialog = new SaveFileDialog { FileName = row.Entry.FileName, AddExtension = false, OverwritePrompt = false };
            if (dialog.ShowDialog(this) != true) return;
            _ = AppDiagnosticsLog.RunSafelyAsync(async () =>
            {
                var ct = _operationCancellation.Token;
                var file = new FileInfo(row.Entry.FilePath);
                if (_isGameActive() || !file.Exists || file.Length != row.Entry.SizeBytes
                    || file.LastWriteTimeUtc != row.Entry.ModifiedAtUtc.UtcDateTime)
                    throw new InvalidOperationException("El estado cambió o el juego está abierto. Vuelve a revisar la lista.");
                var temp = dialog.FileName + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    await using (var source = File.OpenRead(file.FullName))
                    await using (var destination = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, true))
                        await source.CopyToAsync(destination, ct);
                    ct.ThrowIfCancellationRequested();
                    File.Move(temp, dialog.FileName);
                }
                finally { File.Delete(temp); }
                status.Text = LocalizationService.Translate("Copia del estado guardada.");
            }, "RetroSaves", message => status.Text = message, _operationCancellation.Token);
        };
        return expander;
    }
}

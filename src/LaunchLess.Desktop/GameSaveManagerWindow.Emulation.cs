using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Emulation;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Emulation;
using Microsoft.Win32;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media.Imaging;

namespace LaunchLess.Desktop;

public sealed partial class GameSaveManagerWindow
{
    private sealed record RetroStateRow(EmulatorSaveStateEntry Entry, string Label);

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
        var states = new ListBox { DisplayMemberPath = nameof(RetroStateRow.Label), MaxHeight = 140 };
        AutomationProperties.SetName(states, LocalizationService.Translate("Estados locales del emulador"));
        panel.Children.Add(states);
        var thumbnail = new Image { MaxHeight = 100, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 6, 0, 0) };
        panel.Children.Add(thumbnail);
        var copyButton = new Button
        {
            Content = LocalizationService.Translate("Guardar una copia del estado"), Margin = new Thickness(0, 6, 0, 0), IsEnabled = false
        };
        copyButton.SetResourceReference(StyleProperty, "SecondaryButton");
        panel.Children.Add(copyButton);
        states.SelectionChanged += (_, _) =>
        {
            thumbnail.Source = null;
            copyButton.IsEnabled = states.SelectedItem is RetroStateRow;
            if (states.SelectedItem is RetroStateRow { Entry.ThumbnailPath: { } path })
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
                var found = await Task.Run(() => EmulatorSaveManagerService.ScanSaveStates([profile], emulated.ExternalId), ct);
                if (_isClosed || current != generation) return;
                var core = string.IsNullOrEmpty(profile.RetroArchCorePath) ? "" : $" · {Path.GetFileNameWithoutExtension(profile.RetroArchCorePath)}";
                status.Text = $"{profile.Name}{core} · " + LocalizationService.Translate(found.Count == 0
                    ? "Sin estados con el nombre exacto de esta ROM."
                    : "Estados posibles por nombre. Confirma la compatibilidad en el emulador antes de cargar.");
                states.ItemsSource = found.Select(item => new RetroStateRow(item,
                    $"{item.FileName} · {(item.SlotNumber is { } slot ? $"slot {slot}" : "—")} · {item.ModifiedAtUtc.ToLocalTime():g}")).ToArray();
            }, "RetroSaves", message => { if (current == generation) status.Text = message; }, ct);
        }
        expander.Expanded += (_, _) => Refresh();
        selector.SelectionChanged += (_, _) => { if (expander.IsExpanded) Refresh(); };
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

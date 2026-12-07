using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Metadata;
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;

namespace LaunchLess.Desktop;

public partial class MetadataManagerWindow
{
    private bool _readyForSourceRules;
    private MetadataSourceRules _sourceRules = MetadataSourceRules.Empty();
    private (string Id, string Identity)? _lastSourceBatch;
    public ObservableCollection<MetadataSourceOption> OrderedMetadataSources { get; } = [];
    public ObservableCollection<MetadataBatchSlot> MetadataBatchSlots { get; } = [];
    public ObservableCollection<MetadataRomChoice> MetadataRomChoices { get; } = [];
    public bool CanPrepareSourceBatch => !IsSearching && !IsApplying;
    public bool CanUndoSourceBatch => _lastSourceBatch is not null;

    private void InitializeMetadataSources()
    {
        foreach (var slot in Enum.GetValues<GameMetadataField>().Where(slot => slot != GameMetadataField.UserRating))
            MetadataBatchSlots.Add(new(slot.ToString(), LocalizationService.Translate(FieldLabel(slot))));
        foreach (var slot in Enum.GetValues<MetadataImageRole>())
            MetadataBatchSlots.Add(new(slot.ToString(), LocalizationService.Translate(ImageLabel(slot))));
        MetadataRuleSlot.ItemsSource = MetadataBatchSlots;
        MetadataRuleSlot.SelectedIndex = 0;
        MetadataRuleProfile.SelectedIndex = 0;
    }

    private async void MetadataRules_Loaded(object sender, RoutedEventArgs e)
    {
        await AppDiagnosticsLog.RunSafelyAsync(async () =>
        {
            _sourceRules = await _store.GetMetadataSourceRulesAsync(_windowCancellation.Token);
            _readyForSourceRules = true;
            ReloadSourceOrder();
        }, "MetadataSources", message => StatusText = message, _windowCancellation.Token);
    }

    private void MetadataRuleSelection_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_readyForSourceRules) ReloadSourceOrder();
    }

    private void ReloadSourceOrder()
    {
        if (MetadataRuleSlot.SelectedItem is not MetadataBatchSlot slot) return;
        var emulated = MetadataRuleProfile.SelectedIndex == 1;
        var options = new[] { new MetadataSourceOption("Steam", "Steam"), new MetadataSourceOption("Epic", "Epic Games") }
            .Concat(AvailableMetadataProviders).DistinctBy(option => option.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(option => option.Id, StringComparer.OrdinalIgnoreCase);
        var defaults = emulated ? AvailableMetadataProviders.Select(option => option.Id).Concat(["Steam", "Epic"]) : options.Keys;
        var order = _sourceRules.GetOrder(emulated, slot.Id).Concat(defaults).Distinct(StringComparer.OrdinalIgnoreCase);
        OrderedMetadataSources.Clear();
        foreach (var id in order)
            OrderedMetadataSources.Add(options.GetValueOrDefault(id) ?? new(id, LocalizationService.Format("{0} · no disponible", id)));
        MetadataSourceOrder.SelectedIndex = 0;
    }

    private void MoveMetadataSource_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string direction }) return;
        var index = MetadataSourceOrder.SelectedIndex;
        var destination = direction == "up" ? index - 1 : index + 1;
        if (index >= 0 && destination >= 0 && destination < OrderedMetadataSources.Count)
        {
            OrderedMetadataSources.Move(index, destination);
            MetadataSourceOrder.SelectedIndex = destination;
        }
    }

    private async void SaveMetadataSourceOrder_Click(object sender, RoutedEventArgs e)
    {
        if (MetadataRuleSlot.SelectedItem is not MetadataBatchSlot slot || !_readyForSourceRules) return;
        var pc = new Dictionary<string, string[]>(_sourceRules.Pc, StringComparer.Ordinal);
        var emulation = new Dictionary<string, string[]>(_sourceRules.Emulation, StringComparer.Ordinal);
        var rules = MetadataRuleProfile.SelectedIndex == 1 ? emulation : pc;
        if (sender is Button { Tag: "default" }) rules.Remove(slot.Id);
        else rules[slot.Id] = OrderedMetadataSources.Select(option => option.Id).ToArray();
        await AppDiagnosticsLog.RunSafelyAsync(async () =>
        {
            var updated = new MetadataSourceRules(pc, emulation);
            await _store.SaveMetadataSourceRulesAsync(updated, _windowCancellation.Token);
            _sourceRules = updated;
            ReloadSourceOrder();
            InvalidatePreview();
            StatusText = "Prioridad guardada en el perfil activo.";
        }, "MetadataSources", message => StatusText = message, _windowCancellation.Token);
    }

    private async void PrepareMetadataSourceBatch_Click(object sender, RoutedEventArgs e)
    {
        if (!CanPrepareSourceBatch) return;
        var ids = SelectedGameIds.ToHashSet();
        var games = (SourceBatchUseFilter.IsChecked == true ? RowsView.Cast<MetadataLibraryRow>()
            : Rows.Where(row => ids.Contains(row.Game.Id))).Select(row => row.Game).ToArray();
        var slots = MetadataBatchSlots.Where(slot => slot.Included).Select(slot => slot.Id).ToHashSet(StringComparer.Ordinal);
        if (games.Length == 0 || slots.Count == 0)
        {
            StatusText = "Selecciona juegos y campos para preparar la revisión.";
            return;
        }
        InvalidatePreview();
        IsSearching = true;
        var cancellation = _searchCancellation = CancellationTokenSource.CreateLinkedTokenSource(_windowCancellation.Token);
        var generation = _previewGeneration;
        try
        {
            var fillOnly = sender is Button { Tag: "fill" };
            var progress = new Progress<string>(message => { if (!cancellation.IsCancellationRequested) StatusText = message; });
            var preview = await Task.Run(
                () => _service.CreateSourceBatchPreviewAsync(games, slots, fillOnly, progress, cancellation.Token), cancellation.Token);
            if (generation == _previewGeneration && !cancellation.IsCancellationRequested)
                SetPreview(preview, "Revisa las coincidencias aprobadas y los cambios de cada ficha.");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            StatusText = "Revisión cancelada.";
        }
        catch (Exception exception) { StatusText = exception.Message; }
        finally
        {
            FinishProviderOperation(cancellation);
            IsSearching = false;
        }
    }

    private void CancelSourceBatch_Click(object sender, RoutedEventArgs e) => _searchCancellation?.Cancel();

    private void LoadMetadataRomChoices(Game? game)
    {
        MetadataRomChoices.Clear();
        if (game is null) return;
        foreach (var copy in game.Copies.Where(copy => copy.Store == "Emulador" && !copy.IsRetired))
            MetadataRomChoices.Add(new(copy, $"{Path.GetFileName(copy.ExternalId)} · {Path.GetFileNameWithoutExtension(copy.LaunchTarget)}"));
        MetadataRomCopySelector.SelectedIndex = MetadataRomChoices.Count == 1 ? 0 : -1;
    }

    private void MetadataRomCopy_Changed(object sender, SelectionChangedEventArgs e) =>
        CancelProviderOperationForQueryChange();

    private async void SearchRetroRom_Click(object sender, RoutedEventArgs e)
    {
        if (!CanPrepareSourceBatch) return;
        var row = SelectedRow;
        if (row is null || MetadataRomCopySelector.SelectedItem is not MetadataRomChoice choice)
        {
            SearchStatus = "Selecciona la copia emulada que quieres buscar.";
            return;
        }
        SelectedMetadataProvider = "ScreenScraper";
        var cancellation = _searchCancellation = CancellationTokenSource.CreateLinkedTokenSource(_windowCancellation.Token);
        var generation = Volatile.Read(ref _queryGeneration);
        IsSearching = true;
        SearchStatus = "Calculando el MD5 de la ROM local…";
        try
        {
            var candidate = await _service.FindRetroMetadataByRomAsync(choice.Copy, cancellation.Token);
            if (!IsCurrentProviderOperation(cancellation) || generation != Volatile.Read(ref _queryGeneration)
                || SelectedRow?.Game.Id != row.Game.Id) return;
            Candidates.Clear();
            if (candidate is null)
            {
                SearchStatus = "Sin coincidencia por ROM. Comprueba la cuenta de ScreenScraper o busca por nombre y sistema.";
                return;
            }
            var match = new MetadataCandidateRow(candidate);
            Candidates.Add(match);
            SelectedCandidate = match;
            PopulateCandidateReview(candidate);
            CandidateDetailLabel = $"{candidate.Title} · {candidate.PlatformsLabel} · {Path.GetFileName(choice.Copy.ExternalId)}";
            SearchStatus = "Propuesta para la ROM seleccionada. Revisa la edición y los campos antes de aplicar.";
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception exception)
        {
            if (IsLatestProviderOperation(cancellation)) SearchStatus = GameMetadataService.SafeError(exception);
        }
        finally { FinishProviderOperation(cancellation); }
    }

    private async void UndoSourceBatch_Click(object sender, RoutedEventArgs e)
    {
        if (!CanPrepareSourceBatch || _lastSourceBatch is not { } batch) return;
        IsApplying = true;
        try
        {
            var report = await Task.Run(() => _service.UndoSourceBatchAsync(batch.Id, batch.Identity, _windowCancellation.Token),
                _windowCancellation.Token);
            InvalidatePreview();
            await LoadRowsAsync();
            await RefreshSelectionSnapshotsAsync();
            StatusText = LocalizationService.Format("Fichas restauradas: {0} · con cambios posteriores: {1}.", report.Applied, report.Conflicts);
            _lastSourceBatch = null;
            OnPropertyChanged(nameof(CanUndoSourceBatch));
        }
        catch (Exception exception) { StatusText = exception.Message; }
        finally { IsApplying = false; TryCloseWhenIdle(); }
    }
}

public sealed class MetadataBatchSlot(string id, string label)
{
    public string Id { get; } = id;
    public string Label { get; } = label;
    public bool Included { get; set; } = true;
}
public sealed record MetadataRomChoice(GameCopy Copy, string Label);

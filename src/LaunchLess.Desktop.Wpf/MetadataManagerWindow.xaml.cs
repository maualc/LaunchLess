using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services.Metadata;
using Microsoft.Win32;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace LaunchLess.Desktop;

public partial class MetadataManagerWindow : Window, INotifyPropertyChanged
{
    private readonly bool _singleGame;
    private readonly LibraryStore _store;
    private readonly GameMetadataService _service;
    private readonly IgdbEnrichmentService? _igdbEnrichment;
    private readonly HashSet<long> _selectedIds = [];
    private IReadOnlySet<long> _gameIdsWithoutSteamInfo = new HashSet<long>();
    private IReadOnlySet<long> _gameIdsWithApprovedAssociation = new HashSet<long>();
    private IReadOnlySet<long> _multiEditionGameIds = new HashSet<long>();
    private string _selectedReviewFilter = "all";
    private readonly Dictionary<long, GameMetadataSnapshot> _snapshots = [];
    private CancellationTokenSource? _searchCancellation;
    private CancellationTokenSource? _applyCancellation;
    private readonly CancellationTokenSource _windowCancellation = new();
    private MetadataBatchPreview? _preview;
    private MetadataCandidateRow? _selectedCandidate;
    private MetadataLibraryRow? _selectedRow;
    private string _filterText = string.Empty;
    private string _searchTitle = string.Empty;
    private string _searchPlatform = string.Empty;
    private string _searchYear = string.Empty;
    private string _providerStatus = "Cargando configuración de IGDB…";
    private string _searchStatus = "Selecciona un juego y busca coincidencias.";
    private string _statusText = LocalizationService.Translate("Selecciona uno o más juegos para revisar sus metadatos.");
    private string _previewSummary = string.Empty;
    private string _candidateDetailLabel = "Selecciona una coincidencia para revisar sus valores.";
    private bool _includeHidden;
    private bool _onlyWithoutSteamInfo;
    private bool _hasIgdbCredentials;
    private bool _isSearching;
    private bool _isApplying;
    private bool _closeWhenIdle;
    private int _selectionGeneration;
    private int _previewGeneration;
    private int _queryGeneration;

    public MetadataManagerWindow(LibraryStore store, GameMetadataService service, long? initialGameId = null, bool singleGame = false, IgdbEnrichmentService? igdbEnrichment = null)
    {
        InitializeComponent();
        DialogWindowAppearance.UseTitleBar(this);
        var workArea = SystemParameters.WorkArea;
        MaxWidth = Math.Max(1, workArea.Width);
        MaxHeight = Math.Max(1, workArea.Height);
        Width = Math.Min(Width, MaxWidth);
        Height = Math.Min(Height, MaxHeight);
        MinWidth = Math.Min(MinWidth, Width);
        MinHeight = Math.Min(MinHeight, Height);
        _store = store;
        _service = service;
        _igdbEnrichment = igdbEnrichment;
        foreach (var providerItem in _service.AvailableProviders)
            AvailableMetadataProviders.Add(new(providerItem.Id, providerItem.Name));
        _selectedMetadataProvider = _service.ProviderId;
        RowsView = CollectionViewSource.GetDefaultView(Rows);
        RowsView.Filter = MatchesFilter;
        foreach (var field in Enum.GetValues<GameMetadataField>()) FieldEditors.Add(new MetadataFieldEditorRow(field, InvalidatePreview));
        foreach (var role in Enum.GetValues<MetadataImageRole>()) ImageEditors.Add(new MetadataImageEditorRow(role, InvalidatePreview));
        InitializeMetadataSources();
        DataContext = this;
        InitialGameId = initialGameId;
        _singleGame = singleGame;
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public long? InitialGameId { get; }
    public ObservableCollection<MetadataLibraryRow> Rows { get; } = [];
    public ICollectionView RowsView { get; }
    public ObservableCollection<MetadataFieldEditorRow> FieldEditors { get; } = [];
    public ObservableCollection<MetadataImageEditorRow> ImageEditors { get; } = [];
    public ObservableCollection<MetadataCandidateRow> Candidates { get; } = [];
    public ObservableCollection<CandidateFieldReview> CandidateFields { get; } = [];
    public ObservableCollection<CandidateImageReview> CandidateImages { get; } = [];
    public ObservableCollection<MetadataPreviewItem> PreviewItems { get; } = [];
    public ObservableCollection<MetadataSourceOption> AvailableMetadataProviders { get; } = [];
    public bool HasMultipleProviders => AvailableMetadataProviders.Count > 1;
    private string _selectedMetadataProvider = "IGDB";
    public string SelectedMetadataProvider
    {
        get => _selectedMetadataProvider;
        set
        {
            if (string.IsNullOrWhiteSpace(value) || _selectedMetadataProvider == value) return;
            _selectedMetadataProvider = value;
            OnPropertyChanged();
            CancelProviderOperationForQueryChange();
            OnPropertyChanged(nameof(CanLoadApprovedAssociation));
        }
    }

    public IReadOnlyList<MetadataSourceOption> ReviewFilterOptions { get; } =
    [
        new("all", LocalizationService.Translate("Todas las fichas")),
        new("no-match", LocalizationService.Translate("Sin coincidencia aprobada")),
        new("multi-edition", LocalizationService.Translate("Varias copias o ediciones")),
        new("missing-media", LocalizationService.Translate("Medios sin descargar")),
        new("emulated", LocalizationService.Translate("Solo emulación"))
    ];
    public string SelectedReviewFilter
    {
        get => _selectedReviewFilter;
        set
        {
            if (string.IsNullOrWhiteSpace(value) || _selectedReviewFilter == value) return;
            _selectedReviewFilter = value;
            OnPropertyChanged();
            RowsView.Refresh();
        }
    }
    public string FilterText { get => _filterText; set { if (_filterText == value) return; _filterText = value; OnPropertyChanged(); RowsView.Refresh(); } }
    public bool IncludeHidden { get => _includeHidden; set { if (_includeHidden == value) return; _includeHidden = value; OnPropertyChanged(); RowsView.Refresh(); UpdateSelectionState(); _ = RefreshSelectionSnapshotsAsync(); } }
    public bool OnlyWithoutSteamInfo { get => _onlyWithoutSteamInfo; set { if (_onlyWithoutSteamInfo == value) return; _onlyWithoutSteamInfo = value; OnPropertyChanged(); RowsView.Refresh(); } }
    public string SearchTitle { get => _searchTitle; set { if (_searchTitle == value) return; _searchTitle = value; OnPropertyChanged(); OnPropertyChanged(nameof(CanSearch)); CancelProviderOperationForQueryChange(); } }
    public string SearchPlatform { get => _searchPlatform; set { if (_searchPlatform == value) return; _searchPlatform = value; OnPropertyChanged(); CancelProviderOperationForQueryChange(); } }
    public string SearchYear { get => _searchYear; set { if (_searchYear == value) return; _searchYear = value; OnPropertyChanged(); CancelProviderOperationForQueryChange(); } }
    public string ProviderStatus { get => LocalizationService.Translate(_providerStatus); private set { if (_providerStatus == value) return; _providerStatus = value; OnPropertyChanged(); } }
    public string SearchStatus { get => LocalizationService.Translate(_searchStatus); private set { if (_searchStatus == value) return; _searchStatus = value; OnPropertyChanged(); } }
    public string StatusText { get => LocalizationService.Translate(_statusText); private set { if (_statusText == value) return; _statusText = value; OnPropertyChanged(); } }
    public string PreviewSummary { get => LocalizationService.Translate(_previewSummary); private set { if (_previewSummary == value) return; _previewSummary = value; OnPropertyChanged(); } }
    public string CandidateDetailLabel { get => LocalizationService.Translate(_candidateDetailLabel); private set { if (_candidateDetailLabel == value) return; _candidateDetailLabel = value; OnPropertyChanged(); } }
    public bool IsSearching { get => _isSearching; private set { if (_isSearching == value) return; _isSearching = value; OnPropertyChanged(); OnPropertyChanged(nameof(CanSearch)); OnPropertyChanged(nameof(CanSelectCandidate)); OnPropertyChanged(nameof(CanLoadCandidate)); OnPropertyChanged(nameof(CanReviewCandidate)); OnPropertyChanged(nameof(CanLoadApprovedAssociation)); OnPropertyChanged(nameof(CanAutoFillIgdb)); OnPropertyChanged(nameof(CanPrepareSourceBatch)); } }
    public bool IsApplying { get => _isApplying; private set { if (_isApplying == value) return; _isApplying = value; OnPropertyChanged(); OnPropertyChanged(nameof(CanApplyPreview)); OnPropertyChanged(nameof(CanAutoFillIgdb)); OnPropertyChanged(nameof(CanPrepareSourceBatch)); } }
    public bool CanAutoFillIgdb => !IsSearching && !IsApplying && _igdbEnrichment is not null && _hasIgdbCredentials && Rows.Count > 0;
    public string SelectionLabel
    {
        get
        {
            var selected = Rows.Count(row => row.IsSelected && (IncludeHidden || !row.IsHidden));
            var excludedHidden = IncludeHidden ? 0 : Rows.Count(row => row.IsSelected && row.IsHidden);
            return excludedHidden == 0 ? LocalizationService.Format("{0} seleccionado(s)", selected) : LocalizationService.Format("{0} seleccionado(s) · {1} oculto(s) excluido(s)", selected, excludedHidden);
        }
    }
    public bool CanSearch => !IsSearching && SearchTitle.Trim().Length >= 2;
    public bool CanSelectCandidate => !IsSearching;
    public bool CanLoadCandidate => !IsSearching && SelectedCandidate is not null;
    public bool CanReviewCandidate => !IsSearching && SelectedCandidate is not null && (CandidateFields.Count > 0 || CandidateImages.Count > 0) && SelectedGameIds.Length == 1;
    public bool CanLoadApprovedAssociation => !IsSearching && GetSelectedAssociation() is not null;

    private MetadataAssociation? GetSelectedAssociation() =>
        SelectedRow is { } row && _snapshots.TryGetValue(row.Game.Id, out var snapshot)
            ? snapshot.Associations.GetValueOrDefault(SelectedMetadataProvider) : null;
    public bool CanApplyPreview => !IsApplying && _preview is { ChangedGameCount: > 0 };
    public MetadataCandidateRow? SelectedCandidate
    {
        get => _selectedCandidate;
        set
        {
            if (ReferenceEquals(_selectedCandidate, value)) return;
            _selectedCandidate = value;
            OnPropertyChanged(); OnPropertyChanged(nameof(CanLoadCandidate)); OnPropertyChanged(nameof(CanReviewCandidate));
            InvalidatePreview();
            if (value is not null) _ = LoadCandidateThumbnailAsync(value);
            else CandidateDetailLabel = "Selecciona una coincidencia para revisar sus valores.";
        }
    }
    public MetadataLibraryRow? SelectedRow
    {
        get => _selectedRow;
        set
        {
            if (ReferenceEquals(_selectedRow, value)) return;
            _selectedRow = value;
            LoadMetadataRomChoices(value?.Game);
            if (value is not null && !value.IsSelected) value.IsSelected = true;
            OnPropertyChanged(); OnPropertyChanged(nameof(CanLoadApprovedAssociation));
            if (value is not null)
            {
                SearchTitle = value.Title;
                SearchPlatform = IgdbMetadataProvider.IsNonPlatformFilter(value.Platform) ? string.Empty : value.Platform;
                _ = RefreshSelectionSnapshotsAsync();
            }
            ClearCandidateReview();
        }
    }
    private long[] SelectedGameIds => Rows.Where(row => row.IsSelected && (IncludeHidden || !row.IsHidden)).Select(row => row.Game.Id).Distinct().ToArray();

    private async void Window_Loaded(object sender, RoutedEventArgs e) =>
        await AppDiagnosticsLog.RunSafelyAsync(async () =>
        {
            await LoadRowsAsync();
            await LoadProviderStatusAsync();
        }, "MetadataManager", null, _windowCancellation.Token);

    private async Task LoadRowsAsync()
    {
        try
        {
            var visible = await _store.GetGamesAsync(string.Empty, "all", LibraryStore.AllCollectionsId);
            var hidden = await _store.GetGamesAsync(string.Empty, "hidden", LibraryStore.AllCollectionsId);
            _gameIdsWithoutSteamInfo = await _store.GetGameIdsWithoutSteamInfoAsync();
            _gameIdsWithApprovedAssociation = await _store.GetGameIdsWithApprovedAssociationAsync(_windowCancellation.Token);
            var games = visible.Concat(hidden).DistinctBy(game => game.Id).OrderBy(game => game.Title, StringComparer.CurrentCultureIgnoreCase).ToArray();
            var sharedTitles = games.GroupBy(game => NormalizeEditionTitle(game.Title), StringComparer.OrdinalIgnoreCase)
                .Where(group => !string.IsNullOrEmpty(group.Key) && group.Count() > 1)
                .SelectMany(group => group.Select(game => game.Id))
                .ToHashSet();
            _multiEditionGameIds = games
                .Where(game => game.Copies.Count(copy => !copy.IsRetired) > 1 || sharedTitles.Contains(game.Id))
                .Select(game => game.Id)
                .ToHashSet();
            Rows.Clear();
            foreach (var game in games.Where(game => !_singleGame || game.Id == InitialGameId))
            {
                var row = new MetadataLibraryRow(game, _selectedIds.Contains(game.Id));
                row.PropertyChanged += LibraryRow_PropertyChanged;
                Rows.Add(row);
            }
            if (InitialGameId is { } id)
            {
                var initial = Rows.FirstOrDefault(row => row.Game.Id == id);
                if (initial is not null)
                {
                    _selectedIds.Add(id);
                    initial.IsSelected = true;
                    if (initial.IsHidden) IncludeHidden = true;
                    SelectedRow = initial;
                }
            }
            RowsView.Refresh();
            UpdateSelectionState();
            OnPropertyChanged(nameof(CanAutoFillIgdb));
        }
        catch
        {
            StatusText = LocalizationService.Translate("No se pudo cargar la biblioteca para editar metadatos.");
        }
    }

    private async Task LoadProviderStatusAsync()
    {
        try
        {
            var clientId = await _service.GetProviderClientIdAsync();
            var configured = await _service.HasProviderCredentialsAsync();
            _hasIgdbCredentials = configured;
            OnPropertyChanged(nameof(CanAutoFillIgdb));
            ProviderStatus = configured
                ? LocalizationService.Format("IGDB configurado para este usuario · Client ID {0}.", MaskClientId(clientId))
                : "Búsqueda opcional · añade tu Client ID y Client Secret de IGDB. El secreto queda protegido con DPAPI en este equipo.";
            if (!string.IsNullOrWhiteSpace(clientId)) ClientIdBox.Text = clientId;
        }
        catch { ProviderStatus = "No se pudo leer la configuración local de IGDB."; }
    }

    private static string MaskClientId(string? value) => string.IsNullOrWhiteSpace(value) ? "no disponible" : value.Length <= 4 ? "••••" : "••••" + value[^4..];

    private bool MatchesFilter(object item)
    {
        if (item is not MetadataLibraryRow row) return false;
        if (!IncludeHidden && row.IsHidden) return false;
        if (OnlyWithoutSteamInfo && !_gameIdsWithoutSteamInfo.Contains(row.Game.Id)) return false;
        if (!MatchesReviewFilter(row.Game)) return false;
        var query = FilterText.Trim();
        return query.Length == 0 || row.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase)
            || row.Platform.Contains(query, StringComparison.CurrentCultureIgnoreCase)
            || row.Game.Tags.Contains(query, StringComparison.CurrentCultureIgnoreCase);
    }

    private bool MatchesReviewFilter(Game game) => _selectedReviewFilter switch
    {
        "no-match" => !_gameIdsWithApprovedAssociation.Contains(game.Id),
        "multi-edition" => _multiEditionGameIds.Contains(game.Id),
        "missing-media" => !HasLocalMedia(game),
        "emulated" => game.Copies.Any(copy => !copy.IsRetired && copy.Store == "Emulador"),
        _ => true
    };

    private static bool HasLocalMedia(Game game)
    {
        var hasCover = !string.IsNullOrWhiteSpace(game.CoverPath)
            || !string.IsNullOrWhiteSpace(game.MetadataCoverPath)
            || game.HasSteamCopy
            || game.SourceCopies.Any(copy => !copy.IsRetired && Services.GameArtworkResolver.StoreCover(copy) is not null);
        var hasBackground = !string.IsNullOrWhiteSpace(game.MetadataBackgroundPath)
            || game.HasSteamCopy
            || game.SourceCopies.Any(copy => !copy.IsRetired && Services.GameArtworkResolver.StoreBackground(copy) is not null);
        return hasCover && hasBackground;
    }

    private static string NormalizeEditionTitle(string title)
    {
        var cut = title.IndexOfAny(['(', '[']);
        return (cut > 0 ? title[..cut] : title).Trim();
    }

    private void LibraryRow_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(MetadataLibraryRow.IsSelected) || sender is not MetadataLibraryRow row) return;
        if (row.IsSelected) _selectedIds.Add(row.Game.Id);
        else _selectedIds.Remove(row.Game.Id);
        UpdateSelectionState();
        _ = RefreshSelectionSnapshotsAsync();
    }

    private void UpdateSelectionState()
    {
        InvalidatePreview();
        OnPropertyChanged(nameof(SelectionLabel));
        OnPropertyChanged(nameof(CanReviewCandidate));
        if (SelectedGameIds.Length == 0)
        {
            StatusText = LocalizationService.Translate("Selecciona uno o más juegos para revisar sus metadatos.");
            foreach (var editor in FieldEditors) { editor.Value = string.Empty; editor.CurrentLabel = "Sin juego seleccionado"; editor.SelectedAction = MetadataActionChoice.Keep; }
            foreach (var editor in ImageEditors) { editor.LocalPath = string.Empty; editor.CurrentLabel = "Sin imagen"; editor.SelectedAction = MetadataActionChoice.Keep; }
        }
        else if (SelectedGameIds.Length > 1)
        {
            StatusText = LocalizationService.Format("Edición en lote preparada para {0} juegos. Cada campo empieza en Conservar.", SelectedGameIds.Length);
            foreach (var editor in FieldEditors) { editor.Value = string.Empty; editor.CurrentLabel = "Se conservará en cada juego"; editor.SelectedAction = MetadataActionChoice.Keep; }
            foreach (var editor in ImageEditors) { editor.LocalPath = string.Empty; editor.CurrentLabel = "Se conservará en cada juego"; editor.SelectedAction = MetadataActionChoice.Keep; }
        }
    }

    private async Task RefreshSelectionSnapshotsAsync()
    {
        var generation = Interlocked.Increment(ref _selectionGeneration);
        var ids = SelectedGameIds;
        if (ids.Length == 0) { _snapshots.Clear(); return; }
        try
        {
            var snapshots = await _service.GetSnapshotsAsync(ids);
            if (generation != _selectionGeneration) return;
            _snapshots.Clear();
            foreach (var pair in snapshots) _snapshots[pair.Key] = pair.Value;
            OnPropertyChanged(nameof(CanLoadApprovedAssociation));
            if (ids.Length == 1 && SelectedRow is not null && ids[0] == SelectedRow.Game.Id)
            {
                LoadManualEditor(_snapshots.GetValueOrDefault(ids[0]) ?? GameMetadataSnapshot.Empty(ids[0]));
                if (SelectedCandidate is { } candidate) PopulateCandidateReview(candidate.Candidate);
            }
        }
        catch { if (generation == _selectionGeneration) StatusText = LocalizationService.Translate("No se pudieron cargar los valores actuales de la selección."); }
    }

    private void LoadManualEditor(GameMetadataSnapshot snapshot)
    {
        foreach (var editor in FieldEditors)
        {
            var value = snapshot.GetValue(editor.Field);
            editor.Value = MetadataValueCodec.ToDisplay(editor.Field, value);
            var stored = snapshot.Fields.GetValueOrDefault(editor.Field);
            editor.CurrentLabel = stored is null ? "Sin valor guardado"
                : DescribeSource(stored.SourceLabel, stored.PinnedProvider) + " · " + editor.Value;
            editor.SelectedAction = MetadataActionChoice.Keep;
        }
        foreach (var editor in ImageEditors)
        {
            var image = snapshot.Images.GetValueOrDefault(editor.Role);
            editor.LocalPath = string.Empty;
            editor.CurrentLabel = editor.Role == MetadataImageRole.Cover && !string.IsNullOrWhiteSpace(SelectedRow?.Game.CoverPath)
                ? "Portada manual existente · " + Path.GetFileName(SelectedRow.Game.CoverPath)
                : image is not null
                    ? DescribeSource(image.SourceLabel, image.PinnedProvider) + " · " + Path.GetFileName(image.LocalPath)
                    : "Sin imagen";
            editor.SelectedAction = MetadataActionChoice.Keep;
        }
    }

    private async void Search_Click(object sender, RoutedEventArgs e)
    {
        if (IsSearching) return;
        var title = SearchTitle.Trim();
        if (title.Length < 2) { SearchStatus = "Escribe al menos dos caracteres del título."; return; }
        int? year = null;
        if (!string.IsNullOrWhiteSpace(SearchYear))
        {
            if (!int.TryParse(SearchYear, out var parsed) || parsed is < 1800 or > 2200) { SearchStatus = "El año debe estar entre 1800 y 2200."; return; }
            year = parsed;
        }
        _searchCancellation?.Cancel(); _searchCancellation?.Dispose();
        var cancellation = _searchCancellation = CancellationTokenSource.CreateLinkedTokenSource(_windowCancellation.Token);
        var queryGeneration = Volatile.Read(ref _queryGeneration);
        IsSearching = true;
        Candidates.Clear(); SelectedCandidate = null; ClearCandidateReview(); ClearPreview();
        SearchStatus = LocalizationService.FormatKey("MetadataSearchingProvider", SelectedMetadataProvider);
        try
        {
            var candidates = await _service.SearchAsync(SelectedMetadataProvider, new MetadataSearchQuery(title, SearchPlatform, year), cancellation.Token);
            if (!IsCurrentProviderOperation(cancellation) || queryGeneration != Volatile.Read(ref _queryGeneration)) return;
            var addedRows = new List<MetadataCandidateRow>(candidates.Count);
            foreach (var candidate in candidates)
            {
                var row = new MetadataCandidateRow(candidate);
                Candidates.Add(row);
                addedRows.Add(row);
            }
            SearchStatus = candidates.Count == 0 ? "No se encontraron coincidencias. Prueba otro título, plataforma o año." : $"{candidates.Count} coincidencia(s). Revisa título, edición, plataforma y año.";
            if (addedRows.Count > 0)
                _ = LoadCandidateThumbnailsAsync(addedRows, queryGeneration);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { if (IsLatestProviderOperation(cancellation) && queryGeneration == Volatile.Read(ref _queryGeneration)) SearchStatus = "Búsqueda cancelada."; }
        catch (MetadataProviderException exception) { if (IsLatestProviderOperation(cancellation) && queryGeneration == Volatile.Read(ref _queryGeneration)) SearchStatus = exception.Message; }
        catch (ArgumentException exception) { if (IsLatestProviderOperation(cancellation) && queryGeneration == Volatile.Read(ref _queryGeneration)) SearchStatus = exception.Message; }
        catch { if (IsLatestProviderOperation(cancellation) && queryGeneration == Volatile.Read(ref _queryGeneration)) SearchStatus = "No se pudo buscar en la fuente seleccionada. Comprueba la conexión y las credenciales."; }
        finally { FinishProviderOperation(cancellation); }
    }

    private async void LoadCandidateDetails_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedCandidate is null) return;
        await AppDiagnosticsLog.RunSafelyAsync(() => LoadCandidateDetailsAsync(SelectedCandidate.Candidate), "MetadataManager", null, _windowCancellation.Token);
    }

    private async Task LoadCandidateDetailsAsync(MetadataCandidate candidate)
    {
        if (IsSearching) return;
        var selectedRow = SelectedCandidate;
        if (selectedRow is null || selectedRow.Candidate.ExternalId != candidate.ExternalId) return;
        _searchCancellation?.Cancel(); _searchCancellation?.Dispose();
        var cancellation = _searchCancellation = CancellationTokenSource.CreateLinkedTokenSource(_windowCancellation.Token);
        var queryGeneration = Volatile.Read(ref _queryGeneration);
        try
        {
            IsSearching = true;
            SearchStatus = "Cargando detalles de la coincidencia…";
            var detailed = await _service.GetDetailsAsync(candidate.Provider, candidate.ExternalId, cancellation.Token);
            if (!IsCurrentProviderOperation(cancellation) || queryGeneration != Volatile.Read(ref _queryGeneration)
                || !ReferenceEquals(SelectedCandidate, selectedRow)) return;
            selectedRow.Candidate = detailed;
            PopulateCandidateReview(detailed);
            CandidateDetailLabel = detailed.ReleaseDate is { } release ? $"{detailed.Title} · {release.Year}" : detailed.Title;
            SearchStatus = "Detalles cargados. Selecciona los campos e imágenes que quieres incluir.";
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { if (IsLatestProviderOperation(cancellation) && queryGeneration == Volatile.Read(ref _queryGeneration)) SearchStatus = "Carga de detalles cancelada."; }
        catch (MetadataProviderException exception) { if (IsLatestProviderOperation(cancellation) && queryGeneration == Volatile.Read(ref _queryGeneration)) SearchStatus = exception.Message; }
        catch { if (IsLatestProviderOperation(cancellation) && queryGeneration == Volatile.Read(ref _queryGeneration)) SearchStatus = "No se pudieron cargar los detalles de esta coincidencia."; }
        finally { FinishProviderOperation(cancellation); }
    }

    private async void LoadApprovedAssociation_Click(object sender, RoutedEventArgs e)
    {
        if (IsSearching) return;
        if (SelectedRow is null || GetSelectedAssociation() is not { } association) return;
        var selectedGameId = SelectedRow.Game.Id;
        _searchCancellation?.Cancel(); _searchCancellation?.Dispose();
        var cancellation = _searchCancellation = CancellationTokenSource.CreateLinkedTokenSource(_windowCancellation.Token);
        var queryGeneration = Volatile.Read(ref _queryGeneration);
        try
        {
            IsSearching = true;
            SearchStatus = LocalizationService.TranslateKey("MetadataUpdatingAssociation");
            var candidate = await _service.GetDetailsAsync(association.Provider, association.ExternalId, cancellation.Token);
            if (!IsCurrentProviderOperation(cancellation) || queryGeneration != Volatile.Read(ref _queryGeneration)
                || SelectedRow?.Game.Id != selectedGameId) return;
            var wrapper = new MetadataCandidateRow(candidate);
            Candidates.Insert(0, wrapper); SelectedCandidate = wrapper;
            PopulateCandidateReview(candidate);
            CandidateDetailLabel = candidate.Title;
            SearchStatus = "Asociación cargada. Revisa los datos antes de aplicarlos.";
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { if (IsLatestProviderOperation(cancellation) && queryGeneration == Volatile.Read(ref _queryGeneration)) SearchStatus = "Actualización de la asociación cancelada."; }
        catch (MetadataProviderException exception) { if (IsLatestProviderOperation(cancellation) && queryGeneration == Volatile.Read(ref _queryGeneration)) SearchStatus = exception.Message; }
        catch { if (IsLatestProviderOperation(cancellation) && queryGeneration == Volatile.Read(ref _queryGeneration)) SearchStatus = "No se pudo actualizar la asociación aprobada."; }
        finally { FinishProviderOperation(cancellation); }
    }

    private async void AutoFillIgdb_Click(object sender, RoutedEventArgs e)
    {
        if (IsSearching || IsApplying || _igdbEnrichment is null) return;
        var selectedGames = Rows
            .Where(row => row.IsSelected && (IncludeHidden || !row.IsHidden))
            .Select(row => row.Game)
            .ToArray();
        var targets = selectedGames.Length > 0
            ? selectedGames
            : Rows.Where(row => (IncludeHidden || !row.IsHidden) && _gameIdsWithoutSteamInfo.Contains(row.Game.Id))
                .Select(row => row.Game)
                .ToArray();
        if (targets.Length == 0)
        {
            SearchStatus = LocalizationService.TranslateKey("MetadataAutoFillIgdbNoneEligible");
            return;
        }

        _searchCancellation?.Cancel(); _searchCancellation?.Dispose();
        var cancellation = _searchCancellation = CancellationTokenSource.CreateLinkedTokenSource(_windowCancellation.Token);
        var queryGeneration = Volatile.Read(ref _queryGeneration);
        IsSearching = true;
        ClearPreview();
        var progress = new Progress<string>(message =>
        {
            if (IsCurrentProviderOperation(cancellation)) SearchStatus = message;
        });
        try
        {
            var report = await _igdbEnrichment.EnrichGamesWithoutSteamInfoAsync(targets, progress, cancellation.Token);
            if (!IsCurrentProviderOperation(cancellation) || queryGeneration != Volatile.Read(ref _queryGeneration)) return;
            await LoadRowsAsync();
            await RefreshSelectionSnapshotsAsync();
            SearchStatus = report.StoppedEarly
                ? LocalizationService.TranslateKey("MetadataAutoFillIgdbStoppedEarly")
                : LocalizationService.FormatKey("MetadataAutoFillIgdbSummary",
                    report.Updated, report.ImagesUpdated, report.SkippedHasSteamInfo, report.NotMatched, report.Failed);
            StatusText = SearchStatus;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            if (IsLatestProviderOperation(cancellation)) SearchStatus = LocalizationService.TranslateKey("MetadataAutoFillIgdbCancelled");
        }
        catch (MetadataProviderException exception)
        {
            if (IsLatestProviderOperation(cancellation)) SearchStatus = exception.Message;
        }
        catch
        {
            if (IsLatestProviderOperation(cancellation)) SearchStatus = "No se pudo buscar en IGDB. Comprueba la conexión y las credenciales.";
        }
        finally { FinishProviderOperation(cancellation); }
    }

    private bool IsCurrentProviderOperation(CancellationTokenSource cancellation) =>
        ReferenceEquals(_searchCancellation, cancellation) && !cancellation.IsCancellationRequested;

    private bool IsLatestProviderOperation(CancellationTokenSource cancellation) =>
        ReferenceEquals(_searchCancellation, cancellation);

    private void CancelProviderOperationForQueryChange()
    {
        Interlocked.Increment(ref _queryGeneration);
        var hadProviderState = IsSearching || Candidates.Count > 0 || SelectedCandidate is not null;
        if (IsSearching) _searchCancellation?.Cancel();
        if (Candidates.Count > 0 || SelectedCandidate is not null)
        {
            Candidates.Clear();
            SelectedCandidate = null;
            ClearCandidateReview();
            ClearPreview();
        }
        if (hadProviderState) SearchStatus = "Los criterios cambiaron. Vuelve a buscar para ver otras coincidencias.";
    }

    private void FinishProviderOperation(CancellationTokenSource cancellation)
    {
        if (ReferenceEquals(_searchCancellation, cancellation))
        {
            _searchCancellation = null;
            IsSearching = false;
        }
        cancellation.Dispose();
        TryCloseWhenIdle();
    }

    private void PopulateCandidateReview(MetadataCandidate candidate)
    {
        CandidateFields.Clear();
        CandidateImages.Clear();
        var snapshot = SelectedRow is not null && _snapshots.TryGetValue(SelectedRow.Game.Id, out var current)
            ? current : GameMetadataSnapshot.Empty(SelectedRow?.Game.Id ?? 0);
        foreach (var (field, value) in candidate.Fields)
        {
            if (field == GameMetadataField.UserRating || string.IsNullOrWhiteSpace(value)) continue;
            string? normalized;
            try { normalized = MetadataValueCodec.Normalize(field, value); }
            catch (ArgumentException) { continue; }
            var currentValue = snapshot.GetValue(field);
            var manualOverride = snapshot.Fields.TryGetValue(field, out var existing) && existing.IsManualOverride;
            var currentText = MetadataValueCodec.ToDisplay(field, currentValue);
            if (existing is not null && !manualOverride)
                currentText = DescribeSource(existing.SourceLabel, existing.PinnedProvider) + " · " + currentText;
            CandidateFields.Add(new CandidateFieldReview(field, FieldLabel(field), currentText,
                DescribeSource(candidate.Provider, null) + " · " + MetadataValueCodec.ToDisplay(field, normalized),
                isIncluded: string.IsNullOrWhiteSpace(currentValue) && !manualOverride && existing?.PinnedProvider is null, manualOverride, InvalidatePreview));
        }
        foreach (var (role, url) in candidate.Images)
        {
            if (string.IsNullOrWhiteSpace(url)) continue;
            var currentImage = snapshot.Images.GetValueOrDefault(role);
            var selectedGame = SelectedRow?.Game;
            var hasExistingRoleImage = role switch
            {
                MetadataImageRole.Cover => currentImage is not null
                    || !string.IsNullOrWhiteSpace(selectedGame?.CoverPath)
                    || (selectedGame?.HasSteamCopy ?? false)
                    || (selectedGame?.SourceCopies.Any(c => !c.IsRetired && Services.GameArtworkResolver.StoreCover(c) is not null) ?? false),
                MetadataImageRole.Background => currentImage is not null
                    || (selectedGame?.HasSteamCopy ?? false)
                    || (selectedGame?.SourceCopies.Any(c => !c.IsRetired && Services.GameArtworkResolver.StoreBackground(c) is not null) ?? false),
                MetadataImageRole.Icon => currentImage is not null
                    || !string.IsNullOrWhiteSpace(selectedGame?.CoverPath)
                    || (selectedGame?.SourceCopies.Any(c => !c.IsRetired && !string.IsNullOrWhiteSpace(c.IconUrl)) ?? false),
                _ => currentImage is not null
            };
            var currentLabel = role == MetadataImageRole.Cover && !string.IsNullOrWhiteSpace(selectedGame?.CoverPath)
                ? "Portada manual existente"
                : currentImage is not null
                    ? DescribeSource(currentImage.SourceLabel, currentImage.PinnedProvider)
                    : "Sin imagen";
            var backgroundOptions = role == MetadataImageRole.Background
                ? (candidate.BackgroundImageCandidates.Count > 0 ? candidate.BackgroundImageCandidates : new[] { url })
                    .Distinct(StringComparer.Ordinal).Select((candidateUrl, index) => new CandidateImageOption(
                        LocalizationService.Format("Fondo {0}", index + 1), candidateUrl)).ToArray()
                : [];
            var autoIncludeImage = !hasExistingRoleImage && (role != MetadataImageRole.Background || backgroundOptions.Length == 1);
            CandidateImageReview? review = null;
            var currentPresentation = currentImage?.Presentation ?? MetadataImagePresentation.Standard;
            review = new CandidateImageReview(role, ImageLabel(role), currentLabel, autoIncludeImage, backgroundOptions, currentPresentation,
                InvalidatePreview, selectedUrl => _ = LoadCandidateBackgroundPreviewAsync(review!, selectedUrl));
            CandidateImages.Add(review);
            if (review.SelectedBackgroundCandidate is { } initialBackground)
                _ = LoadCandidateBackgroundPreviewAsync(review, initialBackground.Url);
        }
        OnPropertyChanged(nameof(CanReviewCandidate));
    }

    private async Task LoadCandidateThumbnailAsync(MetadataCandidateRow row)
    {
        if (row.Thumbnail is not null) return;
        var url = row.Candidate.Images.GetValueOrDefault(MetadataImageRole.Cover)
            ?? row.Candidate.Images.GetValueOrDefault(MetadataImageRole.Icon);
        if (string.IsNullOrWhiteSpace(url)) return;
        try
        {
            var bitmap = await _service.LoadPreviewImageAsync(url, _windowCancellation.Token);
            if (Candidates.Contains(row) || ReferenceEquals(SelectedCandidate, row)) row.Thumbnail = bitmap;
        }
        catch (OperationCanceledException) when (_windowCancellation.IsCancellationRequested) { }
        catch (Exception diagnosticError) { LaunchLess.Desktop.Services.AppDiagnosticsLog.Warning("MetadataManagerWindow", "MetadataManagerWindow suppressed exception", diagnosticError); }
    }

    private async Task LoadCandidateThumbnailsAsync(IReadOnlyList<MetadataCandidateRow> rows, int queryGeneration)
    {
        using var concurrency = new SemaphoreSlim(3, 3);
        var tasks = rows.Take(10).Select(async row =>
        {
            await concurrency.WaitAsync(_windowCancellation.Token);
            try
            {
                if (queryGeneration != Volatile.Read(ref _queryGeneration) || _windowCancellation.IsCancellationRequested) return;
                await LoadCandidateThumbnailAsync(row);
            }
            finally { concurrency.Release(); }
        }).ToArray();
        try { await Task.WhenAll(tasks); }
        catch (OperationCanceledException) when (_windowCancellation.IsCancellationRequested) { }
    }

    private async Task LoadCandidateBackgroundPreviewAsync(CandidateImageReview review, string url)
    {
        try
        {
            var bitmap = await _service.LoadPreviewImageAsync(url, _windowCancellation.Token);
            if (CandidateImages.Contains(review) && review.SelectedBackgroundCandidate?.Url == url)
                review.PreviewImage = bitmap;
        }
        catch (OperationCanceledException) when (_windowCancellation.IsCancellationRequested) { }
        catch
        {
            if (CandidateImages.Contains(review) && review.SelectedBackgroundCandidate?.Url == url)
                review.PreviewImage = null;
        }
    }

    private async void ReviewManual_Click(object sender, RoutedEventArgs e)
    {
        var ids = SelectedGameIds;
        if (ids.Length == 0) { StatusText = LocalizationService.Translate("Selecciona al menos un juego."); return; }
        var generation = _previewGeneration;
        try
        {
            var fields = FieldEditors.ToDictionary(row => row.Field, row => new MetadataFieldEdit(row.SelectedAction.Action, row.Value, MetadataFieldSource.Manual)
                { UseAutomaticSource = row.SelectedAction.UseAutomaticSource });
            var images = ImageEditors.ToDictionary(row => row.Role, row => new MetadataImageEdit(row.SelectedAction.Action,
                LocalPath: row.SelectedAction.Action == MetadataChangeAction.Set ? row.LocalPath : null,
                Source: MetadataFieldSource.Manual) { UseAutomaticSource = row.SelectedAction.UseAutomaticSource });
            var preview = await _service.CreateManualPreviewAsync(ids, fields, images);
            if (generation != _previewGeneration || !ids.SequenceEqual(SelectedGameIds))
            {
                StatusText = LocalizationService.Translate("La selección o los valores cambiaron mientras se preparaba la vista previa. Vuelve a revisarla.");
                return;
            }
            SetPreview(preview, "Vista previa manual creada. Revisa los juegos y los cambios antes de aplicarlos.");
        }
        catch (Exception exception) { StatusText = exception.Message; }
    }

    private async void ReviewCandidate_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedCandidate is null || CandidateFields.Count == 0 && CandidateImages.Count == 0) return;
        var ids = SelectedGameIds;
        if (ids.Length != 1) { SearchStatus = "Aprueba una coincidencia para un juego cada vez. La edición manual sí admite lotes."; return; }
        var generation = _previewGeneration;
        var candidateRow = SelectedCandidate;
        if (candidateRow is null) return;
        try
        {
            var fields = CandidateFields.Where(row => row.IsIncluded).Select(row => row.Field).ToArray();
            var images = CandidateImages.Where(row => row.IsIncluded).Select(row => row.Role).ToArray();
            var backgroundReview = CandidateImages.FirstOrDefault(row => row.Role == MetadataImageRole.Background);
            if (images.Contains(MetadataImageRole.Background) && backgroundReview is { IsBackgroundChooser: true, SelectedBackgroundCandidate: null })
            {
                SearchStatus = "Elige explícitamente uno de los fondos disponibles antes de preparar los cambios.";
                return;
            }
            var selectedBackground = backgroundReview?.SelectedBackgroundCandidate;
            var candidateImages = new Dictionary<MetadataImageRole, string?>(candidateRow.Candidate.Images);
            if (selectedBackground is not null) candidateImages[MetadataImageRole.Background] = selectedBackground.Url;
            var reviewedCandidate = candidateRow.Candidate with { Images = candidateImages };
            var presentations = CandidateImages.Where(row => row.Role == MetadataImageRole.Background)
                .ToDictionary(row => row.Role, row => row.PreviewPresentation);
            var copies = SelectedRow?.Game.Copies.Where(copy => !copy.IsRetired
                && (reviewedCandidate.Provider is "ScreenScraper" or "TheGamesDB" ? copy.Store == "Emulador" : true)).Take(2).ToArray();
            var pin = PinCandidateSourcesBox.IsChecked == true;
            var associatedCopyId = (MetadataRomCopySelector.SelectedItem as MetadataRomChoice)?.Copy.Id
                ?? (copies is { Length: 1 } ? copies[0].Id : null);
            var preview = await _service.CreateCandidatePreviewAsync(ids[0], reviewedCandidate, fields, images, presentations,
                _windowCancellation.Token, gameCopyId: associatedCopyId,
                pinnedFields: pin ? fields.ToHashSet() : null, pinnedImages: pin ? images.ToHashSet() : null,
                expectedRevision: _snapshots.GetValueOrDefault(ids[0])?.Revision);
            if (generation != _previewGeneration || !ids.SequenceEqual(SelectedGameIds) || !ReferenceEquals(SelectedCandidate, candidateRow))
            {
                SearchStatus = "La selección o los valores cambiaron mientras se preparaba la vista previa. Vuelve a revisarla.";
                return;
            }
            SetPreview(preview, "Coincidencia preparada. La asociación se aprobará al aplicar los cambios revisados.");
        }
        catch (Exception exception) { SearchStatus = exception.Message; }
    }

    private void SetPreview(MetadataBatchPreview preview, string message)
    {
        _preview = preview;
        PreviewItems.Clear();
        foreach (var item in preview.Items) PreviewItems.Add(item);
        var pendingReview = preview.Items.Count(item => !string.IsNullOrWhiteSpace(item.ReviewNote));
        var revisionLabel = preview.Items.FirstOrDefault()?.ExpectedRevision.ToString(CultureInfo.InvariantCulture) ?? "—";
        PreviewSummary = pendingReview > 0
            ? LocalizationService.Format("{0} juego(s) revisados · {1} con cambios · {2} pendientes de revisión · revisión {3}.",
                preview.TargetCount, preview.ChangedGameCount, pendingReview, revisionLabel)
            : LocalizationService.Format("{0} juego(s) revisados · {1} con cambios · revisión {2}.",
                preview.TargetCount, preview.ChangedGameCount, revisionLabel);
        StatusText = message;
        OnPropertyChanged(nameof(CanApplyPreview));
    }

    private async void ApplyPreview_Click(object sender, RoutedEventArgs e)
    {
        if (_preview is null || !CanApplyPreview) return;
        var preview = _preview;
        var cancellation = _applyCancellation = new CancellationTokenSource();
        IsApplying = true;
        StatusText = LocalizationService.Translate("Aplicando cambios juego por juego. Los pendientes conservarán sus valores anteriores.");
        try
        {
            var report = await Task.Run(() => _service.ApplyPreviewAsync(preview, cancellation.Token));
            if (report.Applied > 0 && preview.Items[0].UndoBatchId is { } undoBatch)
            {
                _lastSourceBatch = (undoBatch, preview.LibraryIdentity);
                OnPropertyChanged(nameof(CanUndoSourceBatch));
            }
            _preview = null; PreviewItems.Clear(); PreviewSummary = string.Empty;
            var unchanged = report.Items.Count(item => item.State == MetadataApplyState.Unchanged);
            StatusText = LocalizationService.Format("Aplicados: {0} · sin cambios: {1} · conflictos: {2} · fallidos: {3} · pendientes: {4}.", report.Applied, unchanged, report.Conflicts, report.Failed, report.Pending);
            foreach (var result in report.Items.Where(item => item.State is MetadataApplyState.Conflict or MetadataApplyState.Failed))
                StatusText += LocalizationService.Format("\n{0}: {1}", result.GameTitle, LocalizationService.Translate(result.Message ?? string.Empty));
            await LoadRowsAsync();
            await RefreshSelectionSnapshotsAsync();
            if (report.Pending > 0)
            {
                var pending = report.Items.Where(item => item.State == MetadataApplyState.Cancelled).Select(item => item.GameId).ToHashSet();
                SetPreview(preview with { Items = preview.Items.Where(item => pending.Contains(item.GameId)).ToArray() }, StatusText);
            }
        }
        catch (Exception exception) { StatusText = exception.Message; }
        finally
        {
            IsApplying = false;
            if (ReferenceEquals(_applyCancellation, cancellation)) _applyCancellation = null;
            cancellation.Dispose();
            TryCloseWhenIdle();
        }
    }

    private void CancelApply_Click(object sender, RoutedEventArgs e)
    {
        _applyCancellation?.Cancel();
        StatusText = LocalizationService.Translate("Cancelando. Los juegos ya aplicados se conservarán; los siguientes quedarán pendientes.");
    }

    private async void SaveCredentials_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(ClientIdBox.Text) || string.IsNullOrWhiteSpace(ClientSecretBox.Password))
        {
            ProviderStatus = "Escribe Client ID y Client Secret para configurar IGDB.";
            return;
        }
        try
        {
            await _service.SaveProviderCredentialsAsync(ClientIdBox.Text, ClientSecretBox.Password);
            ClientSecretBox.Clear();
            await LoadProviderStatusAsync();
            ProviderStatus = "Credenciales de IGDB guardadas en este perfil de Windows con DPAPI.";
        }
        catch (Exception exception) { ProviderStatus = exception.Message; }
    }

    private async void RemoveCredentials_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await _service.RemoveProviderCredentialsAsync();
            ClientSecretBox.Clear(); ClientIdBox.Clear();
            await LoadProviderStatusAsync();
            SearchStatus = "Credenciales locales eliminadas.";
        }
        catch { ProviderStatus = "No se pudieron eliminar las credenciales locales."; }
    }

    private void BrowseImage_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: MetadataImageEditorRow editor }) return;
        var dialog = new OpenFileDialog
        {
            Title = LocalizationService.Translate("Elegir imagen"),
            Filter = $"{LocalizationService.Translate("Imágenes")}|*.png;*.jpg;*.jpeg;*.bmp;*.gif|{LocalizationService.Translate("Todos los archivos")}|*.*",
            CheckFileExists = true,
            Multiselect = false
        };
        if (dialog.ShowDialog(this) != true) return;
        editor.LocalPath = dialog.FileName;
        editor.SelectedAction = MetadataActionChoice.Set;
        StatusText = LocalizationService.Format("Imagen seleccionada para {0}. Se validará antes de guardarse.", editor.Label);
    }

    private void CandidateList_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        ClearCandidateReview();
        if (SelectedCandidate is not { } candidate) return;
        if (candidate.Candidate.Provider is "IGDB" or "ScreenScraper" or "TheGamesDB"
            && (candidate.Candidate.Fields.Values.Any(value => !string.IsNullOrWhiteSpace(value)) || candidate.Candidate.Images.Count > 0))
        {
            PopulateCandidateReview(candidate.Candidate);
            CandidateDetailLabel = candidate.Candidate.ReleaseDate is { } release
                ? $"{candidate.Title} · {release.Year}"
                : candidate.Title;
        }
        else
        {
            CandidateDetailLabel = LocalizationService.Format("{0} · selecciona Cargar detalles para revisar los campos completos.", candidate.Title);
        }
    }

    private void SelectionList_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (sender is System.Windows.Controls.ListBox { SelectedItem: MetadataLibraryRow row } && SelectedRow?.Game.Id != row.Game.Id)
            SelectedRow = row;
    }

    private void MetadataGame_Checkbox_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: MetadataLibraryRow row }) SelectedRow = row;
    }

    private void ClearCandidateReview()
    {
        InvalidatePreview();
        CandidateFields.Clear(); CandidateImages.Clear();
        OnPropertyChanged(nameof(CanReviewCandidate));
        if (SelectedCandidate is null) CandidateDetailLabel = "Selecciona una coincidencia para revisar sus valores.";
    }

    private void InvalidatePreview()
    {
        Interlocked.Increment(ref _previewGeneration);
        if (_preview is null) return;
        ClearPreview();
        StatusText = LocalizationService.Translate("Los valores cambiaron. Vuelve a revisar los cambios antes de aplicarlos.");
    }

    private void PinCandidateSources_Changed(object sender, RoutedEventArgs e) => InvalidatePreview();

    private string DescribeSource(string provider, string? pin)
    {
        var name = AvailableMetadataProviders.FirstOrDefault(source => string.Equals(source.Id, provider, StringComparison.OrdinalIgnoreCase))?.Name
            ?? LocalizationService.Translate(provider);
        return pin is null ? name : LocalizationService.Format("{0} · fuente fijada ({1})", name, pin);
    }

    private void ClearPreview()
    {
        _preview = null; PreviewItems.Clear(); PreviewSummary = string.Empty; OnPropertyChanged(nameof(CanApplyPreview));
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (IsSearching || IsApplying)
        {
            e.Cancel = true;
            _closeWhenIdle = true;
            _searchCancellation?.Cancel();
            _applyCancellation?.Cancel();
            StatusText = LocalizationService.Translate("Cancelando la operación activa antes de cerrar. Los juegos ya aplicados se conservarán.");
            return;
        }
        _windowCancellation.Cancel();
        _searchCancellation?.Cancel();
        _applyCancellation?.Cancel();
    }

    private void TryCloseWhenIdle()
    {
        if (!_closeWhenIdle || IsSearching || IsApplying) return;
        _closeWhenIdle = false;
        _windowCancellation.Cancel();
        Dispatcher.BeginInvoke(new Action(Close));
    }

    internal static string FieldLabel(GameMetadataField field) => LocalizationService.Translate(field switch
    {
        GameMetadataField.Description => "Descripción",
        GameMetadataField.ReleaseDate => "Fecha de lanzamiento",
        GameMetadataField.Genres => "Géneros",
        GameMetadataField.Developers => "Desarrolladoras",
        GameMetadataField.Publishers => "Editoras",
        GameMetadataField.UserRating => "Valoración personal",
        GameMetadataField.ProviderRating => "Valoración externa",
        _ => field.ToString()
    });

    internal static string ImageLabel(MetadataImageRole role) => LocalizationService.Translate(role switch
    {
        MetadataImageRole.Cover => "Portada",
        MetadataImageRole.Background => "Fondo",
        MetadataImageRole.Icon => "Icono",
        MetadataImageRole.Logo => "Logo",
        _ => role.ToString()
    });

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

public sealed record MetadataSourceOption(string Id, string Name);

public sealed class MetadataActionChoice(MetadataChangeAction action, string label, bool useAutomaticSource = false)
{
    public MetadataChangeAction Action { get; } = action;
    public string Label => LocalizationService.Translate(label);
    public bool UseAutomaticSource { get; } = useAutomaticSource;
    public static IReadOnlyList<MetadataActionChoice> Options { get; } =
    [
        new(MetadataChangeAction.Keep, "Conservar"),
        new(MetadataChangeAction.Set, "Asignar"),
        new(MetadataChangeAction.Clear, "Vaciar"),
        new(MetadataChangeAction.Keep, "Volver a automático", useAutomaticSource: true)
    ];
    public static MetadataActionChoice Keep => Options[0];
    public static MetadataActionChoice Set => Options[1];
    public override string ToString() => Label;
}

public sealed class MetadataLibraryRow(Game game, bool isSelected) : INotifyPropertyChanged
{
    private bool _isSelected = isSelected;
    public event PropertyChangedEventHandler? PropertyChanged;
    public Game Game { get; } = game;
    public string Title => Game.Title;
    public string Platform => Game.Platform;
    public bool IsHidden => Game.IsHidden;
    public bool IsSelected { get => _isSelected; set { if (_isSelected == value) return; _isSelected = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected))); } }
}

public sealed class MetadataCandidateRow(MetadataCandidate candidate) : INotifyPropertyChanged
{
    private BitmapSource? _thumbnail;
    private MetadataCandidate _candidate = candidate;
    public event PropertyChangedEventHandler? PropertyChanged;
    public MetadataCandidate Candidate
    {
        get => _candidate;
        set
        {
            if (ReferenceEquals(_candidate, value)) return;
            _candidate = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Candidate)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Title)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Edition)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PlatformsLabel)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ReleaseLabel)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RatingLabel)));
        }
    }
    public string Title => _candidate.Title;
    public string? Edition => _candidate.Edition;
    public string PlatformsLabel => _candidate.PlatformsLabel;
    public string ReleaseLabel => _candidate.ReleaseLabel;
    public string RatingLabel => _candidate.RatingLabel;
    public BitmapSource? Thumbnail { get => _thumbnail; set { _thumbnail = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Thumbnail))); } }
}

public sealed class MetadataFieldEditorRow(GameMetadataField metadataField, Action invalidate) : INotifyPropertyChanged
{
    private string _value = string.Empty;
    private string _currentLabel = "Sin valor guardado";
    private MetadataActionChoice _selectedAction = MetadataActionChoice.Keep;
    public event PropertyChangedEventHandler? PropertyChanged;
    public GameMetadataField Field { get; } = metadataField;
    public string Label => LocalizationService.Translate(Field switch
    {
        GameMetadataField.Description => "Descripción",
        GameMetadataField.ReleaseDate => "Fecha",
        GameMetadataField.Genres => "Géneros",
        GameMetadataField.Developers => "Desarrolladoras",
        GameMetadataField.Publishers => "Editoras",
        GameMetadataField.UserRating => "Tu valoración / 10",
        GameMetadataField.ProviderRating => "Valoración externa / 100",
        _ => Field.ToString()
    });
    public bool IsMultiline => Field == GameMetadataField.Description;
    public string Value { get => _value; set { if (_value == value) return; _value = value; OnChanged(); } }
    public string CurrentLabel { get => LocalizationService.Translate(_currentLabel); set { if (_currentLabel == value) return; _currentLabel = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CurrentLabel))); } }
    public IReadOnlyList<MetadataActionChoice> ActionOptions => Field == GameMetadataField.UserRating
        ? MetadataActionChoice.Options.Where(choice => !choice.UseAutomaticSource).ToArray() : MetadataActionChoice.Options;
    public MetadataActionChoice SelectedAction { get => _selectedAction; set { if (_selectedAction == value) return; _selectedAction = value ?? MetadataActionChoice.Keep; OnChanged(); } }
    private void OnChanged([CallerMemberName] string? name = null) { PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name)); invalidate(); }
}

public sealed class MetadataImageEditorRow(MetadataImageRole role, Action invalidate) : INotifyPropertyChanged
{
    private string _localPath = string.Empty;
    private string _currentLabel = "Sin imagen";
    private MetadataActionChoice _selectedAction = MetadataActionChoice.Keep;
    public event PropertyChangedEventHandler? PropertyChanged;
    public MetadataImageRole Role { get; } = role;
    public string Label => LocalizationService.Translate(Role switch { MetadataImageRole.Cover => "Portada", MetadataImageRole.Background => "Fondo", MetadataImageRole.Icon => "Icono", _ => Role.ToString() });
    public string LocalPath { get => _localPath; set { if (_localPath == value) return; _localPath = value; OnChanged(); } }
    public string CurrentLabel { get => LocalizationService.Translate(_currentLabel); set { if (_currentLabel == value) return; _currentLabel = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CurrentLabel))); } }
    public IReadOnlyList<MetadataActionChoice> ActionOptions => MetadataActionChoice.Options;
    public MetadataActionChoice SelectedAction { get => _selectedAction; set { if (_selectedAction == value) return; _selectedAction = value ?? MetadataActionChoice.Keep; OnChanged(); } }
    private void OnChanged([CallerMemberName] string? name = null) { PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name)); invalidate(); }
}

public sealed class CandidateFieldReview(GameMetadataField field, string label, string currentValue, string proposedValue, bool isIncluded, bool isManualOverride, Action invalidate) : INotifyPropertyChanged
{
    private bool _isIncluded = isIncluded;
    public event PropertyChangedEventHandler? PropertyChanged;
    public GameMetadataField Field { get; } = field;
    public string Label { get; } = LocalizationService.Translate(label);
    public string CurrentValue { get; } = isManualOverride
        ? LocalizationService.Format("Edición manual · {0}", string.IsNullOrWhiteSpace(currentValue) ? LocalizationService.Translate("vacío") : currentValue)
        : string.IsNullOrWhiteSpace(currentValue) ? LocalizationService.Translate("Sin valor") : currentValue;
    public string ManualOverrideHint { get; } = LocalizationService.Translate(isManualOverride
        ? "Activa para reemplazar tu edición con el valor propuesto." : "Importar el valor propuesto.");
    public string ProposedValue { get; } = proposedValue;
    public bool IsIncluded { get => _isIncluded; set { if (_isIncluded == value) return; _isIncluded = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsIncluded))); invalidate(); } }
}

public sealed record CandidateImageOption(string Label, string Url);

public sealed class CandidateImageReview : INotifyPropertyChanged
{
    private readonly Action _invalidate;
    private readonly Action<string> _backgroundSelectionChanged;
    private bool _isIncluded;
    private CandidateImageOption? _selectedBackgroundCandidate;
    private BitmapSource? _previewImage;
    private MetadataImagePresentation _previewPresentation;

    public CandidateImageReview(MetadataImageRole role, string label, string currentLabel, bool isIncluded,
        IReadOnlyList<CandidateImageOption> backgroundCandidates, MetadataImagePresentation presentation,
        Action invalidate, Action<string> backgroundSelectionChanged)
    {
        Role = role;
        Label = LocalizationService.Translate(label);
        CurrentLabel = currentLabel;
        _isIncluded = isIncluded;
        _invalidate = invalidate;
        _backgroundSelectionChanged = backgroundSelectionChanged;
        BackgroundCandidates = new ObservableCollection<CandidateImageOption>(backgroundCandidates);
        _selectedBackgroundCandidate = BackgroundCandidates.Count > 1 ? null : BackgroundCandidates.FirstOrDefault();
        _previewPresentation = presentation.Validate();
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public MetadataImageRole Role { get; }
    public string Label { get; }
    public string CurrentLabel { get; }
    public ObservableCollection<CandidateImageOption> BackgroundCandidates { get; }
    public bool IsBackgroundChooser => BackgroundCandidates.Count > 1;
    public bool HasBackgroundPreview => BackgroundCandidates.Count > 0;
    public BitmapSource? PreviewImage { get => _previewImage; set { if (ReferenceEquals(_previewImage, value)) return; _previewImage = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PreviewImage))); } }
    public MetadataImagePresentation PreviewPresentation => _previewPresentation;
    public Point PreviewRenderOrigin => new(_previewPresentation.FocusX, _previewPresentation.FocusY);
    public ScaleTransform PreviewScale => new(_previewPresentation.Zoom, _previewPresentation.Zoom);
    public double PreviewScrimOpacity => _previewPresentation.Scrim;
    public string FocusXLabel => LocalizationService.Translate("Centro horizontal");
    public string FocusYLabel => LocalizationService.Translate("Centro vertical");
    public string ZoomLabel => LocalizationService.Translate("Ampliación");
    public string ScrimLabel => LocalizationService.Translate("Sombreado");
    public double FocusX { get => _previewPresentation.FocusX; set => UpdatePresentation(value, _previewPresentation.FocusY, _previewPresentation.Zoom, _previewPresentation.Scrim); }
    public double FocusY { get => _previewPresentation.FocusY; set => UpdatePresentation(_previewPresentation.FocusX, value, _previewPresentation.Zoom, _previewPresentation.Scrim); }
    public double Zoom { get => _previewPresentation.Zoom; set => UpdatePresentation(_previewPresentation.FocusX, _previewPresentation.FocusY, value, _previewPresentation.Scrim); }
    public double Scrim { get => _previewPresentation.Scrim; set => UpdatePresentation(_previewPresentation.FocusX, _previewPresentation.FocusY, _previewPresentation.Zoom, value); }

    private void UpdatePresentation(double focusX, double focusY, double zoom, double scrim)
    {
        var presentation = new MetadataImagePresentation(focusX, focusY, zoom, scrim).Validate();
        if (_previewPresentation == presentation) return;
        _previewPresentation = presentation;
        foreach (var property in new[] { nameof(PreviewPresentation), nameof(PreviewRenderOrigin), nameof(PreviewScale), nameof(PreviewScrimOpacity), nameof(FocusX), nameof(FocusY), nameof(Zoom), nameof(Scrim) })
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
        _invalidate();
    }
    public bool IsIncluded
    {
        get => _isIncluded;
        set
        {
            if (_isIncluded == value) return;
            _isIncluded = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsIncluded)));
            _invalidate();
        }
    }
    public CandidateImageOption? SelectedBackgroundCandidate
    {
        get => _selectedBackgroundCandidate;
        set
        {
            if (Equals(_selectedBackgroundCandidate, value)) return;
            _selectedBackgroundCandidate = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SelectedBackgroundCandidate)));
            _invalidate();
            if (value is not null) _backgroundSelectionChanged(value.Url);
        }
    }
}

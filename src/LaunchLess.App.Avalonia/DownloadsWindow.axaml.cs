using System.Globalization;
using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Threading;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services.Downloads;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

[SupportedOSPlatform("linux")]
internal sealed partial class DownloadsWindow : Window
{
    private sealed record PriorityChoice(DownloadPriority Priority, string Label)
    {
        public override string ToString() => Label;
    }

    private static readonly PriorityChoice[] PriorityChoices =
    [
        new(DownloadPriority.High, "High"),
        new(DownloadPriority.Normal, "Normal"),
        new(DownloadPriority.Low, "Low")
    ];

    private readonly LinuxDownloadQueue _downloads;
    private readonly LibraryStore? _store;
    private readonly CancellationTokenSource _closing = new();
    private readonly ListBox _jobs;
    private readonly TextBox _speedLimitBox;
    private readonly Button _queueToggle;
    private readonly Button _rateOptionsButton;
    private readonly Border _rateLimitPanel;
    private readonly Border _activeCard;
    private readonly Border _idleCard;
    private readonly StackPanel _groupedSectionsHost;
    private readonly TextBlock _queueSummaryText;
    private readonly TextBlock _idleSummaryText;
    private readonly TextBlock _status;
    private readonly DownloadActivityChart _chart;
    private readonly LinuxDownloadTelemetry _telemetry = new();
    private readonly DispatcherTimer _sampleTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private IReadOnlyList<DownloadJob> _allJobs = [];
    private DownloadJob? _active;
    private DownloadScheduleWindow? _schedule;
    private bool _refreshing;
    private bool _refreshPending;
    private bool _busy;
    private bool _closed;

    internal bool IsInteractionActive => IsActive || _schedule?.IsActive == true;

    public DownloadsWindow(LinuxDownloadQueue downloads, LibraryStore? store = null)
    {
        _downloads = downloads;
        _store = store;
        AvaloniaXamlLoader.Load(this);
        _jobs = Find<ListBox>("JobsList");
        _status = Find<TextBlock>("StatusText");
        _chart = Find<DownloadActivityChart>("ActivityChart");
        _speedLimitBox = Find<TextBox>("SpeedLimitBox");
        _queueToggle = Find<Button>("QueueToggleButton");
        _rateOptionsButton = Find<Button>("RateOptionsButton");
        _rateLimitPanel = Find<Border>("RateLimitPanel");
        _activeCard = Find<Border>("ActiveDownloadCard");
        _idleCard = Find<Border>("IdleDownloadCard");
        _groupedSectionsHost = Find<StackPanel>("GroupedSectionsHost");
        _queueSummaryText = Find<TextBlock>("QueueSummaryText");
        _idleSummaryText = Find<TextBlock>("IdleSummaryText");

        _sampleTimer.Tick += (_, _) => DrawActivity();
        _downloads.Changed += QueueChanged;
        UpdateToolbarState();
        Opened += async (_, _) => await InitializeDownloadsViewAsync();
    }

    internal Window? EmbeddedHostWindow { get; set; }
    private Window HostWindow => EmbeddedHostWindow ?? this;

    internal void ActivateEmbedded()
    {
        Find<Button>("CloseButton").IsVisible = false;
        _ = InitializeDownloadsViewAsync();
    }

    internal void DeactivateEmbedded() => OnClosed(EventArgs.Empty);

    private async Task InitializeDownloadsViewAsync()
    {
        await LoadSpeedLimitAsync();
        await RefreshAsync();
        if (_closed) return;
        DrawActivity();
        _sampleTimer.Start();
    }

    private async Task LoadSpeedLimitAsync()
    {
        long bps = _downloads.MaxDownloadBytesPerSecond;
        if (bps <= 0 && _store is not null)
        {
            var raw = await _store.GetPreferenceAsync(LinuxDownloadQueue.SpeedLimitPreferenceKey, _closing.Token);
            if (string.IsNullOrWhiteSpace(raw))
                raw = await _store.GetPreferenceAsync(LinuxDownloadQueue.MaxDownloadSpeedPreferenceKey, _closing.Token);
            if (long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) && parsed >= 0)
                bps = parsed;
        }
        if (!_closed)
        {
            var mib = bps > 0 ? bps / (1024d * 1024d) : 0;
            _speedLimitBox.Text = mib > 0 ? mib.ToString("0.##", CultureInfo.InvariantCulture) : "0";
            UpdateRateButtonLabel(mib);
        }
    }

    private void UpdateRateButtonLabel(double mibPerSecond)
    {
        _rateOptionsButton.Content = mibPerSecond > 0
            ? $"Speed limit · {mibPerSecond:0.##} MiB/s"
            : "Speed limit · Unlimited";
    }

    protected override void OnClosed(EventArgs e)
    {
        if (_closed) return;
        _closed = true;
        _sampleTimer.Stop();
        _downloads.Changed -= QueueChanged;
        _closing.Cancel();
        _closing.Dispose();
        base.OnClosed(e);
    }

    internal void HandleGamepad(GamepadNavigationAction action)
    {
        if (_schedule is { } schedule) { schedule.HandleGamepad(action); return; }
        if (action == GamepadNavigationAction.Back) { Close(); return; }
    }

    private void QueueChanged() => Dispatcher.UIThread.Post(async () => await RefreshAsync());

    private async Task RefreshAsync()
    {
        if (_closed) return;
        if (_refreshing) { _refreshPending = true; return; }
        _refreshing = true;
        try
        {
            do
            {
                _refreshPending = false;
                var jobs = await _downloads.GetJobsAsync(_closing.Token);
                if (_closed) return;
                _allJobs = jobs;
                _jobs.ItemsSource = jobs;
                _active = jobs.FirstOrDefault(job => string.Equals(job.State, "Downloading", StringComparison.OrdinalIgnoreCase));
                RenderDownloadsLayout(jobs);
                UpdateToolbarState();
            } while (_refreshPending && !_closed);
        }
        catch (OperationCanceledException) when (_closed) { }
        catch (Exception) { if (!_closed) _status.Text = "The download queue could not be read."; }
        finally { _refreshing = false; }
    }

    private void RenderDownloadsLayout(IReadOnlyList<DownloadJob> jobs)
    {
        var active = _active;
        var scheduled = jobs.Where(j => !ReferenceEquals(j, active) && j.ScheduledForUtc is not null && !j.CanRemoveHistory).ToArray();
        var attention = jobs.Where(j => !ReferenceEquals(j, active) && (string.Equals(j.State, "Failed", StringComparison.OrdinalIgnoreCase) || j.CanRetry)).ToArray();
        var history = jobs.Where(j => !ReferenceEquals(j, active) && j.CanRemoveHistory && !attention.Contains(j)).ToArray();
        var queued = jobs.Where(j => !ReferenceEquals(j, active) && !scheduled.Contains(j) && !attention.Contains(j) && !history.Contains(j)).ToArray();

        // Header summary
        var summaryParts = new List<string>();
        if (active is not null) summaryParts.Add($"Downloading {active.Title}");
        if (queued.Length > 0) summaryParts.Add($"{queued.Length} queued");
        if (scheduled.Length > 0) summaryParts.Add($"{scheduled.Length} scheduled");
        if (attention.Length > 0) summaryParts.Add($"{attention.Length} needs attention");
        if (_downloads.IsQueuePaused) summaryParts.Add("Queue paused");
        _queueSummaryText.Text = summaryParts.Count > 0 ? string.Join(" · ", summaryParts) : "No active downloads.";

        // Active vs Idle card
        _activeCard.IsVisible = active is not null;
        _idleCard.IsVisible = active is null;

        if (active is not null)
        {
            Find<TextBlock>("ActiveTitleText").Text = active.Title;
            Find<TextBlock>("ActiveMetaText").Text = string.Join(" · ",
                new[] { active.Store, active.OperationLabel, active.StateLabel }.Where(s => !string.IsNullOrWhiteSpace(s)));
            var dlcText = Find<TextBlock>("ActiveDlcText");
            dlcText.Text = active.DlcSummaryLabel ?? "";
            dlcText.IsVisible = !string.IsNullOrWhiteSpace(active.DlcSummaryLabel);

            var bar = Find<ProgressBar>("ActiveProgressBar");
            bar.IsIndeterminate = active.IsProgressIndeterminate;
            bar.Value = active.DisplayProgressPercent;
            Find<TextBlock>("ActiveProgressText").Text = active.ProgressLabel ?? "";
            Find<TextBlock>("ActiveEtaText").Text = active.EtaLabel ?? "";
            Find<Button>("ActivePauseButton").IsEnabled = !_busy && active.CanPause;
            Find<Button>("ActiveResumeButton").IsEnabled = !_busy && active.CanResume;
            Find<Button>("ActiveCancelButton").IsEnabled = !_busy && active.CanCancel;
        }
        else
        {
            var nextScheduled = scheduled.OrderBy(j => j.ScheduledForUtc).FirstOrDefault();
            _idleSummaryText.Text = nextScheduled is not null
                ? $"Next scheduled download: {nextScheduled.Title} ({nextScheduled.ScheduledForLocalLabel})."
                : queued.Length > 0 && _downloads.IsQueuePaused
                    ? $"{queued.Length} queued download(s) waiting while queue is paused."
                    : "Queue is idle. Use Select downloads to install games from connected stores.";
        }

        // Grouped Sections with Windows 3-col Divider Headers
        _groupedSectionsHost.Children.Clear();
        AddSection("Queued", queued, "No downloads queued.", isScheduled: false, isHistory: false);
        AddSection("Scheduled", scheduled, "No scheduled downloads.", isScheduled: true, isHistory: false);
        if (attention.Length > 0)
            AddSection("Needs attention", attention, "", isScheduled: false, isHistory: false);

        // Collapsible History Expander
        var historyContent = new StackPanel { Spacing = 0, Margin = new Thickness(0, 6, 0, 0) };
        if (history.Length == 0)
        {
            var emptyHist = new TextBlock { Text = "No completed downloads yet.", Margin = new Thickness(6, 5, 0, 8) };
            emptyHist[!TextBlock.ForegroundProperty] = this.GetResourceObservable("MutedBrush").ToBinding();
            historyContent.Children.Add(emptyHist);
        }
        else
        {
            foreach (var job in history)
                historyContent.Children.Add(BuildHistoryRow(job));
        }
        var historyExpander = new Expander
        {
            Header = $"History ({history.Length})",
            IsExpanded = history.Length > 0 && active is null && queued.Length == 0,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(0, 4, 0, 12),
            Content = historyContent
        };
        _groupedSectionsHost.Children.Add(historyExpander);
    }

    private void AddSection(string heading, DownloadJob[] items, string emptyText, bool isScheduled, bool isHistory)
    {
        var line = new Border { Height = 1, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 4) };
        line[!Border.BackgroundProperty] = this.GetResourceObservable("LineBrush").ToBinding();
        var countText = new TextBlock { Text = items.Length.ToString(CultureInfo.InvariantCulture), VerticalAlignment = VerticalAlignment.Center };
        countText[!TextBlock.ForegroundProperty] = this.GetResourceObservable("MutedBrush").ToBinding();

        var header = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
            Children =
            {
                new TextBlock { Text = heading, FontSize = 19, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center },
                line,
                countText
            }
        };
        Grid.SetColumn(line, 1);
        Grid.SetColumn(countText, 2);

        var section = new StackPanel { Spacing = 4, Children = { header } };
        if (items.Length == 0)
        {
            var empty = new TextBlock { Text = emptyText, Margin = new Thickness(6, 5, 0, 10) };
            empty[!TextBlock.ForegroundProperty] = this.GetResourceObservable("MutedBrush").ToBinding();
            section.Children.Add(empty);
        }
        else
        {
            foreach (var job in items)
                section.Children.Add(isHistory ? BuildHistoryRow(job) : BuildQueueRow(job, isScheduled));
        }

        _groupedSectionsHost.Children.Add(section);
    }

    private Border BuildQueueRow(DownloadJob job, bool isScheduled)
    {
        var cover = new Border
        {
            Width = 42,
            Height = 56,
            CornerRadius = new CornerRadius(3),
            VerticalAlignment = VerticalAlignment.Top,
            Child = new TextBlock
            {
                Text = "LL",
                FontSize = 11,
                FontWeight = FontWeight.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Opacity = 0.6
            }
        };
        cover[!Border.BackgroundProperty] = this.GetResourceObservable("RaisedBrush").ToBinding();

        var meta = new TextBlock
        {
            Text = string.Join(" · ", new[] { job.Store, job.OperationLabel, job.ProgressLabel, job.StateLabel }.Where(s => !string.IsNullOrWhiteSpace(s))),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap
        };
        meta[!TextBlock.ForegroundProperty] = this.GetResourceObservable("MutedBrush").ToBinding();

        var infoStack = new StackPanel
        {
            Spacing = 3,
            Children =
            {
                new TextBlock { Text = job.Title, FontSize = 15, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis },
                meta
            }
        };

        if (isScheduled && !string.IsNullOrWhiteSpace(job.ScheduledForLocalLabel))
        {
            infoStack.Children.Add(new TextBlock { Text = job.ScheduledForLocalLabel, FontSize = 13 });
        }
        if (!string.IsNullOrWhiteSpace(job.LocalizedErrorMessage))
        {
            var err = new TextBlock { Text = job.LocalizedErrorMessage, FontSize = 12, TextWrapping = TextWrapping.Wrap };
            err[!TextBlock.ForegroundProperty] = this.GetResourceObservable("ErrorBrush").ToBinding();
            infoStack.Children.Add(err);
        }

        // Inline per-row actions (matching Windows QueueJobTemplate / ScheduledJobTemplate)
        var actions = new WrapPanel { ItemSpacing = 6, LineSpacing = 6, Margin = new Thickness(0, 6, 0, 0) };
        if (!isScheduled && job.CanChangePriority)
        {
            var prioBox = new ComboBox
            {
                Width = 104,
                Height = 32,
                ItemsSource = PriorityChoices,
                SelectedItem = PriorityChoices.FirstOrDefault(c => c.Priority == job.Priority) ?? PriorityChoices[1]
            };
            prioBox.SelectionChanged += async (_, _) =>
            {
                if (prioBox.SelectedItem is PriorityChoice choice && choice.Priority != job.Priority)
                    await ApplyJobActionAsync(job.Id, (id, ct) => _downloads.SetPriorityAsync(id, choice.Priority, ct));
            };
            actions.Children.Add(prioBox);
        }
        if (!isScheduled && job.CanReorder)
        {
            actions.Children.Add(MakeRowButton("↑", () => ApplyJobActionAsync(job.Id, (id, ct) => _downloads.MoveQueuedAsync(id, -1, ct))));
            actions.Children.Add(MakeRowButton("↓", () => ApplyJobActionAsync(job.Id, (id, ct) => _downloads.MoveQueuedAsync(id, +1, ct))));
        }
        if (!isScheduled && job.CanChangePriority)
            actions.Children.Add(MakeRowButton("Download next", () => ApplyJobActionAsync(job.Id, _downloads.DownloadNextAsync)));
        if (job.CanChangePriority)
        {
            actions.Children.Add(MakeRowButton(isScheduled ? "Change schedule" : "Schedule", () => ScheduleJobAsync(job)));
            if (job.ScheduledForUtc is not null)
                actions.Children.Add(MakeRowButton("Clear schedule", () => ApplyJobActionAsync(job.Id, (id, ct) => _downloads.ScheduleAsync(id, null, ct))));
        }
        if (job.CanPause)
            actions.Children.Add(MakeRowButton("Pause", () => ApplyJobActionAsync(job.Id, _downloads.PauseAsync)));
        if (job.CanResume)
            actions.Children.Add(MakeRowButton("Resume", () => ApplyJobActionAsync(job.Id, _downloads.ResumeAsync)));
        if (job.CanRetry)
            actions.Children.Add(MakeRowButton("Retry", () => ApplyJobActionAsync(job.Id, _downloads.RetryAsync)));
        if (job.CanCancel)
            actions.Children.Add(MakeRowButton("Cancel", () => ApplyJobActionAsync(job.Id, _downloads.CancelAsync)));
        if (job.CanRemoveHistory)
            actions.Children.Add(MakeRowButton("Remove", () => RemoveJobAsync(job)));

        if (actions.Children.Count > 0)
            infoStack.Children.Add(actions);

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 12, Children = { cover, infoStack } };
        Grid.SetColumn(infoStack, 1);

        var row = new Border
        {
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(8, 12),
            Child = grid
        };
        row[!Border.BorderBrushProperty] = this.GetResourceObservable("LineBrush").ToBinding();
        return row;
    }

    private Border BuildHistoryRow(DownloadJob job)
    {
        var cover = new Border
        {
            Width = 42,
            Height = 56,
            CornerRadius = new CornerRadius(3),
            Child = new TextBlock { Text = "LL", FontSize = 11, FontWeight = FontWeight.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Opacity = 0.6 }
        };
        cover[!Border.BackgroundProperty] = this.GetResourceObservable("RaisedBrush").ToBinding();

        var storeText = new TextBlock { Text = job.Store, FontSize = 12 };
        storeText[!TextBlock.ForegroundProperty] = this.GetResourceObservable("MutedBrush").ToBinding();
        var stateText = new TextBlock { Text = job.StateLabel, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        stateText[!TextBlock.ForegroundProperty] = this.GetResourceObservable("MutedBrush").ToBinding();

        var removeBtn = MakeRowButton("Remove", () => RemoveJobAsync(job));
        var right = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { stateText, removeBtn }
        };

        var middle = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Spacing = 2,
            Children =
            {
                new TextBlock { Text = job.Title, FontSize = 14, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis },
                storeText
            }
        };

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 12, Children = { cover, middle, right } };
        Grid.SetColumn(middle, 1);
        Grid.SetColumn(right, 2);

        var row = new Border
        {
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(8, 9),
            Child = grid
        };
        row[!Border.BorderBrushProperty] = this.GetResourceObservable("LineBrush").ToBinding();
        return row;
    }

    private Button MakeRowButton(string label, Func<Task> onClick)
    {
        var btn = new Button
        {
            Content = label,
            Height = 32,
            Padding = new Thickness(10, 4),
            FontSize = 12,
            IsEnabled = !_busy
        };
        btn.Click += async (_, _) => await onClick();
        return btn;
    }

    private void DrawActivity()
    {
        if (_active is null) return;
        var sample = _telemetry.Sample(_active);
        _chart.Add(sample);
        Find<TextBlock>("DownloadRate").Text = DisplayRate(sample.DownloadMiBPerSecond);
        Find<TextBlock>("ReadRate").Text = DisplayRate(sample.ReadMiBPerSecond);
        Find<TextBlock>("WriteRate").Text = DisplayRate(sample.WriteMiBPerSecond);
        Find<TextBlock>("DriveVolumeText").Text = string.IsNullOrWhiteSpace(_telemetry.Volume) ? "" : $"Drive: {_telemetry.Volume}";
        var peak = _chart.PeakDownloadMiBPerSecond;
        Find<TextBlock>("PeakSpeedText").Text = peak > 0 ? $"{peak:0.0} MiB/s" : "—";
    }

    private static string DisplayRate(double? rate) => rate is { } value ? $"{value:0.0} MiB/s" : "—";

    private void SeriesToggleChanged(object? sender, RoutedEventArgs e)
    {
        if (_chart is null) return;
        _chart.ShowDownload = Find<CheckBox>("ShowDownloadSeriesBox").IsChecked == true;
        _chart.ShowRead = Find<CheckBox>("ShowReadSeriesBox").IsChecked == true;
        _chart.ShowWrite = Find<CheckBox>("ShowWriteSeriesBox").IsChecked == true;
        _chart.InvalidateVisual();
    }

    private void UpdateToolbarState()
    {
        _queueToggle.IsEnabled = !_busy;
        _queueToggle.Content = _downloads.IsQueuePaused ? "Resume queue" : "Pause queue";
        Find<Button>("ApplySpeedButton").IsEnabled = !_busy;
        Find<Button>("BatchInstallButton").IsEnabled = !_busy && _store is not null;
    }

    private async Task ApplyJobActionAsync(string jobId, Func<string, CancellationToken, Task> action)
    {
        if (_busy || _closed) return;
        _busy = true;
        UpdateToolbarState();
        try { await action(jobId, _closing.Token); }
        catch (OperationCanceledException) when (_closed) { }
        catch (Exception ex) { if (!_closed) _status.Text = ex is InvalidOperationException ? ex.Message : "The download could not be changed."; }
        finally { _busy = false; if (!_closed) UpdateToolbarState(); }
    }

    private async Task RemoveJobAsync(DownloadJob job)
    {
        if (!job.CanRemoveHistory) return;
        var deletePartial = false;
        if (job.CanDeletePartial)
        {
            deletePartial = await ConfirmDialog.ShowAsync(
                HostWindow,
                "Remove download",
                $"Remove '{job.Title}' from history and also delete any partial downloaded files?",
                "Remove & delete files",
                "Keep files",
                isDestructive: true);
        }
        await ApplyJobActionAsync(job.Id, (id, ct) => _downloads.RemoveFromHistoryAsync(id, deletePartial, ct));
    }

    private async Task ScheduleJobAsync(DownloadJob job)
    {
        if (_busy || _closed || _schedule is not null) return;
        var initial = job.ScheduledForUtc is { } scheduled && scheduled > DateTimeOffset.UtcNow
            ? scheduled : DateTimeOffset.UtcNow.AddHours(1);
        var window = new DownloadScheduleWindow(initial);
        _schedule = window;
        try
        {
            if (await window.ShowDialog<DateTimeOffset?>(HostWindow) is not { } time || _closed) return;
            await _downloads.ScheduleAsync(job.Id, time, _closing.Token);
        }
        catch (OperationCanceledException) when (_closed) { }
        catch (Exception) { if (!_closed) _status.Text = "The download could not be scheduled."; }
        finally { _schedule = null; }
    }

    private void RateOptionsClicked(object? sender, RoutedEventArgs e) =>
        _rateLimitPanel.IsVisible = !_rateLimitPanel.IsVisible;

    private async void PresetSpeedClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string raw }) return;
        _speedLimitBox.Text = raw;
        await ApplySpeedLimitValueAsync(raw);
    }

    private async void ApplySpeedClicked(object? sender, RoutedEventArgs e) =>
        await ApplySpeedLimitValueAsync(_speedLimitBox.Text?.Trim() ?? "0");

    private async Task ApplySpeedLimitValueAsync(string raw)
    {
        if (_busy || _closed) return;
        if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var mbPerSec) || mbPerSec < 0)
        {
            _status.Text = "Enter a valid non-negative speed in MiB/s (0 = unlimited).";
            return;
        }
        _busy = true;
        UpdateToolbarState();
        try
        {
            var bps = (long)Math.Round(mbPerSec * 1024d * 1024d);
            await _downloads.SetMaxDownloadBytesPerSecondAsync(bps, _closing.Token);
            UpdateRateButtonLabel(mbPerSec);
            _status.Text = bps == 0 ? "Download speed limit disabled (unlimited)." : $"Download speed limit set to {mbPerSec:0.##} MiB/s.";
        }
        catch (OperationCanceledException) when (_closed) { }
        catch (Exception ex) { if (!_closed) _status.Text = ex.Message; }
        finally { _busy = false; if (!_closed) UpdateToolbarState(); }
    }

    private async void QueueToggleClicked(object? sender, RoutedEventArgs e)
    {
        if (_busy || _closed) return;
        _busy = true;
        UpdateToolbarState();
        try
        {
            var nextPaused = !_downloads.IsQueuePaused;
            await _downloads.SetQueuePausedAsync(nextPaused, _closing.Token);
            _status.Text = nextPaused ? "Download queue paused." : "Download queue resumed.";
        }
        catch (OperationCanceledException) when (_closed) { }
        catch (Exception ex) { if (!_closed) _status.Text = ex.Message; }
        finally { _busy = false; if (!_closed) UpdateToolbarState(); }
    }

    private async void ActivePauseClicked(object? sender, RoutedEventArgs e)
    {
        if (_active is { } job) await ApplyJobActionAsync(job.Id, _downloads.PauseAsync);
    }

    private async void ActiveResumeClicked(object? sender, RoutedEventArgs e)
    {
        if (_active is { } job) await ApplyJobActionAsync(job.Id, _downloads.ResumeAsync);
    }

    private async void ActiveCancelClicked(object? sender, RoutedEventArgs e)
    {
        if (_active is { } job) await ApplyJobActionAsync(job.Id, _downloads.CancelAsync);
    }

    private async void BatchInstallClicked(object? sender, RoutedEventArgs e)
    {
        if (_busy || _closed || _store is null) return;
        var dialog = new DownloadSelectionWindow(_downloads, _store);
        try
        {
            var queued = await dialog.ShowDialog<int>(HostWindow);
            if (!_closed && queued > 0)
            {
                _status.Text = $"Queued {queued} game(s) for download.";
                await RefreshAsync();
            }
        }
        catch (Exception ex)
        {
            if (!_closed) _status.Text = ex.Message;
        }
    }

    private void CloseClicked(object? sender, RoutedEventArgs e) => Close();
    private T Find<T>(string name) where T : Control => this.FindControl<T>(name)!;
}

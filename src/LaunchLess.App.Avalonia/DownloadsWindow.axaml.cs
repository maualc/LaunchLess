using System.Globalization;
using System.Runtime.Versioning;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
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
        new(DownloadPriority.High, "Priority: High"),
        new(DownloadPriority.Normal, "Priority: Normal"),
        new(DownloadPriority.Low, "Priority: Low")
    ];

    private readonly LinuxDownloadQueue _downloads;
    private readonly LibraryStore? _store;
    private readonly CancellationTokenSource _closing = new();
    private readonly ListBox _jobs;
    private readonly Button[] _actions;
    private readonly ComboBox _priorityBox;
    private readonly TextBox _speedLimitBox;
    private readonly Button _queueToggle;
    private readonly TextBlock _status;
    private readonly DownloadActivityChart _chart;
    private readonly LinuxDownloadTelemetry _telemetry = new();
    private readonly DispatcherTimer _sampleTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private DownloadJob? _active;
    private DownloadScheduleWindow? _schedule;
    private bool _refreshing;
    private bool _refreshPending;
    private bool _syncingPriority;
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
        _priorityBox = Find<ComboBox>("PriorityBox");
        _speedLimitBox = Find<TextBox>("SpeedLimitBox");
        _queueToggle = Find<Button>("QueueToggleButton");
        _priorityBox.ItemsSource = PriorityChoices;
        _priorityBox.SelectedIndex = 1;
        _sampleTimer.Tick += (_, _) => DrawActivity();
        _actions = new[]
        {
            "BatchInstallButton", "MoveUpButton", "MoveDownButton", "DownloadNextButton",
            "PauseButton", "ResumeButton", "ScheduleButton", "UnscheduleButton",
            "CancelButton", "RemoveButton", "CloseButton"
        }.Select(Find<Button>).ToArray();
        _downloads.Changed += QueueChanged;
        UpdateButtons();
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
        _jobs.Focus();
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
            _speedLimitBox.Text = bps > 0 ? (bps / (1024d * 1024d)).ToString("0.##", CultureInfo.InvariantCulture) : "0";
    }

    protected override void OnClosed(EventArgs e)
    {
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
        var choices = _actions.Where(button => button.IsEnabled).ToArray();
        var index = Array.FindIndex(choices, button => button.IsFocused);
        switch (action)
        {
            case GamepadNavigationAction.Up or GamepadNavigationAction.Down:
                _jobs.Focus();
                if (_jobs.ItemCount > 0) _jobs.SelectedIndex = Math.Clamp(_jobs.SelectedIndex + (action == GamepadNavigationAction.Up ? -1 : 1), 0, _jobs.ItemCount - 1);
                break;
            case GamepadNavigationAction.Left or GamepadNavigationAction.Right:
                choices[Math.Clamp(index + (action == GamepadNavigationAction.Left ? -1 : 1), 0, choices.Length - 1)].Focus();
                break;
            case GamepadNavigationAction.Play when index >= 0:
                choices[index].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                break;
        }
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
                var previous = (_jobs.SelectedItem as DownloadJob)?.Id;
                var jobs = await _downloads.GetJobsAsync(_closing.Token);
                if (_closed) return;
                _jobs.ItemsSource = jobs;
                _active = jobs.FirstOrDefault(job => job.State == "Downloading");
                _jobs.SelectedItem = jobs.FirstOrDefault(job => job.Id == previous) ?? jobs.FirstOrDefault();
                if (!_busy) _status.Text = jobs.Count == 0 ? "No downloads in this profile." : "";
                UpdateButtons();
            } while (_refreshPending && !_closed);
        }
        catch (OperationCanceledException) when (_closed) { }
        catch (Exception) { if (!_closed) _status.Text = "The download queue could not be read."; }
        finally { _refreshing = false; }
    }

    private void DrawActivity()
    {
        var sample = _telemetry.Sample(_active);
        _chart.Add(sample);
        Find<TextBlock>("DownloadRate").Text = "Download " + DisplayRate(sample.DownloadMiBPerSecond);
        Find<TextBlock>("ReadRate").Text = "Disk read " + DisplayRate(sample.ReadMiBPerSecond);
        Find<TextBlock>("WriteRate").Text = "Disk write " + DisplayRate(sample.WriteMiBPerSecond);
        ToolTip.SetTip(_chart, _telemetry.Volume);
    }

    private static string DisplayRate(double? rate) => rate is { } value ? $"{value:0.0} MiB/s" : "—";

    private void UpdateButtons()
    {
        var job = _jobs.SelectedItem as DownloadJob;
        var canReorder = !_busy && job?.CanReorder == true;
        var canPriority = !_busy && job?.CanChangePriority == true;

        Find<Button>("MoveUpButton").IsEnabled = canReorder;
        Find<Button>("MoveDownButton").IsEnabled = canReorder;
        Find<Button>("DownloadNextButton").IsEnabled = canPriority;
        _priorityBox.IsEnabled = canPriority;
        if (job is not null)
        {
            _syncingPriority = true;
            try
            {
                _priorityBox.SelectedItem = PriorityChoices.FirstOrDefault(c => c.Priority == job.Priority) ?? PriorityChoices[1];
            }
            finally { _syncingPriority = false; }
        }

        Find<Button>("PauseButton").IsEnabled = !_busy && job?.CanPause == true;
        var resumeBtn = Find<Button>("ResumeButton");
        resumeBtn.IsEnabled = !_busy && (job?.CanResume == true || job?.CanRetry == true);
        resumeBtn.Content = job?.CanRetry == true ? "Retry" : "Resume";
        Find<Button>("ScheduleButton").IsEnabled = canPriority;
        Find<Button>("UnscheduleButton").IsEnabled = canPriority && job?.ScheduledForUtc is not null;
        Find<Button>("CancelButton").IsEnabled = !_busy && job?.CanCancel == true;
        Find<Button>("RemoveButton").IsEnabled = !_busy && job?.CanRemoveHistory == true;

        _queueToggle.IsEnabled = !_busy;
        _queueToggle.Content = _downloads.IsQueuePaused ? "Resume queue" : "Pause queue";
        Find<Button>("ApplySpeedButton").IsEnabled = !_busy;
        Find<Button>("BatchInstallButton").IsEnabled = !_busy && _store is not null;
    }

    private async Task ApplyAsync(Func<string, CancellationToken, Task> action)
    {
        if (_busy || _closed || _jobs.SelectedItem is not DownloadJob job) return;
        _busy = true;
        UpdateButtons();
        try { await action(job.Id, _closing.Token); }
        catch (OperationCanceledException) when (_closed) { }
        catch (Exception ex) { if (!_closed) _status.Text = ex is InvalidOperationException ? ex.Message : "The download could not be changed."; }
        finally { _busy = false; if (!_closed) UpdateButtons(); }
    }

    private void SelectionChanged(object? sender, SelectionChangedEventArgs e) { if (_jobs is not null) UpdateButtons(); }
    private async void MoveUpClicked(object? sender, RoutedEventArgs e) => await ApplyAsync((id, ct) => _downloads.MoveQueuedAsync(id, -1, ct));
    private async void MoveDownClicked(object? sender, RoutedEventArgs e) => await ApplyAsync((id, ct) => _downloads.MoveQueuedAsync(id, +1, ct));
    private async void DownloadNextClicked(object? sender, RoutedEventArgs e) => await ApplyAsync(_downloads.DownloadNextAsync);

    private async void PriorityChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_syncingPriority || _busy || _closed || _priorityBox?.SelectedItem is not PriorityChoice choice) return;
        if (_jobs?.SelectedItem is not DownloadJob job || job.Priority == choice.Priority || !job.CanChangePriority) return;
        await ApplyAsync((id, ct) => _downloads.SetPriorityAsync(id, choice.Priority, ct));
    }

    private async void ApplySpeedClicked(object? sender, RoutedEventArgs e)
    {
        if (_busy || _closed) return;
        if (!double.TryParse(_speedLimitBox.Text?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var mbPerSec) || mbPerSec < 0)
        {
            _status.Text = "Enter a valid non-negative speed in MB/s (0 = unlimited).";
            return;
        }
        _busy = true;
        UpdateButtons();
        try
        {
            var bps = (long)Math.Round(mbPerSec * 1024d * 1024d);
            await _downloads.SetMaxDownloadBytesPerSecondAsync(bps, _closing.Token);
            _status.Text = bps == 0 ? "Download speed limit disabled (unlimited)." : $"Download speed limit set to {mbPerSec:0.##} MB/s.";
        }
        catch (OperationCanceledException) when (_closed) { }
        catch (Exception ex) { if (!_closed) _status.Text = ex.Message; }
        finally { _busy = false; if (!_closed) UpdateButtons(); }
    }

    private async void QueueToggleClicked(object? sender, RoutedEventArgs e)
    {
        if (_busy || _closed) return;
        _busy = true;
        UpdateButtons();
        try
        {
            var nextPaused = !_downloads.IsQueuePaused;
            await _downloads.SetQueuePausedAsync(nextPaused, _closing.Token);
            _status.Text = nextPaused ? "Download queue paused." : "Download queue resumed.";
        }
        catch (OperationCanceledException) when (_closed) { }
        catch (Exception ex) { if (!_closed) _status.Text = ex.Message; }
        finally { _busy = false; if (!_closed) UpdateButtons(); }
    }

    private async void PauseClicked(object? sender, RoutedEventArgs e) => await ApplyAsync(_downloads.PauseAsync);

    private async void ResumeClicked(object? sender, RoutedEventArgs e)
    {
        if (_jobs.SelectedItem is DownloadJob { CanRetry: true })
            await ApplyAsync(_downloads.RetryAsync);
        else
            await ApplyAsync(_downloads.ResumeAsync);
    }

    private async void CancelClicked(object? sender, RoutedEventArgs e) => await ApplyAsync(_downloads.CancelAsync);

    private async void RemoveClicked(object? sender, RoutedEventArgs e)
    {
        if (_jobs.SelectedItem is not DownloadJob job || !job.CanRemoveHistory) return;
        var deletePartial = false;
        if (job.CanDeletePartial)
        {
            deletePartial = await ConfirmDialog.ShowAsync(
                this,
                "Remove download",
                $"Remove '{job.Title}' from history and also delete any partial downloaded files?",
                "Remove & delete files",
                "Keep files",
                isDestructive: true);
        }
        await ApplyAsync((id, ct) => _downloads.RemoveFromHistoryAsync(id, deletePartial, ct));
    }

    private async void ScheduleClicked(object? sender, RoutedEventArgs e)
    {
        if (_busy || _closed || _schedule is not null || _jobs.SelectedItem is not DownloadJob job) return;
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
        finally
        {
            _schedule = null;
            if (!_closed) _jobs.Focus();
        }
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
        finally
        {
            if (!_closed) _jobs.Focus();
        }
    }

    private async void UnscheduleClicked(object? sender, RoutedEventArgs e) => await ApplyAsync((id, ct) => _downloads.ScheduleAsync(id, null, ct));
    private void CloseClicked(object? sender, RoutedEventArgs e) => Close();
    private T Find<T>(string name) where T : Control => this.FindControl<T>(name)!;
}

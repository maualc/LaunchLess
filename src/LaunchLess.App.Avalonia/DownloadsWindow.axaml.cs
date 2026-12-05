using System.Runtime.Versioning;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using LaunchLess.Desktop.Models;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

[SupportedOSPlatform("linux")]
internal sealed partial class DownloadsWindow : Window
{
    private readonly LinuxDownloadQueue _downloads;
    private readonly CancellationTokenSource _closing = new();
    private readonly ListBox _jobs;
    private readonly Button[] _actions;
    private readonly TextBlock _status;
    private bool _refreshing;
    private bool _refreshPending;
    private bool _busy;
    private bool _closed;

    public DownloadsWindow(LinuxDownloadQueue downloads)
    {
        _downloads = downloads;
        AvaloniaXamlLoader.Load(this);
        _jobs = Find<ListBox>("JobsList");
        _status = Find<TextBlock>("StatusText");
        _actions = new[] { "PauseButton", "ResumeButton", "ScheduleButton", "UnscheduleButton", "CancelButton", "CloseButton" }
            .Select(Find<Button>).ToArray();
        _downloads.Changed += QueueChanged;
        UpdateButtons();
        Opened += async (_, _) => { await RefreshAsync(); if (!_closed) _jobs.Focus(); };
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        _downloads.Changed -= QueueChanged;
        _closing.Cancel();
        _closing.Dispose();
        base.OnClosed(e);
    }

    internal void HandleGamepad(GamepadNavigationAction action)
    {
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
                _jobs.SelectedItem = jobs.FirstOrDefault(job => job.Id == previous) ?? jobs.FirstOrDefault();
                if (!_busy) _status.Text = jobs.Count == 0 ? "No downloads in this profile." : "";
                UpdateButtons();
            } while (_refreshPending && !_closed);
        }
        catch (OperationCanceledException) when (_closed) { }
        catch (Exception) { if (!_closed) _status.Text = "The download queue could not be read."; }
        finally { _refreshing = false; }
    }

    private void UpdateButtons()
    {
        var job = _jobs.SelectedItem as DownloadJob;
        _actions[0].IsEnabled = !_busy && job?.CanPause == true;
        _actions[1].IsEnabled = !_busy && (job?.CanResume == true || job?.CanRetry == true);
        _actions[2].IsEnabled = !_busy && job?.CanChangePriority == true;
        _actions[3].IsEnabled = !_busy && job?.CanChangePriority == true && job.ScheduledForUtc is not null;
        _actions[4].IsEnabled = !_busy && job?.CanCancel == true;
    }

    private async Task ApplyAsync(Func<string, CancellationToken, Task> action)
    {
        if (_busy || _closed || _jobs.SelectedItem is not DownloadJob job) return;
        _busy = true;
        UpdateButtons();
        try { await action(job.Id, _closing.Token); }
        catch (OperationCanceledException) when (_closed) { }
        catch (Exception) { if (!_closed) _status.Text = "The download could not be changed."; }
        finally { _busy = false; if (!_closed) UpdateButtons(); }
    }

    private void SelectionChanged(object? sender, SelectionChangedEventArgs e) { if (_jobs is not null) UpdateButtons(); }
    private async void PauseClicked(object? sender, RoutedEventArgs e) => await ApplyAsync(_downloads.PauseAsync);
    private async void ResumeClicked(object? sender, RoutedEventArgs e) => await ApplyAsync(_downloads.ResumeAsync);
    private async void CancelClicked(object? sender, RoutedEventArgs e) => await ApplyAsync(_downloads.CancelAsync);
    private async void ScheduleClicked(object? sender, RoutedEventArgs e) => await ApplyAsync((id, ct) => _downloads.ScheduleAsync(id, DateTimeOffset.UtcNow.AddHours(1), ct));
    private async void UnscheduleClicked(object? sender, RoutedEventArgs e) => await ApplyAsync((id, ct) => _downloads.ScheduleAsync(id, null, ct));
    private void CloseClicked(object? sender, RoutedEventArgs e) => Close();
    private T Find<T>(string name) where T : Control => this.FindControl<T>(name)!;
}

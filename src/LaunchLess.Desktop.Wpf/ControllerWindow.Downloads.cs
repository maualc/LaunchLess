using System.ComponentModel;
using System.Net.Http;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Documents;
using System.Windows.Threading;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Presentation;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Downloads;
using LaunchLess.Desktop.Services.Media;
using LaunchLess.Desktop.ViewModels;
using Forms = System.Windows.Forms;

namespace LaunchLess.Desktop;

public sealed partial class ControllerWindow
{
    private void DownloadJobs_CollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    { if (!_closed && _screen == "Descargas" && !_downloadSelectorOpen && _modal is null) { RememberDownloadFocus(); Render(); } }

    private void DownloadQueue_JobChanged(Models.DownloadJob job)
    { if (!_closed && _screen == "Descargas") _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_closed || _screen != "Descargas" || _downloadSelectorOpen || _modal is not null) return;
            if (_downloadProgressViews.TryGetValue(job.Id, out var view) && view.Signature == DownloadViewSignature(job))
            {
                view.State.Text = job.StateLabel;
                view.Label.Text = DownloadProgressText(job);
                view.Progress.Value = job.DisplayProgressPercent;
                view.Progress.IsIndeterminate = job.IsProgressIndeterminate;
                return;
            }
            RememberDownloadFocus(); Render();
        })); }

    private readonly Dictionary<string, (string Signature, TextBlock State, TextBlock Label, ProgressBar Progress)> _downloadProgressViews = new();
    private static string DownloadViewSignature(Models.DownloadJob job) =>
        $"{job.State}|{job.Operation}|{job.ProgressPhase}|{job.ScheduledForUtc:O}|{job.LocalizedErrorMessage}|{job.Priority}|{job.QueueOrder}|{job.CanPause}|{job.CanChangePriority}|{job.CanResume}|{job.CanRetry}|{job.CanDeletePartial}|{job.CanRemoveHistory}";
    private static string DownloadProgressText(Models.DownloadJob job) => job.ProgressLabel
        + (string.IsNullOrWhiteSpace(job.SpeedLabel) ? "" : " · " + job.SpeedLabel)
        + (string.IsNullOrWhiteSpace(job.EtaLabel) ? "" : " · " + job.EtaLabel);

    private void RememberDownloadFocus()
    {
        if (System.Windows.Input.Keyboard.FocusedElement is FrameworkElement focused && focused.Tag is string tag && tag.StartsWith("download:", StringComparison.Ordinal))
            _downloadFocusTag = tag;
    }

    private void RenderDownloads()
    {
        _downloadProgressViews.Clear();
        if (_downloadSelectorOpen) { RenderConsoleDownloadSelection(); return; }
        _body.Children.Add(Text("Descargas", 34));

        var queueActions = new WrapPanel { Margin = new Thickness(0, 4, 0, 12) };
        void AddQueueAction(string id, string title, Action action)
        {
            var button = DownloadToolbarButton(title, action);
            button.Tag = id;
            queueActions.Children.Add(button);
        }
        AddQueueAction("downloads:pause-queue", _vm.IsDownloadQueuePaused ? "Reanudar cola" : "Pausar cola",
            () => _vm.ToggleDownloadQueuePauseCommand.Execute(null));
        var downloadButton = DownloadToolbarButton(LocalizationService.TranslateKey("DownloadsQueueAction"), OpenConsoleDownloadSelection);
        downloadButton.Width = 240;
        downloadButton.Tag = "downloads:queue";
        queueActions.Children.Add(downloadButton);
        var speedOptions = new List<(string Id, string Label)>
        {
            ("0", "Sin límite"), ("1", "1 MiB/s"), ("5", "5 MiB/s"), ("10", "10 MiB/s"), ("25", "25 MiB/s"), ("custom", "Límite personalizado")
        };
        var currentRate = _vm.Downloads.MaxDownloadBytesPerSecond;
        var currentMiBExact = currentRate / 1048576m;
        var presetId = currentRate == 0 ? "0" : currentRate % 1048576 == 0 ? ((long)currentMiBExact).ToString(System.Globalization.CultureInfo.InvariantCulture) : "";
        var selectedRate = speedOptions.Any(option => option.Id == presetId) ? presetId : "current-custom";
        if (selectedRate == "current-custom") speedOptions.Insert(5, (selectedRate, $"{currentMiBExact:0.##} MiB/s (actual)"));
        var speedSelector = CreateConsoleValueSelector("downloads:speed", "Límite de velocidad", "Velocidad global de las descargas de juegos y sus dependencias.",
            "Descargas", selectedRate, speedOptions, value =>
            {
                if (value == "custom") Keyboard("Límite máximo (MiB/s)", _vm.DownloadRateLimitInput, input =>
                {
                    _vm.DownloadRateLimitInput = input;
                    _vm.ApplyDownloadRateLimitCommand.Execute(null);
                });
                else if (value != "current-custom") _vm.SetDownloadRateLimitPresetCommand.Execute(value);
            });
        StyleDownloadValueSelector(speedSelector.Row, "Límite de velocidad");
        queueActions.Children.Add(speedSelector.Row);
        _body.Children.Add(queueActions);
        BoundText(_body, nameof(MainViewModel.DownloadQueueSummary), 17);
        BoundText(_body, nameof(MainViewModel.DownloadStatus), 19);
        if (_vm.HasDownloadStorageIssue)
        {
            BoundText(_body, nameof(MainViewModel.DownloadStorageIssueMessage), 19);
            var retryQueue = Button(_vm.RetryDownloadQueueLabel, () => _vm.RetryDownloadStorageCommand.Execute(null));
            retryQueue.Tag = "downloads:retry-storage";
            _body.Children.Add(retryQueue);
        }
        if (_vm.DownloadJobs.Count == 0)
        {
            _body.Children.Add(Text("The queue is empty. Select an Epic, GOG, or Amazon Games copy in your library to get started.", 20));
            FocusFirst(_body); return;
        }

        var active = _vm.ActiveDownloadJob;
        if (active is not null)
        {
            AddDownloadsSection("Current activity", 1);
            var activeContent = new StackPanel();
            activeContent.Children.Add(RawText(active.Title, 26));
            var activeMeta = RawText(active.Store + " · " + active.OperationLabel + " · " + active.ProgressPhaseLabel, 18);
            activeMeta.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            activeContent.Children.Add(activeMeta);
            var activeState = RawText(active.StateLabel, 18);
            activeContent.Children.Add(activeState);
            var activeLabel = RawText(DownloadProgressText(active), 18);
            activeLabel.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            activeContent.Children.Add(activeLabel);
            var activeProgress = new ProgressBar { Minimum = 0, Maximum = 100, Value = active.DisplayProgressPercent,
                IsIndeterminate = active.IsProgressIndeterminate, Height = 14, Margin = new Thickness(0, 0, 0, 14) };
            activeProgress.SetResourceReference(ProgressBar.ForegroundProperty, "AccentBrush");
            activeProgress.SetResourceReference(ProgressBar.BackgroundProperty, "RaisedBrush");
            activeContent.Children.Add(activeProgress);
            _downloadProgressViews[active.Id] = (DownloadViewSignature(active), activeState, activeLabel, activeProgress);
            var activeActions = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
            void AddActiveAction(string key, string label, Action action)
            {
                var button = Button(label, action);
                button.Tag = $"download:{active.Id}:{key}";
                button.GotKeyboardFocus += (_, _) => _downloadFocusTag = button.Tag as string;
                activeActions.Children.Add(button);
            }
            AddActiveAction("activity-details", "Activity details", () => ShowDownloadActivityDetails(active));
            AddActiveAction("pause", "Pause", () => _vm.PauseDownloadCommand.Execute(active.Id));
            AddActiveAction("cancel", "Cancel", () => _vm.CancelDownloadCommand.Execute(active.Id));
            activeContent.Children.Add(activeActions);
            var activeRow = new Border { Child = activeContent, Margin = new Thickness(0, 0, 0, 14), Padding = new Thickness(20, 14, 20, 12) };
            activeRow.Tag = $"download-job:{active.Id}";
            LaunchLess.Desktop.Presentation.ConsoleComponents.StyleSurface(activeRow, UsesModernConsolePresentation);
            _body.Children.Add(activeRow);
        }

        AddDownloadsSection("Up next", _vm.QueuedDownloadJobs.Count);
        foreach (var job in _vm.QueuedDownloadJobs.ToArray()) AddDownloadJobRow(job, "queue");
        AddDownloadsSection("Scheduled", _vm.ScheduledDownloadJobs.Count);
        foreach (var job in _vm.ScheduledDownloadJobs.ToArray()) AddDownloadJobRow(job, "scheduled");
        AddDownloadsSection("Needs attention", _vm.AttentionDownloadJobs.Count);
        foreach (var job in _vm.AttentionDownloadJobs.ToArray()) AddDownloadJobRow(job, "attention");

        var historyToggle = Button(LocalizationService.Format(_downloadsHistoryExpanded ? "Hide history ({0})" : "History ({0})", _vm.HistoryDownloadJobs.Count),
            () => { _downloadsHistoryExpanded = !_downloadsHistoryExpanded; _downloadFocusTag = "downloads:history"; Render(); }, translate: false);
        historyToggle.Tag = "downloads:history";
        historyToggle.GotKeyboardFocus += (_, _) => _downloadFocusTag = "downloads:history";
        _body.Children.Add(historyToggle);
        if (_downloadsHistoryExpanded)
        {
            var historyGrid = new UniformGrid { Columns = 4, Margin = new Thickness(0, 6, 0, 12) };
            foreach (var job in _vm.HistoryDownloadJobs.ToArray())
                historyGrid.Children.Add(CreateDownloadHistoryCard(job));
            _body.Children.Add(historyGrid);
        }

        var restoreTag = _downloadFocusTag;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (_closed || _screen != "Descargas" || _downloadSelectorOpen || _modal is not null) return;
            var target = restoreTag is null ? null : Descendants(_body).OfType<Control>().FirstOrDefault(control => Equals(control.Tag, restoreTag) && control.IsEnabled && control.IsVisible);
            if (target is not null && target.Focus()) return;
            if (restoreTag is not null && TryGetDownloadFocusJobId(restoreTag) is { } jobId)
            {
                var jobs = Descendants(_body).OfType<Border>().Where(border => border.Tag is string tag && tag.StartsWith("download-job:", StringComparison.Ordinal)).ToArray();
                var currentIndex = Array.FindIndex(jobs, border => Equals(border.Tag, "download-job:" + jobId));
                var sameJobAction = currentIndex >= 0 ? Descendants(jobs[currentIndex]).OfType<Button>().FirstOrDefault(button => button.IsEnabled && button.IsVisible) : null;
                if (sameJobAction is not null && sameJobAction.Focus()) { _downloadFocusTag = sameJobAction.Tag as string; return; }
                for (var index = Math.Max(0, currentIndex + 1); index < jobs.Length; index++)
                {
                    var nextAction = Descendants(jobs[index]).OfType<Button>().FirstOrDefault(button => button.IsEnabled && button.IsVisible);
                    if (nextAction is null || !nextAction.Focus()) continue;
                    _downloadFocusTag = nextAction.Tag as string;
                    return;
                }
            }
            var first = Descendants(_body).OfType<Control>().FirstOrDefault(control => control.Focusable && control.IsEnabled && control.IsVisible);
            first?.Focus();
            if (first is not null) _downloadFocusTag = first.Tag as string;
        }));

        void AddDownloadsSection(string title, int count)
        {
            var heading = RawText(LocalizationService.Format("{0} · {1}", LocalizationService.Translate(title), count), 24);
            heading.FontWeight = FontWeights.SemiBold;
            _body.Children.Add(heading);
        }

        void AddDownloadJobRow(Models.DownloadJob job, string section)
        {
            var content = new StackPanel();
            content.Children.Add(RawText(job.Title, 24));
            var operation = RawText(job.Store + " · " + job.OperationLabel, 17);
            operation.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            content.Children.Add(operation);
            var state = RawText(job.StateLabel, 18);
            state.SetResourceReference(TextBlock.ForegroundProperty, job.State is "Failed" or "NeedsReview" or "NeedsAccount" ? "ErrorBrush" : "TextBrush");
            content.Children.Add(state);
            var labelText = section == "scheduled"
                ? job.ScheduledForLocalLabel + " · " + job.QueueSizeLabel
                : section == "history" ? job.StateLabel + " · " + job.ProgressLabel : DownloadProgressText(job);
            var progressLabel = RawText(labelText, 17);
            progressLabel.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            content.Children.Add(progressLabel);
            var progress = new ProgressBar { Minimum = 0, Maximum = 100, Value = job.DisplayProgressPercent,
                IsIndeterminate = job.IsProgressIndeterminate, Height = 12, Margin = new Thickness(0, 0, 0, 12) };
            progress.SetResourceReference(ProgressBar.ForegroundProperty, "AccentBrush");
            progress.SetResourceReference(ProgressBar.BackgroundProperty, "RaisedBrush");
            if (job.State is "Downloading" or "Queued" or "Paused") content.Children.Add(progress);
            _downloadProgressViews[job.Id] = (DownloadViewSignature(job), state, progressLabel, progress);
            if (!string.IsNullOrWhiteSpace(job.LocalizedErrorMessage)) content.Children.Add(Text(job.LocalizedErrorMessage, 17));

            if (job.CanChangePriority)
            {
                var priorityChoices = new[] { ("2", "Prioridad alta"), ("1", "Prioridad normal"), ("0", "Prioridad baja") };
                var prioritySelector = CreateConsoleValueSelector($"download:{job.Id}:priority", "Priority",
                    "Only changes the order of pending downloads.", "Descargas", ((int)job.Priority).ToString(), priorityChoices,
                    selected => { if (int.TryParse(selected, out var value)) _vm.SetDownloadPriorityCommand.Execute(new DownloadPriorityRequest(job.Id, (DownloadPriority)value)); });
                content.Children.Add(prioritySelector.Row);
            }

            var actions = new WrapPanel { Margin = new Thickness(0, 12, 0, 0) };
            void AddAction(string key, string label, Action action)
            {
                var button = Button(label, action);
                button.Tag = $"download:{job.Id}:{key}";
                button.GotKeyboardFocus += (_, _) => _downloadFocusTag = button.Tag as string;
                actions.Children.Add(button);
            }
            if (section == "scheduled")
            {
                AddAction("edit-schedule", "Edit schedule", () => OpenDownloadScheduleEditor(job));
                AddAction("now", "Download now", () => _vm.DownloadNextCommand.Execute(job.Id));
                AddAction("unschedule", "Remove schedule", () => _vm.RemoveDownloadScheduleCommand.Execute(job.Id));
                if (job.CanResume) AddAction("resume", "Resume", () => _vm.ResumeDownloadCommand.Execute(job.Id));
                if (job.CanPause) AddAction("pause", "Pause", () => _vm.PauseDownloadCommand.Execute(job.Id));
                AddAction("up", "Move up", () => _vm.MoveDownloadUpCommand.Execute(job.Id));
                AddAction("down", "Move down", () => _vm.MoveDownloadDownCommand.Execute(job.Id));
                AddAction("cancel", "Cancel", () => _vm.CancelDownloadCommand.Execute(job.Id));
            }
            else if (section == "history")
            {
                if (job.CanRemoveHistory) AddAction("remove", "Remove", () => _vm.RemoveDownloadCommand.Execute(job.Id));
            }
            else
            {
                if (job.CanRetry) AddAction("retry", "Retry", () => _vm.RetryDownloadCommand.Execute(job.Id));
                if (job.CanPause) AddAction("pause", "Pause", () => _vm.PauseDownloadCommand.Execute(job.Id));
                if (job.CanResume) AddAction("resume", "Resume", () => _vm.ResumeDownloadCommand.Execute(job.Id));
                if (job.CanChangePriority)
                {
                    AddAction("next", "Download next", () => _vm.DownloadNextCommand.Execute(job.Id));
                    AddAction("schedule", "Schedule…", () => OpenDownloadScheduleEditor(job));
                    AddAction("up", "Move up", () => _vm.MoveDownloadUpCommand.Execute(job.Id));
                    AddAction("down", "Move down", () => _vm.MoveDownloadDownCommand.Execute(job.Id));
                }
                if (job.CanCancel) AddAction("cancel", "Cancel", () => _vm.CancelDownloadCommand.Execute(job.Id));
                if (job.HasFailureDetails) AddAction("details", "Technical details", () =>
                {
                    var details = new StackPanel();
                    details.Children.Add(Text(job.LocalizedErrorMessage, 24));
                    details.Children.Add(Text(job.SafeFailureDiagnostic, 16));
                    details.Children.Add(Button("Close", Dismiss));
                    ShowModal(details);
                });
                if (job.CanDeletePartial) AddAction("remove-files", "Delete partial files", () =>
                {
                    var confirmation = new StackPanel();
                    confirmation.Children.Add(Text("Eliminar archivos parciales", 28));
                    confirmation.Children.Add(Text("Se eliminarán los archivos parciales de esta carpeta", 18));
                    confirmation.Children.Add(RawText(job.InstallPath, 18));
                    confirmation.Children.Add(Button("Cancelar", Dismiss));
                    confirmation.Children.Add(AsyncButton("Eliminar archivos parciales", async () =>
                    {
                        await _vm.Downloads.RemoveFromHistoryAsync(job.Id, true);
                        Dismiss();
                    }));
                    ShowModal(confirmation);
                });
            }
            content.Children.Add(actions);
            var row = new Border { Child = content, Margin = new Thickness(0, 0, 0, 12), Padding = new Thickness(20, 14, 20, 12) };
            row.Tag = $"download-job:{job.Id}";
            LaunchLess.Desktop.Presentation.ConsoleComponents.StyleSurface(row, UsesModernConsolePresentation);
            _body.Children.Add(row);
        }

        Border CreateDownloadHistoryCard(Models.DownloadJob job)
        {
            var game = _games.FirstOrDefault(item => item.Id == job.GameId)
                ?? _vm.Games.FirstOrDefault(item => item.Id == job.GameId);
            var coverSource = game is null ? null : ResolveArtwork(game.ArtworkSource, 240);

            var coverBorder = new Border
            {
                Width = 92,
                Height = 138,
                CornerRadius = new CornerRadius(4),
                ClipToBounds = true,
                VerticalAlignment = VerticalAlignment.Stretch
            };
            coverBorder.SetResourceReference(Border.BackgroundProperty, "RaisedBrush");
            if (coverSource is not null)
            {
                coverBorder.Child = new Image
                {
                    Source = coverSource,
                    Stretch = Stretch.UniformToFill,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
            }
            else
            {
                var fallback = RawText(GetProfileInitials(job.Title), 22);
                fallback.HorizontalAlignment = HorizontalAlignment.Center;
                fallback.VerticalAlignment = VerticalAlignment.Center;
                fallback.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
                coverBorder.Child = fallback;
            }

            var info = new StackPanel { VerticalAlignment = VerticalAlignment.Top };
            info.Children.Add(CreateMarqueeTitle(job.Title, 18));

            var metaRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 4, 0, 4) };
            var storeIcon = CreateDownloadStoreIcon(job.Store, 15);
            if (storeIcon is not null)
            {
                storeIcon.Margin = new Thickness(0, 0, 6, 0);
                storeIcon.ToolTip = job.Store;
                metaRow.Children.Add(storeIcon);
            }
            var opText = RawText(job.OperationLabel, 14);
            opText.Margin = new Thickness(0);
            opText.VerticalAlignment = VerticalAlignment.Center;
            opText.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            metaRow.Children.Add(opText);
            info.Children.Add(metaRow);

            var state = RawText(job.StateLabel, 14);
            state.Margin = new Thickness(0, 0, 0, 2);
            state.TextTrimming = TextTrimming.CharacterEllipsis;
            state.TextWrapping = TextWrapping.NoWrap;
            state.SetResourceReference(TextBlock.ForegroundProperty, job.State is "Failed" or "NeedsReview" or "NeedsAccount" ? "ErrorBrush" : "TextBrush");
            info.Children.Add(state);

            var progressLabel = RawText(job.ProgressLabel, 13);
            progressLabel.Margin = new Thickness(0);
            progressLabel.TextTrimming = TextTrimming.CharacterEllipsis;
            progressLabel.TextWrapping = TextWrapping.NoWrap;
            progressLabel.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            info.Children.Add(progressLabel);

            var actions = new UniformGrid { Rows = 1, Margin = new Thickness(0, 8, 0, 0), VerticalAlignment = VerticalAlignment.Bottom };
            void AddHistoryAction(string key, string label, Action action)
            {
                var button = Button(label, action);
                button.Tag = $"download:{job.Id}:{key}";
                button.MinWidth = 0;
                button.MinHeight = 36;
                button.FontSize = 14;
                button.Padding = new Thickness(10, 4, 10, 4);
                button.Margin = new Thickness(0, 0, 6, 0);
                button.HorizontalAlignment = HorizontalAlignment.Stretch;
                button.GotKeyboardFocus += (_, _) => _downloadFocusTag = button.Tag as string;
                actions.Children.Add(button);
            }
            if (job.CanResume) AddHistoryAction("resume", "Resume", () => _vm.ResumeDownloadCommand.Execute(job.Id));
            if (job.CanRetry) AddHistoryAction("retry", "Retry", () => _vm.RetryDownloadCommand.Execute(job.Id));
            if (job.CanRemoveHistory) AddHistoryAction("remove", "Remove", () => _vm.RemoveDownloadCommand.Execute(job.Id));

            var right = new Grid { Margin = new Thickness(12, 0, 0, 0) };
            right.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            right.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(info, 0);
            Grid.SetRow(actions, 1);
            right.Children.Add(info);
            right.Children.Add(actions);

            var layout = new Grid();
            layout.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(coverBorder, 0);
            Grid.SetColumn(right, 1);
            layout.Children.Add(coverBorder);
            layout.Children.Add(right);

            var card = new Border
            {
                Child = layout,
                Margin = new Thickness(0, 0, 12, 12),
                Padding = new Thickness(12),
                Tag = $"download-job:{job.Id}"
            };
            LaunchLess.Desktop.Presentation.ConsoleComponents.StyleSurface(card, UsesModernConsolePresentation);
            return card;
        }

        FrameworkElement? CreateDownloadStoreIcon(string store, double size)
        {
            var normalized = store?.Trim() ?? string.Empty;
            if (normalized.Contains("amazon", StringComparison.OrdinalIgnoreCase))
            {
                return new Image
                {
                    Source = new BitmapImage(new Uri("pack://application:,,,/LaunchLess;component/Assets/Connections/amazon-games.png", UriKind.Absolute)),
                    Width = size + 3,
                    Height = size,
                    Stretch = Stretch.Uniform,
                    VerticalAlignment = VerticalAlignment.Center
                };
            }
            var brush = TryFindResource("MutedBrush") as Brush ?? Brushes.White;
            if (LaunchLess.Desktop.Presentation.StoreLogos.Create(normalized, size, brush) is { } logo)
                return logo;
            return null;
        }

        FrameworkElement CreateMarqueeTitle(string title, double fontSize)
        {
            var shift = new TranslateTransform();
            var label = new TextBlock
            {
                Text = title,
                FontSize = fontSize,
                FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.NoWrap,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Left,
                RenderTransform = shift
            };
            label.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");

            var viewport = new Grid { ClipToBounds = true, Height = Math.Ceiling(fontSize * 1.4) };
            var canvas = new Canvas { ClipToBounds = false };
            canvas.Children.Add(label);
            viewport.Children.Add(canvas);

            void UpdateMarquee()
            {
                shift.BeginAnimation(TranslateTransform.XProperty, null);
                shift.X = 0;
                if (!MotionEnabled || viewport.ActualWidth <= 0) return;
                label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                var overflow = label.DesiredSize.Width - viewport.ActualWidth;
                if (overflow <= 2) return;
                var travelSeconds = Math.Clamp(overflow / 36d, 1.8, 8.0);
                const double holdSeconds = 1.4;
                var animation = new DoubleAnimationUsingKeyFrames { RepeatBehavior = RepeatBehavior.Forever };
                animation.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(holdSeconds))));
                animation.KeyFrames.Add(new LinearDoubleKeyFrame(-overflow, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(holdSeconds + travelSeconds))));
                animation.KeyFrames.Add(new LinearDoubleKeyFrame(-overflow, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(holdSeconds * 2 + travelSeconds))));
                animation.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(holdSeconds * 2 + travelSeconds * 2))));
                shift.BeginAnimation(TranslateTransform.XProperty, animation);
            }

            viewport.Loaded += (_, _) => UpdateMarquee();
            viewport.SizeChanged += (_, _) => UpdateMarquee();
            viewport.Unloaded += (_, _) => shift.BeginAnimation(TranslateTransform.XProperty, null);
            return viewport;
        }
    }

    private bool _downloadsHistoryExpanded;

    private void ShowDownloadActivityDetails(Models.DownloadJob job)
    {
        var details = new StackPanel();
        details.Children.Add(Text("Activity details", 30));
        details.Children.Add(Text(job.Title + " · " + job.Store + " · " + job.OperationLabel, 20));
        details.Children.Add(RawText(LocalizationService.Format("Download: {0}", _vm.DownloadActivitySpeed), 20));
        details.Children.Add(RawText(LocalizationService.Format("Maximum in the last five minutes: {0}", _vm.DownloadActivityPeak), 20));
        details.Children.Add(RawText(LocalizationService.Format("Read: {0}", _vm.DownloadActivityRead), 20));
        details.Children.Add(RawText(LocalizationService.Format("Write: {0}", _vm.DownloadActivityWrite), 20));
        details.Children.Add(Text(_vm.DownloadActivityDriveLabel, 18));
        details.Children.Add(Button("Close", Dismiss));
        ShowModal(details);
    }

    private void OpenDownloadScheduleEditor(Models.DownloadJob job)
    {
        var today = DateTime.Today;
        var firstTime = job.ScheduledForUtc?.ToLocalTime().LocalDateTime ?? DateTime.Now.AddHours(1);
        var roundedMinutes = ((firstTime.Minute + 14) / 15) * 15;
        firstTime = new DateTime(firstTime.Year, firstTime.Month, firstTime.Day, firstTime.Hour, 0, 0).AddMinutes(roundedMinutes);
        var selectedDate = firstTime.Date;
        var selectedTime = firstTime.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        var panel = new StackPanel();
        panel.Children.Add(Text("Schedule download", 30));
        panel.Children.Add(Text(job.Title, 20));
        var preview = Text("", 18);
        preview.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        var dates = Enumerable.Range(0, 91).Select(offset =>
        {
            var date = today.AddDays(offset);
            return (date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                date.ToString("ddd, d MMM", System.Globalization.CultureInfo.CurrentCulture));
        }).ToArray();
        var times = Enumerable.Range(0, 96).Select(index =>
        {
            var time = TimeSpan.FromMinutes(index * 15);
            var label = time.ToString(@"hh\:mm", System.Globalization.CultureInfo.InvariantCulture);
            return (label, label);
        }).ToArray();
        var datePicker = CreateConsoleValueSelector($"download:{job.Id}:schedule-date", "Date",
            "Choose a local calendar date.", "Descargas", selectedDate.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
            dates, value =>
            {
                if (DateTime.TryParseExact(value, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.None, out var date)) selectedDate = date.Date;
                UpdatePreview();
            });
        var timePicker = CreateConsoleValueSelector($"download:{job.Id}:schedule-time", "Time",
            "Choose local time in 15-minute steps.", "Descargas", selectedTime, times,
            value => { selectedTime = value; UpdatePreview(); });
        panel.Children.Add(datePicker.Row);
        panel.Children.Add(timePicker.Row);
        panel.Children.Add(preview);
        panel.Children.Add(AsyncButton("Confirm schedule", async () =>
        {
            if (!TryGetLocalSchedule(selectedDate, selectedTime, out var utc, out var error))
            {
                preview.Text = LocalizationService.Translate(error);
                preview.SetResourceReference(TextBlock.ForegroundProperty, "ErrorBrush");
                return;
            }
            await _vm.Downloads.ScheduleAsync(job.Id, utc);
            Dismiss();
            _notice.Text = LocalizationService.Translate("Download scheduled.");
        }));
        panel.Children.Add(Button("Cancel", Dismiss));
        UpdatePreview();
        ShowModal(panel);

        void UpdatePreview()
        {
            if (TryGetLocalSchedule(selectedDate, selectedTime, out _, out var error))
            {
                _ = TryGetLocalSchedule(selectedDate, selectedTime, out var utc, out _);
                preview.Text = LocalizationService.Format("The download will be added to the queue for {0}.",
                    utc.ToLocalTime().ToString("f", System.Globalization.CultureInfo.CurrentCulture));
                preview.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            }
            else
            {
                preview.Text = LocalizationService.Translate(error);
                preview.SetResourceReference(TextBlock.ForegroundProperty, "ErrorBrush");
            }
        }
    }

    private static bool TryGetLocalSchedule(DateTime date, string time, out DateTimeOffset utc, out string error)
    {
        utc = default;
        error = "";
        if (!TimeSpan.TryParseExact(time, @"hh\:mm", System.Globalization.CultureInfo.InvariantCulture, out var timeOfDay))
        { error = "Enter a valid local time."; return false; }
        var local = DateTime.SpecifyKind(date.Date.Add(timeOfDay), DateTimeKind.Unspecified);
        return DownloadScheduleTime.TryConvertLocal(local, TimeZoneInfo.Local, DateTimeOffset.Now, out utc, out error);
    }

    private static string? TryGetDownloadFocusJobId(string tag)
    {
        var parts = tag.Split(':');
        return parts.Length >= 3 && parts[0] == "download" && !string.IsNullOrWhiteSpace(parts[1]) ? parts[1] : null;
    }
}

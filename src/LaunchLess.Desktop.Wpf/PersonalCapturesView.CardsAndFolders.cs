using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Presentation;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Media;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace LaunchLess.Desktop;

public sealed partial class PersonalCapturesView
{

    private async Task RefreshFoldersAsync()
    {
        var folders = await _catalog.GetFoldersAsync();
        _watchedFolders = folders.Where(item => item.IsEnabled).ToArray();
        _foldersCount.Text = _watchedFolders.Count.ToString(CultureInfo.CurrentCulture);

        if (_watchedFolders.Count == 0 && !_foldersExpanded)
        {
            _foldersExpanded = true;
            _foldersExpandedHost.Visibility = Visibility.Visible;
            _foldersSummaryChips.Visibility = Visibility.Collapsed;
            UpdateFoldersToggleLabel();
        }

        _foldersSummaryChips.Children.Clear();
        foreach (var folder in _watchedFolders)
        {
            var chip = CreateFolderSummaryChip(folder);
            _foldersSummaryChips.Children.Add(chip);
        }

        if (_foldersExpanded) RebuildExpandedFoldersGrid();
    }

    private Border CreateFolderSummaryChip(MediaWatchedFolder folder)
    {
        var friendly = FriendlyFolderName(folder.Path);
        var statusText = TranslateFolderStatus(folder.LastScanStatus);
        var chip = new Border
        {
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8, 3, 9, 3),
            Margin = new Thickness(0, 2, 7, 2),
            Cursor = Cursors.Hand,
            ToolTip = $"{folder.Path}\n{statusText}"
        };
        chip.SetResourceReference(Border.BackgroundProperty, "RaisedBrush");
        chip.SetResourceReference(Border.BorderBrushProperty, "LineBrush");

        var content = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        content.Children.Add(new Ellipse
        {
            Width = 7, Height = 7,
            Fill = FolderStatusBrush(folder.LastScanStatus),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0)
        });
        var label = new TextBlock
        {
            Text = friendly,
            FontSize = 12,
            MaxWidth = 220,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        label.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        content.Children.Add(label);
        chip.Child = content;
        return chip;
    }

    private void RebuildExpandedFoldersGrid()
    {
        _foldersGrid.Children.Clear();
        _foldersGrid.ColumnDefinitions.Clear();
        _foldersGrid.RowDefinitions.Clear();

        if (_watchedFolders.Count == 0)
        {
            var empty = new TextBlock
            {
                Text = T("No watched folders. Add a folder to start indexing."),
                FontSize = 13,
                TextWrapping = TextWrapping.Wrap
            };
            empty.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            _foldersGrid.Children.Add(empty);
            return;
        }

        var twoColumns = _foldersCard.ActualWidth >= 1220 && _watchedFolders.Count > 1;
        var cols = twoColumns ? 2 : 1;
        for (var c = 0; c < cols; c++)
        {
            if (c > 0) _foldersGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
            _foldersGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        }

        var rows = (_watchedFolders.Count + cols - 1) / cols;
        for (var r = 0; r < rows; r++)
            _foldersGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        for (var index = 0; index < _watchedFolders.Count; index++)
        {
            var folder = _watchedFolders[index];
            var card = CreateExpandedFolderCard(folder);
            var row = index / cols;
            var col = index % cols;
            card.Margin = new Thickness(0, 0, 0, row < rows - 1 ? 10 : 0);
            Grid.SetRow(card, row);
            Grid.SetColumn(card, col * 2);
            _foldersGrid.Children.Add(card);
        }
    }

    private Border CreateExpandedFolderCard(MediaWatchedFolder folder)
    {
        var friendly = FriendlyFolderName(folder.Path);
        var statusText = TranslateFolderStatus(folder.LastScanStatus);

        var card = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 10, 12, 10)
        };
        card.SetResourceReference(Border.BackgroundProperty, "RaisedBrush");
        card.SetResourceReference(Border.BorderBrushProperty, "LineBrush");

        var layout = new Grid();
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var iconBadge = new Border
        {
            Width = 34, Height = 34,
            CornerRadius = new CornerRadius(7),
            Margin = new Thickness(0, 0, 12, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        iconBadge.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
        iconBadge.Child = CreateVectorIcon("M3,6 H9 L11,8 H21 V18 H3 Z", 17, "AccentBrush", strokeThickness: 1.7);
        layout.Children.Add(iconBadge);

        var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
        var topLine = new DockPanel { HorizontalAlignment = HorizontalAlignment.Left, LastChildFill = true };

        var statusPill = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(7, 1.5, 7, 1.5),
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        statusPill.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
        var statusContent = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        statusContent.Children.Add(new Ellipse
        {
            Width = 6, Height = 6,
            Fill = FolderStatusBrush(folder.LastScanStatus),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 5, 0)
        });
        var statusLabel = new TextBlock { Text = statusText, FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
        statusLabel.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        statusContent.Children.Add(statusLabel);
        statusPill.Child = statusContent;
        DockPanel.SetDock(statusPill, Dock.Right);
        topLine.Children.Add(statusPill);

        var nameBlock = new TextBlock
        {
            Text = friendly,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        nameBlock.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        topLine.Children.Add(nameBlock);
        info.Children.Add(topLine);

        var pathBlock = new TextBlock
        {
            Text = folder.Path,
            FontSize = 11.5,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 3, 0, 0),
            ToolTip = folder.Path
        };
        pathBlock.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        info.Children.Add(pathBlock);
        Grid.SetColumn(info, 1);
        layout.Children.Add(info);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var openButton = new Button
        {
            Width = 30, Height = 30, MinWidth = 0, MinHeight = 0,
            Padding = new Thickness(0),
            ToolTip = TK("CapturesFolderOpen"),
            Margin = new Thickness(0, 0, 6, 0)
        };
        openButton.SetResourceReference(StyleProperty, "SecondaryButton");
        var openIcon = CreateVectorIcon("M14,4 H20 V10 M10,14 L20,4 M18,14 V19 H5 V6 H10", 13, null, strokeThickness: 1.8);
        openIcon.SetBinding(Shape.StrokeProperty, new System.Windows.Data.Binding(nameof(Control.Foreground)) { Source = openButton });
        openButton.Content = openIcon;
        AutomationProperties.SetName(openButton, TK("CapturesFolderOpen"));
        openButton.Click += (_, _) => OpenDirectory(folder.Path);
        actions.Children.Add(openButton);

        var excludeButton = CreateCompactActionButton(T("Exclude folder"), async () =>
        {
            await RunActionAsync(async () =>
            {
                await _catalog.SetExclusionAsync(folder.Path, true, true);
                await RefreshFoldersAsync();
                await LoadPageAsync();
            });
        }, new Thickness(0, 0, 6, 0));
        actions.Children.Add(excludeButton);

        var removeButton = CreateCompactActionButton(T("Stop watching"), async () =>
        {
            await RunActionAsync(async () =>
            {
                await _catalog.RemoveFolderAsync(folder.Id);
                await RefreshFoldersAsync();
                await LoadPageAsync();
            });
        }, new Thickness(0));
        actions.Children.Add(removeButton);

        Grid.SetColumn(actions, 2);
        layout.Children.Add(actions);

        card.Child = layout;
        return card;
    }

    private Button CreateCompactActionButton(string label, Func<Task> action, Thickness margin)
    {
        var button = new Button
        {
            Content = label,
            Padding = new Thickness(10, 4, 10, 4),
            MinHeight = 30,
            FontSize = 12,
            Margin = margin,
            ToolTip = label
        };
        button.SetResourceReference(StyleProperty, "SecondaryButton");
        button.Click += async (_, _) => await action();
        return button;
    }

    private async Task RunRescanAsync()
    {
        if (_rescanning || _disposed) return;
        _rescanning = true;
        _rescan.IsEnabled = false;
        UpdateHeaderSubtitle();
        try
        {
            SetStatus(T("Scanning watched folders…"));
            await _catalog.ScanAllAsync(removeDeletedClips: true);
            await RefreshFoldersAsync();
            await LoadPageAsync();
        }
        catch (Exception error) { SetStatus(error.Message, true); }
        finally
        {
            _rescan.IsEnabled = true;
            _rescanning = false;
            UpdateHeaderSubtitle();
        }
    }

    public async Task LoadPageAsync()
    {
        if (_loading || _disposed) return;
        _loading = true;
        var version = ++_loadVersion;
        try
        {
            var pageSize = CurrentPageSize;
            var page = await _catalog.GetPageAsync(BuildQuery(), _page * pageSize, pageSize);
            var totalPages = Math.Max(1, (page.TotalCount + pageSize - 1) / pageSize);
            if (_page >= totalPages)
            {
                _page = totalPages - 1;
                page = await _catalog.GetPageAsync(BuildQuery(), _page * pageSize, pageSize);
            }

            _totalCount = page.TotalCount;
            _pageEntries = page.Items.Take(pageSize).ToArray();
            RebuildCardsGrid();
            UpdateHeaderSubtitle();

            _pageLabel.Text = LocalizationService.Format("Page {0} of {1}", _page + 1, totalPages);
            _previous.IsEnabled = _page > 0;
            _next.IsEnabled = _page + 1 < totalPages;
            SetStatus(LocalizationService.Format("{0} captures indexed", page.TotalCount));

            _ = LoadThumbnailsAsync(_cards.ToArray(), version);
        }
        catch (Exception error) { SetStatus(error.Message, true); }
        finally { _loading = false; }
    }

    private void RebuildCardsGrid()
    {
        _cardsGrid.Children.Clear();
        _cardsGrid.ColumnDefinitions.Clear();
        _cardsGrid.RowDefinitions.Clear();
        _cards.Clear();

        if (_pageEntries.Count == 0)
        {
            var filtered = _typeFilterValue != "all"
                || (_gameFilter.SelectedItem as GameChoice)?.Id is not null
                || ((_dateFilter.SelectedItem as FilterChoice)?.Value ?? "any") != "any";
            _emptyText.Text = TK(filtered ? "CapturesNoMatch" : "CapturesEmpty");
            _emptyState.Visibility = Visibility.Visible;
            return;
        }
        _emptyState.Visibility = Visibility.Collapsed;

        var cols = Math.Max(MinColumns, _columns);
        for (var c = 0; c < cols; c++)
        {
            if (c > 0) _cardsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(GridGap) });
            _cardsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(_cardWidth) });
        }

        var rows = (_pageEntries.Count + cols - 1) / cols;
        for (var r = 0; r < rows; r++)
            _cardsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        for (var index = 0; index < _pageEntries.Count; index++)
        {
            var entry = _pageEntries[index];
            var card = CreateCaptureCard(entry, index);
            var row = index / cols;
            var col = index % cols;
            card.Root.Margin = new Thickness(0, 0, 0, row < rows - 1 ? GridGap : 0);
            Grid.SetRow(card.Root, row);
            Grid.SetColumn(card.Root, col * 2);
            _cardsGrid.Children.Add(card.Root);
            _cards.Add(card);
        }
    }

    private CardVisual CreateCaptureCard(PersonalMediaCatalogEntry entry, int index)
    {
        var asset = entry.Asset;
        var isClip = asset.Kind == GameMediaKind.PersonalClip;
        var isMissing = asset.Availability != MediaAvailability.LocalReady;
        var (displayTitle, isGame) = ResolveDisplayTitle(entry);
        var date = asset.FileCreatedAtUtc ?? asset.FileModifiedAtUtc ?? asset.CreatedAtUtc;
        var dateText = date.ToLocalTime().ToString("g", CultureInfo.CurrentCulture);
        var sizeText = FormatBytes(asset.SizeBytes);
        var metaLine = $"{T(isClip ? "Video" : "Image")} · {dateText} · {sizeText}";

        var cardBorder = new Border
        {
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            ClipToBounds = true,
            Opacity = isMissing ? 0.58 : 1.0
        };
        cardBorder.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
        cardBorder.SetResourceReference(Border.BorderBrushProperty, "LineBrush");

        var contentStack = new StackPanel();
        contentStack.SizeChanged += (_, e) =>
        {
            if (e.NewSize.Width > 0 && e.NewSize.Height > 0)
                contentStack.Clip = new RectangleGeometry(new Rect(0, 0, e.NewSize.Width, e.NewSize.Height), 9, 9);
        };

        // ---- Thumbnail Stage (16:9 full bleed) ----
        var thumbHost = new Grid
        {
            Height = _thumbHeight,
            ClipToBounds = true
        };
        thumbHost.SetResourceReference(Panel.BackgroundProperty, "RaisedBrush");

        var placeholderGlyph = CreateVectorIcon(
            isClip ? "M4,6 H20 V18 H4 Z M10,9.5 L15.5,12 L10,14.5 Z" : "M3,5 H21 V19 H3 Z M7,16 L11,11.5 L14,14.5 L17,10.5 L20,16 M8,9 H8.1",
            32, "MutedBrush", strokeThickness: 1.5);
        placeholderGlyph.Opacity = 0.35;
        placeholderGlyph.HorizontalAlignment = HorizontalAlignment.Center;
        placeholderGlyph.VerticalAlignment = VerticalAlignment.Center;
        thumbHost.Children.Add(placeholderGlyph);

        var image = new Image
        {
            Stretch = Stretch.UniformToFill,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false
        };
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
        if (_thumbCache.TryGetValue(asset.Id, out var cachedThumb))
        {
            image.Source = cachedThumb;
            placeholderGlyph.Visibility = Visibility.Collapsed;
        }
        thumbHost.Children.Add(image);

        // Subtle bottom vignette for depth
        thumbHost.Children.Add(new Border
        {
            Height = 38,
            VerticalAlignment = VerticalAlignment.Bottom,
            Background = ClipScrimBrush,
            IsHitTestVisible = false
        });

        Border? playBadge = null;
        if (isClip)
        {
            // Top-left CLIP pill
            var clipPill = new Border
            {
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(9, 9, 0, 0),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(7, 2.5, 7, 2.5),
                Background = new SolidColorBrush(Color.FromArgb(185, 0, 0, 0)),
                IsHitTestVisible = false
            };
            var clipPillRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            clipPillRow.Children.Add(new System.Windows.Shapes.Path
            {
                Data = Geometry.Parse("M0,0 L6,3.5 L0,7 Z"),
                Fill = Brushes.White,
                Width = 6, Height = 7,
                Stretch = Stretch.Uniform,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 5, 0)
            });
            clipPillRow.Children.Add(new TextBlock
            {
                Text = TK("CapturesClipBadge"),
                Foreground = Brushes.White,
                FontSize = 10,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            });
            clipPill.Child = clipPillRow;
            thumbHost.Children.Add(clipPill);

            // Centered translucent play circle
            var playTriangle = new System.Windows.Shapes.Path
            {
                Data = Geometry.Parse("M0,0 L14,8.5 L0,17 Z"),
                Fill = Brushes.White,
                Width = 14, Height = 17,
                Stretch = Stretch.Uniform,
                Margin = new Thickness(3, 0, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            playBadge = new Border
            {
                Width = 46, Height = 46,
                CornerRadius = new CornerRadius(23),
                Background = new SolidColorBrush(Color.FromArgb(156, 0, 0, 0)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(135, 255, 255, 255)),
                BorderThickness = new Thickness(1.5),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false,
                Child = playTriangle
            };
            thumbHost.Children.Add(playBadge);
        }
        else if (isMissing)
        {
            var missingPill = new Border
            {
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(9, 9, 0, 0),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(7, 2.5, 7, 2.5),
                Background = new SolidColorBrush(Color.FromArgb(200, 140, 32, 36)),
                IsHitTestVisible = false,
                Child = new TextBlock { Text = T("Missing"), Foreground = Brushes.White, FontSize = 10, FontWeight = FontWeights.SemiBold }
            };
            thumbHost.Children.Add(missingPill);
        }

        // Top-right options button (⋯) revealed on hover/focus
        var optionsButton = new Button
        {
            Width = 28, Height = 28, MinWidth = 0, MinHeight = 0,
            Padding = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 8, 8, 0),
            Cursor = Cursors.Hand,
            Opacity = 0,
            Focusable = false,
            ToolTip = TK("CapturesOptionsHint"),
            Template = CreateCircleOverlayButtonTemplate(),
            Content = CreateDotsIcon()
        };
        AutomationProperties.SetName(optionsButton, TK("CapturesOptionsHint"));
        thumbHost.Children.Add(optionsButton);

        contentStack.Children.Add(thumbHost);

        // ---- Metadata Footer (2 crisp lines) ----
        var footer = new StackPanel { Margin = new Thickness(12, 9, 12, 10) };
        var titleRow = new DockPanel { LastChildFill = true };
        if (isGame)
        {
            var gameDot = new Ellipse
            {
                Width = 7, Height = 7,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 6, 0),
                Opacity = entry.IsSuggestedAssociation ? 0.55 : 1.0
            };
            gameDot.SetResourceReference(Shape.FillProperty, "AccentBrush");
            DockPanel.SetDock(gameDot, Dock.Left);
            titleRow.Children.Add(gameDot);
        }
        var titleText = new TextBlock
        {
            Text = displayTitle,
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        titleText.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        titleRow.Children.Add(titleText);
        footer.Children.Add(titleRow);

        var metaText = new TextBlock
        {
            Text = isMissing ? $"{T("Missing")} · {dateText}" : metaLine,
            FontSize = 11.5,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 3, 0, 0)
        };
        metaText.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        footer.Children.Add(metaText);
        contentStack.Children.Add(footer);

        cardBorder.Child = contentStack;

        var tooltipLines = new List<string> { System.IO.Path.GetFileName(asset.LocalPath) ?? displayTitle };
        if (!string.IsNullOrWhiteSpace(entry.GameTitle))
            tooltipLines.Add($"{T(entry.IsSuggestedAssociation ? "Suggested game" : "Game")}: {entry.GameTitle}");
        tooltipLines.Add(metaLine);
        if (!string.IsNullOrWhiteSpace(asset.LocalPath)) tooltipLines.Add(asset.LocalPath);

        var button = new Button
        {
            Content = cardBorder,
            Padding = new Thickness(0),
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch,
            Cursor = isMissing ? Cursors.Arrow : Cursors.Hand,
            FocusVisualStyle = null,
            Tag = entry,
            ToolTip = string.Join("\n", tooltipLines),
            Template = CreateCardButtonTemplate()
        };
        AutomationProperties.SetName(button, $"{displayTitle} · {metaLine}");

        void ApplyHoverVisual(bool active)
        {
            optionsButton.Opacity = active ? 0.96 : 0;
            if (active)
            {
                cardBorder.SetResourceReference(Border.BorderBrushProperty, "AccentBrush");
                cardBorder.SetResourceReference(Border.BackgroundProperty, "HoverBrush");
                if (playBadge is not null)
                {
                    playBadge.Background = new SolidColorBrush(Color.FromArgb(210, 0, 0, 0));
                    playBadge.SetResourceReference(Border.BorderBrushProperty, "AccentBrush");
                }
            }
            else
            {
                cardBorder.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
                cardBorder.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
                if (playBadge is not null)
                {
                    playBadge.Background = new SolidColorBrush(Color.FromArgb(156, 0, 0, 0));
                    playBadge.BorderBrush = new SolidColorBrush(Color.FromArgb(135, 255, 255, 255));
                }
            }
        }

        button.MouseEnter += (_, _) => ApplyHoverVisual(true);
        button.MouseLeave += (_, _) => { if (!button.IsKeyboardFocused) ApplyHoverVisual(false); };
        button.GotKeyboardFocus += (_, _) => ApplyHoverVisual(true);
        button.LostKeyboardFocus += (_, _) => { if (!button.IsMouseOver) ApplyHoverVisual(false); };

        button.Click += async (_, _) => await ActivateCaptureAsync(entry);
        var menu = new ContextMenu();
        button.ContextMenu = menu;
        button.ContextMenuOpening += (_, _) =>
        {
            menu.ClearValue(ContextMenu.PlacementProperty);
            menu.ClearValue(ContextMenu.PlacementTargetProperty);
            PopulateCardContextMenu(menu, entry);
        };
        optionsButton.PreviewMouseLeftButtonDown += (_, e) => { e.Handled = true; };
        optionsButton.PreviewMouseLeftButtonUp += (_, e) =>
        {
            PopulateCardContextMenu(menu, entry);
            menu.PlacementTarget = optionsButton;
            menu.Placement = PlacementMode.Bottom;
            menu.IsOpen = true;
            e.Handled = true;
        };

        return new CardVisual(entry, button, thumbHost, image, placeholderGlyph);
    }

    private static ControlTemplate CreateCardButtonTemplate()
    {
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        var template = new ControlTemplate(typeof(Button)) { VisualTree = presenter };
        template.Seal();
        return template;
    }

    private static ControlTemplate CreateCircleOverlayButtonTemplate()
    {
        var grid = new FrameworkElementFactory(typeof(Grid));
        var circle = new FrameworkElementFactory(typeof(Ellipse));
        circle.Name = "CircleBg";
        circle.SetValue(Shape.FillProperty, new SolidColorBrush(Color.FromArgb(185, 16, 18, 22)));
        circle.SetValue(Shape.StrokeProperty, new SolidColorBrush(Color.FromArgb(90, 255, 255, 255)));
        circle.SetValue(Shape.StrokeThicknessProperty, 1d);
        grid.AppendChild(circle);

        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        presenter.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        grid.AppendChild(presenter);

        var template = new ControlTemplate(typeof(Button)) { VisualTree = grid };
        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Shape.FillProperty, new SolidColorBrush(Color.FromArgb(235, 28, 30, 36)), "CircleBg"));
        template.Triggers.Add(hover);
        template.Seal();
        return template;
    }

    private static StackPanel CreateDotsIcon()
    {
        var dots = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        for (var i = 0; i < 3; i++)
        {
            dots.Children.Add(new Ellipse
            {
                Width = 3.2, Height = 3.2,
                Fill = Brushes.White,
                Margin = new Thickness(i == 0 ? 0 : 2.2, 0, 0, 0)
            });
        }
        return dots;
    }

    private void PopulateCardContextMenu(ContextMenu menu, PersonalMediaCatalogEntry entry)
    {
        menu.Items.Clear();
        var asset = entry.Asset;
        var isClip = asset.Kind == GameMediaKind.PersonalClip;
        var hasPath = !string.IsNullOrWhiteSpace(asset.LocalPath);
        var fileExists = File.Exists(asset.LocalPath);

        var primaryItem = new CompactMenuItem(isClip ? T("Play clip") : TK("CapturesViewImage"), isClip ? "\uE768" : "\uEB9F")
        {
            FontWeight = FontWeights.SemiBold,
            IsEnabled = fileExists && asset.Availability == MediaAvailability.LocalReady
                && (!isClip || VideoPlaybackMediaResolver.TryApprove(asset, out _, out _))
        };
        primaryItem.Click += async (_, _) => await ActivateCaptureAsync(entry);
        menu.Items.Add(primaryItem);

        var openFileItem = new CompactMenuItem(T("Open file"), "\uE8E5")
        {
            IsEnabled = fileExists
        };
        openFileItem.Click += (_, _) => OpenFile(asset.LocalPath);
        menu.Items.Add(openFileItem);

        var openFolderItem = new CompactMenuItem(T("Open folder"), "\uE838")
        {
            IsEnabled = hasPath && Directory.Exists(System.IO.Path.GetDirectoryName(asset.LocalPath))
        };
        openFolderItem.Click += (_, _) => OpenContainingFolder(asset.LocalPath);
        menu.Items.Add(openFolderItem);

        var separatorStyle = (Style)FindResource("ContextMenuSeparator");
        menu.Items.Add(new Separator { Style = separatorStyle });

        var linkItem = new CompactMenuItem(TK(entry.GameId is null ? "CapturesLinkGame" : "CapturesChangeGameLink"), "\uE71B");
        linkItem.Click += async (_, _) => await ShowLinkGameDialogAsync(entry);
        menu.Items.Add(linkItem);

        if (entry.GameId is not null)
        {
            var unlinkItem = new CompactMenuItem(TK("CapturesUnlinkGame"), "\uE8D8");
            unlinkItem.Click += async (_, _) => await RunActionAsync(async () =>
            {
                await _catalog.AssociateAsync(asset.Id, null);
                await LoadPageAsync();
            });
            menu.Items.Add(unlinkItem);
        }

        menu.Items.Add(new Separator { Style = separatorStyle });

        var removeItem = new CompactMenuItem(T("Remove from catalog"), "\uE738");
        removeItem.Click += async (_, _) => await RunActionAsync(async () =>
        {
            if (!ConfirmCatalogAction("CapturesRemoveConfirm", T("Remove from catalog"))) return;
            await _catalog.RemoveFromCatalogAsync(asset.Id);
            await LoadPageAsync();
        });
        menu.Items.Add(removeItem);

        var excludeItem = new CompactMenuItem(T("Exclude file"), "\uE733")
        {
            IsEnabled = hasPath
        };
        excludeItem.Click += async (_, _) => await RunActionAsync(async () =>
        {
            if (string.IsNullOrWhiteSpace(asset.LocalPath)) return;
            if (!ConfirmCatalogAction("CapturesExcludeConfirm", T("Exclude file"))) return;
            await _catalog.SetExclusionAsync(asset.LocalPath, false, true);
            await RefreshFoldersAsync();
            await LoadPageAsync();
        });
        menu.Items.Add(excludeItem);

    }

    private bool ConfirmCatalogAction(string messageKey, string action) =>
        Window.GetWindow(this) is { } owner && DialogService.Confirm(owner, TK(messageKey), action, action);

    private async Task ActivateCaptureAsync(PersonalMediaCatalogEntry entry)
    {
        var asset = entry.Asset;
        if (asset.Availability != MediaAvailability.LocalReady)
        {
            SetStatus(T("Missing"), true);
            return;
        }
        if (asset.Kind == GameMediaKind.PersonalClip && !VideoPlaybackMediaResolver.TryApprove(asset, out _, out _))
        {
            SetStatus(TK("CapturesClipUnavailable"), true);
            return;
        }

        var snapshot = _pageEntries.ToArray();
        var allAssets = snapshot.Select(item => item.Asset).ToArray();
        var request = new PersonalCaptureOpenRequest(asset, allAssets, candidate => BuildCaptionForAsset(snapshot, candidate));
        await RunActionAsync(() => _openCapture(request));
    }

    private (string Title, string? Subtitle) BuildCaptionForAsset(IReadOnlyList<PersonalMediaCatalogEntry> snapshot, MediaAsset asset)
    {
        var index = -1;
        for (var i = 0; i < snapshot.Count; i++)
        {
            if (string.Equals(snapshot[i].Asset.Id, asset.Id, StringComparison.Ordinal)) { index = i; break; }
        }
        if (index < 0)
            return (System.IO.Path.GetFileNameWithoutExtension(asset.LocalPath) ?? "", null);

        var entry = snapshot[index];
        var (title, _) = ResolveDisplayTitle(entry);
        var date = asset.FileCreatedAtUtc ?? asset.FileModifiedAtUtc ?? asset.CreatedAtUtc;
        var kind = T(asset.Kind == GameMediaKind.PersonalClip ? "Video" : "Image");
        var subtitle = $"{kind} · {date.ToLocalTime():g} · {FormatBytes(asset.SizeBytes)} · {index + 1}/{snapshot.Count}";
        return (title, subtitle);
    }

    private async Task ShowLinkGameDialogAsync(PersonalMediaCatalogEntry entry)
    {
        if (_games.Count == 0) await LoadGameChoicesAsync();
        var owner = Window.GetWindow(this);
        var (captureTitle, _) = ResolveDisplayTitle(entry);
        var currentId = entry.GameId ?? entry.SuggestedGameId;

        var dialog = new Window
        {
            Owner = owner,
            Title = TK("CapturesLinkTitle"),
            Width = 440,
            Height = 520,
            MinWidth = 380,
            MinHeight = 400,
            ShowInTaskbar = false,
            WindowStartupLocation = owner is not null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen
        };
        dialog.SetResourceReference(Window.BackgroundProperty, "CanvasBrush");
        dialog.SetResourceReference(Window.ForegroundProperty, "TextBrush");

        var root = new Grid { Margin = new Thickness(20, 16, 20, 18) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var subtitle = new TextBlock
        {
            Text = captureTitle,
            FontSize = 13,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 0, 0, 12)
        };
        subtitle.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        root.Children.Add(subtitle);

        var search = new TextBox
        {
            Height = 36,
            Padding = new Thickness(10, 7, 10, 7),
            Margin = new Thickness(0, 0, 0, 10),
            ToolTip = TK("CapturesLinkSearchPlaceholder")
        };
        AutomationProperties.SetName(search, TK("CapturesLinkSearchPlaceholder"));
        Presentation.SearchBoxFocus.SetClearFocusOnOutsideClick(search, true);
        Grid.SetRow(search, 1);
        root.Children.Add(search);

        var allChoices = _gameChoices.Skip(1).ToArray();
        var list = new ListBox
        {
            ItemsSource = allChoices,
            DisplayMemberPath = nameof(GameChoice.Title),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(4)
        };
        list.SetResourceReference(Control.BackgroundProperty, "SurfaceBrush");
        list.SetResourceReference(Control.BorderBrushProperty, "LineBrush");
        list.SelectedItem = allChoices.FirstOrDefault(choice => choice.Id == currentId);
        if (list.SelectedItem is not null) list.ScrollIntoView(list.SelectedItem);
        Grid.SetRow(list, 2);
        root.Children.Add(list);

        search.TextChanged += (_, _) =>
        {
            var term = search.Text.Trim();
            var filtered = string.IsNullOrEmpty(term)
                ? allChoices
                : allChoices.Where(c => c.Title.Contains(term, StringComparison.OrdinalIgnoreCase)).ToArray();
            list.ItemsSource = filtered;
            if (list.SelectedItem is null && filtered.Length > 0) list.SelectedIndex = 0;
        };

        var buttons = new DockPanel { LastChildFill = false, Margin = new Thickness(0, 14, 0, 0) };
        if (entry.GameId is not null)
        {
            var unlink = new Button { Content = TK("CapturesUnlinkGame"), Padding = new Thickness(12, 6, 12, 6) };
            unlink.SetResourceReference(StyleProperty, "SecondaryButton");
            unlink.Click += (_, _) => { list.SelectedItem = null; dialog.Tag = "unlink"; dialog.DialogResult = true; };
            DockPanel.SetDock(unlink, Dock.Left);
            buttons.Children.Add(unlink);
        }

        var rightButtons = new StackPanel { Orientation = Orientation.Horizontal };
        var cancel = new Button { Content = TK("CapturesLinkCancel"), MinWidth = 88, Margin = new Thickness(0, 0, 8, 0) };
        cancel.SetResourceReference(StyleProperty, "SecondaryButton");
        cancel.IsCancel = true;

        var confirm = new Button { Content = TK("CapturesLinkConfirm"), MinWidth = 110, IsEnabled = list.SelectedItem is not null };
        confirm.SetResourceReference(StyleProperty, "PrimaryButton");
        confirm.IsDefault = true;
        confirm.Click += (_, _) => { if (list.SelectedItem is GameChoice) dialog.DialogResult = true; };

        list.SelectionChanged += (_, _) => confirm.IsEnabled = list.SelectedItem is GameChoice;
        list.MouseDoubleClick += (_, _) => { if (list.SelectedItem is GameChoice) dialog.DialogResult = true; };

        rightButtons.Children.Add(cancel);
        rightButtons.Children.Add(confirm);
        DockPanel.SetDock(rightButtons, Dock.Right);
        buttons.Children.Add(rightButtons);
        Grid.SetRow(buttons, 3);
        root.Children.Add(buttons);

        dialog.Content = root;
        DialogWindowAppearance.UseTitleBar(dialog);

        if (dialog.ShowDialog() != true) return;
        long? chosenId = string.Equals(dialog.Tag as string, "unlink", StringComparison.Ordinal)
            ? null
            : (list.SelectedItem as GameChoice)?.Id;
        await RunActionAsync(async () =>
        {
            await _catalog.AssociateAsync(entry.Asset.Id, chosenId);
            await LoadPageAsync();
        });
    }

    private async Task LoadThumbnailsAsync(IReadOnlyList<CardVisual> cards, int version)
    {
        using var semaphore = new SemaphoreSlim(4, 4);
        await Task.WhenAll(cards.Select(async card =>
        {
            if (_disposed || version != _loadVersion) return;
            var asset = card.Entry.Asset;
            if (_thumbCache.TryGetValue(asset.Id, out var cached))
            {
                await Dispatcher.InvokeAsync(() =>
                {
                    if (_disposed || version != _loadVersion) return;
                    card.Image.Source = cached;
                    card.Placeholder.Visibility = Visibility.Collapsed;
                });
                return;
            }
            await semaphore.WaitAsync();
            try
            {
                if (_disposed || version != _loadVersion) return;
                var image = await _thumbnails.GetThumbnailAsync(asset, ThumbnailDecodeWidth);
                if (image is null || _disposed || version != _loadVersion) return;
                await Dispatcher.InvokeAsync(() =>
                {
                    if (_disposed || version != _loadVersion) return;
                    if (_thumbCache.Count > 260) _thumbCache.Clear();
                    _thumbCache[asset.Id] = image;
                    card.Image.Source = image;
                    card.Placeholder.Visibility = Visibility.Collapsed;
                });
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
            finally { semaphore.Release(); }
        }));
    }

}

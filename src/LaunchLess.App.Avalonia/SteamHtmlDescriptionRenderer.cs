using System.Net;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using HtmlAgilityPack;
using LaunchLess.Desktop.Services;

namespace LaunchLess.App.Avalonia;

/// <summary>
/// Renders sanitized Steam Store HTML descriptions (section headers, formatted paragraphs, bullet lists,
/// and inline Steam CDN images/GIFs) into native Avalonia controls matching Windows' DesktopGameDescription.
/// </summary>
internal static class SteamHtmlDescriptionRenderer
{
    public static void Render(
        Panel host,
        string? rawHtml,
        string? fallbackPlainText,
        CancellationToken ct)
    {
        host.Children.Clear();

        var palette = AvaloniaAppearanceService.Current;
        var accentBrush = AvaloniaAppearanceService.Brush(palette, "AccentBrush", "#3B82F6");
        var textBrush = AvaloniaAppearanceService.Brush(palette, "TextBrush", "#E8ECF1");
        var mutedBrush = AvaloniaAppearanceService.Brush(palette, "MutedBrush", "#9AA4B2");
        var lineBrush = AvaloniaAppearanceService.Brush(palette, "LineBrush", "#2B313D");
        var surfaceBrush = AvaloniaAppearanceService.Brush(palette, "SurfaceBrush", "#181B20");

        if (!string.IsNullOrWhiteSpace(rawHtml))
        {
            var sanitized = SteamDescriptionMarkup.Build(rawHtml, videos: true);
            if (!string.IsNullOrWhiteSpace(sanitized))
            {
                var doc = new HtmlDocument();
                doc.LoadHtml(sanitized);
                var pendingInlines = new List<Inline>();
                void FlushPendingParagraph()
                {
                    if (pendingInlines.Count == 0) return;
                    var hasText = pendingInlines.Any(i => i is Run r && !string.IsNullOrWhiteSpace(r.Text));
                    if (hasText)
                    {
                        var tb = CreateParagraphTextBlock(textBrush);
                        foreach (var inline in pendingInlines) tb.Inlines!.Add(inline);
                        host.Children.Add(tb);
                    }
                    pendingInlines.Clear();
                }

                RenderNodes(doc.DocumentNode.ChildNodes, host, pendingInlines, FlushPendingParagraph,
                    accentBrush, textBrush, mutedBrush, lineBrush, surfaceBrush, ct);
                FlushPendingParagraph();
                if (host.Children.Count > 0) return;
            }
        }

        if (string.IsNullOrWhiteSpace(fallbackPlainText)) return;

        var paragraphs = fallbackPlainText
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Split("\n\n", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        foreach (var para in paragraphs)
        {
            host.Children.Add(new TextBlock
            {
                Text = para.Trim(),
                Foreground = textBrush,
                Opacity = 0.92,
                FontSize = 13.5,
                LineHeight = 21,
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Justify,
                Margin = new Thickness(0, 0, 0, 6)
            });
        }
    }

    private static void RenderNodes(
        HtmlNodeCollection nodes,
        Panel host,
        List<Inline> pendingInlines,
        Action flushParagraph,
        IBrush accentBrush,
        IBrush textBrush,
        IBrush mutedBrush,
        IBrush lineBrush,
        IBrush surfaceBrush,
        CancellationToken ct)
    {
        foreach (var node in nodes)
        {
            if (node.NodeType == HtmlNodeType.Text)
            {
                var decoded = CleanInlineText(WebUtility.HtmlDecode(node.InnerText));
                if (!string.IsNullOrEmpty(decoded))
                    pendingInlines.Add(new Run(decoded));
                continue;
            }

            if (node.NodeType != HtmlNodeType.Element) continue;
            var tag = node.Name.ToLowerInvariant();

            switch (tag)
            {
                case "h1":
                case "h2":
                case "h3":
                case "h4":
                case "h5":
                case "h6":
                {
                    flushParagraph();
                    var heading = CleanBlockText(WebUtility.HtmlDecode(node.InnerText));
                    if (!string.IsNullOrWhiteSpace(heading))
                    {
                        host.Children.Add(new TextBlock
                        {
                            Text = heading,
                            Foreground = accentBrush,
                            FontWeight = FontWeight.Bold,
                            FontSize = tag is "h1" or "h2" ? 16 : 14.5,
                            TextWrapping = TextWrapping.Wrap,
                            Margin = new Thickness(0, host.Children.Count == 0 ? 2 : 12, 0, 4)
                        });
                    }
                    break;
                }
                case "img":
                {
                    flushParagraph();
                    var src = WebUtility.HtmlDecode(node.GetAttributeValue("src", ""));
                    if (!string.IsNullOrWhiteSpace(src))
                        host.Children.Add(CreateInlineMediaCard(src, surfaceBrush, ct));
                    break;
                }
                case "video":
                {
                    flushParagraph();
                    var poster = WebUtility.HtmlDecode(node.GetAttributeValue("poster", ""));
                    var sources = node.Elements("source")
                        .Select(s => WebUtility.HtmlDecode(s.GetAttributeValue("src", "")))
                        .Where(s => !string.IsNullOrWhiteSpace(s))
                        .Distinct(StringComparer.Ordinal)
                        .ToArray();
                    var preferredSrc = sources.FirstOrDefault(s => s.Contains(".mp4", StringComparison.OrdinalIgnoreCase))
                        ?? sources.FirstOrDefault(s => s.Contains(".webm", StringComparison.OrdinalIgnoreCase))
                        ?? sources.FirstOrDefault();
                    if (!string.IsNullOrWhiteSpace(preferredSrc) || !string.IsNullOrWhiteSpace(poster))
                        host.Children.Add(CreateInlineVideoCard(preferredSrc, poster, surfaceBrush, ct));
                    break;
                }
                case "hr":
                {
                    flushParagraph();
                    host.Children.Add(new Border
                    {
                        Height = 1,
                        Background = lineBrush,
                        Margin = new Thickness(0, 8, 0, 8)
                    });
                    break;
                }
                case "br":
                {
                    if (pendingInlines.Count > 0)
                        pendingInlines.Add(new LineBreak());
                    break;
                }
                case "p":
                case "div":
                case "blockquote":
                {
                    flushParagraph();
                    // Check if block contains nested images/headings; if so, recurse as block children
                    var hasBlockChildren = node.Descendants().Any(d =>
                        d.NodeType == HtmlNodeType.Element
                        && d.Name.ToLowerInvariant() is "img" or "video" or "h1" or "h2" or "h3" or "h4" or "h5" or "h6" or "ul" or "ol" or "hr" or "p" or "div");
                    if (hasBlockChildren)
                    {
                        RenderNodes(node.ChildNodes, host, pendingInlines, flushParagraph,
                            accentBrush, textBrush, mutedBrush, lineBrush, surfaceBrush, ct);
                        flushParagraph();
                    }
                    else
                    {
                        var inlines = new List<Inline>();
                        CollectInlines(node, inlines, bold: false, italic: false, underline: false, strike: false);
                        if (inlines.Any(i => i is Run r && !string.IsNullOrWhiteSpace(r.Text)))
                        {
                            var tb = CreateParagraphTextBlock(tag == "blockquote" ? mutedBrush : textBrush);
                            if (tag == "blockquote") tb.Margin = new Thickness(14, 4, 0, 8);
                            foreach (var inline in inlines) tb.Inlines!.Add(inline);
                            host.Children.Add(tb);
                        }
                    }
                    break;
                }
                case "ul":
                case "ol":
                {
                    flushParagraph();
                    var listStack = new StackPanel { Spacing = 4, Margin = new Thickness(10, 2, 0, 8) };
                    var index = 1;
                    foreach (var li in node.Elements("li"))
                    {
                        var inlines = new List<Inline>();
                        CollectInlines(li, inlines, bold: false, italic: false, underline: false, strike: false);
                        if (!inlines.Any(i => i is Run r && !string.IsNullOrWhiteSpace(r.Text))) continue;

                        var bullet = tag == "ol" ? $"{index++}. " : "• ";
                        var tb = CreateParagraphTextBlock(textBrush);
                        tb.Margin = new Thickness(0, 0, 0, 2);
                        tb.Inlines!.Add(new Run(bullet) { Foreground = accentBrush, FontWeight = FontWeight.SemiBold });
                        foreach (var inline in inlines) tb.Inlines!.Add(inline);
                        listStack.Children.Add(tb);
                    }
                    if (listStack.Children.Count > 0)
                        host.Children.Add(listStack);
                    break;
                }
                default:
                {
                    CollectInlines(node, pendingInlines, bold: false, italic: false, underline: false, strike: false);
                    break;
                }
            }
        }
    }

    private static void CollectInlines(
        HtmlNode node,
        List<Inline> target,
        bool bold,
        bool italic,
        bool underline,
        bool strike)
    {
        if (node.NodeType == HtmlNodeType.Text)
        {
            var text = CleanInlineText(WebUtility.HtmlDecode(node.InnerText));
            if (string.IsNullOrEmpty(text)) return;
            var run = new Run(text);
            if (bold) run.FontWeight = FontWeight.SemiBold;
            if (italic) run.FontStyle = FontStyle.Italic;
            if (underline) run.TextDecorations = TextDecorations.Underline;
            else if (strike) run.TextDecorations = TextDecorations.Strikethrough;
            target.Add(run);
            return;
        }

        if (node.NodeType != HtmlNodeType.Element) return;
        var tag = node.Name.ToLowerInvariant();
        if (tag == "br")
        {
            target.Add(new LineBreak());
            return;
        }

        var nextBold = bold || tag is "b" or "strong";
        var nextItalic = italic || tag is "i" or "em";
        var nextUnderline = underline || tag == "u";
        var nextStrike = strike || tag is "s" or "del";

        foreach (var child in node.ChildNodes)
            CollectInlines(child, target, nextBold, nextItalic, nextUnderline, nextStrike);
    }

    private static TextBlock CreateParagraphTextBlock(IBrush foreground) => new()
    {
        Foreground = foreground,
        Opacity = 0.92,
        FontSize = 13.5,
        LineHeight = 21.5,
        TextWrapping = TextWrapping.Wrap,
        TextAlignment = TextAlignment.Justify,
        Margin = new Thickness(0, 0, 0, 6)
    };

    private static Control CreateInlineMediaCard(string imageUrl, IBrush surfaceBrush, CancellationToken ct)
    {
        var image = new Image
        {
            Stretch = Stretch.Uniform,
            MaxHeight = 360,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        var frame = new Border
        {
            Background = surfaceBrush,
            CornerRadius = new CornerRadius(5),
            ClipToBounds = true,
            Margin = new Thickness(0, 6, 0, 10),
            HorizontalAlignment = HorizontalAlignment.Center,
            IsVisible = false,
            Child = image
        };

        if (Uri.TryCreate(imageUrl, UriKind.Absolute, out var uri)
            && uri.AbsolutePath.EndsWith(".gif", StringComparison.OrdinalIgnoreCase))
        {
            _ = LoadAnimatedGifOrStaticAsync(image, frame, imageUrl, ct);
        }
        else
        {
            AvaloniaArtworkCache.LoadIntoImage(image, [imageUrl], 780, loaded =>
            {
                frame.IsVisible = loaded;
            }, ct);
        }

        return frame;
    }

    private static Control CreateInlineVideoCard(string? videoUrl, string? posterUrl, IBrush surfaceBrush, CancellationToken ct)
    {
        var grid = new Grid();
        if (!string.IsNullOrWhiteSpace(posterUrl))
        {
            var poster = new Image { Stretch = Stretch.UniformToFill };
            AvaloniaArtworkCache.LoadIntoImage(poster, [posterUrl], 720, null, ct);
            grid.Children.Add(poster);
        }

        if (!string.IsNullOrWhiteSpace(videoUrl))
        {
            var surface = new VideoSurface
            {
                MuteAndLoop = true
            };
            surface.SetMuted(true);
            surface.SetSource(videoUrl);
            surface.PlaybackFailed += _ => surface.IsVisible = false;
            grid.Children.Add(surface);
        }

        return new Border
        {
            Background = surfaceBrush,
            CornerRadius = new CornerRadius(5),
            ClipToBounds = true,
            Margin = new Thickness(0, 6, 0, 10),
            MaxWidth = 640,
            Height = 360,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Child = grid
        };
    }

    private static async Task LoadAnimatedGifOrStaticAsync(Image target, Border frame, string url, CancellationToken ct)
    {
        try
        {
            var localPath = await AvaloniaArtworkCache.EnsureDownloadedAsync(url, ct).ConfigureAwait(false);
            if (localPath is null || ct.IsCancellationRequested) return;
            var anim = await Task.Run(() => AvaloniaAnimatedGif.Decode(localPath, maxSize: 680), ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested) { anim?.Dispose(); return; }

            if (anim is not null && anim.Frames.Count > 1)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (ct.IsCancellationRequested) { anim.Dispose(); return; }
                    frame.IsVisible = true;
                    target.Source = anim.Frames[0].Bitmap;
                    var frameIndex = 0;
                    var timer = new DispatcherTimer { Interval = anim.Frames[0].Delay < TimeSpan.FromMilliseconds(40) ? TimeSpan.FromMilliseconds(40) : anim.Frames[0].Delay };
                    void ReleaseAnimation()
                    {
                        timer.Stop();
                        if (target.Source is null) return;
                        target.Source = null;
                        anim.Dispose();
                    }
                    timer.Tick += (_, _) =>
                    {
                        if (ct.IsCancellationRequested)
                        {
                            ReleaseAnimation();
                            return;
                        }
                        if (!target.IsEffectivelyVisible) return;
                        frameIndex = (frameIndex + 1) % anim.Frames.Count;
                        target.Source = anim.Frames[frameIndex].Bitmap;
                        var delay = anim.Frames[frameIndex].Delay;
                        timer.Interval = delay < TimeSpan.FromMilliseconds(40) ? TimeSpan.FromMilliseconds(40) : delay;
                    };
                    target.DetachedFromVisualTree += (_, _) => ReleaseAnimation();
                    if (target.IsAttachedToVisualTree()) timer.Start();
                    else target.AttachedToVisualTree += (_, _) =>
                    {
                        if (!ct.IsCancellationRequested && target.Source is not null) timer.Start();
                    };
                });
                return;
            }

            Dispatcher.UIThread.Post(() =>
            {
                AvaloniaArtworkCache.LoadIntoImage(target, [localPath], 680, loaded => frame.IsVisible = loaded, ct);
            });
        }
        catch { }
    }

    private static string CleanInlineText(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var normalized = text.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');
        while (normalized.Contains("  ", StringComparison.Ordinal))
            normalized = normalized.Replace("  ", " ", StringComparison.Ordinal);
        return normalized;
    }

    private static string CleanBlockText(string text) => CleanInlineText(text).Trim();
}

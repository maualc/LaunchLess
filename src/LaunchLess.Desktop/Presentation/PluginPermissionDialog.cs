using LaunchLess.Desktop.Models.Plugins;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Plugins;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace LaunchLess.Desktop.Presentation;

internal sealed class PluginPermissionDialog : Window
{
    public PluginPermissionDialog(Window? owner, PluginManifest manifest, bool inspectionOnly = false, InstalledPluginRecord? installedRecord = null)
    {
        Title = inspectionOnly
            ? LocalizationService.FormatKey("PluginsPermissionsInspectTitle", manifest.Name)
            : LocalizationService.FormatKey("PluginsPermissionsApproveTitle", manifest.Name);

        if (owner is { IsVisible: true }) Owner = owner;
        WindowStartupLocation = Owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.CanResizeWithGrip;
        WindowStyle = WindowStyle.None;

        var area = SystemParameters.WorkArea;
        Width = Math.Min(600, area.Width);
        Height = Math.Min(600, area.Height);
        MinWidth = Math.Min(420, Width);
        MinHeight = Math.Min(360, Height);
        MaxWidth = area.Width;
        MaxHeight = area.Height;

        SetResourceReference(BackgroundProperty, "CanvasBrush");
        SetResourceReference(ForegroundProperty, "TextBrush");

        var root = new Grid { Margin = new Thickness(24) };
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var body = new StackPanel();
        body.Children.Add(new TextBlock
        {
            Text = manifest.Name,
            FontSize = 20,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap
        });

        var kindLabel = LocalizationService.TranslateKey(manifest.Kind == PluginKind.DotNet
            ? "PluginsKindDotNetLong"
            : "PluginsKindDeclarativeLong");
        var meta = new TextBlock
        {
            Text = $"v{manifest.Version} · {manifest.Author} · {manifest.Id} · {kindLabel}",
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 12)
        };
        meta.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        body.Children.Add(meta);

        body.Children.Add(new TextBlock
        {
            Text = manifest.Description,
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 14)
        });

        if (manifest.Kind == PluginKind.DotNet)
        {
            var warningBorder = new Border
            {
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(12, 10, 12, 10),
                BorderThickness = new Thickness(1),
                Margin = new Thickness(0, 0, 0, 14)
            };
            warningBorder.SetResourceReference(Border.BackgroundProperty, "RaisedBrush");
            warningBorder.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
            warningBorder.Child = new TextBlock
            {
                Text = LocalizationService.TranslateKey("PluginsPermissionsDotNetWarning"),
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap
            };
            body.Children.Add(warningBorder);
        }

        var trustSnapshot = installedRecord is not null ? PluginTrustInspector.Inspect(installedRecord) : null;
        if (trustSnapshot is not null)
        {
            var trustBorder = new Border
            {
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(12, 10, 12, 10),
                BorderThickness = new Thickness(1),
                Margin = new Thickness(0, 0, 0, 14)
            };
            trustBorder.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
            trustBorder.SetResourceReference(Border.BorderBrushProperty, "LineBrush");

            var trustStack = new StackPanel();
            var trustTitle = new TextBlock
            {
                Text = LocalizationService.TranslateKey(trustSnapshot.TrustTierKey),
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap
            };
            trustStack.Children.Add(trustTitle);

            var trustExplain = new TextBlock
            {
                Text = LocalizationService.TranslateKey(trustSnapshot.TrustExplanationKey),
                FontSize = 11.5,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 3, 0, 6)
            };
            trustExplain.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            trustStack.Children.Add(trustExplain);

            var shortHash = trustSnapshot.PackageHashSha256.Length > 16
                ? trustSnapshot.PackageHashSha256[..16] + "…"
                : trustSnapshot.PackageHashSha256;
            var sizeKb = Math.Max(1, (trustSnapshot.TotalPackageBytes + 1023) / 1024);
            var hashRow = new DockPanel { LastChildFill = true };
            var copyHashBtn = new Button
            {
                Content = LocalizationService.TranslateKey("PluginsCopyHashButton"),
                Padding = new Thickness(8, 3, 8, 3),
                FontSize = 11,
                Margin = new Thickness(8, 0, 0, 0)
            };
            copyHashBtn.SetResourceReference(StyleProperty, "SecondaryButton");
            copyHashBtn.Click += (_, _) =>
            {
                try { Clipboard.SetText(trustSnapshot.PackageHashSha256); }
                catch { /* clipboard busy */ }
            };
            DockPanel.SetDock(copyHashBtn, Dock.Right);
            hashRow.Children.Add(copyHashBtn);

            var hashInfo = new TextBlock
            {
                Text = LocalizationService.FormatKey("PluginsTrustIntegrityLine", shortHash, trustSnapshot.FileCount, sizeKb),
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = trustSnapshot.PackageHashSha256
            };
            hashInfo.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            hashRow.Children.Add(hashInfo);
            trustStack.Children.Add(hashRow);

            trustBorder.Child = trustStack;
            body.Children.Add(trustBorder);
        }

        if (trustSnapshot?.PermissionDiff is { HasPreviousGrant: true, Added.Count: > 0 } diff)
        {
            var addedTitle = new TextBlock
            {
                Text = LocalizationService.TranslateKey("PluginsPermissionsAddedHeader"),
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 0, 0, 6)
            };
            addedTitle.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
            body.Children.Add(addedTitle);

            var addedPanel = new Border
            {
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(14, 10, 14, 10),
                BorderThickness = new Thickness(1),
                Margin = new Thickness(0, 0, 0, 14)
            };
            addedPanel.SetResourceReference(Border.BackgroundProperty, "RaisedBrush");
            addedPanel.SetResourceReference(Border.BorderBrushProperty, "AccentBrush");
            var addedList = new StackPanel();
            foreach (var line in diff.Added)
            {
                addedList.Children.Add(new TextBlock
                {
                    Text = "+ " + line,
                    FontSize = 13,
                    FontWeight = FontWeights.SemiBold,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 3, 0, 3)
                });
            }
            addedPanel.Child = addedList;
            body.Children.Add(addedPanel);
        }

        var isEscalationWithNoRetained = trustSnapshot?.PermissionDiff is { HasPreviousGrant: true, Added.Count: > 0, Retained.Count: 0 };
        var permTitle = new TextBlock
        {
            Text = LocalizationService.TranslateKey(trustSnapshot?.PermissionDiff is { HasPreviousGrant: true, Added.Count: > 0 }
                ? "PluginsPermissionsExistingHeader"
                : "PluginsPermissionsHeader"),
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 8)
        };
        permTitle.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        body.Children.Add(permTitle);

        var permPanel = new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(14, 10, 14, 10),
            BorderThickness = new Thickness(1)
        };
        permPanel.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
        permPanel.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
        var permList = new StackPanel();
        IReadOnlyList<string> permLines = isEscalationWithNoRetained
            ? [LocalizationService.TranslateKey("PluginsPermNone")]
            : trustSnapshot?.PermissionDiff is { HasPreviousGrant: true, Added.Count: > 0 } d && d.Retained.Count > 0
                ? d.Retained
                : PluginManifestValidator.DescribePermissions(manifest);
        foreach (var line in permLines)
        {
            permList.Children.Add(new TextBlock
            {
                Text = "• " + line,
                FontSize = 13,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 3, 0, 3)
            });
        }
        permPanel.Child = permList;
        body.Children.Add(permPanel);

        var scroll = new ScrollViewer
        {
            Content = body,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        Grid.SetRow(scroll, 0);
        root.Children.Add(scroll);

        var footer = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        Grid.SetRow(footer, 1);
        root.Children.Add(footer);

        var cancel = new Button
        {
            Content = inspectionOnly ? LocalizationService.Translate("Cerrar") : LocalizationService.Translate("Cancelar"),
            MinHeight = 36,
            MinWidth = 96,
            Padding = new Thickness(14, 6, 14, 6),
            Margin = new Thickness(6, 0, 0, 0),
            IsCancel = true
        };
        cancel.SetResourceReference(StyleProperty, "SecondaryButton");
        cancel.Click += (_, _) => DialogResult = false;
        footer.Children.Add(cancel);

        if (!inspectionOnly)
        {
            var approve = new Button
            {
                Content = LocalizationService.TranslateKey("PluginsPermissionsApproveButton"),
                MinHeight = 36,
                MinWidth = 140,
                Padding = new Thickness(14, 6, 14, 6),
                Margin = new Thickness(8, 0, 0, 0),
                IsDefault = true
            };
            approve.SetResourceReference(StyleProperty, "PrimaryButton");
            approve.Click += (_, _) => DialogResult = true;
            footer.Children.Add(approve);
            Loaded += (_, _) => approve.Focus();
        }
        else
        {
            Loaded += (_, _) => cancel.Focus();
        }

        Content = root;
        DialogWindowAppearance.UseTitleBar(this);
        DesktopAccessibilityService.ApplyToSecondaryWindow(this, owner);
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; Close(); } };
    }
}

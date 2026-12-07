using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

[SupportedOSPlatform("linux")]
public sealed class StartupProfileWindow : Window
{
    private readonly ListBox _list;
    private readonly IReadOnlyList<LocalProfileInfo> _profiles;

    public LocalProfileInfo? SelectedProfile { get; private set; }

    public StartupProfileWindow(IReadOnlyList<LocalProfileInfo> profiles, string activeProfileId)
    {
        _profiles = profiles;
        Title = "Choose Profile";
        Width = 520;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        this[!BackgroundProperty] = this.GetResourceObservable("CanvasBrush").ToBinding();
        this[!ForegroundProperty] = this.GetResourceObservable("TextBrush").ToBinding();

        _list = new ListBox
        {
            ItemsSource = profiles.Select(p => $"{p.Name}{(p.Id == activeProfileId ? " (Last used)" : "")}").ToArray(),
            MinHeight = 160
        };
        var activeIdx = 0;
        for (var i = 0; i < profiles.Count; i++)
            if (profiles[i].Id == activeProfileId) { activeIdx = i; break; }
        _list.SelectedIndex = activeIdx;
        _list.DoubleTapped += (_, _) => ConfirmSelection();

        var openBtn = new Button { Content = "Continue", Classes = { "accent" }, IsDefault = true };
        openBtn.Click += (_, _) => ConfirmSelection();

        Content = new StackPanel
        {
            Margin = new Thickness(24),
            Spacing = 14,
            Children =
            {
                new TextBlock { Text = "Who is playing?", FontSize = 24, FontWeight = FontWeight.SemiBold },
                _list,
                new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Children = { openBtn } }
            }
        };
    }

    private void ConfirmSelection()
    {
        var idx = _list.SelectedIndex;
        if (idx >= 0 && idx < _profiles.Count)
            SelectedProfile = _profiles[idx];
        Close(SelectedProfile);
    }

    internal void HandleGamepad(GamepadNavigationAction action)
    {
        switch (action)
        {
            case GamepadNavigationAction.Up when _list.SelectedIndex > 0: _list.SelectedIndex--; break;
            case GamepadNavigationAction.Down when _list.SelectedIndex < _profiles.Count - 1: _list.SelectedIndex++; break;
            case GamepadNavigationAction.Play: ConfirmSelection(); break;
            case GamepadNavigationAction.Back: Close(null); break;
        }
    }
}

public sealed class PluginPermissionDialog : Window
{
    public PluginPermissionDialog(string pluginName, string pluginId, IReadOnlyList<string> permissions)
    {
        Title = $"Approve permissions · {pluginName}";
        Width = 500;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        this[!BackgroundProperty] = this.GetResourceObservable("CanvasBrush").ToBinding();
        this[!ForegroundProperty] = this.GetResourceObservable("TextBrush").ToBinding();

        var permList = new StackPanel { Spacing = 6 };
        foreach (var p in permissions.Count == 0 ? ["No elevated permissions requested"] : permissions)
            permList.Children.Add(new TextBlock { Text = "• " + p, TextWrapping = TextWrapping.Wrap });

        var approveBtn = new Button { Content = "Approve & Enable", Classes = { "accent" } };
        approveBtn.Click += (_, _) => Close(true);
        var denyBtn = new Button { Content = "Cancel", IsCancel = true };
        denyBtn.Click += (_, _) => Close(false);

        Content = new StackPanel
        {
            Margin = new Thickness(24),
            Spacing = 14,
            Children =
            {
                new TextBlock { Text = $"Allow {pluginName}?", FontSize = 20, FontWeight = FontWeight.SemiBold },
                new TextBlock { Text = $"Plugin ID: {pluginId}", Opacity = 0.75, FontSize = 12 },
                new Border { Classes = { "card" }, Child = permList },
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Spacing = 10,
                    Children = { denyBtn, approveBtn }
                }
            }
        };
    }
}

using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using LaunchLess.App.Avalonia.ConsoleMode;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

[SupportedOSPlatform("linux")]
public sealed class StartupProfileWindow : Window
{
    private readonly ListBox _list;
    private readonly IReadOnlyList<LocalProfileInfo> _profiles;
    private readonly bool _consoleMode;
    private readonly DispatcherTimer _gamepadTimer = new() { Interval = TimeSpan.FromMilliseconds(20) };
    private ConsoleMultiGamepadPoller? _gamepad;
    private bool _gamepadBaseline = true;

    public LocalProfileInfo? SelectedProfile { get; private set; }

    public StartupProfileWindow(IReadOnlyList<LocalProfileInfo> profiles, string activeProfileId, bool consoleMode = false)
    {
        _profiles = profiles;
        _consoleMode = consoleMode;
        Title = "Choose Profile";
        AvaloniaAppearanceService.ApplyToWindow(this, AvaloniaAppearanceService.Current);

        if (consoleMode)
        {
            WindowState = WindowState.FullScreen;
            Width = 1280;
            Height = 720;
        }
        else
        {
            Width = 520;
            SizeToContent = SizeToContent.Height;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        _list = new ListBox
        {
            ItemsSource = profiles.Select(p => $"{p.Name}{(p.Id == activeProfileId ? " (Last used)" : "")}").ToArray(),
            MinHeight = consoleMode ? 240 : 160,
            FontSize = consoleMode ? 18 : 14
        };
        var activeIdx = 0;
        for (var i = 0; i < profiles.Count; i++)
            if (profiles[i].Id == activeProfileId) { activeIdx = i; break; }
        _list.SelectedIndex = activeIdx;
        _list.DoubleTapped += (_, _) => ConfirmSelection();

        var openBtn = new Button
        {
            Content = consoleMode ? "Enter Console Mode" : "Continue",
            Classes = { "accent" },
            IsDefault = true,
            Padding = consoleMode ? new Thickness(20, 10) : new Thickness(14, 7),
            FontSize = consoleMode ? 16 : 14
        };
        openBtn.Click += (_, _) => ConfirmSelection();

        var cardContent = new StackPanel
        {
            Spacing = consoleMode ? 18 : 14,
            Children =
            {
                new TextBlock
                {
                    Text = "Who is playing?",
                    FontSize = consoleMode ? 34 : 24,
                    FontWeight = FontWeight.SemiBold,
                    HorizontalAlignment = consoleMode ? HorizontalAlignment.Center : HorizontalAlignment.Left
                },
                new TextBlock
                {
                    Text = consoleMode ? "Select a local profile to launch LaunchLess Console" : "Select your local LaunchLess profile",
                    FontSize = consoleMode ? 15 : 13,
                    Opacity = 0.78,
                    HorizontalAlignment = consoleMode ? HorizontalAlignment.Center : HorizontalAlignment.Left
                },
                _list,
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Spacing = 12,
                    Children = { openBtn }
                }
            }
        };

        if (consoleMode)
        {
            var glyphHints = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 18,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 6, 0, 0),
                Children =
                {
                    ConsoleGamepadGlyphs.CreateHintItem(GamepadGlyphFamily.Xbox, ConsoleGlyphButton.Confirm, "Continue"),
                    ConsoleGamepadGlyphs.CreateHintItem(GamepadGlyphFamily.Xbox, ConsoleGlyphButton.Back, "Use Last Profile")
                }
            };
            cardContent.Children.Add(glyphHints);

            Content = new Grid
            {
                Children =
                {
                    new Border
                    {
                        MaxWidth = 640,
                        MinWidth = 480,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                        CornerRadius = new CornerRadius(16),
                        Padding = new Thickness(34, 30),
                        Classes = { "card" },
                        Child = cardContent
                    }
                }
            };
        }
        else
        {
            cardContent.Margin = new Thickness(24);
            Content = cardContent;
        }

        KeyDown += OnPickerKeyDown;
        _gamepadTimer.Tick += PollGamepad;
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        _list.Focus();
        if (_consoleMode)
        {
            _gamepad = ConsoleMultiGamepadPoller.TryOpen();
            if (_gamepad is not null) _gamepadTimer.Start();
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _gamepadTimer.Stop();
        _gamepad?.Dispose();
        _gamepad = null;
        base.OnClosed(e);
    }

    private void PollGamepad(object? sender, EventArgs e)
    {
        if (!IsActive || _gamepad is null) return;
        var action = _gamepad.Poll(_gamepadBaseline);
        _gamepadBaseline = false;
        if (action is { } input) HandleGamepad(input);
    }

    private void OnPickerKeyDown(object? sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Up: HandleGamepad(GamepadNavigationAction.Up); e.Handled = true; break;
            case Key.Down: HandleGamepad(GamepadNavigationAction.Down); e.Handled = true; break;
            case Key.Enter: HandleGamepad(GamepadNavigationAction.Play); e.Handled = true; break;
            case Key.Escape: HandleGamepad(GamepadNavigationAction.Back); e.Handled = true; break;
        }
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

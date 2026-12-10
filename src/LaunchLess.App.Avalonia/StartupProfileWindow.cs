using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using LaunchLess.App.Avalonia.ConsoleMode;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Services;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

[SupportedOSPlatform("linux")]
public sealed class StartupProfileWindow : Window
{
    private readonly ListBox _list;
    private readonly IReadOnlyList<LocalProfileInfo> _profiles;
    private readonly bool _consoleMode;
    private readonly bool _startupHostMode;
    private readonly LinuxActivationRequest? _startupRequest;
    private readonly bool _disablePlugins;
    private readonly IClassicDesktopStyleApplicationLifetime? _desktop;
    private readonly DispatcherTimer _gamepadTimer = new() { Interval = TimeSpan.FromMilliseconds(20) };
    private readonly DispatcherTimer _spinnerTimer = new() { Interval = TimeSpan.FromMilliseconds(33) };
    private readonly CancellationTokenSource _startupCts = new();
    private ConsoleMultiGamepadPoller? _gamepad;
    private bool _gamepadBaseline = true;
    private bool _handedOff;

    // Startup host mode UI elements
    private Grid? _loadingLayer;
    private Border? _pickerLayer;
    private TextBlock? _loadingStatusText;
    private TextBlock? _loadingPercentText;
    private ProgressBar? _loadingBar;
    private Border? _profileBadge;
    private TextBlock? _profileBadgeName;
    private TextBlock? _profileBadgeInitial;
    private RotateTransform? _spinnerRotate;
    private CheckBox? _chooseAtStartupBox;
    private StackPanel? _errorPanel;
    private TextBlock? _errorText;
    private TaskCompletionSource<LocalProfileInfo?>? _pickerTcs;
    private IReadOnlyList<LocalProfileInfo> _dynamicProfiles = [];
    private double _spinnerAngle;
    private bool _reducedMotion;

    public LocalProfileInfo? SelectedProfile { get; private set; }

    public static bool ShouldShowProfilePicker(string? chooseProfilePreference, int profileCount) =>
        profileCount > 1 && string.Equals(chooseProfilePreference, "true", StringComparison.OrdinalIgnoreCase);

    public static bool ShouldShowStartupLoadingWindow(
        string? chooseProfilePreference,
        int profileCount,
        bool launchToTray,
        bool startConsole) =>
        ShouldShowProfilePicker(chooseProfilePreference, profileCount) || (!launchToTray && !startConsole);

    public static StartupProfileWindow CreateStartupHost(
        LinuxActivationRequest request,
        bool disablePlugins,
        IClassicDesktopStyleApplicationLifetime desktop) =>
        new(request, disablePlugins, desktop);

    private StartupProfileWindow(
        LinuxActivationRequest request,
        bool disablePlugins,
        IClassicDesktopStyleApplicationLifetime desktop)
    {
        _startupHostMode = true;
        _startupRequest = request;
        _disablePlugins = disablePlugins;
        _desktop = desktop;
        _profiles = [];
        _consoleMode = request.ConsoleMode == true;

        Title = "LaunchLess";
        CanResize = false;
        WindowDecorations = WindowDecorations.BorderOnly;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Width = 620;
        Height = 390;
        Background = new SolidColorBrush(Color.Parse("#0B0D11"));
        Foreground = new SolidColorBrush(Color.Parse("#F1F5F9"));

        _list = new ListBox
        {
            MinHeight = 140,
            MaxHeight = 200,
            FontSize = 14
        };
        _list.DoubleTapped += (_, _) => ConfirmDynamicPickerSelection();

        BuildStartupHostContent();

        KeyDown += OnPickerKeyDown;
        _gamepadTimer.Tick += PollGamepad;
        _spinnerTimer.Tick += (_, _) =>
        {
            if (_reducedMotion || _spinnerRotate is null) return;
            _spinnerAngle = (_spinnerAngle + 6.5) % 360;
            _spinnerRotate.Angle = _spinnerAngle;
        };
    }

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

    private void BuildStartupHostContent()
    {
        var accentBrush = AvaloniaAppearanceService.Brush(AvaloniaAppearanceService.Current, "AccentBrush", "#3B82F6");
        var accentColor = accentBrush is SolidColorBrush scb ? scb.Color : Color.Parse("#3B82F6");

        // Ambient radial dark glow matching Windows StartupProfileWindow
        var ambientBackdrop = new Border
        {
            Background = new RadialGradientBrush
            {
                Center = new RelativePoint(0.5, 0.28, RelativeUnit.Relative),
                GradientOrigin = new RelativePoint(0.5, 0.28, RelativeUnit.Relative),
                RadiusX = new RelativeScalar(0.75, RelativeUnit.Relative),
                RadiusY = new RelativeScalar(0.75, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop(Color.FromArgb(46, accentColor.R, accentColor.G, accentColor.B), 0),
                    new GradientStop(Color.Parse("#0B0D11"), 1)
                }
            }
        };

        Image? logoImage = null;
        try
        {
            using var stream = AssetLoader.Open(new Uri("avares://LaunchLess.App.Avalonia/Assets/launchless-logo.png"));
            logoImage = new Image
            {
                Source = new Bitmap(stream),
                Height = 84,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center
            };
        }
        catch { }

        _spinnerRotate = new RotateTransform(0);
        var spinnerRing = new Border
        {
            Width = 28,
            Height = 28,
            CornerRadius = new CornerRadius(14),
            BorderThickness = new Thickness(2.5),
            BorderBrush = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop(accentColor, 0),
                    new GradientStop(Color.FromArgb(30, accentColor.R, accentColor.G, accentColor.B), 1)
                }
            },
            RenderTransform = _spinnerRotate,
            RenderTransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
            HorizontalAlignment = HorizontalAlignment.Center
        };

        _loadingStatusText = new TextBlock
        {
            Text = Loc.T("StartupPreparing", "Preparing LaunchLess…"),
            FontSize = 15,
            FontWeight = FontWeight.Medium,
            Foreground = new SolidColorBrush(Color.Parse("#E2E8F0")),
            HorizontalAlignment = HorizontalAlignment.Center
        };

        _loadingPercentText = new TextBlock
        {
            Text = "0%",
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.Parse("#94A3B8")),
            HorizontalAlignment = HorizontalAlignment.Center
        };

        _loadingBar = new ProgressBar
        {
            Width = 300,
            Height = 5,
            Minimum = 0,
            Maximum = 100,
            Value = 8,
            Foreground = accentBrush,
            Background = new SolidColorBrush(Color.Parse("#1E2430")),
            CornerRadius = new CornerRadius(3),
            HorizontalAlignment = HorizontalAlignment.Center
        };

        _profileBadgeInitial = new TextBlock
        {
            Text = "L",
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
            Foreground = Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        _profileBadgeName = new TextBlock
        {
            Text = "",
            FontSize = 13,
            FontWeight = FontWeight.Medium,
            Foreground = new SolidColorBrush(Color.Parse("#E2E8F0")),
            VerticalAlignment = VerticalAlignment.Center
        };
        _profileBadge = new Border
        {
            IsVisible = false,
            HorizontalAlignment = HorizontalAlignment.Center,
            Background = new SolidColorBrush(Color.FromArgb(180, 24, 28, 36)),
            BorderBrush = new SolidColorBrush(Color.Parse("#2B313D")),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(18),
            Padding = new Thickness(8, 5, 14, 5),
            Margin = new Thickness(0, 6, 0, 0),
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                Children =
                {
                    new Border
                    {
                        Width = 24,
                        Height = 24,
                        CornerRadius = new CornerRadius(12),
                        Background = accentBrush,
                        Child = _profileBadgeInitial
                    },
                    _profileBadgeName
                }
            }
        };

        _errorText = new TextBlock
        {
            Foreground = new SolidColorBrush(Color.Parse("#FCA5A5")),
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap,
            HorizontalAlignment = HorizontalAlignment.Center,
            MaxWidth = 460
        };
        var retryBtn = new Button { Content = "Retry", Classes = { "accent" }, Padding = new Thickness(14, 6) };
        retryBtn.Click += (_, _) => _ = RunStartupSequenceAsync();
        var closeBtn = new Button { Content = "Close", Padding = new Thickness(14, 6) };
        closeBtn.Click += (_, _) => Close();
        _errorPanel = new StackPanel
        {
            IsVisible = false,
            Spacing = 10,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 8, 0, 0),
            Children =
            {
                _errorText,
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Children = { retryBtn, closeBtn }
                }
            }
        };

        var loadingStack = new StackPanel
        {
            Spacing = 12,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        if (logoImage is not null) loadingStack.Children.Add(logoImage);
        loadingStack.Children.Add(new TextBlock
        {
            Text = "LaunchLess",
            FontSize = 22,
            FontWeight = FontWeight.SemiBold,
            Foreground = Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Center
        });
        loadingStack.Children.Add(spinnerRing);
        loadingStack.Children.Add(_loadingStatusText);
        loadingStack.Children.Add(_loadingBar);
        loadingStack.Children.Add(_loadingPercentText);
        loadingStack.Children.Add(_profileBadge);
        loadingStack.Children.Add(_errorPanel);

        _loadingLayer = new Grid { Children = { loadingStack } };

        // Multi-profile picker layer (hidden unless >1 profile and profiles.chooseAtStartup == "true")
        _chooseAtStartupBox = new CheckBox
        {
            Content = "Choose profile at startup",
            IsChecked = true,
            Foreground = new SolidColorBrush(Color.Parse("#CBD5E1")),
            FontSize = 13
        };
        var continueBtn = new Button
        {
            Content = "Continue",
            Classes = { "accent" },
            IsDefault = true,
            Padding = new Thickness(18, 8)
        };
        continueBtn.Click += (_, _) => ConfirmDynamicPickerSelection();

        _pickerLayer = new Border
        {
            IsVisible = false,
            Margin = new Thickness(28, 22),
            Background = new SolidColorBrush(Color.FromArgb(225, 22, 26, 33)),
            BorderBrush = new SolidColorBrush(Color.Parse("#2B313D")),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(24, 20),
            Child = new StackPanel
            {
                Spacing = 12,
                Children =
                {
                    new TextBlock { Text = "Who is playing?", FontSize = 22, FontWeight = FontWeight.SemiBold, Foreground = Brushes.White },
                    new TextBlock { Text = "Select your local LaunchLess profile", FontSize = 13, Foreground = new SolidColorBrush(Color.Parse("#94A3B8")) },
                    _list,
                    new DockPanel
                    {
                        Margin = new Thickness(0, 4, 0, 0),
                        Children =
                        {
                            _chooseAtStartupBox,
                            new Border
                            {
                                HorizontalAlignment = HorizontalAlignment.Right,
                                Child = continueBtn
                            }
                        }
                    }
                }
            }
        };

        Content = new Grid
        {
            Children = { ambientBackdrop, _loadingLayer, _pickerLayer }
        };
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        if (_startupHostMode)
        {
            _spinnerTimer.Start();
            _gamepad = ConsoleMultiGamepadPoller.TryOpen();
            if (_gamepad is not null) _gamepadTimer.Start();
            _ = RunStartupSequenceAsync();
            return;
        }

        _list.Focus();
        if (_consoleMode)
        {
            _gamepad = ConsoleMultiGamepadPoller.TryOpen();
            if (_gamepad is not null) _gamepadTimer.Start();
        }
    }

    private async Task RunStartupSequenceAsync()
    {
        if (_startupRequest is null || _desktop is null) return;

        var ct = _startupCts.Token;
        LinuxLibrarySession? session = null;
        LibraryWindow? destination = null;

        try
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (_errorPanel is not null) _errorPanel.IsVisible = false;
                if (_loadingLayer is not null) _loadingLayer.IsVisible = true;
                if (_pickerLayer is not null) _pickerLayer.IsVisible = false;
            });

            ReportProgress("Opening local profile…", 10);

            var paths = XdgPlatformPaths.Resolve();
            session = await LinuxLibrarySession.OpenOrActivateAsync(
                paths,
                _startupRequest,
                request => Dispatcher.UIThread.Post(() =>
                {
                    if (_desktop.MainWindow is LibraryWindow libWin)
                        libWin.ApplyActivation(request);
                }),
                ct);

            if (session is null)
            {
                // Activated an already-running LaunchLess instance — exit cleanly.
                _handedOff = true;
                Close();
                return;
            }

            await LibraryWindow.MigrateAlignedPreferencesAsync(session.Store, ct);
            var prefs = await session.Store.GetAllPreferencesAsync(ct);

            _reducedMotion = string.Equals(prefs.GetValueOrDefault("controller.reducedMotion"), "true", StringComparison.OrdinalIgnoreCase);

            // Apply saved UI language early so preload status & LibraryWindow start localized.
            var savedLang = prefs.GetValueOrDefault("ui.language");
            if (!string.IsNullOrWhiteSpace(savedLang))
                LocalizationService.SetLanguage(savedLang);

            var choosePref = prefs.GetValueOrDefault(LibraryStore.ChooseProfileAtStartupPreference)
                ?? prefs.GetValueOrDefault("startup.profilePicker");

            if (session.Store.Profiles is { } directory)
            {
                var profiles = await directory.GetProfilesAsync(ct);
                var activeId = await directory.GetActiveProfileIdAsync(ct);
                var activeProfile = profiles.FirstOrDefault(p => p.Id == activeId) ?? profiles.FirstOrDefault();

                if (ShouldShowProfilePicker(choosePref, profiles.Count))
                {
                    var chosen = await PromptDynamicProfileAsync(profiles, activeId, ct);
                    if (ct.IsCancellationRequested)
                    {
                        session.Dispose();
                        return;
                    }
                    if (_chooseAtStartupBox is not null)
                    {
                        var keepAsking = _chooseAtStartupBox.IsChecked == true;
                        await session.Store.SetPreferenceAsync(
                            LibraryStore.ChooseProfileAtStartupPreference,
                            keepAsking ? "true" : "false",
                            ct);
                    }
                    if (chosen is not null && !string.Equals(chosen.Id, activeId, StringComparison.Ordinal))
                    {
                        activeProfile = chosen;
                        await session.SwitchProfileAsync(chosen.Id, ct);
                        prefs = await session.Store.GetAllPreferencesAsync(ct);
                    }
                }

                if (activeProfile is not null)
                    ShowProfileBadge(activeProfile.Name);
            }

            ReportProgress("Preparing library and services…", 28);

            destination = new LibraryWindow(_startupRequest, _disablePlugins, deferStartupLoad: true);
            await destination.PrepareForStartupAsync(session, paths, prefs, ReportProgress, ct);
            if (ct.IsCancellationRequested)
            {
                destination.AbortDeferredStartup();
                return;
            }

            ReportProgress("Ready", 100);
            _handedOff = true;

            // Hand off as main window before closing splash so Avalonia Desktop lifetime stays alive.
            _desktop.MainWindow = destination;

            var startConsole = _startupRequest.ConsoleMode == true
                || (string.Equals(prefs.GetValueOrDefault("controller.startup"), "true", StringComparison.OrdinalIgnoreCase)
                    && _startupRequest.ConsoleMode != false);

            if (startConsole)
            {
                await destination.EnterUnifiedConsoleModeAsync();
            }
            else
            {
                if (_startupRequest.Minimized)
                    destination.WindowState = WindowState.Minimized;
                destination.Show();
                destination.Activate();
            }

            Close();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (destination is not null) destination.AbortDeferredStartup();
            else session?.Dispose();
        }
        catch (Exception ex)
        {
            AppDiagnosticsLog.Warning("StartupProfileWindow", "Startup preload failed.", ex);
            if (destination is not null) destination.AbortDeferredStartup();
            else session?.Dispose();
            Dispatcher.UIThread.Post(() =>
            {
                if (_errorText is not null) _errorText.Text = $"Could not start LaunchLess: {ex.Message}";
                if (_errorPanel is not null) _errorPanel.IsVisible = true;
                if (_loadingStatusText is not null) _loadingStatusText.Text = "Startup failed";
            });
        }
    }

    private void ReportProgress(string status, double percent)
    {
        var clamped = Math.Clamp(percent, 0, 100);
        Dispatcher.UIThread.Post(() =>
        {
            if (_loadingStatusText is not null) _loadingStatusText.Text = status;
            if (_loadingBar is not null) _loadingBar.Value = clamped;
            if (_loadingPercentText is not null) _loadingPercentText.Text = $"{Math.Round(clamped)}%";
        });
    }

    private void ShowProfileBadge(string name)
    {
        var trimmed = string.IsNullOrWhiteSpace(name) ? "Player" : name.Trim();
        Dispatcher.UIThread.Post(() =>
        {
            if (_profileBadgeName is not null) _profileBadgeName.Text = trimmed;
            if (_profileBadgeInitial is not null) _profileBadgeInitial.Text = char.ToUpperInvariant(trimmed[0]).ToString();
            if (_profileBadge is not null) _profileBadge.IsVisible = true;
        });
    }

    private Task<LocalProfileInfo?> PromptDynamicProfileAsync(IReadOnlyList<LocalProfileInfo> profiles, string activeId, CancellationToken ct)
    {
        _dynamicProfiles = profiles;
        _pickerTcs = new TaskCompletionSource<LocalProfileInfo?>(TaskCreationOptions.RunContinuationsAsynchronously);
        ct.Register(() => _pickerTcs?.TrySetCanceled(ct));

        Dispatcher.UIThread.Post(() =>
        {
            _list.ItemsSource = profiles.Select(p => $"{p.Name}{(p.Id == activeId ? " (Last used)" : "")}").ToArray();
            var activeIdx = 0;
            for (var i = 0; i < profiles.Count; i++)
                if (profiles[i].Id == activeId) { activeIdx = i; break; }
            _list.SelectedIndex = activeIdx;
            if (_loadingLayer is not null) _loadingLayer.IsVisible = false;
            if (_pickerLayer is not null) _pickerLayer.IsVisible = true;
            _list.Focus();
        });

        return _pickerTcs.Task;
    }

    private void ConfirmDynamicPickerSelection()
    {
        var idx = _list.SelectedIndex;
        LocalProfileInfo? picked = idx >= 0 && idx < _dynamicProfiles.Count ? _dynamicProfiles[idx] : _dynamicProfiles.FirstOrDefault();
        if (_pickerLayer is not null) _pickerLayer.IsVisible = false;
        if (_loadingLayer is not null) _loadingLayer.IsVisible = true;
        _pickerTcs?.TrySetResult(picked);
    }

    protected override void OnClosed(EventArgs e)
    {
        _spinnerTimer.Stop();
        _gamepadTimer.Stop();
        _gamepad?.Dispose();
        _gamepad = null;
        if (_startupHostMode && !_handedOff)
        {
            try { _startupCts.Cancel(); } catch { }
            _pickerTcs?.TrySetCanceled();
        }
        _startupCts.Dispose();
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
        if (_startupHostMode && _pickerLayer?.IsVisible != true) return;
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
        if (_startupHostMode)
        {
            ConfirmDynamicPickerSelection();
            return;
        }
        var idx = _list.SelectedIndex;
        if (idx >= 0 && idx < _profiles.Count)
            SelectedProfile = _profiles[idx];
        Close(SelectedProfile);
    }

    internal void HandleGamepad(GamepadNavigationAction action)
    {
        var count = _startupHostMode ? _dynamicProfiles.Count : _profiles.Count;
        if (count == 0) return;
        switch (action)
        {
            case GamepadNavigationAction.Up when _list.SelectedIndex > 0: _list.SelectedIndex--; break;
            case GamepadNavigationAction.Down when _list.SelectedIndex < count - 1: _list.SelectedIndex++; break;
            case GamepadNavigationAction.Play: ConfirmSelection(); break;
            case GamepadNavigationAction.Back:
                if (_startupHostMode) ConfirmDynamicPickerSelection();
                else Close(null);
                break;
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

using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;
using LaunchLess.Platform.Linux;
using System.Runtime.Versioning;

namespace LaunchLess.App.Avalonia;

internal sealed record CompatibilitySelection(LinuxGameRuntime Runtime, bool UpdateDefaultProton);

[SupportedOSPlatform("linux")]
internal sealed partial class CompatibilityWindow : Window
{
    private sealed record Choice<T>(T Value, string Label)
    {
        public override string ToString() => Label;
    }

    private readonly Func<string?, string> _resolvePrefix;
    private readonly ProtonReleaseInstaller _installer;
    private readonly ComboBox _versions;
    private readonly List<Choice<string?>> _protonChoices;
    private readonly Control[] _gamepadStops;
    private readonly CancellationTokenSource _closing = new();
    private bool _installing;
    private bool _closed;

    public CompatibilityWindow(LinuxGameRuntime current, IReadOnlyList<ProtonInstallation> proton, Func<string?, string> resolvePrefix,
        ProtonReleaseInstaller installer)
    {
        _resolvePrefix = resolvePrefix;
        _installer = installer;
        AvaloniaXamlLoader.Load(this);
        Choice<LinuxRuntimeKind>[] modes =
        [
            new(LinuxRuntimeKind.Auto, "Automatic"), new(LinuxRuntimeKind.Native, "Native Linux"),
            new(LinuxRuntimeKind.Proton, "Windows with Proton")
        ];
        var runtime = Control<ComboBox>("RuntimeKindBox");
        runtime.ItemsSource = modes;
        runtime.SelectedItem = modes.FirstOrDefault(mode => mode.Value == current.Kind) ?? modes[0];

        _protonChoices = [new(null, "Default Proton version")];
        _protonChoices.AddRange(proton.Select(version => new Choice<string?>(version.Id, version.Id)));
        if (current.ProtonRuntimeId is { } id && _protonChoices.All(version => version.Value != id))
            _protonChoices.Add(new(id, $"{id} (unavailable)"));
        _versions = Control<ComboBox>("ProtonBox");
        SetProtonChoices(current.ProtonRuntimeId);

        Control<TextBox>("PrefixBox").Text = current.WinePrefixPath;
        Control<CheckBox>("GameModeBox").IsChecked = current.UseGameMode == true;
        var mangoHud = Control<ComboBox>("MangoHudBox");
        Choice<bool?>[] hudChoices = [new(null, "MangoHud · Use profile setting"), new(true, "MangoHud · On"), new(false, "MangoHud · Off")];
        mangoHud.ItemsSource = hudChoices;
        mangoHud.SelectedItem = hudChoices.First(choice => choice.Value == current.UseMangoHud);
        Control<CheckBox>("DedicatedGpuBox").IsChecked = current.PreferDedicatedGpu == true;
        Control<CheckBox>("GamescopeBox").IsChecked = current.UseGamescope == true;
        Control<TextBox>("GamescopeArgsBox").Text = current.GamescopeArgs;
        Control<TextBox>("EnvironmentBox").Text = string.Join('\n', (current.EnvironmentOverrides ?? []).Select(entry => $"{entry.Key}={entry.Value}"));
        _gamepadStops = [runtime, _versions, Control<CheckBox>("DefaultProtonBox"), Control<Button>("InstallProtonButton"),
            Control<CheckBox>("GameModeBox"), mangoHud,
            Control<CheckBox>("DedicatedGpuBox"), Control<CheckBox>("GamescopeBox"), Control<Button>("SaveButton"), Control<Button>("CancelButton")];
        Opened += (_, _) => runtime.Focus();
    }

    private void OpenPrefixClicked(object? sender, RoutedEventArgs e)
    {
        try
        {
            var prefix = _resolvePrefix(Control<TextBox>("PrefixBox").Text?.Trim());
            var mgr = new WinePrefixManager(new LinuxGameLauncher());
            if (!mgr.OpenDriveC(prefix))
                Control<TextBlock>("ErrorText").Text = "Prefix folder does not exist yet (launch the game once to create it).";
        }
        catch (Exception ex) { Control<TextBlock>("ErrorText").Text = ex.Message; }
    }

    private void WinecfgClicked(object? sender, RoutedEventArgs e) => LaunchPrefixTool("winecfg");
    private void WinetricksClicked(object? sender, RoutedEventArgs e) => LaunchPrefixTool("winetricks");

    private void LaunchPrefixTool(string tool)
    {
        try
        {
            var prefix = _resolvePrefix(Control<TextBox>("PrefixBox").Text?.Trim());
            var mgr = new WinePrefixManager(new LinuxGameLauncher());
            var start = mgr.PreparePrefixTool(prefix, tool);
            System.Diagnostics.Process.Start(start);
        }
        catch (Exception ex) { Control<TextBlock>("ErrorText").Text = ex.Message; }
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        _closing.Cancel();
        _closing.Dispose();
        base.OnClosed(e);
    }

    internal void HandleGamepad(GamepadNavigationAction action)
    {
        var stops = _gamepadStops.Where(stop => stop.IsEnabled).ToArray();
        var index = Array.FindIndex(stops, stop => stop.IsKeyboardFocusWithin);
        if (action == GamepadNavigationAction.Back)
        {
            Close();
            return;
        }
        if (action is GamepadNavigationAction.Up or GamepadNavigationAction.Down || index < 0)
        {
            var step = action == GamepadNavigationAction.Up ? -1 : 1;
            stops[Math.Clamp(index + step, 0, stops.Length - 1)].Focus(NavigationMethod.Directional);
            return;
        }

        switch (stops[index])
        {
            case ComboBox choices when action is GamepadNavigationAction.Left or GamepadNavigationAction.Right:
                choices.SelectedIndex = Math.Clamp(choices.SelectedIndex + (action == GamepadNavigationAction.Left ? -1 : 1), 0, choices.ItemCount - 1);
                break;
            case CheckBox toggle when action == GamepadNavigationAction.Play:
                toggle.IsChecked = toggle.IsChecked != true;
                break;
            case Button button when action == GamepadNavigationAction.Play:
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                break;
        }
    }

    private void SaveClicked(object? sender, RoutedEventArgs e)
    {
        if (_installing) return;
        try
        {
            var kind = ((Choice<LinuxRuntimeKind>)Control<ComboBox>("RuntimeKindBox").SelectedItem!).Value;
            var proton = ((Choice<string?>)Control<ComboBox>("ProtonBox").SelectedItem!).Value;
            var prefix = Control<TextBox>("PrefixBox").Text?.Trim();
            _resolvePrefix(prefix);
            var args = Control<TextBox>("GamescopeArgsBox").Text ?? "";
            if (LaunchArguments.Tokenize(args).Contains("--", StringComparer.Ordinal))
                throw new ArgumentException("Gamescope options cannot set a separate command.");

            var mangoHud = ((Choice<bool?>)Control<ComboBox>("MangoHudBox").SelectedItem!).Value;
            var configuration = new LinuxGameRuntime(kind, proton, prefix,
                Control<CheckBox>("GameModeBox").IsChecked, mangoHud,
                Control<CheckBox>("GamescopeBox").IsChecked, args, Control<CheckBox>("DedicatedGpuBox").IsChecked,
                ReadEnvironment(Control<TextBox>("EnvironmentBox").Text ?? ""));
            configuration.GetValidatedEnvironment();
            Close(new CompatibilitySelection(configuration, Control<CheckBox>("DefaultProtonBox").IsChecked == true));
        }
        catch (ArgumentException error) { Control<TextBlock>("ErrorText").Text = error.Message; }
    }

    private async void InstallProtonClicked(object? sender, RoutedEventArgs e)
    {
        if (_closed || _installing) return;
        _installing = true;
        var install = Control<Button>("InstallProtonButton");
        var save = Control<Button>("SaveButton");
        install.IsEnabled = save.IsEnabled = false;
        var status = Control<TextBlock>("ErrorText");
        var progress = new Progress<string>(message => { if (_installing && !_closed) status.Text = message; });
        try
        {
            var proton = await _installer.InstallLatestAsync(progress, _closing.Token);
            if (_closed) return;
            _protonChoices.RemoveAll(option => option.Value == proton.Id);
            _protonChoices.Add(new(proton.Id, proton.Id));
            SetProtonChoices(proton.Id);
            status.Text = $"Installed {proton.Id}.";
        }
        catch (OperationCanceledException) when (_closed) { }
        catch (Exception error) when (error is IOException or HttpRequestException or UnauthorizedAccessException
            or OperationCanceledException or InvalidOperationException or PlatformNotSupportedException or System.Text.Json.JsonException)
        {
            if (!_closed) status.Text = $"Could not install GE-Proton. {error.Message}";
        }
        finally
        {
            _installing = false;
            if (!_closed) install.IsEnabled = save.IsEnabled = true;
        }
    }

    private void SetProtonChoices(string? selected)
    {
        _versions.ItemsSource = _protonChoices.ToArray();
        _versions.SelectedItem = _protonChoices.First(choice => choice.Value == selected);
    }

    private static List<GameLaunchEnvironmentEntry> ReadEnvironment(string environment)
    {
        var entries = new List<GameLaunchEnvironmentEntry>();
        foreach (var line in environment.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var separator = line.IndexOf('=');
            if (separator <= 0) throw new ArgumentException("Enter one NAME=value setting per line.");
            entries.Add(new(line[..separator].Trim(), line[(separator + 1)..]));
        }
        return entries;
    }

    private void CancelClicked(object? sender, RoutedEventArgs e) => Close();
    private T Control<T>(string name) where T : Control => this.FindControl<T>(name)!;
}

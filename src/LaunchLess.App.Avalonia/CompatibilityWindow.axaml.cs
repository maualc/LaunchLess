using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

internal sealed partial class CompatibilityWindow : Window
{
    private sealed record Choice<T>(T Value, string Label)
    {
        public override string ToString() => Label;
    }

    private readonly Func<string?, string> _resolvePrefix;
    private readonly Control[] _gamepadStops;

    public CompatibilityWindow(LinuxGameRuntime current, IReadOnlyList<ProtonInstallation> proton, Func<string?, string> resolvePrefix)
    {
        _resolvePrefix = resolvePrefix;
        AvaloniaXamlLoader.Load(this);
        Choice<LinuxRuntimeKind>[] modes =
        [
            new(LinuxRuntimeKind.Auto, "Automatic"), new(LinuxRuntimeKind.Native, "Native Linux"),
            new(LinuxRuntimeKind.Proton, "Windows with Proton")
        ];
        var runtime = Control<ComboBox>("RuntimeKindBox");
        runtime.ItemsSource = modes;
        runtime.SelectedItem = modes.FirstOrDefault(mode => mode.Value == current.Kind) ?? modes[0];

        var versions = new List<Choice<string?>> { new(null, "Default Proton version") };
        versions.AddRange(proton.Select(version => new Choice<string?>(version.Id, version.Id)));
        if (current.ProtonRuntimeId is { } id && versions.All(version => version.Value != id))
            versions.Add(new(id, $"{id} (unavailable)"));
        var runtimeVersion = Control<ComboBox>("ProtonBox");
        runtimeVersion.ItemsSource = versions;
        runtimeVersion.SelectedItem = versions.First(version => version.Value == current.ProtonRuntimeId);

        Control<TextBox>("PrefixBox").Text = current.WinePrefixPath;
        Control<CheckBox>("GameModeBox").IsChecked = current.UseGameMode == true;
        Control<CheckBox>("MangoHudBox").IsChecked = current.UseMangoHud == true;
        Control<CheckBox>("DedicatedGpuBox").IsChecked = current.PreferDedicatedGpu == true;
        Control<CheckBox>("GamescopeBox").IsChecked = current.UseGamescope == true;
        Control<TextBox>("GamescopeArgsBox").Text = current.GamescopeArgs;
        Control<TextBox>("EnvironmentBox").Text = string.Join('\n', (current.EnvironmentOverrides ?? []).Select(entry => $"{entry.Key}={entry.Value}"));
        _gamepadStops = [runtime, runtimeVersion, Control<CheckBox>("GameModeBox"), Control<CheckBox>("MangoHudBox"),
            Control<CheckBox>("DedicatedGpuBox"), Control<CheckBox>("GamescopeBox"), Control<Button>("SaveButton"), Control<Button>("CancelButton")];
        Opened += (_, _) => runtime.Focus();
    }

    internal void HandleGamepad(GamepadNavigationAction action)
    {
        var index = Array.FindIndex(_gamepadStops, stop => stop.IsKeyboardFocusWithin);
        if (action == GamepadNavigationAction.Back)
        {
            Close();
            return;
        }
        if (action is GamepadNavigationAction.Up or GamepadNavigationAction.Down || index < 0)
        {
            var step = action == GamepadNavigationAction.Up ? -1 : 1;
            _gamepadStops[Math.Clamp(index + step, 0, _gamepadStops.Length - 1)].Focus(NavigationMethod.Directional);
            return;
        }

        switch (_gamepadStops[index])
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
        try
        {
            var kind = ((Choice<LinuxRuntimeKind>)Control<ComboBox>("RuntimeKindBox").SelectedItem!).Value;
            var proton = ((Choice<string?>)Control<ComboBox>("ProtonBox").SelectedItem!).Value;
            var prefix = Control<TextBox>("PrefixBox").Text?.Trim();
            _resolvePrefix(prefix);
            var args = Control<TextBox>("GamescopeArgsBox").Text ?? "";
            if (LaunchArguments.Tokenize(args).Contains("--", StringComparer.Ordinal))
                throw new ArgumentException("Gamescope options cannot set a separate command.");

            var configuration = new LinuxGameRuntime(kind, proton, prefix,
                Control<CheckBox>("GameModeBox").IsChecked, Control<CheckBox>("MangoHudBox").IsChecked,
                Control<CheckBox>("GamescopeBox").IsChecked, args, Control<CheckBox>("DedicatedGpuBox").IsChecked,
                ReadEnvironment(Control<TextBox>("EnvironmentBox").Text ?? ""));
            configuration.GetValidatedEnvironment();
            Close(configuration);
        }
        catch (ArgumentException error) { Control<TextBlock>("ErrorText").Text = error.Message; }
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

using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using LaunchLess.Desktop.Models.Emulation;
using LaunchLess.Desktop.Services.Emulation;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

internal sealed record RomImportSelection(EmulatorProfile Emulator, EmulationSystemDefinition System, bool IncludeSubfolders);

internal sealed partial class EmulationImportWindow : Window
{
    private readonly ComboBox _emulators;
    private readonly ComboBox _systems;
    private readonly string? _detectedSystem;

    public EmulationImportWindow(IReadOnlyList<LinuxEmulatorOption> emulators, string? detectedSystem)
    {
        AvaloniaXamlLoader.Load(this);
        _detectedSystem = detectedSystem;
        _emulators = this.FindControl<ComboBox>("EmulatorBox")!;
        _systems = this.FindControl<ComboBox>("SystemBox")!;
        _emulators.ItemsSource = emulators;
        _emulators.SelectionChanged += (_, _) => UpdateSystems();
        _emulators.SelectedItem = emulators.FirstOrDefault(option => detectedSystem is not null && option.Systems.Contains(detectedSystem)) ?? emulators[0];
        Opened += (_, _) => _emulators.Focus();
    }

    private void UpdateSystems()
    {
        if (_emulators.SelectedItem is not LinuxEmulatorOption option) return;
        var choices = option.Systems.Select(EmulationSystemCatalog.FindByKey).OfType<EmulationSystemDefinition>().ToArray();
        _systems.ItemsSource = choices;
        _systems.SelectedItem = choices.FirstOrDefault(system => system.Key == _detectedSystem) ?? choices.FirstOrDefault();
    }

    private void ImportClicked(object? sender, RoutedEventArgs e)
    {
        if (_emulators.SelectedItem is LinuxEmulatorOption emulator && _systems.SelectedItem is EmulationSystemDefinition system)
            Close(new RomImportSelection(emulator.Profile, system, this.FindControl<CheckBox>("SubfoldersBox")!.IsChecked == true));
    }

    private void CancelClicked(object? sender, RoutedEventArgs e) => Close();
}

namespace LaunchLess.Desktop.Services.Emulation;

public sealed record ClassicButtonBinding(
    string ClassicButton,
    string XboxLabel,
    string PlayStationLabel,
    string KeyboardLabel);

public sealed record ClassicControllerMap(
    string SystemKey,
    string SystemDisplayName,
    IReadOnlyList<ClassicButtonBinding> Bindings);

/// <summary>
/// Reference mapping between classic console controls and the user's active Xbox / PlayStation / Keyboard layout.
/// Used inside the in-game emulation overlay pause screen.
/// </summary>
public static class ConsoleControllerMapCatalog
{
    private static readonly Dictionary<string, ClassicControllerMap> Maps = new(StringComparer.OrdinalIgnoreCase)
    {
        ["nes"] = new("nes", "NES", [
            new("Cruceta", "D-Pad / Stick Izq.", "Cruceta / Stick Izq.", "Flechas / WASD"),
            new("Botón A", "B", "○", "X"),
            new("Botón B", "A", "✕", "Z"),
            new("Start", "Menú (☰)", "Options", "Intro"),
            new("Select", "Vista (⧉)", "Create", "Shift Der.")
        ]),
        ["snes"] = new("snes", "Super Nintendo", [
            new("Cruceta", "D-Pad / Stick Izq.", "Cruceta / Stick Izq.", "Flechas"),
            new("B / A", "A / B", "✕ / ○", "Z / X"),
            new("Y / X", "X / Y", "□ / △", "A / S"),
            new("L / R", "LB / RB", "L1 / R1", "Q / W"),
            new("Start / Select", "Menú / Vista", "Options / Create", "Intro / Shift")
        ]),
        ["n64"] = new("n64", "Nintendo 64", [
            new("Stick Analógico", "Stick Izq.", "Stick Izq.", "WASD / Flechas"),
            new("A / B", "A / X", "✕ / □", "Z / X"),
            new("Botones C (↑↓←→)", "Stick Der.", "Stick Der.", "I / K / J / L"),
            new("Gatillo Z", "LT", "L2", "C / Ctrl"),
            new("L / R", "LB / RB", "L1 / R1", "Q / E"),
            new("Start", "Menú (☰)", "Options", "Intro")
        ]),
        ["gb"] = new("gb", "Game Boy / GBC", [
            new("Cruceta", "D-Pad / Stick Izq.", "Cruceta / Stick Izq.", "Flechas"),
            new("A / B", "B / A", "○ / ✕", "X / Z"),
            new("Start / Select", "Menú / Vista", "Options / Create", "Intro / Shift")
        ]),
        ["gba"] = new("gba", "Game Boy Advance", [
            new("Cruceta", "D-Pad / Stick Izq.", "Cruceta / Stick Izq.", "Flechas"),
            new("A / B", "B / A", "○ / ✕", "X / Z"),
            new("L / R", "LB / RB", "L1 / R1", "A / S"),
            new("Start / Select", "Menú / Vista", "Options / Create", "Intro / Shift")
        ]),
        ["nds"] = new("nds", "Nintendo DS", [
            new("Cruceta", "D-Pad / Stick Izq.", "Cruceta / Stick Izq.", "Flechas"),
            new("B / A / Y / X", "A / B / X / Y", "✕ / ○ / □ / △", "Z / X / A / S"),
            new("L / R", "LB / RB", "L1 / R1", "Q / W"),
            new("Pantalla táctil", "Ratón / Stick Der.", "Ratón / Touchpad", "Ratón")
        ]),
        ["megadrive"] = new("megadrive", "Mega Drive / Genesis", [
            new("Cruceta", "D-Pad / Stick Izq.", "Cruceta / Stick Izq.", "Flechas"),
            new("A / B / C", "X / A / B", "□ / ✕ / ○", "A / S / D"),
            new("X / Y / Z (6 botones)", "LB / Y / RB", "L1 / △ / R1", "Q / W / E"),
            new("Start", "Menú (☰)", "Options", "Intro")
        ]),
        ["ps1"] = new("ps1", "PlayStation", [
            new("Cruceta / Sticks", "D-Pad / Sticks", "Cruceta / Sticks", "Flechas / WASD"),
            new("✕ / ○ / □ / △", "A / B / X / Y", "✕ / ○ / □ / △", "Z / X / A / S"),
            new("L1 / R1 · L2 / R2", "LB / RB · LT / RT", "L1 / R1 · L2 / R2", "Q / E · 1 / 3"),
            new("Start / Select", "Menú / Vista", "Options / Create", "Intro / Shift")
        ]),
        ["ps2"] = new("ps2", "PlayStation 2", [
            new("Sticks Izq. / Der.", "Stick Izq. / Der.", "L3 / R3", "WASD / IJKL"),
            new("✕ / ○ / □ / △", "A / B / X / Y", "✕ / ○ / □ / △", "Z / X / A / S"),
            new("L1/R1 · L2/R2", "LB/RB · LT/RT", "L1/R1 · L2/R2", "Q/E · 1/3"),
            new("Start / Select", "Menú / Vista", "Options / Create", "Intro / Shift")
        ]),
        ["psp"] = new("psp", "PlayStation Portable", [
            new("Stick / Cruceta", "Stick Izq. / D-Pad", "Stick Izq. / Cruceta", "WASD / Flechas"),
            new("✕ / ○ / □ / △", "A / B / X / Y", "✕ / ○ / □ / △", "Z / X / A / S"),
            new("L / R", "LB / RB", "L1 / R1", "Q / W"),
            new("Start / Select", "Menú / Vista", "Options / Create", "Intro / Shift")
        ]),
        ["gamecube"] = new("gamecube", "GameCube", [
            new("Stick / C-Stick", "Stick Izq. / Der.", "Stick Izq. / Der.", "WASD / IJKL"),
            new("A / B / X / Y", "A / X / B / Y", "✕ / □ / ○ / △", "Z / X / C / V"),
            new("L / R / Z", "LT / RT / RB", "L2 / R2 / R1", "Q / E / R"),
            new("Start", "Menú (☰)", "Options", "Intro")
        ]),
        ["dreamcast"] = new("dreamcast", "Dreamcast", [
            new("Stick / Cruceta", "Stick Izq. / D-Pad", "Stick Izq. / Cruceta", "WASD / Flechas"),
            new("A / B / X / Y", "A / B / X / Y", "✕ / ○ / □ / △", "Z / X / A / S"),
            new("Gatillos L / R", "LT / RT", "L2 / R2", "Q / E"),
            new("Start", "Menú (☰)", "Options", "Intro")
        ]),
        ["arcade"] = new("arcade", "Arcade (MAME / FBNeo)", [
            new("Joystick", "Stick Izq. / D-Pad", "Stick Izq. / Cruceta", "Flechas"),
            new("Botones 1–4", "A / B / X / Y", "✕ / ○ / □ / △", "Ctrl / Alt / Espacio / Shift"),
            new("Botones 5–6", "LB / RB", "L1 / R1", "Z / X"),
            new("Insert Coin / Start", "Vista / Menú", "Create / Options", "5 / 1")
        ])
    };

    public static ClassicControllerMap GetForSystem(string? systemKey)
    {
        if (!string.IsNullOrWhiteSpace(systemKey))
        {
            if (Maps.TryGetValue(systemKey.Trim(), out var exact)) return exact;
            if (systemKey.Equals("gbc", StringComparison.OrdinalIgnoreCase)) return Maps["gb"];
            if (systemKey.Equals("neogeo", StringComparison.OrdinalIgnoreCase)) return Maps["arcade"];
            if (systemKey.Equals("segacd", StringComparison.OrdinalIgnoreCase) || systemKey.Equals("sega32x", StringComparison.OrdinalIgnoreCase))
                return Maps["megadrive"];
        }

        var display = EmulationSystemCatalog.FindByKey(systemKey)?.DisplayName ?? "Consola retro";
        return new ClassicControllerMap(systemKey ?? "generic", display,
        [
            new("Dirección", "D-Pad / Stick Izq.", "Cruceta / Stick Izq.", "Flechas / WASD"),
            new("Acción principal", "A / B / X / Y", "✕ / ○ / □ / △", "Z / X / A / S"),
            new("Botones superiores", "LB / RB · LT / RT", "L1 / R1 · L2 / R2", "Q / E · 1 / 3"),
            new("Pausa / Selección", "Menú / Vista", "Options / Create", "Intro / Esc")
        ]);
    }
}

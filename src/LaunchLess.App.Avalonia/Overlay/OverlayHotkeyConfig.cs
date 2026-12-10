using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using LaunchLess.Desktop.Infrastructure;

namespace LaunchLess.App.Avalonia.Overlay;

/// <summary>
/// Persists, validates, parses, and captures the configurable in-game overlay toggle hotkey (<c>overlay.hotkey</c>).
/// Shared by both <see cref="GameOverlayWindow"/> and <see cref="QuickMenuWindow"/>.
/// </summary>
public static class OverlayHotkeyConfig
{
    public const string PreferenceKey = "overlay.hotkey";
    public const string DefaultHotkey = "Shift+Tab";

    public static readonly IReadOnlyList<string> Presets =
    [
        "Shift+Tab",
        "Alt+Z",
        "F9",
        "Ctrl+Shift+O"
    ];

    public static async Task<string> LoadAsync(LibraryStore? store, CancellationToken ct = default)
    {
        if (store is null) return DefaultHotkey;
        try
        {
            var saved = await store.GetPreferenceAsync(PreferenceKey, ct).ConfigureAwait(false);
            return Normalize(saved);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return DefaultHotkey; }
    }

    public static async Task<string> SaveAsync(LibraryStore? store, string? hotkey, CancellationToken ct = default)
    {
        var normalized = Normalize(hotkey);
        if (store is not null)
            await store.SetPreferenceAsync(PreferenceKey, normalized, ct).ConfigureAwait(false);
        return normalized;
    }

    public static string Normalize(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return DefaultHotkey;
        var tokens = raw.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length == 0) return DefaultHotkey;

        var ctrl = false;
        var alt = false;
        var shift = false;
        string? mainKey = null;

        foreach (var token in tokens)
        {
            if (token.Equals("Ctrl", StringComparison.OrdinalIgnoreCase)
                || token.Equals("Control", StringComparison.OrdinalIgnoreCase))
            {
                ctrl = true;
            }
            else if (token.Equals("Alt", StringComparison.OrdinalIgnoreCase))
            {
                alt = true;
            }
            else if (token.Equals("Shift", StringComparison.OrdinalIgnoreCase))
            {
                shift = true;
            }
            else if (mainKey is null && TryParseKeyName(token, out var parsed))
            {
                mainKey = FormatKeyName(parsed);
            }
            else
            {
                return DefaultHotkey;
            }
        }

        if (mainKey is null) return DefaultHotkey;
        if (!TryParseKeyName(mainKey, out var keyEnum)) return DefaultHotkey;
        if (!IsAllowedCombination(ctrl, alt, shift, keyEnum)) return DefaultHotkey;

        return FormatCombination(ctrl, alt, shift, keyEnum);
    }

    public static bool TryFormatKeyEvent(KeyEventArgs e, out string formatted)
    {
        formatted = DefaultHotkey;
        if (IsModifierKey(e.Key) || e.Key is Key.None or Key.Escape)
            return false;

        var ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        var alt = e.KeyModifiers.HasFlag(KeyModifiers.Alt);
        var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);

        if (!IsAllowedCombination(ctrl, alt, shift, e.Key))
            return false;

        formatted = FormatCombination(ctrl, alt, shift, e.Key);
        return true;
    }

    public static bool Matches(KeyEventArgs e, string? hotkey)
    {
        if (IsModifierKey(e.Key) || e.Key == Key.None) return false;
        var normalized = Normalize(hotkey);
        return TryFormatKeyEvent(e, out var pressed)
            && string.Equals(pressed, normalized, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsModifierKey(Key key) => key is
        Key.LeftCtrl or Key.RightCtrl or
        Key.LeftAlt or Key.RightAlt or
        Key.LeftShift or Key.RightShift or
        Key.LWin or Key.RWin;

    private static bool IsAllowedCombination(bool ctrl, bool alt, bool shift, Key key)
    {
        if (IsModifierKey(key) || key is Key.None or Key.Escape) return false;
        // Never allow Alt+F4 or Ctrl+Alt+Delete
        if (alt && key == Key.F4) return false;
        if (ctrl && alt && key == Key.Delete) return false;

        var isFunctionKey = key is >= Key.F1 and <= Key.F12;
        var hasModifier = ctrl || alt || shift;

        // Function keys can be bound solo or with modifiers; other keys require at least one modifier
        if (!isFunctionKey && !hasModifier) return false;

        return isFunctionKey
            || key is Key.Tab or Key.OemTilde or Key.Insert or Key.Home or Key.End or Key.PageUp or Key.PageDown
            || (key is >= Key.A and <= Key.Z)
            || (key is >= Key.D0 and <= Key.D9);
    }

    private static string FormatCombination(bool ctrl, bool alt, bool shift, Key key)
    {
        var parts = new List<string>(4);
        if (ctrl) parts.Add("Ctrl");
        if (alt) parts.Add("Alt");
        if (shift) parts.Add("Shift");
        parts.Add(FormatKeyName(key));
        return string.Join('+', parts);
    }

    private static string FormatKeyName(Key key) => key switch
    {
        >= Key.D0 and <= Key.D9 => ((int)(key - Key.D0)).ToString(),
        Key.OemTilde => "`",
        _ => key.ToString()
    };

    private static bool TryParseKeyName(string token, out Key key)
    {
        if (token == "`")
        {
            key = Key.OemTilde;
            return true;
        }
        if (token.Length == 1 && token[0] is >= '0' and <= '9')
        {
            key = Key.D0 + (token[0] - '0');
            return true;
        }
        return Enum.TryParse(token, ignoreCase: true, out key);
    }
}

/// <summary>
/// Visually integrated Avalonia overlay hotkey selector with presets (<c>Shift+Tab</c>, <c>Alt+Z</c>,
/// <c>F9</c>, <c>Ctrl+Shift+O</c>) and an interactive custom key-capture rebinding button.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class OverlayHotkeyPicker : UserControl
{
    private readonly LibraryStore? _store;
    private readonly ComboBox _presetBox;
    private readonly Button _captureButton;
    private readonly TextBlock _activeBadgeText;
    private readonly TextBlock _hintText;
    private readonly List<string> _options = [];
    private string _currentHotkey = OverlayHotkeyConfig.DefaultHotkey;
    private bool _capturing;
    private bool _syncing;

    public OverlayHotkeyPicker(LibraryStore? store, bool compact = false)
    {
        _store = store;

        _presetBox = new ComboBox
        {
            MinWidth = compact ? 140 : 170,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        _presetBox.SelectionChanged += async (_, _) =>
        {
            if (_syncing || _presetBox.SelectedItem is not string selected) return;
            await ApplyHotkeyAsync(selected);
        };

        _captureButton = new Button
        {
            Content = "Rebind key…",
            Padding = new Thickness(12, 6)
        };
        _captureButton.Click += (_, _) => ToggleCapture();

        _activeBadgeText = new TextBlock
        {
            Text = _currentHotkey,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };

        var badge = new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 4),
            BorderThickness = new Thickness(1),
            Child = _activeBadgeText
        };
        badge[!Border.BackgroundProperty] = this.GetResourceObservable("SurfaceBrush").ToBinding();
        badge[!Border.BorderBrushProperty] = this.GetResourceObservable("LineBrush").ToBinding();

        _hintText = new TextBlock
        {
            Text = "Press Rebind and hold modifiers + key (or F1–F12). Esc cancels.",
            Classes = { "caption" },
            TextWrapping = TextWrapping.Wrap,
            IsVisible = !compact
        };

        var row = new WrapPanel
        {
            ItemSpacing = 8,
            LineSpacing = 8,
            Children = { _presetBox, _captureButton, badge }
        };

        var stack = new StackPanel
        {
            Spacing = 6,
            Children = { row, _hintText }
        };

        Content = stack;
        RebuildOptions(_currentHotkey);
        AddHandler(KeyDownEvent, OnCaptureKeyDown, global::Avalonia.Interactivity.RoutingStrategies.Tunnel);
    }

    public string CurrentHotkey => _currentHotkey;
    public bool IsCapturing => _capturing;
    public ComboBox PresetComboBox => _presetBox;
    public Button CaptureButton => _captureButton;

    public event Action<string>? HotkeyChanged;
    public event Action<string>? StatusChanged;

    public async Task LoadAsync(CancellationToken ct = default)
    {
        var loaded = await OverlayHotkeyConfig.LoadAsync(_store, ct);
        RebuildOptions(loaded);
    }

    private void ToggleCapture()
    {
        if (_capturing)
        {
            CancelCapture("Key capture cancelled.");
            return;
        }

        _capturing = true;
        _captureButton.Content = "Press keys… (Esc cancels)";
        _captureButton.Classes.Add("accent");
        _captureButton.Focus();
        StatusChanged?.Invoke("Press your desired overlay shortcut (e.g. Shift+Tab, Alt+Z, F9, Ctrl+Shift+O).");
    }

    private void CancelCapture(string? status = null)
    {
        _capturing = false;
        _captureButton.Content = "Rebind key…";
        _captureButton.Classes.Remove("accent");
        if (!string.IsNullOrWhiteSpace(status))
            StatusChanged?.Invoke(status);
    }

    private async void OnCaptureKeyDown(object? sender, KeyEventArgs e)
    {
        if (!_capturing) return;

        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            CancelCapture("Key capture cancelled.");
            return;
        }

        if (OverlayHotkeyConfig.IsModifierKey(e.Key))
        {
            e.Handled = true;
            return;
        }

        e.Handled = true;
        if (!OverlayHotkeyConfig.TryFormatKeyEvent(e, out var formatted))
        {
            StatusChanged?.Invoke("Use F1–F12 or a modifier (Ctrl/Alt/Shift) + key. Alt+F4 is reserved.");
            return;
        }

        CancelCapture();
        await ApplyHotkeyAsync(formatted);
    }

    private async Task ApplyHotkeyAsync(string rawHotkey)
    {
        try
        {
            var saved = await OverlayHotkeyConfig.SaveAsync(_store, rawHotkey);
            RebuildOptions(saved);
            HotkeyChanged?.Invoke(saved);
            StatusChanged?.Invoke($"Overlay hotkey set to {saved}.");
        }
        catch (Exception ex)
        {
            StatusChanged?.Invoke($"Could not save overlay hotkey: {ex.Message}");
        }
    }

    private void RebuildOptions(string active)
    {
        _syncing = true;
        try
        {
            _currentHotkey = OverlayHotkeyConfig.Normalize(active);
            _options.Clear();
            foreach (var preset in OverlayHotkeyConfig.Presets)
                _options.Add(preset);
            if (!_options.Contains(_currentHotkey, StringComparer.OrdinalIgnoreCase))
                _options.Add(_currentHotkey);

            _presetBox.ItemsSource = _options.ToArray();
            _presetBox.SelectedItem = _options.FirstOrDefault(o => string.Equals(o, _currentHotkey, StringComparison.OrdinalIgnoreCase)) ?? _options[0];
            _activeBadgeText.Text = _currentHotkey;
        }
        finally
        {
            _syncing = false;
        }
    }
}

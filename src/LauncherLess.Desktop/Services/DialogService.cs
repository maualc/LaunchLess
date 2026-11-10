using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace LauncherLess.Desktop.Services;

public enum AppDialogResult { OK, Cancel, Yes, No, Replace, Merge }
public enum AppDialogButtons { OK, OKCancel, YesNo, YesNoCancel, ReplaceMergeCancel }
public enum AppDialogKind { None, Information, Warning, Question, Error }

public static class DialogService
{
    public static AppDialogResult Show(Window owner, string message) => Show(owner, message, "LauncherLess");
    public static AppDialogResult Show(Window owner, string message, string caption) => Show(owner, message, caption, AppDialogButtons.OK);
    public static AppDialogResult Show(Window owner, string message, string caption, AppDialogButtons buttons) => Show(owner, message, caption, buttons, AppDialogKind.None);
    public static AppDialogResult Show(string message, string caption, AppDialogButtons buttons, AppDialogKind kind) => Show(Application.Current?.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive), message, caption, buttons, kind);

    public static AppDialogResult Show(Window? owner, string message, string caption, AppDialogButtons buttons, AppDialogKind kind)
    {
        var previousFocus = Keyboard.FocusedElement;
        var dialog = CreateWindow(owner, message, caption, buttons, kind);
        try { dialog.ShowDialog(); return dialog.Result; }
        finally { if (previousFocus is IInputElement input && owner?.IsVisible == true) Keyboard.Focus(input); }
    }

    public static bool Confirm(Window owner, string message, string caption, string action, AppDialogKind kind = AppDialogKind.Warning)
    {
        var previousFocus = Keyboard.FocusedElement;
        var dialog = new AppDialogWindow(owner, message, caption, AppDialogButtons.OKCancel, kind, action);
        try { dialog.ShowDialog(); return dialog.Result == AppDialogResult.OK; }
        finally { if (previousFocus is IInputElement input && owner.IsVisible) Keyboard.Focus(input); }
    }

    internal static AppDialogWindow CreateWindow(Window? owner, string message, string caption, AppDialogButtons buttons, AppDialogKind kind) =>
        new(owner, message, caption, buttons, kind);
}

internal sealed class AppDialogWindow : Window
{
    internal AppDialogResult Result { get; private set; }

    internal AppDialogWindow(Window? owner, string message, string caption, AppDialogButtons buttons, AppDialogKind kind, string? confirmLabel = null)
    {
        Result = buttons == AppDialogButtons.OK ? AppDialogResult.OK : buttons == AppDialogButtons.YesNo ? AppDialogResult.No : AppDialogResult.Cancel;
        Title = LocalizationService.Translate(caption);
        if (owner is { IsVisible: true }) Owner = owner;
        WindowStartupLocation = Owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false; ResizeMode = ResizeMode.CanResizeWithGrip; WindowStyle = WindowStyle.None;
        var area = SystemParameters.WorkArea;
        Width = Math.Min(560, area.Width); Height = Math.Min(390, area.Height);
        MinWidth = Math.Min(360, Width); MinHeight = Math.Min(250, Height);
        MaxWidth = area.Width; MaxHeight = area.Height;
        SetResourceReference(BackgroundProperty, "CanvasBrush"); SetResourceReference(ForegroundProperty, "TextBrush");
        var root = new Grid { Margin = new Thickness(24) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
        var close = new Button { Content = "×", Width = 38, Height = 32, ToolTip = LocalizationService.Translate("Cerrar ventana") };
        AutomationProperties.SetName(close, LocalizationService.Translate("Cerrar ventana"));
        close.SetResourceReference(StyleProperty, "CloseWindowButton");
        close.Click += (_, _) => Close();
        DockPanel.SetDock(close, Dock.Right); header.Children.Add(close);
        header.Children.Add(new TextBlock { Text = Title, FontSize = 23, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center });
        header.MouseLeftButtonDown += (_, e) => { if (e.ButtonState == MouseButtonState.Pressed && e.OriginalSource is not Button) DragMove(); };
        root.Children.Add(header);
        var text = new TextBlock { Text = LocalizationService.Translate(message), TextWrapping = TextWrapping.Wrap, FontSize = 15, Margin = new Thickness(0, 0, 0, 12) };
        if (kind is AppDialogKind.Error or AppDialogKind.Warning) text.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        AutomationProperties.SetLiveSetting(text, AutomationLiveSetting.Polite);
        var scroll = new ScrollViewer { Content = text, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        Grid.SetRow(scroll, 1); root.Children.Add(scroll);
        var footer = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        Grid.SetRow(footer, 2); root.Children.Add(footer);
        var actions = buttons switch
        {
            AppDialogButtons.OK => new[] { ("Aceptar", AppDialogResult.OK) },
            AppDialogButtons.OKCancel => new[] { ("Cancelar", AppDialogResult.Cancel), ("Aceptar", AppDialogResult.OK) },
            AppDialogButtons.YesNo => new[] { ("No", AppDialogResult.No), ("Sí", AppDialogResult.Yes) },
            AppDialogButtons.YesNoCancel => new[] { ("Cancelar", AppDialogResult.Cancel), ("No", AppDialogResult.No), ("Sí", AppDialogResult.Yes) },
            _ => new[] { ("Cancelar", AppDialogResult.Cancel), ("Combinar", AppDialogResult.Merge), ("Reemplazar", AppDialogResult.Replace) }
        };
        Button? initial = null;
        foreach (var (label, result) in actions)
        {
            var button = new Button { Content = LocalizationService.Translate(result == AppDialogResult.OK && confirmLabel is not null ? confirmLabel : label), MinHeight = 38, MinWidth = 90, Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(6, 3, 0, 3), IsDefault = result == Result, IsCancel = result == Result && result is AppDialogResult.Cancel or AppDialogResult.No };
            button.SetResourceReference(StyleProperty, result == Result ? "SecondaryButton" : "PrimaryButton");
            button.Click += (_, _) => { Result = result; DialogResult = true; };
            footer.Children.Add(button);
            if (result == Result) initial = button;
        }
        Content = root;
        DesktopAccessibilityService.ApplyToSecondaryWindow(this, owner);
        Loaded += (_, _) => initial?.Focus();
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; Close(); } };
    }
}

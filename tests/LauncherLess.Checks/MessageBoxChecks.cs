using LauncherLess.Desktop.Services;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Shell;
using System.Windows.Threading;

internal static partial class Program
{
    private static int RunMessageBoxChecks()
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var xaml = File.ReadAllText("src/LauncherLess.Desktop/App.xaml");
        var start = xaml.IndexOf("<Application.Resources>", StringComparison.Ordinal) + "<Application.Resources>".Length;
        app.Resources = (ResourceDictionary)XamlReader.Parse(
            "<ResourceDictionary xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" xmlns:sys=\"clr-namespace:System;assembly=mscorlib\" xmlns:shell=\"clr-namespace:System.Windows.Shell;assembly=PresentationFramework\">"
            + xaml[start..xaml.IndexOf("</Application.Resources>", StringComparison.Ordinal)] + "</ResourceDictionary>");
        var owner = new Window { Width = 300, Height = 180, ShowInTaskbar = false, Content = new Button { Content = "Owner" } };
        owner.Show();
        DesktopAccessibilityService.Apply(owner, 150, true, true);
        try
        {
            foreach (var language in new[] { "en-US", "es-ES" })
            {
                LocalizationService.SetLanguage(language);
                VerifyDialog(AppDialogButtons.OK, AppDialogResult.OK, "Aceptar", false);
                VerifyDialog(AppDialogButtons.YesNo, AppDialogResult.No, "No", false);
                VerifyDialog(AppDialogButtons.ReplaceMergeCancel, AppDialogResult.Replace, "Reemplazar", false);
                VerifyDialog(AppDialogButtons.ReplaceMergeCancel, AppDialogResult.Cancel, "", true);
            }
            var browser = new Border();
            var popup = new Window { Owner = owner, Title = "Synthetic browser", Width = 400, Height = 300, ShowInTaskbar = false };
            popup.Content = browser;
            DialogWindowAppearance.UseTitleBar(popup);
            popup.Show(); popup.UpdateLayout();
            Check(ReferenceEquals(popup.Content, browser) && popup.Owner == owner,
                "The browser popup retains its original view inside an owned themed window");
            VerifyAndCloseFromTitleBar(popup);
            Check(!popup.IsVisible, "The browser popup close control closes only its own window");

            var prompt = new AppTextPromptWindow(owner, "Nickname", "Edit nickname", "Example", 40);
            prompt.ContentRendered += (_, _) => VerifyAndCloseFromTitleBar(prompt);
            Check(prompt.ShowDialog() != true && owner.IsVisible, "Closing the nickname prompt cancels input and keeps its owner open");

            var category = new LauncherLess.Desktop.DeleteCategoryConfirmationWindow("Synthetic") { Owner = owner };
            category.ContentRendered += (_, _) => VerifyAndCloseFromTitleBar(category);
            Check(category.ShowDialog() != true, "Closing a destructive confirmation from the title bar does not confirm it");
            Console.WriteLine($"PASS: {_checks} application dialog checks.");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        finally { owner.Close(); app.Shutdown(); }

        void VerifyDialog(AppDialogButtons buttons, AppDialogResult expected, string label, bool escape)
        {
            owner.Activate();
            Keyboard.Focus((Button)owner.Content);
            var previousFocus = Keyboard.FocusedElement;
            var observed = false;
            Button? lateButton = null;
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
            timer.Tick += (_, _) =>
            {
                var window = app.Windows.OfType<AppDialogWindow>().SingleOrDefault();
                if (window is null || !window.IsVisible) return;
                if (lateButton is null)
                {
                    lateButton = new Button { Content = "Late control" };
                    ((Grid)window.Content).Children.OfType<WrapPanel>().Single().Children.Add(lateButton);
                    window.UpdateLayout();
                    return;
                }
                if (!lateButton.IsLoaded) return;
                timer.Stop();
                var controls = Descendants(window).OfType<Button>().ToArray();
                Check(window.Owner == owner && window.Background is not null && controls.Length > 0,
                    "The application dialog uses its owner, theme and application controls");
                Check(controls.All(button => ReferenceEquals(button.FocusVisualStyle, ((Button)owner.Content).FocusVisualStyle)), "Dialog controls inherit reinforced focus: " + string.Join(", ", controls.Where(button => !ReferenceEquals(button.FocusVisualStyle, ((Button)owner.Content).FocusVisualStyle)).Select(button => button.Content)));
                var heading = Descendants(window).OfType<TextBlock>().Single(text => text.Text == "Synthetic dialog");
                DesktopAccessibilityService.Apply(owner, 125, false, true);
                Check(Math.Abs(heading.FontSize - 17.5) < .01, "A secondary window follows accessibility changes while it is open");
                DesktopAccessibilityService.Apply(owner, 150, true, true);
                if (buttons == AppDialogButtons.ReplaceMergeCancel)
                    Check(controls.Single(button => button.IsDefault).Content?.ToString() == LocalizationService.Translate("Cancelar"),
                        "Restoring a backup defaults to cancellation");
                observed = true;
                if (escape)
                {
                    var source = PresentationSource.FromVisual(window)!;
                    window.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.Escape) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
                }
                else
                    controls.Single(button => Equals(button.Content, LocalizationService.Translate(label))).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            };
            timer.Start();
            var result = DialogService.Show(owner, "A long synthetic message", "Synthetic dialog", buttons, AppDialogKind.Question);
            timer.Stop();
            Check(observed && result == expected, $"The themed dialog returns {expected} in {languageName()}");
            Check(previousFocus is not null && ReferenceEquals(Keyboard.FocusedElement, previousFocus),
                "Closing an application dialog restores the previous keyboard focus");
        }
        void VerifyAndCloseFromTitleBar(Window window)
        {
            var close = (Button)window.Template.FindName("DialogCloseButton", window);
            Check(WindowChrome.GetWindowChrome(window) is { GlassFrameThickness: { Top: 0 } }
                && WindowChrome.GetIsHitTestVisibleInChrome(close)
                && close.TranslatePoint(new Point(), window).Y < ((FrameworkElement)window.Content).TranslatePoint(new Point(), window).Y,
                "The close button is clickable in the themed title bar above the content");
            ((RoutedCommand)close.Command).Execute(null, close);
        }
        static string languageName() => LocalizationService.CurrentCode;
    }
}

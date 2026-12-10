using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LaunchLess.App.Avalonia.Controls;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Media;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia.ConsoleMode;

public sealed partial class ConsoleShellWindow
{
    private static readonly SolidColorBrush ConsoleFocusWhiteBrush = new(Color.Parse("#F5F5F5"));

    // ==================== Browser & Stores Auto-Triggered Compact OSK ====================
    private ConsoleVirtualKeyboardOverlay _browserOsk = null!;
    private LinuxWebViewControl? _browserOskWebView;
    private TextBox? _browserOskAddressBox;
    private Action<string>? _browserOskAddressSubmit;

    private ConsoleVirtualKeyboardOverlay BuildBrowserOskOverlay()
    {
        _browserOsk = new ConsoleVirtualKeyboardOverlay();
        _browserOsk.TextEntered += text =>
        {
            _uiSounds.Play(UiSound.Navigate);
            if (_browserOskAddressBox is { } box)
            {
                var caret = Math.Clamp(box.CaretIndex, 0, (box.Text ?? "").Length);
                var current = box.Text ?? "";
                box.Text = current.Insert(caret, text);
                box.CaretIndex = caret + text.Length;
            }
            else
            {
                _browserOskWebView?.InjectText(text);
            }
        };
        _browserOsk.BackspaceRequested += () =>
        {
            _uiSounds.Play(UiSound.Navigate);
            if (_browserOskAddressBox is { } box)
            {
                var current = box.Text ?? "";
                var caret = Math.Clamp(box.CaretIndex, 0, current.Length);
                if (caret > 0)
                {
                    box.Text = current.Remove(caret - 1, 1);
                    box.CaretIndex = caret - 1;
                }
            }
            else
            {
                _browserOskWebView?.InjectVirtualKey(0x08);
            }
        };
        _browserOsk.CursorLeftRequested += () =>
        {
            if (_browserOskAddressBox is { } box)
                box.CaretIndex = Math.Max(0, box.CaretIndex - 1);
            else
                _browserOskWebView?.InjectVirtualKey(0x25);
        };
        _browserOsk.CursorRightRequested += () =>
        {
            if (_browserOskAddressBox is { } box)
                box.CaretIndex = Math.Min((box.Text ?? "").Length, box.CaretIndex + 1);
            else
                _browserOskWebView?.InjectVirtualKey(0x27);
        };
        _browserOsk.SubmitRequested += () =>
        {
            _uiSounds.Play(UiSound.Confirm);
            if (_browserOskAddressBox is { } box && _browserOskAddressSubmit is { } submit)
            {
                var value = box.Text ?? "";
                CloseBrowserOsk();
                submit(value);
            }
            else
            {
                var view = _browserOskWebView;
                CloseBrowserOsk();
                view?.InjectVirtualKey(0x0D);
            }
        };
        _browserOsk.DismissRequested += () =>
        {
            _uiSounds.Play(UiSound.Back);
            CloseBrowserOsk();
        };
        return _browserOsk;
    }

    private void OpenBrowserOskForWebView(LinuxWebViewControl webView)
    {
        if (ActiveSection is not (ConsoleSection.Browser or ConsoleSection.Stores)) return;
        _browserOskAddressBox = null;
        _browserOskAddressSubmit = null;
        _browserOskWebView = webView;
        _browserOsk.Open(Loc.T("ConsoleOskTypeOnPage", "Type on this page"), Loc.T("UiEnter", "Enter"));
    }

    private void OpenBrowserOskForAddressBar(TextBox addressBox, Action<string> onSubmit)
    {
        if (ActiveSection is not (ConsoleSection.Browser or ConsoleSection.Stores)) return;
        _browserOskWebView = null;
        _browserOskAddressBox = addressBox;
        _browserOskAddressSubmit = onSubmit;
        _browserOsk.Open(Loc.T("ConsoleOskWebAddress", "Web address or search"), Loc.T("UiGo", "Go"));
    }

    private void CloseBrowserOsk()
    {
        _browserOskWebView = null;
        _browserOskAddressBox = null;
        _browserOskAddressSubmit = null;
        _browserOsk?.Close();
    }
}

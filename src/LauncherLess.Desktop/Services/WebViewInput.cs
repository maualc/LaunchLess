using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;

namespace LauncherLess.Desktop.Services;

public static class WebViewInput
{
    public const string TextFieldFocusScript = """
        (() => {
            let wasFocused = false;
            const isTextField = element => {
                if (!element || element.disabled || element.readOnly) return false;
                if (element instanceof HTMLTextAreaElement) return true;
                if (element instanceof HTMLInputElement)
                    return /^(text|search|email|password|tel|url|number)$/i.test(element.type || 'text');
                return element.isContentEditable
                    && (element.contentEditable === 'true' || element.contentEditable === 'plaintext-only');
            };
            const post = message => {
                try { chrome.webview.postMessage(JSON.stringify(message)); } catch {}
            };
            const report = focused => {
                if (focused === wasFocused) return;
                wasFocused = focused;
                post({ type: 'textFieldFocus', value: focused });
            };
            const probe = () => report(document.hasFocus() && isTextField(document.activeElement));
            const reportTyping = event => {
                if (event.isTrusted && document.hasFocus() && isTextField(document.activeElement))
                    post({ type: 'textFieldTyping' });
            };
            document.addEventListener('keydown', event => {
                // Unicode input sent by the virtual keyboard has no physical key code.
                if (event.key.length === 1 && event.code && event.code !== 'Unidentified' &&
                    !event.metaKey && ((!event.ctrlKey && !event.altKey) || event.getModifierState('AltGraph')))
                    reportTyping(event);
            }, true);
            document.addEventListener('compositionend', reportTyping, true);
            document.addEventListener('paste', reportTyping, true);
            document.addEventListener('focusin', probe, true);
            document.addEventListener('focusout', () => setTimeout(probe, 0), true);
            window.addEventListener('blur', () => report(false));
            window.addEventListener('focus', () => setTimeout(probe, 0));
        })();
        """;

    public const string TextFieldClickScript = """
        (() => {
            const isTextField = element => {
                if (!element || element.disabled || element.readOnly) return false;
                if (element instanceof HTMLTextAreaElement) return true;
                if (element instanceof HTMLInputElement)
                    return /^(text|search|email|password|tel|url|number)$/i.test(element.type || 'text');
                return element.isContentEditable
                    && (element.contentEditable === 'true' || element.contentEditable === 'plaintext-only');
            };
            document.addEventListener('click', () => {
                setTimeout(() => {
                    if (document.hasFocus() && isTextField(document.activeElement)) {
                        try { chrome.webview.postMessage(JSON.stringify({ type: 'textFieldFocus', value: true })); } catch {}
                    }
                }, 0);
            }, true);
        })();
        """;

    private static readonly MethodInfo? MouseMethod = typeof(WebView2CompositionControl).GetMethod("SendMouseInput", BindingFlags.Instance | BindingFlags.NonPublic);
    public static void Mouse(WebView2CompositionControl view, CoreWebView2MouseEventKind kind, CoreWebView2MouseEventVirtualKeys keys, uint data, Point point)
    {
        if (MouseMethod is null) throw new NotSupportedException("El runtime no permite el puntero virtual.");
        var matrix = PresentationSource.FromVisual(view)?.CompositionTarget?.TransformToDevice ?? Matrix.Identity;
        var pixel = matrix.Transform(point);
        var send = MouseMethod.CreateDelegate<Action<CoreWebView2MouseEventKind, CoreWebView2MouseEventVirtualKeys, uint, System.Drawing.Point>>(view);
        send(kind, keys, data, new((int)Math.Round(pixel.X), (int)Math.Round(pixel.Y)));
    }
    public static float Axis(short raw)
    {
        var value=raw/32767f; var magnitude=Math.Abs(value);
        if(magnitude<=.18f) return 0;
        var scaled=(magnitude-.18f)/.82f;
        return MathF.CopySign(scaled*scaled,value);
    }
    public static void SendText(string value)
    {
        foreach (var character in value) SendUnicode(character);
    }

    public static void SendKey(ushort key, bool shift = false, bool control = false)
    {
        if (control) SendVirtual(0x11, false);
        if (shift) SendVirtual(0x10, false);
        SendVirtual(key, false); SendVirtual(key, true);
        if (shift) SendVirtual(0x10, true);
        if (control) SendVirtual(0x11, true);
    }

    private static void SendUnicode(char character)
    {
        var down = new NativeInput { Type = 1, Union = new NativeInputUnion { Keyboard = new NativeKeyboardInput { Scan = character, Flags = 0x0004 } } };
        var up = new NativeInput { Type = 1, Union = new NativeInputUnion { Keyboard = new NativeKeyboardInput { Scan = character, Flags = 0x0004 | 0x0002 } } };
        SendInput(1, [down], Marshal.SizeOf<NativeInput>()); SendInput(1, [up], Marshal.SizeOf<NativeInput>());
    }

    private static void SendVirtual(ushort key, bool up)
    {
        var input = new NativeInput { Type = 1, Union = new NativeInputUnion { Keyboard = new NativeKeyboardInput { VirtualKey = key, Flags = up ? 0x0002u : 0u } } };
        SendInput(1, [input], Marshal.SizeOf<NativeInput>());
    }

    [StructLayout(LayoutKind.Sequential)] private struct NativeInput { public uint Type; public NativeInputUnion Union; }
    [StructLayout(LayoutKind.Explicit)] private struct NativeInputUnion
    {
        [FieldOffset(0)] public NativeMouseInput Mouse;
        [FieldOffset(0)] public NativeKeyboardInput Keyboard;
        [FieldOffset(0)] public NativeHardwareInput Hardware;
    }
    [StructLayout(LayoutKind.Sequential)] private struct NativeMouseInput { public int Dx; public int Dy; public uint MouseData; public uint Flags; public uint Time; public nint ExtraInfo; }
    [StructLayout(LayoutKind.Sequential)] private struct NativeKeyboardInput { public ushort VirtualKey; public ushort Scan; public uint Flags; public uint Time; public nint ExtraInfo; }
    [StructLayout(LayoutKind.Sequential)] private struct NativeHardwareInput { public uint Message; public ushort ParamL; public ushort ParamH; }
    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint count, [MarshalAs(UnmanagedType.LPArray), In] NativeInput[] inputs, int size);
}

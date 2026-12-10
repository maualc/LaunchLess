using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;

namespace LaunchLess.App.Avalonia;

internal sealed class LibMpvPlayer : IDisposable
{
    private const string Library = "libmpv.so.2";
    private const int NoEvent = 0;
    private const int EndFileEvent = 7;
    private const int FileEof = 0;
    private const int FileError = 4;
    private const int OptionNotFound = -5;
    private const int FlagFormat = 3;
    private const int DoubleFormat = 5;
    private const int ApiType = 1;
    private const int OpenGlInit = 2;
    private const int OpenGlFramebuffer = 3;
    private const int FlipY = 4;
    private const int SwSize = 17;
    private const int SwFormat = 18;
    private const int SwStride = 19;
    private const int SwPointer = 20;
    private nint _handle;
    private nint _renderer;
    private nint _swFormatPtr;
    private GlProcAddress? _gl;
    private UpdateCallback? _renderUpdated;

    static LibMpvPlayer()
    {
        NativeLibrary.SetDllImportResolver(typeof(LibMpvPlayer).Assembly, static (name, assembly, searchPath) =>
        {
            if (!string.Equals(name, Library, StringComparison.Ordinal)) return 0;
            foreach (var candidate in new[] { "libmpv.so.2", "libmpv.so.1", "libmpv.so" })
            {
                if (NativeLibrary.TryLoad(candidate, assembly, searchPath, out var handle))
                    return handle;
            }
            return 0;
        });
    }

    public LibMpvPlayer(string source, double volume, bool paused, double? endSeconds = null, bool keepOpen = true)
    {
        Initialize(source, () =>
        {
            SetOption("vid", "no");
            SetOption("audio-display", "no");
            SetOption("keep-open", keepOpen ? "yes" : "no");
            SetOption("volume", FormatVolume(volume));
            SetOption("pause", paused ? "yes" : "no");
            if (endSeconds is { } end) SetOption("end", end.ToString(CultureInfo.InvariantCulture));
        }, () => Command("loadfile", source, "replace"));
    }

    public unsafe LibMpvPlayer(Func<string, nint> getGlProcAddress, Action requestFrame, string source, bool muteAndLoop = false)
    {
        _gl = (_, name) => getGlProcAddress(Marshal.PtrToStringUTF8(name) ?? "");
        _renderUpdated = _ => requestFrame();
        Initialize(source, () =>
        {
            SetOption("hwdec", "auto-safe");
            SetOption("vo", "libmpv");
            if (muteAndLoop)
            {
                // Keep the audio track available (do not pass aid=no) so trailers can be unmuted live.
                SetOption("mute", "yes");
                SetOption("loop-file", "inf");
                SetOption("keep-open", "yes");
                SetOption("panscan", "1.0");
            }
        }, () =>
        {
            var init = new OpenGlInitParameters(Marshal.GetFunctionPointerForDelegate(_gl), 0);
            var api = Marshal.StringToCoTaskMemUTF8("opengl");
            try
            {
                var parameters = stackalloc RenderParameter[3] { new(ApiType, api), new(OpenGlInit, (nint)(&init)), default };
                RequireSuccess(mpv_render_context_create(out _renderer, _handle, parameters));
            }
            finally { Marshal.FreeCoTaskMem(api); }
            mpv_render_context_set_update_callback(_renderer, _renderUpdated, 0);
            Command("loadfile", source, "replace");
        });
    }

    /// <summary>Creates a CPU software-rendered libmpv player (MPV_RENDER_API_TYPE_SW) that works across X11, Wayland, Vulkan, and software compositors.</summary>
    public unsafe LibMpvPlayer(Action requestUpdate, string source, bool loop, bool muted, double volume)
    {
        _renderUpdated = _ => requestUpdate();
        Initialize(source, () =>
        {
            SetOption("hwdec", "no");
            SetOption("vo", "libmpv");
            SetOption("video-timing-offset", "0");
            SetOption("mute", muted ? "yes" : "no");
            SetOption("volume", FormatVolume(volume));
            SetOption("network-timeout", "15");
            if (loop)
            {
                SetOption("loop-file", "inf");
                SetOption("keep-open", "yes");
            }
        }, () =>
        {
            var api = Marshal.StringToCoTaskMemUTF8("sw");
            _swFormatPtr = Marshal.StringToCoTaskMemUTF8("bgr0");
            try
            {
                var parameters = stackalloc RenderParameter[2] { new(ApiType, api), default };
                RequireSuccess(mpv_render_context_create(out _renderer, _handle, parameters));
            }
            finally { Marshal.FreeCoTaskMem(api); }
            mpv_render_context_set_update_callback(_renderer, _renderUpdated, 0);
            mpv_set_wakeup_callback(_handle, _renderUpdated, 0);
            Command("loadfile", source, "replace");
        });
    }

    public void LoadFile(string source) => Command("loadfile", source, "replace");

    private void Initialize(string source, Action configure, Action load)
    {
        _handle = mpv_create();
        if (_handle == 0) throw new InvalidOperationException("Could not create a libmpv player.");
        try
        {
            SetOption("config", "no");
            SetOption("load-scripts", "no");
            SetOption("ytdl", "no", optional: true);
            SetOption("autoload-files", "no");
            SetOption("tls-verify", "yes");
            var isRemote = Uri.TryCreate(source, UriKind.Absolute, out var uri)
                && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp);
            // Quote the list for mpv so FFmpeg receives it as a single comma-separated value.
            SetOption("demuxer-lavf-o", isRemote
                ? "protocol_whitelist=[https,http,tls,tcp,crypto,data]"
                : "protocol_whitelist=[file,crypto,data,pipe,fd]", optional: true);
            if (isRemote)
            {
                SetOption("user-agent", "LaunchLess/1.0 (+https://github.com/maualc/LaunchLess)", optional: true);
                SetOption("cache", "yes", optional: true);
            }
            configure();
            RequireSuccess(mpv_initialize(_handle));
            load();
        }
        catch { Dispose(); throw; }
    }

    public void TogglePause() => Command("cycle", "pause");

    public void SetPaused(bool paused) => Command("set", "pause", paused ? "yes" : "no");
    public void SetMuted(bool muted) => Command("set", "mute", muted ? "yes" : "no");
    public void SetVolume(double volume) => Command("set", "volume", FormatVolume(volume));
    public void SeekAbsolute(double seconds) => Command("seek", Math.Max(0, seconds).ToString("0.###", CultureInfo.InvariantCulture), "absolute");
    public double? Position => ReadNumber("time-pos");
    public double? Duration => ReadNumber("duration");
    public bool EndReached => mpv_get_property_flag(_handle, "eof-reached", FlagFormat, out var value) >= 0 && value != 0;
    public bool HasPlaybackPosition() => Position is > 0;
    public bool HasVideo => ReadNumber("dwidth") is > 0;

    private double? ReadNumber(string property) => mpv_get_property(_handle, property, DoubleFormat, out var value) >= 0
        && double.IsFinite(value) ? value : null;

    private static string FormatVolume(double volume) => volume.ToString("0.###", CultureInfo.InvariantCulture);

    public unsafe void Render(int framebuffer, int width, int height)
    {
        var target = new OpenGlTarget(framebuffer, width, height, 0);
        var flip = 1;
        var parameters = stackalloc RenderParameter[3] { new(OpenGlFramebuffer, (nint)(&target)), new(FlipY, (nint)(&flip)), default };
        RequireSuccess(mpv_render_context_render(_renderer, parameters));
    }

    public unsafe bool RenderSoftware(nint pixels, int width, int height, int strideBytes)
    {
        if (_renderer == 0 || pixels == 0 || width <= 0 || height <= 0 || strideBytes <= 0) return false;
        var size = stackalloc int[2] { width, height };
        var stride = (nuint)strideBytes;
        var parameters = stackalloc RenderParameter[5]
        {
            new(SwSize, (nint)size),
            new(SwFormat, _swFormatPtr),
            new(SwStride, (nint)(&stride)),
            new(SwPointer, pixels),
            default
        };
        RequireSuccess(mpv_render_context_render(_renderer, parameters));

        // libmpv leaves the fourth byte of bgr0 undefined. Populate the Avalonia bitmap's alpha channel.
        const uint opaqueAlpha = 0xff000000;
        var opaqueBlock = new Vector<uint>(opaqueAlpha);
        for (var y = 0; y < height; y++)
        {
            var row = new Span<uint>((void*)(pixels + y * strideBytes), width);
            var blocks = MemoryMarshal.Cast<uint, Vector<uint>>(row);
            foreach (ref var block in blocks) block |= opaqueBlock;
            foreach (ref var pixel in row[(blocks.Length * Vector<uint>.Count)..]) pixel |= opaqueAlpha;
        }
        return true;
    }

    public bool HasPendingFrame() => _renderer != 0 && (mpv_render_context_update(_renderer) & 1) != 0;

    public string? ReadPlaybackError()
    {
        PollPlaybackEvents(out var error, out _);
        return error;
    }

    public void PollPlaybackEvents(out string? error, out bool ended)
    {
        error = null;
        ended = false;
        while (true)
        {
            var pointer = mpv_wait_event(_handle, 0);
            if (pointer == 0) return;
            var message = Marshal.PtrToStructure<PlayerEvent>(pointer);
            if (message.Id == NoEvent) return;
            if (message.Id != EndFileEvent || message.Data == 0) continue;
            var reason = Marshal.ReadInt32(message.Data);
            if (reason == FileError)
            {
                error = ReadError(Marshal.ReadInt32(message.Data, sizeof(int)));
                return;
            }
            if (reason == FileEof)
                ended = true;
        }
    }

    private void SetOption(string option, string value, bool optional = false)
    {
        var result = mpv_set_option_string(_handle, option, value);
        if (optional && result == OptionNotFound) return;
        if (result < 0) throw new InvalidOperationException($"libmpv option {option}: {ReadError(result)}");
    }

    private unsafe void Command(params string[] values)
    {
        var arguments = stackalloc nint[values.Length + 1];
        for (var index = 0; index <= values.Length; index++) arguments[index] = 0;
        try
        {
            for (var index = 0; index < values.Length; index++) arguments[index] = Marshal.StringToCoTaskMemUTF8(values[index]);
            RequireSuccess(mpv_command_async(_handle, 0, arguments));
        }
        finally
        {
            for (var index = 0; index < values.Length; index++) Marshal.FreeCoTaskMem(arguments[index]);
        }
    }

    private static void RequireSuccess(int result)
    {
        if (result < 0) throw new InvalidOperationException(ReadError(result));
    }

    private static string ReadError(int result) => Marshal.PtrToStringUTF8(mpv_error_string(result)) ?? "Video playback failed.";

    public void Dispose()
    {
        if (_renderer != 0)
        {
            mpv_render_context_set_update_callback(_renderer, null, 0);
            mpv_render_context_free(_renderer);
            _renderer = 0;
        }
        if (_handle != 0)
        {
            if (_renderUpdated is not null)
                mpv_set_wakeup_callback(_handle, null, 0);
            mpv_terminate_destroy(_handle);
            _handle = 0;
        }
        if (_swFormatPtr != 0)
        {
            Marshal.FreeCoTaskMem(_swFormatPtr);
            _swFormatPtr = 0;
        }
        GC.KeepAlive(_gl);
        GC.KeepAlive(_renderUpdated);
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct RenderParameter(int Type, nint Data);
    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct OpenGlInitParameters(nint GetProcAddress, nint Context);
    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct OpenGlTarget(int Framebuffer, int Width, int Height, int InternalFormat);
    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct PlayerEvent(int Id, int Error, ulong UserData, nint Data);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate nint GlProcAddress(nint context, nint name);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void UpdateCallback(nint context);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern nint mpv_create();
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int mpv_initialize(nint handle);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern void mpv_terminate_destroy(nint handle);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int mpv_set_option_string(nint handle,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string option, [MarshalAs(UnmanagedType.LPUTF8Str)] string value);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern unsafe int mpv_command_async(nint handle, ulong userData, nint* arguments);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern nint mpv_error_string(int error);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern nint mpv_wait_event(nint handle, double timeout);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern void mpv_set_wakeup_callback(nint handle, UpdateCallback? callback, nint context);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int mpv_get_property(nint handle,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int format, out double value);
    [DllImport(Library, EntryPoint = "mpv_get_property", CallingConvention = CallingConvention.Cdecl)]
    private static extern int mpv_get_property_flag(nint handle,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int format, out int value);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern unsafe int mpv_render_context_create(out nint context, nint handle, RenderParameter* parameters);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern unsafe int mpv_render_context_render(nint context, RenderParameter* parameters);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern ulong mpv_render_context_update(nint context);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern void mpv_render_context_free(nint context);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern void mpv_render_context_set_update_callback(nint context, UpdateCallback? callback, nint callbackContext);
}

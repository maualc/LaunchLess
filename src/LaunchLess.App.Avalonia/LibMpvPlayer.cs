using System.Runtime.InteropServices;
using System.Globalization;

namespace LaunchLess.App.Avalonia;

internal sealed class LibMpvPlayer : IDisposable
{
    private const string Library = "libmpv.so.2";
    private const int NoEvent = 0;
    private const int EndFileEvent = 7;
    private const int FileError = 4;
    private const int OptionNotFound = -5;
    private const int FlagFormat = 3;
    private const int DoubleFormat = 5;
    private const int ApiType = 1;
    private const int OpenGlInit = 2;
    private const int OpenGlFramebuffer = 3;
    private const int FlipY = 4;
    private nint _handle;
    private nint _renderer;
    private GlProcAddress? _gl;
    private UpdateCallback? _renderUpdated;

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
            // Allow HLS/DASH sub-manifests and redirects while restricting local files to file/crypto.
            // Note: FFmpeg's av_dict_parse_string expects comma-separated values without square brackets.
            SetOption("demuxer-lavf-o", isRemote
                ? "protocol_whitelist=https,http,tls,tcp,crypto,data,file,subfile"
                : "protocol_whitelist=file,crypto");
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

    public string? ReadPlaybackError()
    {
        while (true)
        {
            var pointer = mpv_wait_event(_handle, 0);
            if (pointer == 0) return null;
            var message = Marshal.PtrToStructure<PlayerEvent>(pointer);
            if (message.Id == NoEvent) return null;
            if (message.Id != EndFileEvent || message.Data == 0) continue;
            var reason = Marshal.ReadInt32(message.Data);
            if (reason == FileError) return ReadError(Marshal.ReadInt32(message.Data, sizeof(int)));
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
            mpv_terminate_destroy(_handle);
            _handle = 0;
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
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern int mpv_get_property(nint handle,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int format, out double value);
    [DllImport(Library, EntryPoint = "mpv_get_property", CallingConvention = CallingConvention.Cdecl)]
    private static extern int mpv_get_property_flag(nint handle,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int format, out int value);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern unsafe int mpv_render_context_create(out nint context, nint handle, RenderParameter* parameters);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern unsafe int mpv_render_context_render(nint context, RenderParameter* parameters);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern void mpv_render_context_free(nint context);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)] private static extern void mpv_render_context_set_update_callback(nint context, UpdateCallback? callback, nint callbackContext);
}

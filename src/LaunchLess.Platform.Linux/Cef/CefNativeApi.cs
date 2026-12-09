using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace LaunchLess.Platform.Linux.Cef;

#region CEF Enums

public enum CefThreadId
{
    UI = 0,
    FileBackground = 1,
    FileUserVisible = 2,
    FileUserBlocking = 3,
    ProcessLauncher = 4,
    IO = 5,
    Renderer = 6
}

public enum CefLogSeverity
{
    Default = 0,
    Verbose = 1,
    Info = 2,
    Warning = 3,
    Error = 4,
    Fatal = 5,
    Disable = 99
}

[Flags]
public enum CefLogItems
{
    Default = 0,
    None = 1,
    FlagProcessId = 1 << 1,
    FlagThreadId = 1 << 2,
    FlagTimeStamp = 1 << 3,
    FlagTickCount = 1 << 4
}

public enum CefState
{
    Default = 0,
    Enabled = 1,
    Disabled = 2
}

public enum CefPaintElementType
{
    View = 0,
    Popup = 1
}

public enum CefMouseButtonType
{
    Left = 0,
    Middle = 1,
    Right = 2
}

public enum CefKeyEventType
{
    RawKeyDown = 0,
    KeyDown = 1,
    KeyUp = 2,
    Char = 3
}

public enum CefCookieSameSite
{
    Unspecified = 0,
    NoRestriction = 1,
    LaxMode = 2,
    StrictMode = 3
}

public enum CefCookiePriority
{
    Low = -1,
    Medium = 0,
    High = 1
}

public enum CefRuntimeStyle
{
    Default = 0,
    Chrome = 1,
    Alloy = 2
}

public enum CefWindowOpenDisposition
{
    Unknown = 0,
    CurrentTab = 1,
    SingletonTab = 2,
    NewForegroundTab = 3,
    NewBackgroundTab = 4,
    NewPopup = 5,
    NewWindow = 6,
    SaveToDisk = 7,
    OffTheRecord = 8,
    IgnoreAction = 9
}

public enum CefTerminationStatus
{
    AbnormalTermination = 0,
    ProcessWasKilled = 1,
    ProcessCrashed = 2,
    ProcessOom = 3,
    LaunchFailed = 4,
    IntegrityFailure = 5,
    NumValues = 6
}

public enum CefPermissionRequestResult
{
    Accept = 0,
    Deny = 1,
    Dismiss = 2,
    Ignore = 3
}

#endregion

#region CEF Core C ABI Structs (Linux x64 / arm64)

[StructLayout(LayoutKind.Sequential)]
public unsafe struct cef_base_ref_counted_t
{
    public nuint size;
    public delegate* unmanaged[Cdecl]<cef_base_ref_counted_t*, void> add_ref;
    public delegate* unmanaged[Cdecl]<cef_base_ref_counted_t*, int> release;
    public delegate* unmanaged[Cdecl]<cef_base_ref_counted_t*, int> has_one_ref;
    public delegate* unmanaged[Cdecl]<cef_base_ref_counted_t*, int> has_at_least_one_ref;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct cef_string_utf16_t
{
    public char* str;
    public nuint length;
    public delegate* unmanaged[Cdecl]<char*, void> dtor;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct cef_main_args_t
{
    public int argc;
    public byte** argv;
}

[StructLayout(LayoutKind.Sequential)]
public struct cef_rect_t
{
    public int x;
    public int y;
    public int width;
    public int height;
}

[StructLayout(LayoutKind.Sequential)]
public struct cef_point_t
{
    public int x;
    public int y;
}

[StructLayout(LayoutKind.Sequential)]
public struct cef_size_t
{
    public int width;
    public int height;
}

[StructLayout(LayoutKind.Sequential)]
public struct cef_range_t
{
    public uint from;
    public uint to;
}

[StructLayout(LayoutKind.Sequential)]
public struct cef_basetime_t
{
    /// <summary>Microseconds since 1601-01-01 00:00:00 UTC.</summary>
    public long val;
}

[StructLayout(LayoutKind.Sequential)]
public struct cef_screen_info_t
{
    public nuint size;
    public float device_scale_factor;
    public int depth;
    public int depth_per_component;
    public int is_monochrome;
    public cef_rect_t rect;
    public cef_rect_t available_rect;
}

[StructLayout(LayoutKind.Sequential)]
public struct cef_mouse_event_t
{
    public int x;
    public int y;
    public uint modifiers;
}

[StructLayout(LayoutKind.Sequential)]
public struct cef_key_event_t
{
    public nuint size;
    public CefKeyEventType type;
    public uint modifiers;
    public int windows_key_code;
    public int native_key_code;
    public int is_system_key;
    public ushort character;
    public ushort unmodified_character;
    public int focus_on_editable_field;
}

[StructLayout(LayoutKind.Sequential)]
public struct cef_popup_features_t
{
    public nuint size;
    public int x;
    public int xSet;
    public int y;
    public int ySet;
    public int width;
    public int widthSet;
    public int height;
    public int heightSet;
    public int isPopup;
}

[StructLayout(LayoutKind.Sequential)]
public struct cef_cookie_t
{
    public nuint size;
    public cef_string_utf16_t name;
    public cef_string_utf16_t value;
    public cef_string_utf16_t domain;
    public cef_string_utf16_t path;
    public int secure;
    public int httponly;
    public cef_basetime_t creation;
    public cef_basetime_t last_access;
    public int has_expires;
    public cef_basetime_t expires;
    public CefCookieSameSite same_site;
    public CefCookiePriority priority;
}

/// <summary>Linux cef_window_info_t layout (CEF 128+).</summary>
[StructLayout(LayoutKind.Sequential)]
public struct cef_window_info_t
{
    public nuint size;
    public cef_string_utf16_t window_name;
    public cef_rect_t bounds;
    public nuint parent_window;
    public int windowless_rendering_enabled;
    public int shared_texture_enabled;
    public int external_begin_frame_enabled;
    public nuint window;
    public CefRuntimeStyle runtime_style;
}

/// <summary>CEF global initialization settings (CEF 131+ Linux C API).</summary>
[StructLayout(LayoutKind.Sequential)]
public struct cef_settings_t
{
    public nuint size;
    public int no_sandbox;
    public cef_string_utf16_t browser_subprocess_path;
    public cef_string_utf16_t framework_dir_path;
    public cef_string_utf16_t main_bundle_path;
    public int multi_threaded_message_loop;
    public int external_message_pump;
    public int windowless_rendering_enabled;
    public int command_line_args_disabled;
    public cef_string_utf16_t cache_path;
    public cef_string_utf16_t root_cache_path;
    public int persist_session_cookies;
    public cef_string_utf16_t user_agent;
    public cef_string_utf16_t user_agent_product;
    public cef_string_utf16_t locale;
    public cef_string_utf16_t log_file;
    public CefLogSeverity log_severity;
    public CefLogItems log_items;
    public cef_string_utf16_t javascript_flags;
    public cef_string_utf16_t resources_dir_path;
    public cef_string_utf16_t locales_dir_path;
    public int remote_debugging_port;
    public int uncaught_exception_stack_size;
    public uint background_color;
    public cef_string_utf16_t accept_language_list;
    public cef_string_utf16_t cookieable_schemes_list;
    public int cookieable_schemes_exclude_defaults;
    public cef_string_utf16_t chrome_policy_id;
    public int chrome_app_icon_id;
    public int disable_signal_handlers;
}

/// <summary>CEF per-profile request context settings for storefront cookie/storage isolation.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct cef_request_context_settings_t
{
    public nuint size;
    public cef_string_utf16_t cache_path;
    public int persist_session_cookies;
    public cef_string_utf16_t accept_language_list;
    public cef_string_utf16_t cookieable_schemes_list;
    public int cookieable_schemes_exclude_defaults;
}

/// <summary>CEF per-browser settings.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct cef_browser_settings_t
{
    public nuint size;
    public int windowless_frame_rate;
    public cef_string_utf16_t standard_font_family;
    public cef_string_utf16_t fixed_font_family;
    public cef_string_utf16_t serif_font_family;
    public cef_string_utf16_t sans_serif_font_family;
    public cef_string_utf16_t cursive_font_family;
    public cef_string_utf16_t fantasy_font_family;
    public int default_font_size;
    public int default_fixed_font_size;
    public int minimum_font_size;
    public int minimum_logical_font_size;
    public cef_string_utf16_t default_encoding;
    public CefState remote_fonts;
    public CefState javascript;
    public CefState javascript_close_windows;
    public CefState javascript_access_clipboard;
    public CefState javascript_dom_paste;
    public CefState image_loading;
    public CefState image_shrink_standalone_to_fit;
    public CefState text_area_resize;
    public CefState tab_to_links;
    public CefState local_storage;
    public CefState databases_deprecated;
    public CefState webgl;
    public uint background_color;
    public CefState chrome_status_bubble;
    public CefState chrome_zoom_bubble;
}

#endregion

#region CEF Handler & Object Structs

[StructLayout(LayoutKind.Sequential)]
public unsafe struct cef_command_line_t
{
    public cef_base_ref_counted_t @base;
    public nint is_valid;
    public nint is_read_only;
    public nint copy;
    public nint init_from_argv;
    public nint init_from_string;
    public nint reset;
    public nint get_argv;
    public nint get_command_line_string;
    public nint get_program;
    public nint set_program;
    public nint has_switches;
    public nint has_switch;
    public nint get_switch_value;
    public nint get_switches;
    public delegate* unmanaged[Cdecl]<cef_command_line_t*, cef_string_utf16_t*, void> append_switch;
    public delegate* unmanaged[Cdecl]<cef_command_line_t*, cef_string_utf16_t*, cef_string_utf16_t*, void> append_switch_with_value;
    public nint has_arguments;
    public nint get_arguments;
    public nint append_argument;
    public nint prepend_wrapper;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct cef_browser_process_handler_t
{
    public cef_base_ref_counted_t @base;
    public nint on_register_custom_preferences;
    public nint on_context_initialized;
    public nint on_before_child_process_launch;
    public nint on_already_running_app_relaunch;
    public delegate* unmanaged[Cdecl]<cef_browser_process_handler_t*, long, void> on_schedule_message_pump_work;
    public nint get_default_client;
    public nint get_default_request_context_handler;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct cef_app_t
{
    public cef_base_ref_counted_t @base;
    public delegate* unmanaged[Cdecl]<cef_app_t*, cef_string_utf16_t*, cef_command_line_t*, void> on_before_command_line_processing;
    public nint on_register_custom_schemes;
    public nint get_resource_bundle_handler;
    public delegate* unmanaged[Cdecl]<cef_app_t*, cef_browser_process_handler_t*> get_browser_process_handler;
    public nint get_render_process_handler;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct cef_client_t
{
    public cef_base_ref_counted_t @base;
    public nint get_audio_handler;
    public nint get_command_handler;
    public delegate* unmanaged[Cdecl]<cef_client_t*, cef_context_menu_handler_t*> get_context_menu_handler;
    public delegate* unmanaged[Cdecl]<cef_client_t*, cef_dialog_handler_t*> get_dialog_handler;
    public delegate* unmanaged[Cdecl]<cef_client_t*, cef_display_handler_t*> get_display_handler;
    public delegate* unmanaged[Cdecl]<cef_client_t*, cef_download_handler_t*> get_download_handler;
    public nint get_drag_handler;
    public nint get_find_handler;
    public nint get_focus_handler;
    public nint get_frame_handler;
    public delegate* unmanaged[Cdecl]<cef_client_t*, cef_permission_handler_t*> get_permission_handler;
    public delegate* unmanaged[Cdecl]<cef_client_t*, cef_jsdialog_handler_t*> get_jsdialog_handler;
    public nint get_keyboard_handler;
    public delegate* unmanaged[Cdecl]<cef_client_t*, cef_life_span_handler_t*> get_life_span_handler;
    public delegate* unmanaged[Cdecl]<cef_client_t*, cef_load_handler_t*> get_load_handler;
    public nint get_print_handler;
    public delegate* unmanaged[Cdecl]<cef_client_t*, cef_render_handler_t*> get_render_handler;
    public delegate* unmanaged[Cdecl]<cef_client_t*, cef_request_handler_t*> get_request_handler;
    public nint on_process_message_received;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct cef_render_handler_t
{
    public cef_base_ref_counted_t @base;
    public nint get_accessibility_handler;
    public delegate* unmanaged[Cdecl]<cef_render_handler_t*, cef_browser_t*, cef_rect_t*, int> get_root_screen_rect;
    public delegate* unmanaged[Cdecl]<cef_render_handler_t*, cef_browser_t*, cef_rect_t*, void> get_view_rect;
    public delegate* unmanaged[Cdecl]<cef_render_handler_t*, cef_browser_t*, int, int, int*, int*, int> get_screen_point;
    public delegate* unmanaged[Cdecl]<cef_render_handler_t*, cef_browser_t*, cef_screen_info_t*, int> get_screen_info;
    public delegate* unmanaged[Cdecl]<cef_render_handler_t*, cef_browser_t*, int, void> on_popup_show;
    public delegate* unmanaged[Cdecl]<cef_render_handler_t*, cef_browser_t*, cef_rect_t*, void> on_popup_size;
    public delegate* unmanaged[Cdecl]<cef_render_handler_t*, cef_browser_t*, CefPaintElementType, nuint, cef_rect_t*, void*, int, int, void> on_paint;
    public nint on_accelerated_paint;
    public nint get_touch_handle_size;
    public nint on_touch_handle_state_changed;
    public delegate* unmanaged[Cdecl]<cef_render_handler_t*, cef_browser_t*, void*, int, int, int, int> start_dragging;
    public nint update_drag_cursor;
    public nint on_scroll_offset_changed;
    public nint on_ime_composition_range_changed;
    public nint on_text_selection_changed;
    public nint on_virtual_keyboard_requested;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct cef_run_context_menu_callback_t
{
    public cef_base_ref_counted_t @base;
    public delegate* unmanaged[Cdecl]<cef_run_context_menu_callback_t*, int, int, void> cont;
    public delegate* unmanaged[Cdecl]<cef_run_context_menu_callback_t*, void> cancel;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct cef_context_menu_handler_t
{
    public cef_base_ref_counted_t @base;
    public delegate* unmanaged[Cdecl]<cef_context_menu_handler_t*, cef_browser_t*, cef_frame_t*, void*, void*, void> on_before_context_menu;
    public delegate* unmanaged[Cdecl]<cef_context_menu_handler_t*, cef_browser_t*, cef_frame_t*, void*, void*, cef_run_context_menu_callback_t*, int> run_context_menu;
    public nint on_context_menu_command;
    public nint on_context_menu_dismissed;
    public nint run_quick_menu;
    public nint on_quick_menu_command;
    public nint on_quick_menu_dismissed;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct cef_file_dialog_callback_t
{
    public cef_base_ref_counted_t @base;
    public delegate* unmanaged[Cdecl]<cef_file_dialog_callback_t*, nint, void> cont;
    public delegate* unmanaged[Cdecl]<cef_file_dialog_callback_t*, void> cancel;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct cef_dialog_handler_t
{
    public cef_base_ref_counted_t @base;
    public delegate* unmanaged[Cdecl]<cef_dialog_handler_t*, cef_browser_t*, int, cef_string_utf16_t*, cef_string_utf16_t*, nint, nint, nint, cef_file_dialog_callback_t*, int> on_file_dialog;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct cef_jsdialog_callback_t
{
    public cef_base_ref_counted_t @base;
    public delegate* unmanaged[Cdecl]<cef_jsdialog_callback_t*, int, cef_string_utf16_t*, void> cont;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct cef_jsdialog_handler_t
{
    public cef_base_ref_counted_t @base;
    public delegate* unmanaged[Cdecl]<cef_jsdialog_handler_t*, cef_browser_t*, cef_string_utf16_t*, int, cef_string_utf16_t*, cef_string_utf16_t*, cef_jsdialog_callback_t*, int*, int> on_jsdialog;
    public delegate* unmanaged[Cdecl]<cef_jsdialog_handler_t*, cef_browser_t*, cef_string_utf16_t*, int, cef_jsdialog_callback_t*, int> on_before_unload_dialog;
    public nint on_reset_dialog_state;
    public nint on_dialog_closed;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct cef_media_access_callback_t
{
    public cef_base_ref_counted_t @base;
    public delegate* unmanaged[Cdecl]<cef_media_access_callback_t*, uint, void> cont;
    public delegate* unmanaged[Cdecl]<cef_media_access_callback_t*, void> cancel;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct cef_permission_prompt_callback_t
{
    public cef_base_ref_counted_t @base;
    public delegate* unmanaged[Cdecl]<cef_permission_prompt_callback_t*, CefPermissionRequestResult, void> cont;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct cef_permission_handler_t
{
    public cef_base_ref_counted_t @base;
    public delegate* unmanaged[Cdecl]<cef_permission_handler_t*, cef_browser_t*, cef_frame_t*, cef_string_utf16_t*, uint, cef_media_access_callback_t*, int> on_request_media_access_permission;
    public delegate* unmanaged[Cdecl]<cef_permission_handler_t*, cef_browser_t*, ulong, cef_string_utf16_t*, uint, cef_permission_prompt_callback_t*, int> on_show_permission_prompt;
    public nint on_dismiss_permission_prompt;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct cef_load_handler_t
{
    public cef_base_ref_counted_t @base;
    public delegate* unmanaged[Cdecl]<cef_load_handler_t*, cef_browser_t*, int, int, int, void> on_loading_state_change;
    public delegate* unmanaged[Cdecl]<cef_load_handler_t*, cef_browser_t*, cef_frame_t*, int, void> on_load_start;
    public delegate* unmanaged[Cdecl]<cef_load_handler_t*, cef_browser_t*, cef_frame_t*, int, void> on_load_end;
    public delegate* unmanaged[Cdecl]<cef_load_handler_t*, cef_browser_t*, cef_frame_t*, int, cef_string_utf16_t*, cef_string_utf16_t*, void> on_load_error;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct cef_display_handler_t
{
    public cef_base_ref_counted_t @base;
    public delegate* unmanaged[Cdecl]<cef_display_handler_t*, cef_browser_t*, cef_frame_t*, cef_string_utf16_t*, void> on_address_change;
    public delegate* unmanaged[Cdecl]<cef_display_handler_t*, cef_browser_t*, cef_string_utf16_t*, void> on_title_change;
    public nint on_favicon_urlchange;
    public nint on_fullscreen_mode_change;
    public nint on_tooltip;
    public nint on_status_message;
    public delegate* unmanaged[Cdecl]<cef_display_handler_t*, cef_browser_t*, int, cef_string_utf16_t*, cef_string_utf16_t*, int, int> on_console_message;
    public nint on_auto_resize;
    public nint on_loading_progress_change;
    public nint on_cursor_change;
    public nint on_media_access_change;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct cef_life_span_handler_t
{
    public cef_base_ref_counted_t @base;
    public delegate* unmanaged[Cdecl]<cef_life_span_handler_t*, cef_browser_t*, cef_frame_t*, int, cef_string_utf16_t*, cef_string_utf16_t*, CefWindowOpenDisposition, int, cef_popup_features_t*, cef_window_info_t*, cef_client_t**, cef_browser_settings_t*, nint*, int*, int> on_before_popup;
    public nint on_before_popup_aborted;
    public nint on_before_dev_tools_popup;
    public delegate* unmanaged[Cdecl]<cef_life_span_handler_t*, cef_browser_t*, void> on_after_created;
    public delegate* unmanaged[Cdecl]<cef_life_span_handler_t*, cef_browser_t*, int> do_close;
    public delegate* unmanaged[Cdecl]<cef_life_span_handler_t*, cef_browser_t*, void> on_before_close;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct cef_request_handler_t
{
    public cef_base_ref_counted_t @base;
    public delegate* unmanaged[Cdecl]<cef_request_handler_t*, cef_browser_t*, cef_frame_t*, cef_request_t*, int, int, int> on_before_browse;
    public delegate* unmanaged[Cdecl]<cef_request_handler_t*, cef_browser_t*, cef_frame_t*, cef_string_utf16_t*, CefWindowOpenDisposition, int, int> on_open_urlfrom_tab;
    public nint get_resource_request_handler;
    public nint get_auth_credentials;
    public nint on_certificate_error;
    public nint on_select_client_certificate;
    public nint on_render_view_ready;
    public nint on_render_process_unresponsive;
    public nint on_render_process_responsive;
    public delegate* unmanaged[Cdecl]<cef_request_handler_t*, cef_browser_t*, CefTerminationStatus, int, cef_string_utf16_t*, void> on_render_process_terminated;
    public nint on_document_available_in_main_frame;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct cef_download_handler_t
{
    public cef_base_ref_counted_t @base;
    public delegate* unmanaged[Cdecl]<cef_download_handler_t*, cef_browser_t*, cef_string_utf16_t*, cef_string_utf16_t*, int> can_download;
    public delegate* unmanaged[Cdecl]<cef_download_handler_t*, cef_browser_t*, cef_download_item_t*, cef_string_utf16_t*, nint, int> on_before_download;
    public nint on_download_updated;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct cef_cookie_visitor_t
{
    public cef_base_ref_counted_t @base;
    public delegate* unmanaged[Cdecl]<cef_cookie_visitor_t*, cef_cookie_t*, int, int, int*, int> visit;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct cef_set_cookie_callback_t
{
    public cef_base_ref_counted_t @base;
    public delegate* unmanaged[Cdecl]<cef_set_cookie_callback_t*, int, void> on_complete;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct cef_delete_cookies_callback_t
{
    public cef_base_ref_counted_t @base;
    public delegate* unmanaged[Cdecl]<cef_delete_cookies_callback_t*, int, void> on_complete;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct cef_completion_callback_t
{
    public cef_base_ref_counted_t @base;
    public delegate* unmanaged[Cdecl]<cef_completion_callback_t*, void> on_complete;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct cef_request_context_handler_t
{
    public cef_base_ref_counted_t @base;
    public delegate* unmanaged[Cdecl]<cef_request_context_handler_t*, cef_request_context_t*, void> on_request_context_initialized;
    public nint get_resource_request_handler;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct cef_browser_t
{
    public cef_base_ref_counted_t @base;
    public delegate* unmanaged[Cdecl]<cef_browser_t*, int> is_valid;
    public delegate* unmanaged[Cdecl]<cef_browser_t*, cef_browser_host_t*> get_host;
    public delegate* unmanaged[Cdecl]<cef_browser_t*, int> can_go_back;
    public delegate* unmanaged[Cdecl]<cef_browser_t*, void> go_back;
    public delegate* unmanaged[Cdecl]<cef_browser_t*, int> can_go_forward;
    public delegate* unmanaged[Cdecl]<cef_browser_t*, void> go_forward;
    public delegate* unmanaged[Cdecl]<cef_browser_t*, int> is_loading;
    public delegate* unmanaged[Cdecl]<cef_browser_t*, void> reload;
    public delegate* unmanaged[Cdecl]<cef_browser_t*, void> reload_ignore_cache;
    public delegate* unmanaged[Cdecl]<cef_browser_t*, void> stop_load;
    public delegate* unmanaged[Cdecl]<cef_browser_t*, int> get_identifier;
    public nint is_same;
    public nint is_popup;
    public nint has_document;
    public delegate* unmanaged[Cdecl]<cef_browser_t*, cef_frame_t*> get_main_frame;
    public delegate* unmanaged[Cdecl]<cef_browser_t*, cef_frame_t*> get_focused_frame;
    public nint get_frame_by_identifier;
    public nint get_frame_by_name;
    public nint get_frame_count;
    public nint get_frame_identifiers;
    public nint get_frame_names;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct cef_browser_host_t
{
    public cef_base_ref_counted_t @base;
    public delegate* unmanaged[Cdecl]<cef_browser_host_t*, cef_browser_t*> get_browser;
    public delegate* unmanaged[Cdecl]<cef_browser_host_t*, int, void> close_browser;
    public delegate* unmanaged[Cdecl]<cef_browser_host_t*, int> try_close_browser;
    public nint is_ready_to_be_closed;
    public delegate* unmanaged[Cdecl]<cef_browser_host_t*, int, void> set_focus;
    public nint get_window_handle;
    public nint get_opener_window_handle;
    public nint get_opener_identifier;
    public nint has_view;
    public nint get_client;
    public delegate* unmanaged[Cdecl]<cef_browser_host_t*, cef_request_context_t*> get_request_context;
    public nint can_zoom;
    public nint zoom;
    public nint get_default_zoom_level;
    public nint get_zoom_level;
    public nint set_zoom_level;
    public nint run_file_dialog;
    public nint start_download;
    public nint download_image;
    public nint print;
    public nint print_to_pdf;
    public nint find;
    public nint stop_finding;
    public nint show_dev_tools;
    public nint close_dev_tools;
    public nint has_dev_tools;
    public nint send_dev_tools_message;
    public nint execute_dev_tools_method;
    public nint add_dev_tools_message_observer;
    public nint get_navigation_entries;
    public nint replace_misspelling;
    public nint add_word_to_dictionary;
    public nint is_window_rendering_disabled;
    public delegate* unmanaged[Cdecl]<cef_browser_host_t*, void> was_resized;
    public delegate* unmanaged[Cdecl]<cef_browser_host_t*, int, void> was_hidden;
    public delegate* unmanaged[Cdecl]<cef_browser_host_t*, void> notify_screen_info_changed;
    public delegate* unmanaged[Cdecl]<cef_browser_host_t*, CefPaintElementType, void> invalidate;
    public nint send_external_begin_frame;
    public delegate* unmanaged[Cdecl]<cef_browser_host_t*, cef_key_event_t*, void> send_key_event;
    public delegate* unmanaged[Cdecl]<cef_browser_host_t*, cef_mouse_event_t*, CefMouseButtonType, int, int, void> send_mouse_click_event;
    public delegate* unmanaged[Cdecl]<cef_browser_host_t*, cef_mouse_event_t*, int, void> send_mouse_move_event;
    public delegate* unmanaged[Cdecl]<cef_browser_host_t*, cef_mouse_event_t*, int, int, void> send_mouse_wheel_event;
    public nint send_touch_event;
    public nint send_capture_lost_event;
    public nint notify_move_or_resize_started;
    public nint get_windowless_frame_rate;
    public delegate* unmanaged[Cdecl]<cef_browser_host_t*, int, void> set_windowless_frame_rate;
    public nint ime_set_composition;
    public delegate* unmanaged[Cdecl]<cef_browser_host_t*, cef_string_utf16_t*, cef_range_t*, int, void> ime_commit_text;
    public nint ime_finish_composing_text;
    public nint ime_cancel_composition;
    public nint drag_target_drag_enter;
    public nint drag_target_drag_over;
    public nint drag_target_drag_leave;
    public nint drag_target_drop;
    public nint drag_source_ended_at;
    public nint drag_source_system_drag_ended;
    public nint get_visible_navigation_entry;
    public nint set_accessibility_state;
    public nint set_auto_resize_enabled;
    public nint set_audio_muted;
    public nint is_audio_muted;
    public nint is_fullscreen;
    public nint exit_fullscreen;
    public nint can_execute_chrome_command;
    public nint execute_chrome_command;
    public nint is_render_process_unresponsive;
    public nint get_runtime_style;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct cef_frame_t
{
    public cef_base_ref_counted_t @base;
    public delegate* unmanaged[Cdecl]<cef_frame_t*, int> is_valid;
    public delegate* unmanaged[Cdecl]<cef_frame_t*, void> undo;
    public delegate* unmanaged[Cdecl]<cef_frame_t*, void> redo;
    public delegate* unmanaged[Cdecl]<cef_frame_t*, void> cut;
    public delegate* unmanaged[Cdecl]<cef_frame_t*, void> copy;
    public delegate* unmanaged[Cdecl]<cef_frame_t*, void> paste;
    public delegate* unmanaged[Cdecl]<cef_frame_t*, void> paste_and_match_style;
    public delegate* unmanaged[Cdecl]<cef_frame_t*, void> del;
    public delegate* unmanaged[Cdecl]<cef_frame_t*, void> select_all;
    public nint view_source;
    public nint get_source;
    public nint get_text;
    public nint load_request;
    public delegate* unmanaged[Cdecl]<cef_frame_t*, cef_string_utf16_t*, void> load_url;
    public delegate* unmanaged[Cdecl]<cef_frame_t*, cef_string_utf16_t*, cef_string_utf16_t*, int, void> execute_java_script;
    public delegate* unmanaged[Cdecl]<cef_frame_t*, int> is_main;
    public nint is_focused;
    public nint get_name;
    public nint get_identifier;
    public nint get_parent;
    public delegate* unmanaged[Cdecl]<cef_frame_t*, cef_string_utf16_t*> get_url;
    public delegate* unmanaged[Cdecl]<cef_frame_t*, cef_browser_t*> get_browser;
    public nint get_v8context;
    public nint visit_dom;
    public nint create_urlrequest;
    public nint send_process_message;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct cef_preference_manager_t
{
    public cef_base_ref_counted_t @base;
    public nint has_preference;
    public nint get_preference;
    public nint get_all_preferences;
    public nint can_set_preference;
    public nint set_preference;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct cef_request_context_t
{
    public cef_preference_manager_t @base;
    public nint is_same;
    public nint is_sharing_with;
    public nint is_global;
    public nint get_handler;
    public delegate* unmanaged[Cdecl]<cef_request_context_t*, cef_string_utf16_t*> get_cache_path;
    public delegate* unmanaged[Cdecl]<cef_request_context_t*, cef_completion_callback_t*, cef_cookie_manager_t*> get_cookie_manager;
    public nint register_scheme_handler_factory;
    public nint clear_scheme_handler_factories;
    public nint clear_certificate_exceptions;
    public delegate* unmanaged[Cdecl]<cef_request_context_t*, cef_completion_callback_t*, void> clear_http_auth_credentials;
    public nint close_all_connections;
    public nint resolve_host;
    public nint get_media_router;
    public nint get_website_setting;
    public nint set_website_setting;
    public nint get_content_setting;
    public nint set_content_setting;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct cef_cookie_manager_t
{
    public cef_base_ref_counted_t @base;
    public delegate* unmanaged[Cdecl]<cef_cookie_manager_t*, cef_cookie_visitor_t*, int> visit_all_cookies;
    public delegate* unmanaged[Cdecl]<cef_cookie_manager_t*, cef_string_utf16_t*, int, cef_cookie_visitor_t*, int> visit_url_cookies;
    public delegate* unmanaged[Cdecl]<cef_cookie_manager_t*, cef_string_utf16_t*, cef_cookie_t*, cef_set_cookie_callback_t*, int> set_cookie;
    public delegate* unmanaged[Cdecl]<cef_cookie_manager_t*, cef_string_utf16_t*, cef_string_utf16_t*, cef_delete_cookies_callback_t*, int> delete_cookies;
    public delegate* unmanaged[Cdecl]<cef_cookie_manager_t*, cef_completion_callback_t*, int> flush_store;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct cef_request_t
{
    public cef_base_ref_counted_t @base;
    public nint is_read_only;
    public delegate* unmanaged[Cdecl]<cef_request_t*, cef_string_utf16_t*> get_url;
    public nint set_url;
    public delegate* unmanaged[Cdecl]<cef_request_t*, cef_string_utf16_t*> get_method;
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct cef_download_item_t
{
    public cef_base_ref_counted_t @base;
    public nint is_valid;
    public nint is_in_progress;
    public nint is_complete;
    public nint is_canceled;
    public nint is_interrupted;
    public nint get_interrupt_reason;
    public nint get_current_speed;
    public nint get_percent_complete;
    public delegate* unmanaged[Cdecl]<cef_download_item_t*, long> get_total_bytes;
    public nint get_received_bytes;
    public nint get_start_time;
    public nint get_end_time;
    public nint get_full_path;
    public nint get_id;
    public delegate* unmanaged[Cdecl]<cef_download_item_t*, cef_string_utf16_t*> get_url;
    public nint get_original_url;
    public delegate* unmanaged[Cdecl]<cef_download_item_t*, cef_string_utf16_t*> get_suggested_file_name;
    public nint get_content_disposition;
    public delegate* unmanaged[Cdecl]<cef_download_item_t*, cef_string_utf16_t*> get_mime_type;
}

#endregion

#region Dynamic libcef.so Loader

/// <summary>
/// Safe, lazy dynamic loader for <c>libcef.so</c> on Linux x64/arm64 using <see cref="NativeLibrary.TryLoad"/>.
/// Fails gracefully without throwing <see cref="DllNotFoundException"/> when CEF has not been installed yet.
/// </summary>
public sealed unsafe class CefNativeLibrary : IDisposable
{
    /// <summary>
    /// Pinned CEF C API version (133.x ABI, supported by CEF 133 through 156+ via cef_api_hash).
    /// </summary>
    public const int TargetCefApiVersion = 13300;

    private nint _handle;
    private int _disposed;

    public string LibraryPath { get; }
    public string? ApiHash { get; }
    public string? ReportedVersion { get; }

    internal readonly delegate* unmanaged[Cdecl]<cef_main_args_t*, cef_app_t*, nint, int> ExecuteProcess;
    internal readonly delegate* unmanaged[Cdecl]<cef_main_args_t*, cef_settings_t*, cef_app_t*, nint, int> Initialize;
    internal readonly delegate* unmanaged[Cdecl]<void> Shutdown;
    internal readonly delegate* unmanaged[Cdecl]<void> DoMessageLoopWork;
    internal readonly delegate* unmanaged[Cdecl]<void> QuitMessageLoop;
    internal readonly delegate* unmanaged[Cdecl]<cef_window_info_t*, cef_client_t*, cef_string_utf16_t*, cef_browser_settings_t*, nint, cef_request_context_t*, cef_browser_t*> CreateBrowserSync;
    internal readonly delegate* unmanaged[Cdecl]<cef_request_context_settings_t*, nint, cef_request_context_t*> CreateRequestContext;
    internal readonly delegate* unmanaged[Cdecl]<cef_request_context_t*> GetGlobalRequestContext;
    internal readonly delegate* unmanaged[Cdecl]<cef_completion_callback_t*, cef_cookie_manager_t*> GetGlobalCookieManager;
    internal readonly delegate* unmanaged[Cdecl]<char*, nuint, cef_string_utf16_t*, int, int> StringUtf16Set;
    internal readonly delegate* unmanaged[Cdecl]<cef_string_utf16_t*, void> StringUtf16Clear;
    internal readonly delegate* unmanaged[Cdecl]<cef_string_utf16_t*, void> StringUserFreeUtf16Free;
    internal readonly delegate* unmanaged[Cdecl]<CefThreadId, int> CurrentlyOn;

    private CefNativeLibrary(
        nint handle,
        string libraryPath,
        string? apiHash,
        string? reportedVersion,
        nint executeProcess,
        nint initialize,
        nint shutdown,
        nint doMessageLoopWork,
        nint quitMessageLoop,
        nint createBrowserSync,
        nint createRequestContext,
        nint getGlobalRequestContext,
        nint getGlobalCookieManager,
        nint stringUtf16Set,
        nint stringUtf16Clear,
        nint stringUserFreeUtf16Free,
        nint currentlyOn)
    {
        _handle = handle;
        LibraryPath = libraryPath;
        ApiHash = apiHash;
        ReportedVersion = reportedVersion;
        ExecuteProcess = (delegate* unmanaged[Cdecl]<cef_main_args_t*, cef_app_t*, nint, int>)executeProcess;
        Initialize = (delegate* unmanaged[Cdecl]<cef_main_args_t*, cef_settings_t*, cef_app_t*, nint, int>)initialize;
        Shutdown = (delegate* unmanaged[Cdecl]<void>)shutdown;
        DoMessageLoopWork = (delegate* unmanaged[Cdecl]<void>)doMessageLoopWork;
        QuitMessageLoop = (delegate* unmanaged[Cdecl]<void>)quitMessageLoop;
        CreateBrowserSync = (delegate* unmanaged[Cdecl]<cef_window_info_t*, cef_client_t*, cef_string_utf16_t*, cef_browser_settings_t*, nint, cef_request_context_t*, cef_browser_t*>)createBrowserSync;
        CreateRequestContext = (delegate* unmanaged[Cdecl]<cef_request_context_settings_t*, nint, cef_request_context_t*>)createRequestContext;
        GetGlobalRequestContext = (delegate* unmanaged[Cdecl]<cef_request_context_t*>)getGlobalRequestContext;
        GetGlobalCookieManager = (delegate* unmanaged[Cdecl]<cef_completion_callback_t*, cef_cookie_manager_t*>)getGlobalCookieManager;
        StringUtf16Set = (delegate* unmanaged[Cdecl]<char*, nuint, cef_string_utf16_t*, int, int>)stringUtf16Set;
        StringUtf16Clear = (delegate* unmanaged[Cdecl]<cef_string_utf16_t*, void>)stringUtf16Clear;
        StringUserFreeUtf16Free = (delegate* unmanaged[Cdecl]<cef_string_utf16_t*, void>)stringUserFreeUtf16Free;
        CurrentlyOn = (delegate* unmanaged[Cdecl]<CefThreadId, int>)currentlyOn;
    }

    public static bool TryLoad(string libCefPath, out CefNativeLibrary? library, out string? error)
    {
        library = null;
        error = null;
        if (string.IsNullOrWhiteSpace(libCefPath))
        {
            error = "CEF library path is empty.";
            return false;
        }
        if (!File.Exists(libCefPath))
        {
            error = $"CEF library not found at '{libCefPath}'.";
            return false;
        }

        if (!NativeLibrary.TryLoad(libCefPath, out var handle))
        {
            error = $"Failed to load native CEF library '{libCefPath}'. Ensure required system dependencies (libnss3, libatk, libgbm, libasound) are installed.";
            return false;
        }

        static bool Resolve(nint h, string name, out nint ptr, out string? missing)
        {
            if (NativeLibrary.TryGetExport(h, name, out ptr) && ptr != nint.Zero)
            {
                missing = null;
                return true;
            }
            missing = name;
            return false;
        }

        string? missingExport = null;
        if (!Resolve(handle, "cef_execute_process", out var executeProcess, out missingExport)
            || !Resolve(handle, "cef_initialize", out var initialize, out missingExport)
            || !Resolve(handle, "cef_shutdown", out var shutdown, out missingExport)
            || !Resolve(handle, "cef_do_message_loop_work", out var doMessageLoopWork, out missingExport)
            || !Resolve(handle, "cef_quit_message_loop", out var quitMessageLoop, out missingExport)
            || !Resolve(handle, "cef_browser_host_create_browser_sync", out var createBrowserSync, out missingExport)
            || !Resolve(handle, "cef_request_context_create_context", out var createRequestContext, out missingExport)
            || !Resolve(handle, "cef_request_context_get_global_context", out var getGlobalRequestContext, out missingExport)
            || !Resolve(handle, "cef_cookie_manager_get_global_manager", out var getGlobalCookieManager, out missingExport)
            || !Resolve(handle, "cef_string_utf16_set", out var stringUtf16Set, out missingExport)
            || !Resolve(handle, "cef_string_utf16_clear", out var stringUtf16Clear, out missingExport)
            || !Resolve(handle, "cef_string_userfree_utf16_free", out var stringUserFreeUtf16Free, out missingExport)
            || !Resolve(handle, "cef_currently_on", out var currentlyOn, out missingExport))
        {
            NativeLibrary.Free(handle);
            error = $"CEF library '{libCefPath}' is missing required C API symbol '{missingExport}'.";
            return false;
        }

        string? apiHash = null;
        string? reportedVersion = null;
        if (NativeLibrary.TryGetExport(handle, "cef_version_info", out var versionInfoPtr) && versionInfoPtr != nint.Zero)
        {
            var versionInfo = (delegate* unmanaged[Cdecl]<int, int>)versionInfoPtr;
            // CEF version_info entries: 0=CEF_MAJOR, 1=CEF_MINOR, 2=CEF_PATCH, 4=CHROME_MAJOR, 6=CHROME_BUILD, 7=CHROME_PATCH
            var cefMajor = versionInfo(0);
            var cefMinor = versionInfo(1);
            var cefPatch = versionInfo(2);
            var chromeMajor = versionInfo(4);
            var chromeBuild = versionInfo(6);
            var chromePatch = versionInfo(7);
            if (cefMajor > 0)
                reportedVersion = $"{cefMajor}.{cefMinor}.{cefPatch}+chromium-{chromeMajor}.0.{chromeBuild}.{chromePatch}";
        }

        if (NativeLibrary.TryGetExport(handle, "cef_api_hash", out var apiHashPtr) && apiHashPtr != nint.Zero)
        {
            // CEF 133+ requires configuring the C API version by calling cef_api_hash(CEF_API_VERSION, 0)
            // before any versioned C API wrapper runs; calling cef_api_version() first returns -1 and causes
            // LOG(FATAL) on the first CEF call. Pinning 13300 freezes all C API struct layouts across CEF 133-156+.
            if (NativeLibrary.TryGetExport(handle, "cef_api_version", out var apiVerPtr) && apiVerPtr != nint.Zero)
            {
                var getVersion = (delegate* unmanaged[Cdecl]<int>)apiVerPtr;
                var getHash = (delegate* unmanaged[Cdecl]<int, int, byte*>)apiHashPtr;
                var hashPtr = getHash(TargetCefApiVersion, 0);
                var configuredVersion = getVersion();
                if (hashPtr is null || configuredVersion != TargetCefApiVersion)
                {
                    NativeLibrary.Free(handle);
                    error = $"Installed CEF library '{libCefPath}' does not support pinned CEF C API version {TargetCefApiVersion} (active={configuredVersion}).";
                    return false;
                }
                apiHash = Marshal.PtrToStringUTF8((nint)hashPtr);
            }
            else
            {
                var getHash = (delegate* unmanaged[Cdecl]<int, byte*>)apiHashPtr;
                var hashPtr = getHash(0);
                if (hashPtr is not null) apiHash = Marshal.PtrToStringUTF8((nint)hashPtr);
            }
        }

        library = new CefNativeLibrary(
            handle,
            libCefPath,
            apiHash,
            reportedVersion,
            executeProcess,
            initialize,
            shutdown,
            doMessageLoopWork,
            quitMessageLoop,
            createBrowserSync,
            createRequestContext,
            getGlobalRequestContext,
            getGlobalCookieManager,
            stringUtf16Set,
            stringUtf16Clear,
            stringUserFreeUtf16Free,
            currentlyOn);
        return true;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        // Never dlclose(libcef.so) after CEF symbols have been loaded/configured: Chromium registers
        // global atexit handlers and TLS destructors that SIGSEGV on process exit if libcef is unmapped.
        Interlocked.Exchange(ref _handle, nint.Zero);
    }
}

#endregion

#region CEF Unmanaged Memory, String & Refcount Helpers

public static unsafe class CefNativeHelpers
{
    private static readonly DateTimeOffset CefEpochUtc = new(1601, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private sealed class RefCountedEntry(object owner, nint nativePtr, Action<nint>? onFinalRelease)
    {
        public object Owner { get; } = owner;
        public nint NativePtr { get; } = nativePtr;
        public Action<nint>? OnFinalRelease { get; } = onFinalRelease;
        public int RefCount = 1;
    }

    private static readonly ConcurrentDictionary<nint, RefCountedEntry> LiveObjects = new();

    public static DateTimeOffset? FromCefBaseTime(cef_basetime_t time)
    {
        if (time.val <= 0) return null;
        try
        {
            // 1 microsecond = 10 ticks
            var ticks = checked(time.val * 10L);
            return CefEpochUtc.AddTicks(ticks);
        }
        catch (Exception ex) when (ex is OverflowException or ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    public static cef_basetime_t ToCefBaseTime(DateTimeOffset? value)
    {
        if (value is null) return default;
        var utc = value.Value.ToUniversalTime();
        if (utc <= CefEpochUtc) return default;
        return new cef_basetime_t { val = (utc - CefEpochUtc).Ticks / 10L };
    }

    public static string ReadCefString(cef_string_utf16_t* str)
    {
        if (str is null || str->str is null || str->length == 0)
            return string.Empty;
        var len = checked((int)Math.Min(str->length, (nuint)int.MaxValue));
        return new string(str->str, 0, len);
    }

    public static string ReadAndFreeUserFreeString(CefNativeLibrary lib, cef_string_utf16_t* str)
    {
        if (str is null) return string.Empty;
        try
        {
            return ReadCefString(str);
        }
        finally
        {
            lib.StringUserFreeUtf16Free(str);
        }
    }

    public static cef_string_utf16_t CreateCefString(CefNativeLibrary lib, string? text)
    {
        cef_string_utf16_t result = default;
        if (string.IsNullOrEmpty(text)) return result;
        fixed (char* ptr = text)
        {
            lib.StringUtf16Set(ptr, (nuint)text.Length, &result, 1);
        }
        return result;
    }

    public static void ClearCefString(CefNativeLibrary lib, ref cef_string_utf16_t str)
    {
        fixed (cef_string_utf16_t* ptr = &str)
        {
            lib.StringUtf16Clear(ptr);
        }
    }

    /// <summary>
    /// Allocates an unmanaged CEF ref-counted struct whose <see cref="cef_base_ref_counted_t"/> header is wired to
    /// AOT-safe unmanaged function pointers backed by <see cref="LiveObjects"/>.
    /// </summary>
    public static T* AllocRefCounted<T>(object owner, Action<nint>? onFinalRelease = null) where T : unmanaged
    {
        var size = (nuint)sizeof(T);
        var ptr = (T*)NativeMemory.AllocZeroed(size);
        var basePtr = (cef_base_ref_counted_t*)ptr;
        basePtr->size = size;
        basePtr->add_ref = &OnAddRef;
        basePtr->release = &OnRelease;
        basePtr->has_one_ref = &OnHasOneRef;
        basePtr->has_at_least_one_ref = &OnHasAtLeastOneRef;
        LiveObjects[(nint)ptr] = new RefCountedEntry(owner, (nint)ptr, onFinalRelease);
        return ptr;
    }

    public static T? GetOwner<T>(void* nativePtr) where T : class
    {
        if (nativePtr is null) return null;
        return LiveObjects.TryGetValue((nint)nativePtr, out var entry) ? entry.Owner as T : null;
    }

    public static void AddRefNative(void* nativePtr)
    {
        if (nativePtr is null) return;
        var basePtr = (cef_base_ref_counted_t*)nativePtr;
        if (basePtr->add_ref is not null)
            basePtr->add_ref(basePtr);
    }

    public static void ReleaseNative(void* nativePtr)
    {
        if (nativePtr is null) return;
        var basePtr = (cef_base_ref_counted_t*)nativePtr;
        if (basePtr->release is not null)
            basePtr->release(basePtr);
    }

    public static int ActiveManagedWrapperCount => LiveObjects.Count;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnAddRef(cef_base_ref_counted_t* self)
    {
        if (self is null) return;
        if (LiveObjects.TryGetValue((nint)self, out var entry))
            Interlocked.Increment(ref entry.RefCount);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OnRelease(cef_base_ref_counted_t* self)
    {
        if (self is null) return 0;
        var key = (nint)self;
        if (!LiveObjects.TryGetValue(key, out var entry)) return 0;
        var remaining = Interlocked.Decrement(ref entry.RefCount);
        if (remaining > 0) return 0;
        if (LiveObjects.TryRemove(key, out _))
        {
            try { entry.OnFinalRelease?.Invoke(key); }
            catch { }
            NativeMemory.Free(self);
        }
        return 1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OnHasOneRef(cef_base_ref_counted_t* self) =>
        self is not null && LiveObjects.TryGetValue((nint)self, out var entry) && Volatile.Read(ref entry.RefCount) == 1 ? 1 : 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OnHasAtLeastOneRef(cef_base_ref_counted_t* self) =>
        self is not null && LiveObjects.TryGetValue((nint)self, out var entry) && Volatile.Read(ref entry.RefCount) >= 1 ? 1 : 0;

    /// <summary>Allocates a Linux <c>argc</c>/<c>argv</c> pair for <see cref="cef_main_args_t"/>.</summary>
    public static CefMainArgsScope AllocMainArgs(string programPath, IReadOnlyList<string> args)
    {
        var full = new string[args.Count + 1];
        full[0] = programPath;
        for (var i = 0; i < args.Count; i++) full[i + 1] = args[i];

        var argv = (byte**)NativeMemory.AllocZeroed((nuint)(full.Length + 1), (nuint)sizeof(byte*));
        for (var i = 0; i < full.Length; i++)
        {
            var utf8 = Encoding.UTF8.GetBytes(full[i]);
            var buf = (byte*)NativeMemory.Alloc((nuint)(utf8.Length + 1));
            Marshal.Copy(utf8, 0, (nint)buf, utf8.Length);
            buf[utf8.Length] = 0;
            argv[i] = buf;
        }
        argv[full.Length] = null;
        return new CefMainArgsScope(new cef_main_args_t { argc = full.Length, argv = argv });
    }
}

public sealed unsafe class CefMainArgsScope : IDisposable
{
    public cef_main_args_t Args;
    private int _disposed;

    internal CefMainArgsScope(cef_main_args_t args) => Args = args;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (Args.argv is null) return;
        for (var i = 0; i < Args.argc; i++)
        {
            if (Args.argv[i] is not null)
                NativeMemory.Free(Args.argv[i]);
        }
        NativeMemory.Free(Args.argv);
        Args.argv = null;
        Args.argc = 0;
    }
}

#endregion

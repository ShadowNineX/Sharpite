#pragma once
// Shared by the C++, Objective-C and C system webview adapters.
#include <stdint.h>
#include <stddef.h>
#if defined(_WIN32)
#define SP __declspec(dllexport)
#else
#define SP __attribute__((visibility("default")))
#endif
#ifdef __cplusplus
extern "C" {
#endif
// All functions cdecl, strings UTF-8 NUL terminated. UI thread except sp_wake.
// IDs > 0 owned by managed side. All borrowed arguments valid for duration of
// call.
typedef int (*sp_event_fn)(int id, int kind, const char *value,
                           const char *source);
// Call synchronously once per result. The receiver copies the data immediately.
typedef void (*sp_reply_fn)(void *ctx, int status, const char *mime,
                            const void *bytes, int length);
// The receiver copies a non-null stream and takes ownership of its context.
// Length -1 denotes an unknown length. Read returns a byte count, zero at EOF or
// -1 on failure. Optional cancel may run during a read. Close once after reads.
typedef struct sp_asset_stream {
  void *ctx;
  int64_t length;
  int (*read)(void *ctx, int64_t offset, void *bytes, int length);
  void (*close)(void *ctx);
  void (*cancel)(void *ctx);
} sp_asset_stream;
typedef void (*sp_asset_reply_fn)(void *ctx, int status, const char *mime,
                                  const char *headers, const void *bytes, int length,
                                  const sp_asset_stream *stream);
typedef void (*sp_asset_fn)(int id, const char *url, const char *method,
                            const char *range, const char *origin, void *ctx,
                            sp_asset_reply_fn reply);
// The host checks the ticket before calling read. Read succeeds only for an
// exact-length body and must finish synchronously while ctx is valid.
typedef int (*sp_read_body_fn)(void *ctx, void *bytes, int length);
typedef int (*sp_upload_fn)(int id, const char *url, void *ctx,
                           sp_read_body_fn read);
typedef void (*sp_asset_request_fn)(int id, int ticket, const char *url, const char *method,
                                   const char *headers, const void *body, int length);
typedef void (*sp_asset_cancel_fn)(int id, int ticket);
// Middleware callbacks and replies use the UI thread. Requests are borrowed
// during the callback. A late reply for a closed window or canceled ticket is ignored.
SP void sp_asset_middleware(sp_asset_request_fn request, sp_asset_cancel_fn cancel,
                            int middleware, const char *names);
SP void sp_asset_complete(int id, int ticket, int status, const char *mime,
                          const char *headers, const void *body, int length,
                          const sp_asset_stream *stream);
#define SP_ASSET_REQUEST_BODY_LIMIT (16 * 1024 * 1024)
#define SP_ASSET_HEADER_LIMIT (32 * 1024)
enum sp_event_kind {
  SP_WAKE = 1,       // id=0 drain host queue
  SP_NAVIGATING = 2, // top-level new document, value=url; return 1 to CANCEL
  SP_READY = 3,      // navigation completed, value=url
  SP_MESSAGE = 4,    // value=string JS sent, source=verified top document URI.
                     // Never forward subframes.
  SP_CLOSING = 5,    // return 1 to CANCEL; host hides if tray
  SP_CLOSED = 6,     // window destroyed
  SP_MENU = 7,       // id=0 tray, else window; value=decimal action index
  SP_ERROR = 8,      // value=description
  SP_TRAY_LOST = 9,
  SP_TRAY_READY = 10, // an asynchronous tray host has accepted the icon
  SP_COMMITTED = 11, // top-level new document committed, value=url
  SP_LOAD_FAILED = 12, // committed page failed, value=description
  SP_PROVISIONAL_FAILED = 13, // no replacement committed, value=description
  SP_MAXIMIZE_HOVER = 14, // native caption button state, value=enter or leave
  SP_WINDOW_CHANGED = 15, // position, size, focus, visibility or state changed
  SP_THEME_CHANGED = 16, // id=0, value="dark"/"light"
  SP_FILE_DROP = 17, // id=window, value=one absolute path per event
  SP_HOTKEY = 18, // id=0, value=registration index in decimal
  SP_PROCESS_LOST = 19, // id=window, value=diagnostic; host decides recovery
  SP_CONTEXT = 20, // id=window, value=menu item index in decimal
  SP_OPEN_URL = 21, // id=0, value=macOS application URL, returns whether accepted
  SP_APP_ACTION = 22, // id=0, value=registered Dock command ID
  SP_TASKBAR_READY = 23, // restore cached shell state after Explorer restarts
  SP_CHROMIUM_INPUT = 24, // native Wayland input for the windowless Chromium host
  SP_HOTKEY_RELEASED = 25, // id=0, value=registration index in decimal
  SP_HOTKEY_PORTAL_BOUND = 26, // id=0, value=registration index, source=bound/cancelled/unavailable
  SP_HOTKEY_PORTAL_CLOSED = 27 // id=0, value=registration index
};
#define SP_ABI_VERSION 19
SP int sp_abi_version(void);
#if defined(__linux__)
// Select a native container without initializing the system webview.
SP int sp_chromium_mode(void);
SP uintptr_t sp_chromium_parent(int id, int *width, int *height);
SP int sp_chromium_wayland(void);
SP int sp_chromium_scale(int id);
SP int sp_chromium_paint(int id, int full_width, int full_height, int x, int y,
                         int width, int height, const void *bytes, int length);
SP void sp_chromium_cursor(int id, const char *name);
#endif
#ifndef _WIN32
SP int sp_theme(void); // 1 dark, 0 light, -1 unavailable
// Modifiers: Alt 1, Control 2, Shift 4, Super/Win 8. Key = single ASCII A-Z/0-9 or F1..F24.
// NULL key unregisters. Returns 1 on success, 2 while awaiting the portal, or 0 on failure.
SP int sp_hotkey(int index, int modifiers, const char *key);
#ifdef __linux__
SP int sp_use_hotkey_portal(const char *app_id); // Selects the portal for a Wayland session.
#endif
// UTF8 menu rows: depth TAB flags TAB modifiers TAB key TAB label, LF separated.
// Flags: 1 separator, 2 submenu, 4 checkbox, 8 checked, 16 disabled.
// Index = 0-based row including separators and submenu roots. Plain label rows accepted for compatibility.
SP int sp_context_menu(int id, const char *menu); // popup at cursor; command = SP_CONTEXT
#endif
enum sp_extra_kind {
  SP_DROPS = 1, // a: enable
  SP_PROGRESS, // a: -1 none, -2 indeterminate, 0..100 percent
  SP_BADGE, // text: "" clears
  SP_FLASH, // a: 1 start, 0 stop
  SP_BACKDROP, // a: 0 none, 1 blur, 2 mica, 3 acrylic
  SP_DEVTOOLS, // a: 1 open, 0 close
  SP_CLEAR_DATA, // a: 1 cache, 2 cookies, 3 both
  SP_TITLE_BAR_THEME, // a: sp_title_bar_theme
  SP_PROGRESS_PAUSED, SP_PROGRESS_ERROR, // a: 0..100 percent
  SP_APP_ACTIONS, // text: ID TAB title rows separated by LF, empty clears
  SP_OWNER, // a: owner ID or 0 to detach
  SP_IGNORE_CURSOR_EVENTS, SP_FOCUSABLE // a: 0 disabled, 1 enabled
};
enum sp_title_bar_theme { SP_THEME_SYSTEM, SP_THEME_LIGHT, SP_THEME_DARK };
SP int sp_extra(int id, int kind, int a, const char *text); // 1 accepted, 0 unavailable
SP int sp_init(sp_event_fn event_cb,
               sp_asset_fn asset_cb, sp_upload_fn upload_cb); // 1 success, 0 failure
SP int sp_supports_upload(void);
#ifdef _WIN32
// The managed host owns the parent window and its UI thread.
SP uintptr_t sp_webview_module(void);
SP int sp_webview_attach(int id, uintptr_t parent, const wchar_t *url,
                         const wchar_t *script, int transparent, int borderless,
                         const wchar_t *folder, int width, int height);
SP void sp_webview_bounds(int id, int moved, int width, int height);
SP void sp_webview_detach(int id);
#else
// GTK and AppKit decode the embedded image. Neither input is retained.
SP void sp_app_icon(const char *entry_path, const void *image, int length);
SP int sp_app_icon_file(const char *path); // absolute .png
// Show the window and inject init_js at document start. Returns 1 on success.
SP int sp_create_window(int id, const char *title, int width, int height,
                        const char *url, const char *init_js, int transparent,
                        int borderless, const char *profile, int title_bar_theme);
#endif
enum sp_window_command {
  SP_DRAG = 1, SP_MINIMIZE = 2, SP_MAXIMIZE = 3, SP_RESTORE = 4,
  SP_TOGGLE_MAXIMIZE = 5
};
#ifndef _WIN32
SP void sp_window_action(int id, int action);
#endif
// Logical window sizes. Screen positions use the platform desktop coordinate
// space (physical pixels on Windows). Booleans are 0 or 1. Zoom is percent.
enum sp_control_kind {
  SP_TITLE = 1, SP_SIZE, SP_POSITION, SP_CENTER, SP_FOCUS, SP_TOPMOST,
  SP_RESIZABLE, SP_FULLSCREEN, SP_MIN_SIZE, SP_MAX_SIZE, SP_ZOOM,
  SP_BACK, SP_FORWARD, SP_PRINT, SP_DECORATIONS, SP_DECORATIONS_QUERY
};
// Returns 1 when accepted, 0 when unavailable. Size limits (0,0) clear.
// SP_DECORATIONS_QUERY returns 1 for decorated, 2 for undecorated, and 0 if unavailable.
SP int sp_control(int id, int command, int a, int b, const char *text);
#ifndef _WIN32
// Logical content size limits, with zero clearing each dimension independently.
SP int sp_set_size_constraints(int id, int min_width, int min_height,
                              int max_width, int max_height);
typedef struct sp_placement_rect {
  int x, y, width, height;
} sp_placement_rect;
typedef struct sp_placement_info {
  sp_placement_rect work, icon;
  int width, height, offset_x, offset_y;
} sp_placement_info;
// Fills caller-owned geometry in the coordinate space used by SP_POSITION.
// Returns 0 when positioning or requested tray geometry is unavailable.
SP int sp_placement_geometry(int id, int relative_to_tray, sp_placement_info *out);
#endif
typedef struct sp_window_info {
  int x, y, width, height, visible, focused, minimized, maximized, fullscreen,
      topmost, resizable, zoom, can_back, can_forward;
} sp_window_info;
SP int sp_inspect(int id, sp_window_info *out);
typedef struct sp_display_info {
  int x, y, width, height, work_x, work_y, work_width, work_height;
  int scale_percent, primary, current;
} sp_display_info;
typedef void (*sp_display_fn)(void *ctx, const char *name, const sp_display_info *info);
// Reports each display synchronously, in desktop coordinates.
#ifndef _WIN32
SP int sp_displays(int id, void *ctx, sp_display_fn reply);
// Synchronous replies. One 200 per path/text (UTF-8), 204 for cancel/no
// text, 500 for failure. Alert and confirm use text as the dialog body,
// save uses it as a suggested filename. Confirm returns 200 for acceptance.
enum sp_dialog_kind {
  SP_OPEN_FILES = 1, SP_OPEN_FOLDER, SP_SAVE_FILE, SP_CONFIRM, SP_OPEN_FILE,
  SP_OPEN_FOLDERS
};
SP void sp_dialog(int id, int kind, const char *title, const char *text,
                  void *ctx, sp_reply_fn reply);
// Optional absolute UTF-8 directory and comma-separated bare extensions.
SP void sp_dialog_ex(int id, int kind, const char *title, const char *text,
                     const char *directory, const char *extensions, void *ctx,
                     sp_reply_fn reply);
SP void sp_clipboard_read(void *ctx, sp_reply_fn reply);
SP int sp_clipboard_write(const char *text); // NULL clears the clipboard
SP int sp_clipboard_write_formats(const char *text, const char *html, int sensitive);
// Top-down, tightly packed, straight-alpha RGBA8. Read replies synchronously
// once with 1 for borrowed pixels, 0 for no image, or -1 for failure.
typedef void (*sp_clipboard_image_reply_fn)(void *ctx, int status, int width, int height,
                                            const unsigned char *data, int length);
SP void sp_clipboard_read_image(void *ctx, sp_clipboard_image_reply_fn reply);
SP int sp_clipboard_write_image(int width, int height, const unsigned char *data, int length);
#define SP_CLIPBOARD_IMAGE_LIMIT (64 * 1024 * 1024 - 8)
static inline int sp_clipboard_image_size(int width, int height) {
  if (width <= 0 || height <= 0 || width > SP_CLIPBOARD_IMAGE_LIMIT / 4 / height)
    return 0;
  return width * height * 4;
}
SP int sp_open_url(const char *url); // absolute http(s) URL checked by host
SP int sp_open_path(const char *path); // absolute local path checked by host
// access: 1 read, 2 write, 3 both. create: 0 existing, 1 if missing, 2 exclusive.
SP int sp_open_regular_file(const char *path, int access, int create); // access bit 2 requests append
SP int sp_write_append(intptr_t descriptor, const uint8_t *bytes, int length);
SP int sp_reveal_paths(int count, const char *const *paths);
#endif
// Only serve https://sharpite.localhost/ on Windows; sharpite://localhost/ on
// Mac and Linux. JS -> host string via window.chrome.webview.postMessage(str)
// or window.webkit.messageHandlers.sharpite.postMessage(str) host -> JS run
// globalThis.__sharpiteReceive(JSON-escaped string) in main frame; Windows may
// instead use PostWebMessageAsString.
SP void sp_send(int id, const char *message);
#ifndef _WIN32
SP void sp_run(void);    // returns after sp_quit
SP void sp_wake(void);   // THREAD SAFE: enqueue SP_WAKE onto UI
SP void sp_quit(void);   // force close all and exit loop, bypass SP_CLOSING
#endif
SP void sp_reload(int id);
#ifndef _WIN32
SP void sp_show(int id); // restore + focus
SP void sp_hide(int id);
SP void sp_close(int id);
enum sp_tray_status { SP_TRAY_UNAVAILABLE, SP_TRAY_ACTIVE, SP_TRAY_PENDING };
SP int
sp_tray(const char *tooltip, const char *icon_path,
        const char *menu); // sp_tray_status. empty icon=app default. menu = LF
                           // separated labels; '-' = separator. indexes zero
                           // based including separators. No auto items.
SP int sp_menu(int id, const char *menu); // same labels, attach window menu
#endif
#if defined(__APPLE__)
// Configure one panel before creating its native window. Cancel any unused configuration.
SP int sp_notch_prepare(int windowId, int width, int height, uint32_t display, int animated, double duration);
SP void sp_notch_cancel(int windowId);
SP int sp_notch_show(int windowId);
SP int sp_notch_hide(int windowId);
// LocalAuthentication. The status and prompt entry points run on the UI thread.
// Status returns 0 ready, 1 unavailable, 2 not enrolled, 3 locked out or 4 no passcode.
SP int sp_mac_auth_status(int credentials, int *touch_id);
// A successful start returns an owned request. Poll and release may run on any
// thread. Releasing invalidates the context even if the request is still pending.
SP void *sp_mac_auth_start(int credentials, const char *reason, const char *cancel_title);
SP int sp_mac_auth_result(void *request); // 0 pending, 1 success, 2 canceled, 3 failed, 4 unavailable
SP void sp_mac_auth_release(void *request);
#endif
// Submission status only. The desktop controls banner visibility.
enum sp_notification_result {
  SP_NOTIFICATION_UNAVAILABLE = 0,
  SP_NOTIFICATION_SUBMITTED = 1,
  SP_NOTIFICATION_QUIET = 2
};
#ifndef _WIN32
SP int sp_notify(const char *title, const char *body);
SP void sp_alert(int id, const char *title, const char *body);
SP void sp_pick_file(
    int id, void *ctx,
    sp_reply_fn reply); // sync modal reply 200 UTF8 path, 204 cancelled
#endif
#ifdef __cplusplus
}
#endif

#pragma once
// Shared by the C++, Objective-C and C system webview adapters.
#include <stdint.h>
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
// Call synchronously once; receiver copies bytes and strings before return.
typedef void (*sp_reply_fn)(void *ctx, int status, const char *mime,
                            const void *bytes, int length);
typedef void (*sp_asset_fn)(int id, const char *url, void *ctx,
                            sp_reply_fn reply);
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
  SP_TRAY_READY = 10 // an asynchronous tray host has accepted the icon
};
SP int sp_init(sp_event_fn event_cb,
               sp_asset_fn asset_cb); // 1 success, 0 failure
SP int sp_create(int id, const char *title, int width, int height,
                 const char *url,
                 const char *init_js); // 1 success. show window. Inject init_js
                                       // document-start main frame.
// Only serve https://sharpite.localhost/ on Windows; sharpite://localhost/ on
// Mac and Linux. JS -> host string via window.chrome.webview.postMessage(str)
// or window.webkit.messageHandlers.sharpite.postMessage(str) host -> JS run
// globalThis.__sharpiteReceive(JSON-escaped string) in main frame; Windows may
// instead use PostWebMessageAsString.
SP void sp_send(int id, const char *message);
SP void sp_run(void);    // returns after sp_quit
SP void sp_wake(void);   // THREAD SAFE: enqueue SP_WAKE onto UI
SP void sp_quit(void);   // force close all and exit loop, bypass SP_CLOSING
SP void sp_show(int id); // restore + focus
SP void sp_hide(int id);
SP void sp_close(int id);
SP void sp_reload(int id);
SP int
sp_tray(const char *tooltip, const char *icon_path,
        const char *menu); // 1 if available. empty icon=app default. menu = LF
                           // separated labels; '-' = separator. indexes zero
                           // based including separators. No auto items.
SP int sp_menu(int id, const char *menu); // same labels, attach window menu
SP void sp_notify(const char *title, const char *body);
SP void sp_alert(int id, const char *title, const char *body);
SP void sp_pick_file(
    int id, void *ctx,
    sp_reply_fn reply); // sync modal reply 200 UTF8 path, 204 cancelled
#ifdef __cplusplus
}
#endif

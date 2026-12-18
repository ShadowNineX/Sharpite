#include "../include/sharpite.hpp"
#include <gtk/gtk.h>
#ifdef GDK_WINDOWING_WAYLAND
#include <gdk/gdkwayland.h>
#endif
#ifdef GDK_WINDOWING_X11
#include <gdk/gdkx.h>
#endif
#include <stdlib.h>
#include <string.h>
#include <webkit2/webkit2.h>

typedef struct {
  int id;
  int title_bar_theme;
  GtkWidget *window;
  GtkWidget *box;
  GtkWidget *menu;
  GtkWidget *context_menu;
  GtkWidget *surface;
  cairo_surface_t *pixels;
  GtkIMContext *input;
  int clicks, click_x, click_y;
  guint click_button;
  guint32 click_time;
  WebKitWebView *view;
  gboolean ready;
  gboolean load_failed;
  gboolean privileged;
  char *origin;
} SharpiteWindow;
static sp_event_fn events;
static sp_asset_fn assets;
static GHashTable *windows;
static GdkPixbuf *app_icon;
static GtkStatusIcon *tray;
static GtkWidget *tray_menu;
static gboolean quitting;
static gboolean chromium;
static SharpiteWindow *lookup(int id) {
  return windows ? g_hash_table_lookup(windows, GINT_TO_POINTER(id)) : NULL;
}
static int emit(int id, int kind, const char *v, const char *s) {
  return events ? events(id, kind, v, s) : 0;
}
#include "wayland.h"
static gboolean wake_cb(gpointer p) {
  (void)p;
  emit(0, SP_WAKE, NULL, NULL);
  return G_SOURCE_REMOVE;
}
SP void sp_wake(void) { g_idle_add(wake_cb, NULL); }
static void response(void *ctx, int status, const char *mime, const void *bytes,
                     int length) {
  WebKitURISchemeRequest *r = ctx;
  if (status != 200 || length < 0 || (!bytes && length)) {
    GError *e = g_error_new_literal(g_quark_from_static_string("sharpite"),
                                    status, "Asset unavailable");
    webkit_uri_scheme_request_finish_error(r, e);
    g_error_free(e);
    return;
  }
  void *copy = g_memdup2(bytes, (gsize)length);
  GInputStream *stream =
      g_memory_input_stream_new_from_data(copy, length, g_free);
  WebKitURISchemeResponse *response =
      webkit_uri_scheme_response_new(stream, length);
  webkit_uri_scheme_response_set_content_type(
      response, mime ? mime : "application/octet-stream");
  SoupMessageHeaders *headers =
      soup_message_headers_new(SOUP_MESSAGE_HEADERS_RESPONSE);
  soup_message_headers_append(headers, "Content-Security-Policy",
                              "frame-src 'none'; child-src 'none'; object-src "
                              "'none'; frame-ancestors 'none'");
  /* WebKit takes ownership of the headers. */
  webkit_uri_scheme_response_set_http_headers(response, headers);
  webkit_uri_scheme_request_finish_with_response(r, response);
  g_object_unref(response);
  g_object_unref(stream);
}
static void scheme(WebKitURISchemeRequest *r, gpointer p) {
  (void)p;
  WebKitWebView *v = webkit_uri_scheme_request_get_web_view(r);
  SharpiteWindow *w = g_object_get_data(G_OBJECT(v), "sharpite-window");
  if (w && assets)
    assets(w->id, webkit_uri_scheme_request_get_uri(r), r, response);
  else
    response(r, 404, NULL, NULL, 0);
}
static gboolean close_cb(GtkWidget *widget, GdkEvent *e, gpointer data) {
  (void)widget;
  (void)e;
  SharpiteWindow *w = data;
  return !quitting && emit(w->id, SP_CLOSING, NULL, NULL);
}
static void destroyed(GtkWidget *widget, gpointer data) {
  (void)widget;
  SharpiteWindow *w = data;
  int id = w->id;
  if (w->context_menu)
    gtk_widget_destroy(w->context_menu);
  // The view and its content manager can outlive the parent during shutdown.
  g_signal_handlers_disconnect_by_data(w->window, w);
  g_signal_handlers_disconnect_by_data(w->surface, w);
  if (w->pixels) cairo_surface_destroy(w->pixels);
  if (w->input) {
    g_signal_handlers_disconnect_by_data(w->input, w);
    gtk_im_context_set_client_window(w->input, NULL);
    g_object_unref(w->input);
  }
  if (w->view) {
    g_signal_handlers_disconnect_by_data(
        webkit_web_view_get_back_forward_list(w->view), w);
    g_signal_handlers_disconnect_by_data(
        webkit_web_view_get_user_content_manager(w->view), w);
    g_object_set_data(G_OBJECT(w->view), "sharpite-window", NULL);
  }
  g_hash_table_remove(windows, GINT_TO_POINTER(id));
  emit(id, SP_CLOSED, NULL, NULL);
  g_free(w->origin);
  g_free(w);
}
static gboolean local(const char *uri) {
  return uri && g_str_has_prefix(uri, "sharpite://localhost/");
}
static gboolean permitted(SharpiteWindow *w, const char *uri) {
  if (!uri)
    return FALSE;
  if (!w->origin)
    return local(uri);
  return g_str_has_prefix(uri, w->origin) &&
         (uri[strlen(w->origin)] == '/' || uri[strlen(w->origin)] == '\0' ||
          uri[strlen(w->origin)] == '?' || uri[strlen(w->origin)] == '#');
}
static void message(WebKitUserContentManager *m, WebKitJavascriptResult *result,
                    gpointer data) {
  (void)m;
  SharpiteWindow *w = data;
  const char *uri = webkit_web_view_get_uri(w->view);
  if (!w->privileged || !permitted(w, uri))
    return;
  JSCValue *v = webkit_javascript_result_get_js_value(result);
  if (!jsc_value_is_string(v))
    return;
  char *text = jsc_value_to_string(v);
  emit(w->id, SP_MESSAGE, text, uri);
  g_free(text);
}
static gboolean policy(WebKitWebView *v, WebKitPolicyDecision *decision,
                       WebKitPolicyDecisionType type, gpointer data) {
  (void)v;
  SharpiteWindow *w = data;
  if (type == WEBKIT_POLICY_DECISION_TYPE_NAVIGATION_ACTION) {
    WebKitNavigationAction *a =
        webkit_navigation_policy_decision_get_navigation_action(
            WEBKIT_NAVIGATION_POLICY_DECISION(decision));
    WebKitURIRequest *r = webkit_navigation_action_get_request(a);
    const char *uri = webkit_uri_request_get_uri(r);
    if ((w->privileged && !permitted(w, uri)) ||
        emit(w->id, SP_NAVIGATING, uri, NULL)) {
      webkit_policy_decision_ignore(decision);
      return TRUE;
    }
  } else if (type == WEBKIT_POLICY_DECISION_TYPE_NEW_WINDOW_ACTION) {
    webkit_policy_decision_ignore(decision);
    return TRUE;
  }
  return FALSE;
}
static void load(WebKitWebView *v, WebKitLoadEvent e, gpointer data) {
  SharpiteWindow *w = data;
  if (e == WEBKIT_LOAD_STARTED) {
    w->load_failed = FALSE;
  }
  if (e == WEBKIT_LOAD_COMMITTED) {
    w->ready = FALSE;
    emit(w->id, SP_COMMITTED, webkit_web_view_get_uri(v), NULL);
  }
  if (e == WEBKIT_LOAD_FINISHED && !w->load_failed) {
    w->ready = TRUE;
    emit(w->id, SP_READY, webkit_web_view_get_uri(v), NULL);
  }
}
static gboolean load_failed(WebKitWebView *view, WebKitLoadEvent event,
                            const gchar *uri, GError *error, gpointer data) {
  (void)view; (void)uri;
  SharpiteWindow *w = data;
  w->load_failed = TRUE;
  if (!g_error_matches(error, WEBKIT_NETWORK_ERROR, WEBKIT_NETWORK_ERROR_CANCELLED) &&
      !g_error_matches(error, WEBKIT_POLICY_ERROR, WEBKIT_POLICY_ERROR_FRAME_LOAD_INTERRUPTED_BY_POLICY_CHANGE))
    emit(w->id, event == WEBKIT_LOAD_COMMITTED ? SP_LOAD_FAILED : SP_PROVISIONAL_FAILED,
         error->message, NULL);
  // Suppress WebKit's default error page so a provisional failure keeps the old document.
  return TRUE;
}
static void process_terminated(WebKitWebView *view,
                               WebKitWebProcessTerminationReason reason,
                               gpointer data) {
  (void)view; (void)reason;
  SharpiteWindow *w = data;
  w->ready = FALSE;
  if (!quitting)
    emit(w->id, SP_PROCESS_LOST, "WebKit web process terminated", NULL);
}
static void theme_changed(GObject *, GParamSpec *, gpointer);
SP int sp_chromium_mode(void) {
  if (events)
    return 0;
  chromium = TRUE;
  return 1;
}
SP uintptr_t sp_chromium_parent(int id, int *width, int *height) {
  SharpiteWindow *w = lookup(id);
  if (!chromium || !w || !width || !height)
    return 0;
  if (sp_chromium_wayland()) {
    *width = gtk_widget_get_allocated_width(w->surface);
    *height = gtk_widget_get_allocated_height(w->surface);
    // Opaque surface ID only. No Wayland objects cross a process boundary.
    return (uintptr_t)id;
  }
#ifdef GDK_WINDOWING_X11
  GdkWindow *parent = gtk_widget_get_window(w->surface);
  if (!parent || !GDK_IS_X11_WINDOW(parent))
    return 0;
  int scale = gdk_window_get_scale_factor(parent);
  *width = gdk_window_get_width(parent) * scale;
  *height = gdk_window_get_height(parent) * scale;
  return gdk_x11_window_get_xid(parent);
#else
  (void)id;
  (void)width;
  (void)height;
  return 0;
#endif
}
SP int sp_init(sp_event_fn e, sp_asset_fn a) {
  // Both sockets may be present. Prefer the login session, but let GTK
  // connect to the other display if the preferred socket is unavailable.
  if (!g_getenv("GDK_BACKEND") && !gdk_display_get_default()) {
    const char *session = g_getenv("XDG_SESSION_TYPE");
    if (g_strcmp0(session, "x11") == 0)
      gdk_set_allowed_backends("x11,wayland,*");
    else if (g_strcmp0(session, "wayland") == 0)
      gdk_set_allowed_backends("wayland,x11,*");
  }
  if (!e || !a || !gtk_init_check(NULL, NULL))
    return 0;
  if (g_strcmp0(g_getenv("SHARPITE_TRACE"), "1") == 0)
    g_print("Sharpite GTK display: %s\n", G_OBJECT_TYPE_NAME(gdk_display_get_default()));
#ifdef GDK_WINDOWING_X11
  if (chromium && !sp_chromium_wayland() && !GDK_IS_X11_DISPLAY(gdk_display_get_default()))
    return 0;
#else
  if (chromium && !sp_chromium_wayland())
    return 0;
#endif
  events = e;
  assets = a;
  g_signal_connect(gtk_settings_get_default(), "notify::gtk-theme-name",
                   G_CALLBACK(theme_changed), NULL);
  g_signal_connect(gtk_settings_get_default(),
                   "notify::gtk-application-prefer-dark-theme",
                   G_CALLBACK(theme_changed), NULL);
  windows = g_hash_table_new(g_direct_hash, g_direct_equal);
  if (!chromium)
    webkit_web_context_register_uri_scheme(webkit_web_context_get_default(),
                                           "sharpite", scheme, NULL, NULL);
  return 1;
}
SP void sp_app_icon(const char *entry_path, const void *image, int length) {
  (void)entry_path;
  GInputStream *stream = g_memory_input_stream_new_from_data(image, length, NULL);
  app_icon = gdk_pixbuf_new_from_stream(stream, NULL, NULL);
  g_object_unref(stream);
}
SP int sp_app_icon_file(const char *path) {
  if (!path || !g_path_is_absolute(path))
    return 0;
  const char *ext = strrchr(path, '.');
  if (!ext || g_ascii_strcasecmp(ext, ".png") != 0)
    return 0;
  GdkPixbuf *icon = gdk_pixbuf_new_from_file(path, NULL);
  if (!icon)
    return 0;
  g_clear_object(&app_icon);
  app_icon = icon;
  return 1;
}
static gboolean clear_window(GtkWidget *widget, cairo_t *cr, gpointer data) {
  (void)widget; (void)data;
  cairo_save(cr);
  cairo_set_operator(cr, CAIRO_OPERATOR_SOURCE);
  cairo_set_source_rgba(cr, 0, 0, 0, 0);
  cairo_paint(cr);
  cairo_restore(cr);
  return FALSE;
}
static void history_changed(WebKitBackForwardList *history,
                            WebKitBackForwardListItem *item, GList *removed,
                            gpointer data) {
  (void)history;
  (void)item;
  (void)removed;
  if (!quitting)
    emit(((SharpiteWindow *)data)->id, SP_WINDOW_CHANGED, NULL, NULL);
}
static void zoom_changed(GObject *view, GParamSpec *property, gpointer data) {
  (void)view;
  (void)property;
  if (!quitting)
    emit(((SharpiteWindow *)data)->id, SP_WINDOW_CHANGED, NULL, NULL);
}
static gboolean window_changed(GtkWidget *widget, GdkEvent *event,
                               gpointer data) {
  (void)widget;
  (void)event;
  SharpiteWindow *w = data;
  if (!quitting)
    emit(w->id, SP_WINDOW_CHANGED, NULL, NULL);
  return FALSE;
}
static void widget_changed(GtkWidget *widget, gpointer data) {
  (void)widget;
  SharpiteWindow *w = data;
  if (!quitting)
    emit(w->id, SP_WINDOW_CHANGED, NULL, NULL);
}
static GtkWidget *create_webview(SharpiteWindow *w, const char *url,
                                 const char *init_js, int transparent,
                                 const char *profile) {
  w->privileged = local(url);
  if (g_str_has_prefix(url, "http://127.0.0.1:")) {
    const char *end = strchr(url + 17, '/');
    w->origin = end ? g_strndup(url, end - url) : g_strdup(url);
    w->privileged = TRUE;
  }
  WebKitUserContentManager *m = webkit_user_content_manager_new();
  if (w->privileged) {
    webkit_user_content_manager_register_script_message_handler(m, "sharpite");
    g_signal_connect(m, "script-message-received::sharpite",
                     G_CALLBACK(message), w);
  }
  if (w->privileged && init_js) {
    WebKitUserScript *s = webkit_user_script_new(
        init_js, WEBKIT_USER_CONTENT_INJECT_TOP_FRAME,
        WEBKIT_USER_SCRIPT_INJECT_AT_DOCUMENT_START, NULL, NULL);
    webkit_user_content_manager_add_script(m, s);
    webkit_user_script_unref(s);
  }
  WebKitWebContext *context = webkit_web_context_get_default();
  if (profile && *profile) {
    static GHashTable *contexts;
    if (!contexts)
      contexts = g_hash_table_new_full(g_str_hash, g_str_equal, g_free,
                                       g_object_unref);
    context = g_hash_table_lookup(contexts, profile);
    if (!context) {
      char *data = g_build_filename(g_get_user_data_dir(), "sharpite",
                                    "profiles", profile, NULL);
      char *cache = g_build_filename(g_get_user_cache_dir(), "sharpite",
                                     "profiles", profile, NULL);
      WebKitWebsiteDataManager *manager = webkit_website_data_manager_new(
          "base-data-directory", data, "base-cache-directory", cache, NULL);
      context = webkit_web_context_new_with_website_data_manager(manager);
      g_mkdir_with_parents(data, 0700);
      char *cookies = g_build_filename(data, "cookies.sqlite", NULL);
      webkit_cookie_manager_set_persistent_storage(
          webkit_web_context_get_cookie_manager(context), cookies,
          WEBKIT_COOKIE_PERSISTENT_STORAGE_SQLITE);
      g_free(cookies);
      g_object_unref(manager);
      g_free(data);
      g_free(cache);
      webkit_web_context_register_uri_scheme(context, "sharpite", scheme, NULL,
                                             NULL);
      g_hash_table_insert(contexts, g_strdup(profile), context);
    }
  }
  w->view =
      WEBKIT_WEB_VIEW(g_object_new(WEBKIT_TYPE_WEB_VIEW, "web-context", context,
                                   "user-content-manager", m, NULL));
  g_object_unref(m);
  if (transparent) {
    GdkRGBA clear = {0, 0, 0, 0};
    webkit_web_view_set_background_color(w->view, &clear);
  }
  g_object_set_data(G_OBJECT(w->view), "sharpite-window", w);
  g_signal_connect(w->view, "notify::zoom-level", G_CALLBACK(zoom_changed), w);
  g_signal_connect(webkit_web_view_get_back_forward_list(w->view), "changed",
                   G_CALLBACK(history_changed), w);
  g_signal_connect(w->view, "decide-policy", G_CALLBACK(policy), w);
  g_signal_connect(w->view, "load-changed", G_CALLBACK(load), w);
  g_signal_connect(w->view, "load-failed", G_CALLBACK(load_failed), w);
  g_signal_connect(w->view, "web-process-terminated",
                   G_CALLBACK(process_terminated), w);
  return GTK_WIDGET(w->view);
}
static void surface_resized(GtkWidget *widget, GtkAllocation *allocation,
                            gpointer data) {
  (void)allocation;
  if (gtk_widget_get_realized(widget))
    widget_changed(widget, data);
}
static int set_title_bar_theme(SharpiteWindow *w, int theme) {
  GtkWidget *widget = w->window;
  if (theme < SP_THEME_SYSTEM || theme > SP_THEME_DARK ||
      !gtk_window_get_decorated(GTK_WINDOW(widget)))
    return 0;
#ifdef GDK_WINDOWING_X11
  GdkWindow *window = gtk_widget_get_window(widget);
  if (window && GDK_IS_X11_WINDOW(window)) {
    // This is a per-window hint. Never change the shared GtkSettings.
    w->title_bar_theme = theme;
    if (theme == SP_THEME_SYSTEM && sp_theme() != 1)
      gdk_property_delete(window, gdk_atom_intern_static_string("_GTK_THEME_VARIANT"));
    else
      gdk_x11_window_set_theme_variant(window, theme == SP_THEME_LIGHT ? "light" : "dark");
    return 1;
  }
#endif
  return theme == SP_THEME_SYSTEM;
}
static void refresh_title_bar_theme(GtkWidget *widget, gpointer data) {
  SharpiteWindow *w = data;
  if (w->title_bar_theme != SP_THEME_SYSTEM && gtk_widget_get_realized(widget))
    set_title_bar_theme(w, w->title_bar_theme);
}
SP int sp_create_window(int id, const char *title, int width, int height,
                        const char *url, const char *init_js, int transparent,
                        int borderless, const char *profile, int title_bar_theme) {
  if (!windows || id <= 0 || lookup(id) || !url)
    return 0;
  if (!chromium && profile && *profile) {
    for (const char *p = profile; *p; p++)
      if (!g_ascii_isalnum(*p))
        return 0;
  }
  SharpiteWindow *w = g_new0(SharpiteWindow, 1);
  w->id = id;
  w->window = gtk_window_new(GTK_WINDOW_TOPLEVEL);
  if (app_icon)
    gtk_window_set_icon(GTK_WINDOW(w->window), app_icon);
  if (borderless)
    gtk_window_set_decorated(GTK_WINDOW(w->window), FALSE);
  if (transparent) {
    GdkScreen *screen = gtk_widget_get_screen(w->window);
    GdkVisual *visual = gdk_screen_get_rgba_visual(screen);
    if (visual) gtk_widget_set_visual(w->window, visual);
    gtk_widget_set_app_paintable(w->window, TRUE);
    g_signal_connect(w->window, "draw", G_CALLBACK(clear_window), NULL);
  }
  gtk_window_set_title(GTK_WINDOW(w->window), title ? title : "");
  gtk_window_set_default_size(GTK_WINDOW(w->window), width, height);
  w->box = gtk_box_new(GTK_ORIENTATION_VERTICAL, 0);
  gtk_container_add(GTK_CONTAINER(w->window), w->box);
  if (chromium) {
    w->surface = gtk_drawing_area_new();
    if (sp_chromium_wayland())
      enable_wayland_surface(w);
#ifdef GDK_WINDOWING_X11
    else {
      // The CEF child must match the X11 root visual.
      GdkScreen *screen = gtk_widget_get_screen(w->window);
      Visual *visual = DefaultVisualOfScreen(gdk_x11_screen_get_xscreen(screen));
      gtk_widget_set_visual(w->surface, gdk_x11_screen_lookup_visual(screen, visual->visualid));
    }
#endif
    g_signal_connect(w->surface, "size-allocate", G_CALLBACK(surface_resized), w);
  } else {
    w->surface = create_webview(w, url, init_js, transparent, profile);
  }
  gtk_box_pack_end(GTK_BOX(w->box), w->surface, TRUE, TRUE, 0);
  g_signal_connect(w->window, "configure-event", G_CALLBACK(window_changed), w);
  g_signal_connect(w->window, "window-state-event", G_CALLBACK(window_changed),
                   w);
  g_signal_connect(w->window, "focus-in-event", G_CALLBACK(window_changed), w);
  g_signal_connect(w->window, "focus-out-event", G_CALLBACK(window_changed), w);
  g_signal_connect(w->window, "show", G_CALLBACK(widget_changed), w);
  g_signal_connect(w->window, "hide", G_CALLBACK(widget_changed), w);
  g_signal_connect(w->window, "delete-event", G_CALLBACK(close_cb), w);
  g_signal_connect(w->window, "destroy", G_CALLBACK(destroyed), w);
  g_hash_table_insert(windows, GINT_TO_POINTER(id), w);
  // GTK publishes its own decoration hint when mapping the window.
  w->title_bar_theme = borderless ? SP_THEME_SYSTEM : title_bar_theme;
  g_signal_connect_after(w->window, "map", G_CALLBACK(refresh_title_bar_theme), w);
  g_signal_connect_after(w->window, "style-updated", G_CALLBACK(refresh_title_bar_theme), w);
  gtk_widget_show_all(w->window);
  if (w->view) {
    webkit_web_view_load_uri(w->view, url);
  } else if (sp_chromium_wayland()) {
    gtk_widget_grab_focus(w->surface);
  } else {
    // The browser connects to the X server separately. Publish the XID first.
    GdkWindow *parent = gtk_widget_get_window(w->surface);
    if (!parent || !gdk_window_ensure_native(parent)) {
      gtk_widget_destroy(w->window);
      return 0;
    }
    gdk_display_sync(gtk_widget_get_display(w->surface));
  }
  return 1;
}
SP void sp_send(int id, const char *message) {
  SharpiteWindow *w = lookup(id);
  if (!w || !w->view || !w->privileged || !message ||
      !permitted(w, webkit_web_view_get_uri(w->view)))
    return;
  GString *js = g_string_new("globalThis.__sharpiteReceive(\"");
  for (const unsigned char *p = (const unsigned char *)message; *p; p++) {
    if (*p == '\\' || *p == '"') {
      g_string_append_c(js, '\\');
      g_string_append_c(js, *p);
    } else if (*p < 32)
      g_string_append_printf(js, "\\u%04x", *p);
    else
      g_string_append_c(js, *p);
  }
  g_string_append(js, "\")");
  webkit_web_view_evaluate_javascript(w->view, js->str, -1, NULL, NULL, NULL,
                                      NULL, NULL);
  g_string_free(js, TRUE);
}
SP void sp_run(void) { gtk_main(); }
static gboolean quit_cb(gpointer unused) {
  (void)unused;
  if (windows) {
    GList *vals = g_hash_table_get_values(windows);
    for (GList *p = vals; p; p = p->next)
      gtk_widget_destroy(((SharpiteWindow *)p->data)->window);
    g_list_free(vals);
  }
  if (tray) {
    g_object_unref(tray);
    tray = NULL;
  }
  g_clear_object(&app_icon);
  if (gtk_main_level())
    gtk_main_quit();
  events = NULL;
  assets = NULL;
  return G_SOURCE_REMOVE;
}
SP void sp_quit(void) {
  if (quitting)
    return;
  quitting = TRUE;
  /* Do not destroy a webview while one of its native callbacks is active. */
  g_idle_add(quit_cb, NULL);
}
SP void sp_show(int id) {
  SharpiteWindow *w = lookup(id);
  if (w) {
    gtk_widget_show_all(w->window);
    gtk_window_present(GTK_WINDOW(w->window));
  }
}
SP void sp_hide(int id) {
  SharpiteWindow *w = lookup(id);
  if (w)
    gtk_widget_hide(w->window);
}
SP void sp_close(int id) {
  SharpiteWindow *w = lookup(id);
  if (w)
    gtk_window_close(GTK_WINDOW(w->window));
}
SP void sp_window_action(int id, int action) {
  SharpiteWindow *w = lookup(id);
  if (!w || quitting) return;
  GtkWindow *window = GTK_WINDOW(w->window);
  switch (action) {
  case SP_DRAG: {
    GdkWindow *surface = gtk_widget_get_window(w->window);
    GdkDisplay *display = gtk_widget_get_display(w->window);
    GdkSeat *seat = gdk_display_get_default_seat(display);
    GdkDevice *pointer = seat ? gdk_seat_get_pointer(seat) : NULL;
    if (!surface || !pointer) break;
    GdkWindow *under_pointer = gdk_device_get_window_at_position(pointer, NULL, NULL);
    if (!under_pointer || gdk_window_get_toplevel(under_pointer) != surface) break;
    GdkModifierType state = 0;
    gdk_device_get_state(pointer, surface, NULL, &state);
    if (!(state & GDK_BUTTON1_MASK)) break;
    gint x = 0, y = 0;
    gdk_device_get_position(pointer, NULL, &x, &y);
    gtk_window_begin_move_drag(window, 1, x, y, gtk_get_current_event_time());
    break;
  }
  case SP_MINIMIZE: gtk_window_iconify(window); break;
  case SP_MAXIMIZE: gtk_window_maximize(window); break;
  case SP_RESTORE: gtk_window_deiconify(window); gtk_window_unmaximize(window); break;
  case SP_TOGGLE_MAXIMIZE:
    if (gtk_window_is_maximized(window)) gtk_window_unmaximize(window);
    else gtk_window_maximize(window);
    break;
  default: break;
  }
}
SP void sp_reload(int id) {
  SharpiteWindow *w = lookup(id);
  if (w && w->view)
    webkit_web_view_reload(w->view);
}
static void activated(GtkMenuItem *item, gpointer data) {
  int id = GPOINTER_TO_INT(data);
  int kind = GPOINTER_TO_INT(g_object_get_data(G_OBJECT(item), "event-kind"));
  emit(id, kind, g_object_get_data(G_OBJECT(item), "index"), NULL);
}
static GtkWidget *build_menu(int id, const char *text, int kind, gboolean bar,
                             GtkAccelGroup *accels) {
  GtkWidget *root = bar ? gtk_menu_bar_new() : gtk_menu_new();
  GtkWidget *levels[32] = {root};
  char **lines = g_strsplit(text ? text : "", "\n", -1);
  for (int i = 0; lines[i]; i++) {
    if (!*lines[i] && !lines[i + 1])
      break;
    char **parts = g_strsplit(lines[i], "\t", 5);
    int count = g_strv_length(parts);
    int depth = count == 5 ? (int)g_ascii_strtoll(parts[0], NULL, 10) : 0;
    int flags = count == 5 ? (int)g_ascii_strtoll(parts[1], NULL, 10)
                           : (!strcmp(lines[i], "-") ? 1 : 0);
    int mods = count == 5 ? (int)g_ascii_strtoll(parts[2], NULL, 10) : 0;
    const char *key = count == 5 ? parts[3] : "";
    const char *label = count == 5 ? parts[4] : lines[i];
    if (depth < 0 || depth >= 32 || !levels[depth]) {
      g_strfreev(parts);
      continue;
    }
    for (int n = depth + 1; n < 32; n++)
      levels[n] = NULL;
    GtkWidget *item = flags & 1   ? gtk_separator_menu_item_new()
                      : flags & 4 ? gtk_check_menu_item_new_with_label(label)
                                  : gtk_menu_item_new_with_label(label);
    if (flags & 4)
      gtk_check_menu_item_set_active(GTK_CHECK_MENU_ITEM(item), !!(flags & 8));
    gtk_widget_set_sensitive(item, !(flags & 16));
    g_object_set_data_full(G_OBJECT(item), "index", g_strdup_printf("%d", i),
                           g_free);
    g_object_set_data(G_OBJECT(item), "event-kind", GINT_TO_POINTER(kind));
    if (!(flags & 3))
      g_signal_connect(item, "activate", G_CALLBACK(activated),
                       GINT_TO_POINTER(id));
    gtk_menu_shell_append(GTK_MENU_SHELL(levels[depth]), item);
    if ((flags & 2) && depth < 31) {
      GtkWidget *sub = gtk_menu_new();
      gtk_menu_item_set_submenu(GTK_MENU_ITEM(item), sub);
      levels[depth + 1] = sub;
    }
    if (accels && *key && !(flags & 3)) {
      guint k = gdk_keyval_from_name(key);
      GdkModifierType mask = 0;
      if (mods & 1)
        mask |= GDK_MOD1_MASK;
      if (mods & 2)
        mask |= GDK_CONTROL_MASK;
      if (mods & 4)
        mask |= GDK_SHIFT_MASK;
      if (mods & 8)
        mask |= GDK_SUPER_MASK;
      if (k)
        gtk_widget_add_accelerator(item, "activate", accels, k, mask,
                                   GTK_ACCEL_VISIBLE);
    }
    g_strfreev(parts);
  }
  g_strfreev(lines);
  gtk_widget_show_all(root);
  return root;
}
static GtkWidget *make_menu(int id, const char *text) {
  return build_menu(id, text, SP_MENU, FALSE, NULL);
}
static void context_destroyed(GtkWidget *menu, gpointer data) {
  SharpiteWindow *w = data;
  if (w->context_menu == menu)
    w->context_menu = NULL;
}
SP int sp_context_menu(int id, const char *text) {
  SharpiteWindow *w = lookup(id);
  if (!w)
    return 0;
  if (w->context_menu)
    gtk_widget_destroy(w->context_menu);
  GtkWidget *menu = build_menu(id, text, SP_CONTEXT, FALSE, NULL);
  w->context_menu = menu;
  g_signal_connect(menu, "destroy", G_CALLBACK(context_destroyed), w);
  g_signal_connect_swapped(menu, "selection-done",
                           G_CALLBACK(gtk_widget_destroy), menu);
  GdkWindow *anchor = gtk_widget_get_window(w->window);
  GdkSeat *seat =
      gdk_display_get_default_seat(gtk_widget_get_display(w->window));
  GdkDevice *pointer = seat ? gdk_seat_get_pointer(seat) : NULL;
  if (!anchor || !pointer) {
    gtk_widget_destroy(menu);
    return 0;
  }
  GdkRectangle rect = {0, 0, 1, 1};
  gdk_window_get_device_position(anchor, pointer, &rect.x, &rect.y, NULL);
  gtk_menu_popup_at_rect(GTK_MENU(menu), anchor, &rect, GDK_GRAVITY_SOUTH_WEST,
                         GDK_GRAVITY_NORTH_WEST, NULL);
  return 1;
}
static void popup(GtkStatusIcon *i, guint button, guint time, gpointer data) {
  (void)i;
  gtk_menu_popup(GTK_MENU(data), NULL, NULL, gtk_status_icon_position_menu, i,
                 button, time);
}
static void tray_changed(GtkStatusIcon *icon, GParamSpec *property,
                         gpointer data) {
  (void)property;
  (void)data;
  if (!quitting)
    emit(0, gtk_status_icon_is_embedded(icon) ? SP_TRAY_READY : SP_TRAY_LOST,
         NULL, NULL);
}
SP int sp_tray(const char *tooltip, const char *icon_path, const char *menu) {
#ifdef GDK_WINDOWING_WAYLAND
  // GtkStatusIcon needs an X11 tray manager. Never hide a window on Wayland
  // when the user has no icon to bring it back.
  if (GDK_IS_WAYLAND_DISPLAY(gdk_display_get_default()))
    return 0;
#endif
  if (!tray) {
    tray = gtk_status_icon_new();
    g_signal_connect(tray, "notify::embedded", G_CALLBACK(tray_changed), NULL);
  }
  if (icon_path && *icon_path)
    gtk_status_icon_set_from_file(tray, icon_path);
  else if (app_icon)
    gtk_status_icon_set_from_pixbuf(tray, app_icon);
  else
    gtk_status_icon_set_from_icon_name(tray, "applications-system");
  gtk_status_icon_set_tooltip_text(tray, tooltip);
  if (tray_menu) {
    g_signal_handlers_disconnect_by_func(tray, popup, tray_menu);
    gtk_widget_destroy(tray_menu);
  }
  tray_menu = make_menu(0, menu);
  g_signal_connect(tray, "popup-menu", G_CALLBACK(popup), tray_menu);
  gtk_status_icon_set_visible(tray, TRUE);
  // GTK has installed the menu even when the X11 tray manager is restarting.
  return gtk_status_icon_is_embedded(tray) ? SP_TRAY_ACTIVE : SP_TRAY_PENDING;
}
SP int sp_menu(int id, const char *menu) {
  SharpiteWindow *w = lookup(id);
  if (!w)
    return 0;
  if (w->menu)
    gtk_widget_destroy(w->menu);
  GtkAccelGroup *old = g_object_get_data(G_OBJECT(w->window), "sp-menu-accels");
  if (old)
    gtk_window_remove_accel_group(GTK_WINDOW(w->window), old);
  GtkAccelGroup *group = gtk_accel_group_new();
  gtk_window_add_accel_group(GTK_WINDOW(w->window), group);
  g_object_set_data_full(G_OBJECT(w->window), "sp-menu-accels", group,
                         g_object_unref);
  w->menu = build_menu(id, menu, SP_MENU, TRUE, group);
  gtk_box_pack_start(GTK_BOX(w->box), w->menu, FALSE, FALSE, 0);
  gtk_widget_show_all(w->menu);
  return 1;
}
SP int sp_notify(const char *title, const char *body) {
  GDBusConnection *bus = g_bus_get_sync(G_BUS_TYPE_SESSION, NULL, NULL);
  if (!bus)
    return SP_NOTIFICATION_UNAVAILABLE;
  GVariantBuilder actions, hints;
  g_variant_builder_init(&actions, G_VARIANT_TYPE("as"));
  g_variant_builder_init(&hints, G_VARIANT_TYPE("a{sv}"));
  g_dbus_connection_call(
      bus, "org.freedesktop.Notifications", "/org/freedesktop/Notifications",
      "org.freedesktop.Notifications", "Notify",
      g_variant_new("(susssasa{sv}i)", "Sharpite", 0, "", title ? title : "",
                    body ? body : "", &actions, &hints, -1),
      NULL, G_DBUS_CALL_FLAGS_NONE, -1, NULL, NULL, NULL);
  g_object_unref(bus);
  return SP_NOTIFICATION_SUBMITTED;
}
static void cancel_dialog(GtkWidget *parent, GtkDialog *dialog) {
  (void)parent;
  gtk_dialog_response(dialog, GTK_RESPONSE_CANCEL);
}
static int run_dialog(GtkWidget *dialog, SharpiteWindow *owner) {
  g_signal_connect_object(owner->window, "destroy", G_CALLBACK(cancel_dialog),
                          dialog, 0);
  return gtk_dialog_run(GTK_DIALOG(dialog));
}
SP void sp_alert(int id, const char *title, const char *body) {
  SharpiteWindow *w = lookup(id);
  if (!w || quitting)
    return;
  GtkWidget *d = gtk_message_dialog_new(w ? GTK_WINDOW(w->window) : NULL,
                                        GTK_DIALOG_MODAL, GTK_MESSAGE_INFO,
                                        GTK_BUTTONS_OK, "%s", body ? body : "");
  gtk_window_set_title(GTK_WINDOW(d), title ? title : "");
  run_dialog(d, w);
  gtk_widget_destroy(d);
}
SP void sp_pick_file(int id, void *ctx, sp_reply_fn reply) {
  sp_dialog_ex(id, SP_OPEN_FILE, "Open", NULL, NULL, NULL, ctx, reply);
}
SP int sp_control(int id, int command, int a, int b, const char *text) {
  SharpiteWindow *w = lookup(id);
  if (!w || quitting)
    return 0;
  GtkWindow *win = GTK_WINDOW(w->window);
  switch (command) {
  case SP_TITLE:
    gtk_window_set_title(win, text ? text : "");
    break;
  case SP_SIZE:
    gtk_window_resize(win, a, b);
    break;
  case SP_POSITION:
    gtk_window_move(win, a, b);
    break;
  case SP_CENTER:
    gtk_window_set_position(win, GTK_WIN_POS_CENTER_ALWAYS);
    gtk_window_set_position(win, GTK_WIN_POS_CENTER);
    break;
  case SP_FOCUS:
    gtk_window_present(win);
    break;
  case SP_TOPMOST:
    g_object_set_data(G_OBJECT(win), "sp-topmost", GINT_TO_POINTER(!!a));
    gtk_window_set_keep_above(win, !!a);
    break;
  case SP_RESIZABLE:
    gtk_window_set_resizable(win, !!a);
    break;
  case SP_FULLSCREEN:
    if (a)
      gtk_window_fullscreen(win);
    else
      gtk_window_unfullscreen(win);
    break;
  case SP_MIN_SIZE:
  case SP_MAX_SIZE: {
    g_object_set_data(G_OBJECT(win),
                      command == SP_MIN_SIZE ? "sp-min-w" : "sp-max-w",
                      GINT_TO_POINTER(a));
    g_object_set_data(G_OBJECT(win),
                      command == SP_MIN_SIZE ? "sp-min-h" : "sp-max-h",
                      GINT_TO_POINTER(b));
    GdkGeometry g = {0};
    GdkWindowHints h = 0;
    g.min_width = GPOINTER_TO_INT(g_object_get_data(G_OBJECT(win), "sp-min-w"));
    g.min_height =
        GPOINTER_TO_INT(g_object_get_data(G_OBJECT(win), "sp-min-h"));
    g.max_width = GPOINTER_TO_INT(g_object_get_data(G_OBJECT(win), "sp-max-w"));
    g.max_height =
        GPOINTER_TO_INT(g_object_get_data(G_OBJECT(win), "sp-max-h"));
    if (g.min_width && g.min_height)
      h |= GDK_HINT_MIN_SIZE;
    if (g.max_width && g.max_height)
      h |= GDK_HINT_MAX_SIZE;
    gtk_window_set_geometry_hints(win, NULL, &g, h);
    break;
  }
  case SP_ZOOM:
    if (!w->view)
      return 0;
    webkit_web_view_set_zoom_level(w->view, a / 100.0);
    break;
  case SP_BACK:
    if (!w->view || !webkit_web_view_can_go_back(w->view))
      return 0;
    webkit_web_view_go_back(w->view);
    break;
  case SP_FORWARD:
    if (!w->view || !webkit_web_view_can_go_forward(w->view))
      return 0;
    webkit_web_view_go_forward(w->view);
    break;
  case SP_PRINT: {
    if (!w->view)
      return 0;
    WebKitPrintOperation *op = webkit_print_operation_new(w->view);
    webkit_print_operation_run_dialog(op, win);
    g_object_unref(op);
    break;
  }
  default:
    return 0;
  }
  return 1;
}
SP int sp_displays(int id, void *ctx, sp_display_fn reply) {
  SharpiteWindow *w = lookup(id);
  if (!w || quitting)
    return 0;
  GdkDisplay *display = gtk_widget_get_display(w->window);
  GdkWindow *surface = gtk_widget_get_window(w->window);
  GdkMonitor *current =
      surface ? gdk_display_get_monitor_at_window(display, surface) : NULL;
  for (int i = 0; i < gdk_display_get_n_monitors(display); ++i) {
    GdkMonitor *monitor = gdk_display_get_monitor(display, i);
    GdkRectangle r, work;
    gdk_monitor_get_geometry(monitor, &r);
    gdk_monitor_get_workarea(monitor, &work);
    sp_display_info info = {r.x,
                            r.y,
                            r.width,
                            r.height,
                            work.x,
                            work.y,
                            work.width,
                            work.height,
                            gdk_monitor_get_scale_factor(monitor) * 100,
                            gdk_monitor_is_primary(monitor),
                            monitor == current};
    reply(ctx, gdk_monitor_get_model(monitor), &info);
  }
  return 1;
}
SP int sp_inspect(int id, sp_window_info *out) {
  SharpiteWindow *w = lookup(id);
  if (!w || !out)
    return 0;
  memset(out, 0, sizeof(*out));
  GtkWindow *win = GTK_WINDOW(w->window);
  gtk_window_get_position(win, &out->x, &out->y);
  gtk_window_get_size(win, &out->width, &out->height);
  out->visible = gtk_widget_get_visible(w->window);
  out->focused = gtk_window_is_active(win);
  GdkWindow *surface = gtk_widget_get_window(w->window);
  GdkWindowState state = surface ? gdk_window_get_state(surface) : 0;
  out->minimized = !!(state & GDK_WINDOW_STATE_ICONIFIED);
  out->maximized = !!(state & GDK_WINDOW_STATE_MAXIMIZED);
  out->fullscreen = !!(state & GDK_WINDOW_STATE_FULLSCREEN);
  out->topmost =
      GPOINTER_TO_INT(g_object_get_data(G_OBJECT(win), "sp-topmost"));
  out->resizable = gtk_window_get_resizable(win);
  out->zoom = 100;
  if (w->view) {
    out->zoom = (int)(webkit_web_view_get_zoom_level(w->view) * 100 + 0.5);
    out->can_back = webkit_web_view_can_go_back(w->view);
    out->can_forward = webkit_web_view_can_go_forward(w->view);
  }
  return 1;
}
SP void sp_dialog_ex(int id, int kind, const char *title, const char *text,
                     const char *directory, const char *extensions,
                     void *ctx, sp_reply_fn reply) {
  SharpiteWindow *w = lookup(id);
  GtkWindow *parent = w ? GTK_WINDOW(w->window) : NULL;
  if (!parent || quitting) {
    reply(ctx, 500, NULL, NULL, 0);
    return;
  }
  if (kind == SP_CONFIRM) {
    GtkWidget *d =
        gtk_message_dialog_new(parent, GTK_DIALOG_MODAL, GTK_MESSAGE_QUESTION,
                               GTK_BUTTONS_OK_CANCEL, "%s", text ? text : "");
    gtk_window_set_title(GTK_WINDOW(d), title ? title : "");
    int result = run_dialog(d, w);
    gtk_widget_destroy(d);
    reply(ctx, result == GTK_RESPONSE_OK ? 200 : 204, NULL, NULL, 0);
    return;
  }
  if (kind < SP_OPEN_FILES || kind > SP_OPEN_FILE) {
    reply(ctx, 500, NULL, NULL, 0);
    return;
  }
  GtkFileChooserAction action =
      kind == SP_OPEN_FOLDER ? GTK_FILE_CHOOSER_ACTION_SELECT_FOLDER
      : kind == SP_SAVE_FILE ? GTK_FILE_CHOOSER_ACTION_SAVE
                             : GTK_FILE_CHOOSER_ACTION_OPEN;
  GtkWidget *d = gtk_file_chooser_dialog_new(
      title ? title : "", parent, action, "Cancel", GTK_RESPONSE_CANCEL,
      kind == SP_SAVE_FILE ? "Save" : "Open", GTK_RESPONSE_ACCEPT, NULL);
  if (directory && *directory) {
    char *folder = g_filename_from_utf8(directory, -1, NULL, NULL, NULL);
    if (folder && g_file_test(folder, G_FILE_TEST_IS_DIR))
      gtk_file_chooser_set_current_folder(GTK_FILE_CHOOSER(d), folder);
    g_free(folder);
  }
  if (kind != SP_OPEN_FOLDER && extensions && *extensions) {
    GtkFileFilter *filter = gtk_file_filter_new();
    gchar **parts = g_strsplit(extensions, ",", -1);
    for (gchar **part = parts; *part; part++) {
      GString *pattern = g_string_new("*.");
      for (const char *c = *part; *c; c++) {
        if (g_ascii_isalpha(*c))
          g_string_append_printf(pattern, "[%c%c]", g_ascii_tolower(*c), g_ascii_toupper(*c));
        else
          g_string_append_c(pattern, *c);
      }
      if (**part)
        gtk_file_filter_add_pattern(filter, pattern->str);
      g_string_free(pattern, TRUE);
    }
    g_strfreev(parts);
    gtk_file_filter_set_name(filter, extensions);
    gtk_file_chooser_add_filter(GTK_FILE_CHOOSER(d), filter);
  }
  if (kind == SP_OPEN_FILES)
    gtk_file_chooser_set_select_multiple(GTK_FILE_CHOOSER(d), TRUE);
  if (kind == SP_SAVE_FILE) {
    gtk_file_chooser_set_do_overwrite_confirmation(GTK_FILE_CHOOSER(d), TRUE);
    if (text && *text)
      gtk_file_chooser_set_current_name(GTK_FILE_CHOOSER(d), text);
  }
  if (run_dialog(d, w) == GTK_RESPONSE_ACCEPT) {
    GSList *paths = gtk_file_chooser_get_filenames(GTK_FILE_CHOOSER(d));
    if (!paths)
      reply(ctx, 500, NULL, NULL, 0);
    for (GSList *p = paths; p; p = p->next) {
      char *utf8 = g_filename_to_utf8(p->data, -1, NULL, NULL, NULL);
      if (utf8) {
        reply(ctx, 200, "text/plain", utf8, (int)strlen(utf8));
        g_free(utf8);
      } else
        reply(ctx, 500, NULL, NULL, 0);
    }
    g_slist_free_full(paths, g_free);
  } else
    reply(ctx, 204, NULL, NULL, 0);
  gtk_widget_destroy(d);
}
SP void sp_dialog(int id, int kind, const char *title, const char *text,
                  void *ctx, sp_reply_fn reply) {
  sp_dialog_ex(id, kind, title, text, NULL, NULL, ctx, reply);
}
SP void sp_clipboard_read(void *ctx, sp_reply_fn reply) {
  char *text =
      gtk_clipboard_wait_for_text(gtk_clipboard_get(GDK_SELECTION_CLIPBOARD));
  if (text) {
    reply(ctx, 200, "text/plain", text, (int)strlen(text));
    g_free(text);
  } else
    reply(ctx, 204, NULL, NULL, 0);
}
SP int sp_clipboard_write(const char *text) {
  GtkClipboard *c = gtk_clipboard_get(GDK_SELECTION_CLIPBOARD);
  if (!c)
    return 0;
  // GTK only clears a selection we own. Claim it before releasing it.
  gtk_clipboard_set_text(c, text ? text : "", -1);
  if (!text)
    gtk_clipboard_clear(c);
  else
    gtk_clipboard_store(c);
  return 1;
}
SP int sp_open_url(const char *url) {
  if (!url)
    return 0;
  GError *error = NULL;
  gboolean ok = gtk_show_uri_on_window(NULL, url, GDK_CURRENT_TIME, &error);
  if (error)
    g_error_free(error);
  return ok;
}
SP int sp_abi_version(void) { return SP_ABI_VERSION; }
SP int sp_theme(void) {
  GtkSettings *settings = gtk_settings_get_default();
  if (!settings)
    return -1;
  gboolean dark = FALSE;
  gchar *name = NULL;
  g_object_get(settings, "gtk-application-prefer-dark-theme", &dark,
               "gtk-theme-name", &name, NULL);
  if (name) {
    gchar *lower = g_ascii_strdown(name, -1);
    dark |= strstr(lower, "dark") != NULL;
    g_free(lower);
    g_free(name);
  }
  return dark ? 1 : 0;
}
static void theme_changed(GObject *obj, GParamSpec *param, gpointer data) {
  (void)obj;
  (void)param;
  (void)data;
  int theme = sp_theme();
  if (!quitting && theme >= 0)
    emit(0, SP_THEME_CHANGED, theme ? "dark" : "light", NULL);
}
static void drop_received(GtkWidget *widget, GdkDragContext *drag, gint x,
                          gint y, GtkSelectionData *selection, guint info,
                          guint time, gpointer data) {
  (void)widget;
  (void)x;
  (void)y;
  (void)info;
  SharpiteWindow *w = data;
  gchar **uris = gtk_selection_data_get_uris(selection);
  gboolean accepted = FALSE;
  if (uris) {
    for (int i = 0; uris[i]; i++) {
      gchar *host = NULL;
      gchar *path = g_filename_from_uri(uris[i], &host, NULL);
      if (path && (!host || !*host || !strcmp(host, "localhost"))) {
        gchar *utf8 = g_filename_to_utf8(path, -1, NULL, NULL, NULL);
        if (utf8 && g_path_is_absolute(path)) {
          emit(w->id, SP_FILE_DROP, utf8, NULL);
          accepted = TRUE;
        }
        g_free(utf8);
      }
      g_free(path);
      g_free(host);
    }
    g_strfreev(uris);
  }
  gtk_drag_finish(drag, accepted, FALSE, time);
}
SP int sp_hotkey(int index, int modifiers, const char *key) {
  (void)index;
  (void)modifiers;
  (void)key;
  return 0;
}
SP int sp_extra(int id, int kind, int a, const char *text) {
  (void)text;
  SharpiteWindow *w = lookup(id);
  if (!w)
    return 0;
  switch (kind) {
  case SP_TITLE_BAR_THEME:
    return set_title_bar_theme(w, a);
  case SP_DROPS:
    if (a) {
      GtkTargetEntry targets[] = {{"text/uri-list", 0, 0}};
      gtk_drag_dest_set(w->surface, GTK_DEST_DEFAULT_ALL, targets, 1,
                        GDK_ACTION_COPY);
      g_signal_handlers_disconnect_by_func(w->surface, drop_received, w);
      g_signal_connect(w->surface, "drag-data-received", G_CALLBACK(drop_received),
                       w);
    } else {
      gtk_drag_dest_unset(w->surface);
      g_signal_handlers_disconnect_by_func(w->surface, drop_received, w);
    }
    return 1;
  case SP_FLASH:
    gtk_window_set_urgency_hint(GTK_WINDOW(w->window), !!a);
    return 1;
  case SP_DEVTOOLS: {
    if (!w->view)
      return 0;
    WebKitSettings *settings = webkit_web_view_get_settings(w->view);
    webkit_settings_set_enable_developer_extras(settings, TRUE);
    WebKitWebInspector *inspector = webkit_web_view_get_inspector(w->view);
    if (a)
      webkit_web_inspector_show(inspector);
    else
      webkit_web_inspector_close(inspector);
    return 1;
  }
  case SP_CLEAR_DATA: {
    if (!w->view)
      return 0;
    WebKitWebsiteDataTypes types = 0;
    if (a & 1)
      types |=
          WEBKIT_WEBSITE_DATA_MEMORY_CACHE | WEBKIT_WEBSITE_DATA_DISK_CACHE;
    if (a & 2)
      types |= WEBKIT_WEBSITE_DATA_COOKIES;
    if (!types || (a & ~3))
      return 0;
    webkit_website_data_manager_clear(
        webkit_web_context_get_website_data_manager(
            webkit_web_view_get_context(w->view)),
        types, 0, NULL, NULL, NULL);
    return 1;
  }
  default:
    return 0;
  }
}

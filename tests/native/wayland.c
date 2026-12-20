// Exercise GTK's actual drawing and event handlers without a browser process.
#include "../../native/linux/sharpite.c"
#include <assert.h>

static GPtrArray *input_log;

static int record(int id, int kind, const char *value, const char *source) {
  if (kind == SP_CHROMIUM_INPUT) {
    assert(id == 1);
    g_ptr_array_add(input_log, g_strdup(value));
  }
  return 0;
}

static void asset(int id, const char *url, const char *method, const char *range,
                   const char *origin, void *ctx, sp_asset_reply_fn reply) {}
static int reject_upload(int id, const char *url, void *ctx, sp_read_body_fn read) { return 0; }

static void button(GtkWidget *widget, GdkEventType type, guint32 time) {
  GdkEvent *event = gdk_event_new(type);
  event->button.window = g_object_ref(gtk_widget_get_window(widget));
  event->button.button = 1;
  event->button.x = 8;
  event->button.y = 10;
  event->button.time = time;
  GdkSeat *seat = gdk_display_get_default_seat(gtk_widget_get_display(widget));
  if (seat && gdk_seat_get_pointer(seat)) gdk_event_set_device(event, gdk_seat_get_pointer(seat));
  assert(gtk_widget_event(widget, event));
  gdk_event_free(event);
}

static void check_input(SharpiteWindow *w) {
  g_ptr_array_set_size(input_log, 0);
  button(w->surface, GDK_BUTTON_PRESS, 1000);
  button(w->surface, GDK_BUTTON_RELEASE, 1010);
  button(w->surface, GDK_BUTTON_PRESS, 1020);
  button(w->surface, GDK_2BUTTON_PRESS, 1020);
  button(w->surface, GDK_BUTTON_RELEASE, 1030);
  assert(input_log->len == 4);
  assert(!strcmp(g_ptr_array_index(input_log, 0), "2 8 10 0 0 1"));
  assert(!strcmp(g_ptr_array_index(input_log, 1), "3 8 10 0 0 1"));
  assert(!strcmp(g_ptr_array_index(input_log, 2), "2 8 10 0 0 2"));
  assert(!strcmp(g_ptr_array_index(input_log, 3), "3 8 10 0 0 2"));
  GString *text = g_string_new("10 ");
  for (int i = 0; i < 2048; i++) g_string_append(text, "你好 🦊");
  g_signal_emit_by_name(w->input, "commit", text->str + 3);
  assert(input_log->len == 5 && !strcmp(g_ptr_array_index(input_log, 4), text->str));
  g_string_free(text, TRUE);
}

static void check_drawing(SharpiteWindow *w) {
  const int scale = sp_chromium_scale(1);
  g_print("Wayland compositor scale: %d\n", scale);
  assert(scale >= 1);
  const int side = 4 * scale;
  guint32 *pixels = g_new(guint32, side * side);
  for (int i = 0; i < side * side; i++) pixels[i] = 0xff224466;
  assert(sp_chromium_paint(1, side, side, 0, 0, side, side, pixels, side * side * 4));
  for (int i = 0; i < scale * scale; i++) pixels[i] = 0xff11ff22;
  assert(sp_chromium_paint(1, side, side, scale, scale, scale, scale, pixels, scale * scale * 4));
  assert(!sp_chromium_paint(1, side, side, side, 0, 1, 1, pixels, 4));
  assert(!sp_chromium_paint(1, side, side, 0, 0, 1, 1, pixels, 3));
  assert(!sp_chromium_paint(1, G_MAXINT, G_MAXINT, 0, 0, 1, 1, pixels, 4));
  g_free(pixels);

  cairo_surface_t *target = cairo_image_surface_create(CAIRO_FORMAT_ARGB32, side, side);
  cairo_surface_set_device_scale(target, scale, scale);
  cairo_t *cr = cairo_create(target);
  gtk_widget_draw(w->surface, cr);
  cairo_surface_flush(target);
  guint32 *actual = (guint32 *)cairo_image_surface_get_data(target);
  assert(actual[0] == 0xff224466 && actual[scale * side + scale] == 0xff11ff22);
  cairo_destroy(cr);
  cairo_surface_destroy(target);
}

int main(void) {
  assert(!getenv("DISPLAY"));
  input_log = g_ptr_array_new_with_free_func(g_free);
  assert(sp_chromium_mode() && sp_init(record, asset, reject_upload) && sp_chromium_wayland());
  assert(!sp_hotkey(1, 2 | 4, "F8"));
  assert(sp_tray("Test", "", "Open\nQuit") == 0);
  assert(sp_create_window(1, "Wayland", 320, 180, "about:blank", "", 0, 0, "", SP_THEME_SYSTEM));
  SharpiteWindow *w = lookup(1);
  assert(w && w->input);
  int width, height;
  assert(sp_chromium_parent(1, &width, &height) == 1 && width > 0 && height > 0);
  assert(sp_extra(1, SP_TITLE_BAR_THEME, SP_THEME_SYSTEM, ""));
  assert(!sp_extra(1, SP_TITLE_BAR_THEME, SP_THEME_DARK, ""));
  check_drawing(w);
  check_input(w);
  sp_quit();
  g_ptr_array_unref(input_log);
  g_print("PASS: native Wayland GTK painting, input, decorations and tray fallback\n");
  return 0;
}

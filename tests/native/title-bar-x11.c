#include "../../native/include/sharpite.hpp"
#include <assert.h>
#include <gtk/gtk.h>
#include <string.h>

static int event(int id, int kind, const char *value, const char *source) {
  return 0;
}

static void asset(int id, const char *url, void *ctx, sp_reply_fn reply) {}

static void check_variant(GtkWidget *widget, const char *expected) {
  guchar *data = NULL;
  int size = 0;
  gboolean found = gdk_property_get(
      gtk_widget_get_window(widget), gdk_atom_intern_static_string("_GTK_THEME_VARIANT"),
      gdk_atom_intern_static_string("UTF8_STRING"), 0, 128, FALSE,
      NULL, NULL, &size, &data);
  if (expected)
    assert(found && size == strlen(expected) && !memcmp(data, expected, size));
  else
    assert(!found || size == 0);
  g_free(data);
}

int main(void) {
  // Inspect GTK's actual decoration hint without launching the browser.
  gdk_set_allowed_backends("x11");
  assert(sp_chromium_mode() && sp_init(event, asset));
  assert(sp_create_window(1, "Sharpite frame", 360, 180, "about:blank", "",
                          0, 0, "", SP_THEME_DARK));
  GList *windows = gtk_window_list_toplevels();
  GtkWidget *window = windows->data;
  g_list_free(windows);
  check_variant(window, "dark");
  gtk_widget_hide(window);
  gtk_widget_show_all(window);
  check_variant(window, "dark");
  assert(sp_extra(1, SP_TITLE_BAR_THEME, SP_THEME_LIGHT, ""));
  check_variant(window, "light");
  assert(sp_extra(1, SP_TITLE_BAR_THEME, SP_THEME_SYSTEM, ""));
  check_variant(window, sp_theme() == 1 ? "dark" : NULL);
  assert(!sp_extra(1, SP_TITLE_BAR_THEME, 3, ""));
  sp_quit();
  g_print("PASS X11 title bar creation, remapping, light override and system reset\n");
  return 0;
}

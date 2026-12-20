#include "../../native/include/sharpite.hpp"
#include <assert.h>
#include <gtk/gtk.h>
#include <string.h>

static int event(int id, int kind, const char *value, const char *source) {
  return 0;
}

static void asset(int id, const char *url, void *ctx, sp_reply_fn reply) {}
static int reject_upload(int id, const char *url, void *ctx, sp_read_body_fn read) { return 0; }

static gboolean inspect_dialog(gpointer data) {
  int kind = GPOINTER_TO_INT(data);
  GList *windows = gtk_window_list_toplevels();
  GtkFileChooser *chooser = NULL;
  for (GList *item = windows; item; item = item->next)
    if (GTK_IS_FILE_CHOOSER_DIALOG(item->data) && gtk_widget_get_visible(item->data))
      chooser = GTK_FILE_CHOOSER(item->data);
  g_list_free(windows);
  if (!chooser)
    return G_SOURCE_CONTINUE;
  char *folder = gtk_file_chooser_get_current_folder(chooser);
  gboolean ready = folder && !strcmp(folder, g_get_tmp_dir());
  g_free(folder);
  if (!ready)
    return G_SOURCE_CONTINUE;
  assert(!strcmp(gtk_window_get_title(GTK_WINDOW(chooser)), "Test picker"));
  assert(gtk_file_chooser_get_select_multiple(chooser) == (kind == SP_OPEN_FILES));
  GtkFileFilter *filter = gtk_file_chooser_get_filter(chooser);
  if (kind == SP_OPEN_FOLDER) {
    assert(!filter);
  } else {
    assert(filter);
    GtkFileFilterInfo file = {.contains = GTK_FILE_FILTER_DISPLAY_NAME,
                              .display_name = "server.ZiP"};
    assert(gtk_file_filter_filter(filter, &file));
    file.display_name = "server.jar";
    assert(gtk_file_filter_filter(filter, &file));
    file.display_name = "server.zip.txt";
    assert(!gtk_file_filter_filter(filter, &file));
  }
  gtk_dialog_response(GTK_DIALOG(chooser), GTK_RESPONSE_CANCEL);
  return G_SOURCE_REMOVE;
}

static void dialog_result(void *ctx, int status, const char *mime,
                          const void *data, int length) {
  assert(status == 204 && length == 0);
  ++*(int *)ctx;
}

static gboolean fail_timeout(gpointer data) {
  g_error("Timed out waiting for the GTK picker to load the starting folder");
  return G_SOURCE_REMOVE;
}

static void check_dialog(int kind) {
  int replies = 0;
  guint timeout = g_timeout_add_seconds(10, fail_timeout, NULL);
  g_timeout_add(20, inspect_dialog, GINT_TO_POINTER(kind));
  sp_dialog_ex(1, kind, "Test picker", "server.zip", g_get_tmp_dir(),
               kind == SP_OPEN_FOLDER ? NULL : "zip,jar", &replies, dialog_result);
  g_source_remove(timeout);
  assert(replies == 1);
}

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
  g_setenv("GDK_BACKEND", "x11", TRUE);
  assert(sp_chromium_mode() && sp_init(event, asset, reject_upload));
  // Xvfb has no tray manager. Replacing the menu must still succeed.
  if (!gdk_selection_owner_get(gdk_atom_intern_static_string("_NET_SYSTEM_TRAY_S0"))) {
    assert(sp_tray("Test", "", "Open\nQuit") == SP_TRAY_PENDING);
    assert(sp_tray("Test", "", "Quit\nOpen") == SP_TRAY_PENDING);
  }
  assert(sp_create_window(1, "Sharpite frame", 360, 180, "about:blank", "",
                          0, 0, "", SP_THEME_DARK));
  GList *windows = gtk_window_list_toplevels();
  // The tray icon and popup menu can own earlier GTK top-level windows.
  GtkWidget *window = NULL;
  for (GList *item = windows; item; item = item->next)
    if (g_strcmp0(gtk_window_get_title(GTK_WINDOW(item->data)), "Sharpite frame") == 0)
      window = GTK_WIDGET(item->data);
  g_list_free(windows);
  assert(window);
  check_variant(window, "dark");
  gtk_widget_hide(window);
  gtk_widget_show_all(window);
  check_variant(window, "dark");
  assert(sp_extra(1, SP_TITLE_BAR_THEME, SP_THEME_LIGHT, ""));
  check_variant(window, "light");
  assert(sp_extra(1, SP_TITLE_BAR_THEME, SP_THEME_SYSTEM, ""));
  check_variant(window, sp_theme() == 1 ? "dark" : NULL);
  assert(!sp_extra(1, SP_TITLE_BAR_THEME, 3, ""));
  check_dialog(SP_OPEN_FILE);
  check_dialog(SP_OPEN_FILES);
  check_dialog(SP_SAVE_FILE);
  check_dialog(SP_OPEN_FOLDER);
  g_print("PASS GTK chooser modes, initial folder, extension filters and cancellation\n");
  sp_quit();
  g_print("PASS X11 title bar creation, remapping, light override and system reset\n");
  return 0;
}

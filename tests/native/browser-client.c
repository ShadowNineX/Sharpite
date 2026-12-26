#include <gtk/gtk.h>
#include <webkit2/webkit2.h>
#include <libsoup/soup.h>
#include <string.h>

static int outcome = 1;

static gboolean timeout(gpointer data) {
    (void)data;
    g_printerr("Browser smoke timed out.\n");
    gtk_main_quit();
    return G_SOURCE_REMOVE;
}

static void title_changed(GObject *object, GParamSpec *property, gpointer data) {
    (void)property;
    (void)data;
    const char *title = webkit_web_view_get_title(WEBKIT_WEB_VIEW(object));
    if (g_strcmp0(title, "SHARPITE_BROWSER_PASS") == 0) {
        outcome = 0;
        gtk_main_quit();
    } else if (g_strcmp0(title, "SHARPITE_BROWSER_FAIL") == 0) {
        g_printerr("Browser smoke page reported failure.\n");
        gtk_main_quit();
    }
}

static void cookie_added(GObject *object, GAsyncResult *result, gpointer data) {
    GError *error = NULL;
    if (!webkit_cookie_manager_add_cookie_finish(WEBKIT_COOKIE_MANAGER(object), result, &error)) {
        g_printerr("Could not set browser test cookie.\n");
        g_clear_error(&error);
        gtk_main_quit();
        return;
    }
    webkit_web_view_load_uri(WEBKIT_WEB_VIEW(data), g_getenv("SHARPITE_TEST_ORIGIN"));
}

int main(int argc, char **argv) {
    const char *credential = g_getenv("SHARPITE_TEST_CREDENTIAL");
    const char *origin = g_getenv("SHARPITE_TEST_ORIGIN");
    if (!credential || !*credential || !origin || !g_str_has_prefix(origin, "http://127.0.0.1:")) {
        g_printerr("Missing browser smoke configuration.\n");
        return 1;
    }
    gtk_init(&argc, &argv);
    WebKitWebContext *context = webkit_web_context_new_ephemeral();
    GtkWidget *view = webkit_web_view_new_with_context(context);
    GtkWidget *window = gtk_window_new(GTK_WINDOW_TOPLEVEL);
    gtk_container_add(GTK_CONTAINER(window), view);
    g_signal_connect(view, "notify::title", G_CALLBACK(title_changed), NULL);
    gtk_widget_show_all(window);
    SoupCookie *cookie = soup_cookie_new("sharpite_smoke", credential, "127.0.0.1", "/", -1);
    soup_cookie_set_http_only(cookie, TRUE);
    webkit_cookie_manager_add_cookie(webkit_web_context_get_cookie_manager(context), cookie, NULL, cookie_added, view);
    soup_cookie_free(cookie);
    g_timeout_add_seconds(25, timeout, NULL);
    gtk_main();
    gtk_widget_destroy(window);
    g_object_unref(context);
    return outcome;
}

#include <gio/gio.h>
#include <string.h>

static const char *description =
    "<node><interface name='org.freedesktop.FileManager1'>"
    "<method name='ShowItems'><arg type='as' direction='in'/><arg type='s' direction='in'/>"
    "</method></interface></node>";

static const char *first_path, *second_path, *ready, *received;

static void method(GDBusConnection *bus, const gchar *sender,
                   const gchar *object, const gchar *interface, const gchar *name,
                   GVariant *parameters, GDBusMethodInvocation *invocation, gpointer context) {
  (void)bus;
  (void)sender;
  (void)object;
  (void)interface;
  (void)name;
  (void)context;
  g_auto(GStrv) uris = NULL;
  const char *startup;
  g_variant_get(parameters, "(^as&s)", &uris, &startup);
  if (g_strv_length(uris) != 2 || *startup || g_file_test(received, G_FILE_TEST_EXISTS)) {
    g_dbus_method_invocation_return_error_literal(invocation, G_IO_ERROR, G_IO_ERROR_INVALID_ARGUMENT,
        "Expected exactly one batch of two distinct paths.");
    return;
  }
  g_autofree char *a = g_filename_from_uri(uris[0], NULL, NULL);
  g_autofree char *b = g_filename_from_uri(uris[1], NULL, NULL);
  if (g_strcmp0(a, first_path) || g_strcmp0(b, second_path) || !g_file_set_contents(received, "ok", -1, NULL)) {
    g_dbus_method_invocation_return_error_literal(invocation, G_IO_ERROR, G_IO_ERROR_INVALID_ARGUMENT,
        "The selection did not match the two fixture filenames.");
    return;
  }
  g_dbus_method_invocation_return_value(invocation, NULL);
}

static void acquired(GDBusConnection *bus, const gchar *name, gpointer data) {
  (void)bus;
  (void)name;
  (void)data;
  if (!g_file_set_contents(ready, "ok", -1, NULL)) g_error("Could not mark the file manager ready.");
}

static void connect_bus(GDBusConnection *bus, const gchar *name, gpointer data) {
  (void)name;
  static const GDBusInterfaceVTable vtable = { .method_call = method };
  GDBusNodeInfo *info = data;
  if (!g_dbus_connection_register_object(bus, "/org/freedesktop/FileManager1", info->interfaces[0], &vtable, NULL, NULL, NULL))
    g_error("Could not export FileManager1.");
}

static void lost(GDBusConnection *bus, const gchar *name, gpointer data) {
  (void)bus;
  (void)data;
  g_error("Could not own %s in the isolated D-Bus session.", name);
}

int main(int argc, char **argv) {
  if (argc != 5) return 2;
  first_path = argv[1];
  second_path = argv[2];
  ready = argv[3];
  received = argv[4];
  g_autoptr(GDBusNodeInfo) info = g_dbus_node_info_new_for_xml(description, NULL);
  g_autoptr(GMainLoop) loop = g_main_loop_new(NULL, FALSE);
  guint owner = g_bus_own_name(G_BUS_TYPE_SESSION, "org.freedesktop.FileManager1", 0, connect_bus, acquired, lost, info, NULL);
  g_main_loop_run(loop);
  g_bus_unown_name(owner);
  return 0;
}

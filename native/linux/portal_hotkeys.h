#define SP_PORTAL_NAME "org.freedesktop.portal.Desktop"
#define SP_PORTAL_PATH "/org/freedesktop/portal/desktop"
#define SP_PORTAL_SHORTCUTS "org.freedesktop.portal.GlobalShortcuts"
#define SP_PORTAL_REGISTRY "org.freedesktop.host.portal.Registry"
#define SP_PORTAL_REQUEST "org.freedesktop.portal.Request"
#define SP_PORTAL_SESSION "org.freedesktop.portal.Session"

typedef enum {
  PORTAL_WAITING,
  PORTAL_CREATING,
  PORTAL_BINDING,
  PORTAL_BOUND,
  PORTAL_REMOVED
} PortalHotkeyState;

typedef struct {
  grefcount references;
  PortalHotkeyState state;
  int index;
  char *id, *trigger, *description;
  char *owner, *session, *request;
  GDBusConnection *bus;
  GVariant *response;
  gboolean request_returned, pressed;
  guint response_signal, closed_signal, shortcut_signals;
  guint create_timeout;
} PortalHotkey;

static GHashTable *portal_hotkeys;
static char *portal_app_id, *portal_owner;
static GDBusConnection *portal_bus;
static GCancellable *portal_connecting;
static guint portal_watch;
static gulong portal_disconnect_signal;
static gboolean portal_ready;

static PortalHotkey *portal_hotkey_ref(PortalHotkey *hotkey) {
  g_ref_count_inc(&hotkey->references);
  return hotkey;
}

static void portal_hotkey_unref(gpointer data) {
  PortalHotkey *hotkey = data;
  if (!g_ref_count_dec(&hotkey->references)) return;
  g_clear_object(&hotkey->bus);
  g_clear_pointer(&hotkey->response, g_variant_unref);
  g_free(hotkey->id);
  g_free(hotkey->trigger);
  g_free(hotkey->description);
  g_free(hotkey->owner);
  g_free(hotkey->session);
  g_free(hotkey->request);
  g_free(hotkey);
}

static GPtrArray *snapshot_portal_hotkeys(void) {
  GPtrArray *snapshot = g_ptr_array_new_with_free_func(portal_hotkey_unref);
  if (portal_hotkeys) {
    GHashTableIter entries;
    gpointer hotkey;
    g_hash_table_iter_init(&entries, portal_hotkeys);
    while (g_hash_table_iter_next(&entries, NULL, &hotkey))
      g_ptr_array_add(snapshot, portal_hotkey_ref(hotkey));
  }
  return snapshot;
}

static void emit_portal_hotkey(PortalHotkey *hotkey, int kind, const char *status) {
  if (quitting) return;
  char index[16];
  g_snprintf(index, sizeof index, "%d", hotkey->index);
  emit(0, kind, index, status);
}

static void close_portal_object(PortalHotkey *hotkey, const char *path, const char *interface) {
  if (path && !g_dbus_connection_is_closed(hotkey->bus))
    g_dbus_connection_call(hotkey->bus, hotkey->owner, path, interface, "Close", NULL, NULL,
                           G_DBUS_CALL_FLAGS_NO_AUTO_START, -1, NULL, NULL, NULL);
}

static void unsubscribe_portal_signal(PortalHotkey *hotkey, guint *subscription) {
  if (!*subscription) return;
  g_dbus_connection_signal_unsubscribe(hotkey->bus, *subscription);
  *subscription = 0;
}

static void stop_portal_request(PortalHotkey *hotkey) {
  unsubscribe_portal_signal(hotkey, &hotkey->response_signal);
  if (hotkey->create_timeout) {
    g_source_remove(hotkey->create_timeout);
    hotkey->create_timeout = 0;
  }
  g_clear_pointer(&hotkey->response, g_variant_unref);
}

static void finish_portal_hotkey(PortalHotkey *hotkey, const char *status) {
  if (hotkey->state == PORTAL_REMOVED) return;
  gboolean bound = hotkey->state == PORTAL_BOUND;
  portal_hotkey_ref(hotkey);
  hotkey->state = PORTAL_REMOVED;
  stop_portal_request(hotkey);
  unsubscribe_portal_signal(hotkey, &hotkey->closed_signal);
  unsubscribe_portal_signal(hotkey, &hotkey->shortcut_signals);
  close_portal_object(hotkey, hotkey->request, SP_PORTAL_REQUEST);
  close_portal_object(hotkey, hotkey->session, SP_PORTAL_SESSION);
  g_hash_table_remove(portal_hotkeys, GINT_TO_POINTER(hotkey->index));
  if (status)
    emit_portal_hotkey(hotkey, bound ? SP_HOTKEY_PORTAL_CLOSED : SP_HOTKEY_PORTAL_BOUND,
                       bound ? NULL : status);
  portal_hotkey_unref(hotkey);
}

static gboolean portal_signal_from_owner(PortalHotkey *hotkey, GDBusConnection *bus, const char *sender) {
  return !quitting && hotkey->state != PORTAL_REMOVED && bus == portal_bus &&
         g_strcmp0(sender, hotkey->owner) == 0 && g_strcmp0(sender, portal_owner) == 0;
}

static gboolean portal_has_shortcut(PortalHotkey *hotkey, GVariant *shortcuts) {
  if (!shortcuts || g_variant_n_children(shortcuts) != 1) return FALSE;
  g_autoptr(GVariant) shortcut = g_variant_get_child_value(shortcuts, 0);
  const char *id;
  g_variant_get_child(shortcut, 0, "&s", &id);
  return g_str_equal(id, hotkey->id);
}

static void portal_shortcut_signal(GDBusConnection *bus, const char *sender, const char *path,
                                   const char *interface, const char *member, GVariant *parameters, gpointer data) {
  (void)path;
  (void)interface;
  PortalHotkey *hotkey = data;
  if (hotkey->state != PORTAL_BOUND || !portal_signal_from_owner(hotkey, bus, sender)) return;
  if (g_str_equal(member, "ShortcutsChanged")) {
    if (!g_variant_is_of_type(parameters, G_VARIANT_TYPE("(oa(sa{sv}))"))) return;
    const char *session;
    g_autoptr(GVariant) shortcuts = NULL;
    g_variant_get(parameters, "(&o@a(sa{sv}))", &session, &shortcuts);
    if (g_str_equal(session, hotkey->session) && !portal_has_shortcut(hotkey, shortcuts))
      finish_portal_hotkey(hotkey, "unavailable");
    return;
  }
  gboolean activated = g_str_equal(member, "Activated");
  if ((!activated && !g_str_equal(member, "Deactivated")) ||
      !g_variant_is_of_type(parameters, G_VARIANT_TYPE("(osta{sv})"))) return;
  const char *session, *id;
  g_variant_get_child(parameters, 0, "&o", &session);
  g_variant_get_child(parameters, 1, "&s", &id);
  if (!g_str_equal(session, hotkey->session) || !g_str_equal(id, hotkey->id) || hotkey->pressed == activated) return;
  hotkey->pressed = activated;
  emit_portal_hotkey(hotkey, activated ? SP_HOTKEY : SP_HOTKEY_RELEASED, NULL);
}

static void portal_session_closed(GDBusConnection *bus, const char *sender, const char *path,
                                  const char *interface, const char *member, GVariant *parameters, gpointer data) {
  (void)interface;
  (void)member;
  PortalHotkey *hotkey = data;
  if (!portal_signal_from_owner(hotkey, bus, sender) || g_strcmp0(path, hotkey->session) != 0 ||
      !g_variant_is_of_type(parameters, G_VARIANT_TYPE("(a{sv})"))) return;
  g_clear_pointer(&hotkey->session, g_free);
  finish_portal_hotkey(hotkey, "unavailable");
}

static void bind_portal_shortcut(PortalHotkey *hotkey);

static void complete_portal_request(PortalHotkey *hotkey) {
  if (!hotkey->request_returned || !hotkey->response) return;
  guint code;
  g_autoptr(GVariant) results = NULL;
  g_variant_get(hotkey->response, "(u@a{sv})", &code, &results);
  stop_portal_request(hotkey);
  g_clear_pointer(&hotkey->request, g_free);
  if (code != 0) {
    finish_portal_hotkey(hotkey, code == 1 ? "cancelled" : "unavailable");
    return;
  }
  if (hotkey->state == PORTAL_CREATING) {
    g_autoptr(GVariant) session = g_variant_lookup_value(results, "session_handle", NULL);
    if (!session || (!g_variant_is_of_type(session, G_VARIANT_TYPE_STRING) &&
                     !g_variant_is_of_type(session, G_VARIANT_TYPE_OBJECT_PATH)) ||
        !g_str_equal(g_variant_get_string(session, NULL), hotkey->session)) {
      finish_portal_hotkey(hotkey, "unavailable");
      return;
    }
    bind_portal_shortcut(hotkey);
  } else {
    g_autoptr(GVariant) shortcuts = g_variant_lookup_value(results, "shortcuts", G_VARIANT_TYPE("a(sa{sv})"));
    if (!portal_has_shortcut(hotkey, shortcuts)) {
      finish_portal_hotkey(hotkey, "unavailable");
      return;
    }
    hotkey->state = PORTAL_BOUND;
    emit_portal_hotkey(hotkey, SP_HOTKEY_PORTAL_BOUND, "bound");
  }
}

static void portal_request_response(GDBusConnection *bus, const char *sender, const char *path,
                                    const char *interface, const char *member, GVariant *parameters, gpointer data) {
  (void)interface;
  (void)member;
  PortalHotkey *hotkey = data;
  if (!portal_signal_from_owner(hotkey, bus, sender) || g_strcmp0(path, hotkey->request) != 0 || hotkey->response) return;
  if (!g_variant_is_of_type(parameters, G_VARIANT_TYPE("(ua{sv})"))) {
    finish_portal_hotkey(hotkey, "unavailable");
    return;
  }
  hotkey->response = g_variant_ref(parameters);
  complete_portal_request(hotkey);
}

static void portal_request_returned(GObject *source, GAsyncResult *result, gpointer data) {
  PortalHotkey *hotkey = data;
  g_autoptr(GVariant) reply = g_dbus_connection_call_finish(G_DBUS_CONNECTION(source), result, NULL);
  const char *path = NULL;
  if (reply) g_variant_get(reply, "(&o)", &path);
  gboolean matched = path && g_strcmp0(path, hotkey->request) == 0;
  if (hotkey->state == PORTAL_REMOVED) {
    // Close again when a removed request was still being exported by the portal.
    if (matched) {
      close_portal_object(hotkey, hotkey->request, SP_PORTAL_REQUEST);
      close_portal_object(hotkey, hotkey->session, SP_PORTAL_SESSION);
    }
  } else if (quitting || !matched) {
    finish_portal_hotkey(hotkey, "unavailable");
  } else {
    hotkey->request_returned = TRUE;
    complete_portal_request(hotkey);
  }
  portal_hotkey_unref(hotkey);
}

static char *portal_token(void) {
  g_autofree char *uuid = g_uuid_string_random();
  return g_strconcat("sharpite_", g_strdelimit(uuid, "-", '_'), NULL);
}

static char *portal_path(GDBusConnection *bus, const char *kind, const char *token) {
  const char *unique = g_dbus_connection_get_unique_name(bus);
  g_autofree char *sender = g_strdup(unique + 1);
  return g_strdup_printf(SP_PORTAL_PATH "/%s/%s/%s", kind, g_strdelimit(sender, ".", '_'), token);
}

static void call_portal_request(PortalHotkey *hotkey, const char *method, const char *token, GVariant *parameters) {
  hotkey->request = portal_path(hotkey->bus, "request", token);
  hotkey->request_returned = FALSE;
  hotkey->response_signal = g_dbus_connection_signal_subscribe(hotkey->bus, hotkey->owner, SP_PORTAL_REQUEST,
      "Response", hotkey->request, NULL, G_DBUS_SIGNAL_FLAGS_NONE, portal_request_response,
      portal_hotkey_ref(hotkey), portal_hotkey_unref);
  g_dbus_connection_call(hotkey->bus, hotkey->owner, SP_PORTAL_PATH, SP_PORTAL_SHORTCUTS, method,
      parameters, G_VARIANT_TYPE("(o)"), G_DBUS_CALL_FLAGS_NO_AUTO_START, 10000, NULL,
      portal_request_returned, portal_hotkey_ref(hotkey));
}

static void bind_portal_shortcut(PortalHotkey *hotkey) {
  hotkey->state = PORTAL_BINDING;
  hotkey->shortcut_signals = g_dbus_connection_signal_subscribe(hotkey->bus, hotkey->owner, SP_PORTAL_SHORTCUTS,
      NULL, SP_PORTAL_PATH, hotkey->session, G_DBUS_SIGNAL_FLAGS_MATCH_ARG0_PATH, portal_shortcut_signal,
      portal_hotkey_ref(hotkey), portal_hotkey_unref);
  g_autofree char *token = portal_token();
  GVariantBuilder properties, shortcuts, options;
  g_variant_builder_init(&properties, G_VARIANT_TYPE_VARDICT);
  g_variant_builder_add(&properties, "{sv}", "description", g_variant_new_string(hotkey->description));
  g_variant_builder_add(&properties, "{sv}", "preferred_trigger", g_variant_new_string(hotkey->trigger));
  g_variant_builder_init(&shortcuts, G_VARIANT_TYPE("a(sa{sv})"));
  g_variant_builder_add(&shortcuts, "(s@a{sv})", hotkey->id, g_variant_builder_end(&properties));
  g_variant_builder_init(&options, G_VARIANT_TYPE_VARDICT);
  g_variant_builder_add(&options, "{sv}", "handle_token", g_variant_new_string(token));
  call_portal_request(hotkey, "BindShortcuts", token, g_variant_new("(o@a(sa{sv})s@a{sv})", hotkey->session,
      g_variant_builder_end(&shortcuts), "", g_variant_builder_end(&options)));
}

static gboolean portal_create_timed_out(gpointer data) {
  PortalHotkey *hotkey = data;
  hotkey->create_timeout = 0;
  finish_portal_hotkey(hotkey, "unavailable");
  return G_SOURCE_REMOVE;
}

static void create_portal_session(PortalHotkey *hotkey) {
  hotkey->state = PORTAL_CREATING;
  hotkey->bus = g_object_ref(portal_bus);
  hotkey->owner = g_strdup(portal_owner);
  g_autofree char *token = portal_token();
  g_autofree char *session_token = portal_token();
  hotkey->session = portal_path(hotkey->bus, "session", session_token);
  hotkey->closed_signal = g_dbus_connection_signal_subscribe(hotkey->bus, hotkey->owner, SP_PORTAL_SESSION,
      "Closed", hotkey->session, NULL, G_DBUS_SIGNAL_FLAGS_NONE, portal_session_closed,
      portal_hotkey_ref(hotkey), portal_hotkey_unref);
  // CreateSession has no dialog. BindShortcuts may wait for a user's decision.
  hotkey->create_timeout = g_timeout_add_seconds_full(G_PRIORITY_DEFAULT, 15, portal_create_timed_out,
      portal_hotkey_ref(hotkey), portal_hotkey_unref);
  GVariantBuilder options;
  g_variant_builder_init(&options, G_VARIANT_TYPE_VARDICT);
  g_variant_builder_add(&options, "{sv}", "handle_token", g_variant_new_string(token));
  g_variant_builder_add(&options, "{sv}", "session_handle_token", g_variant_new_string(session_token));
  call_portal_request(hotkey, "CreateSession", token, g_variant_new("(@a{sv})", g_variant_builder_end(&options)));
}

static void reset_portal_connection(gboolean report) {
  g_autoptr(GDBusConnection) bus = g_steal_pointer(&portal_bus);
  g_autoptr(GCancellable) connecting = g_steal_pointer(&portal_connecting);
  portal_ready = FALSE;
  g_clear_pointer(&portal_owner, g_free);
  if (connecting) g_cancellable_cancel(connecting);
  if (portal_watch) {
    g_bus_unwatch_name(portal_watch);
    portal_watch = 0;
  }
  if (portal_disconnect_signal) {
    g_signal_handler_disconnect(bus, portal_disconnect_signal);
    portal_disconnect_signal = 0;
  }
  g_autoptr(GPtrArray) snapshot = snapshot_portal_hotkeys();
  for (guint i = 0; i < snapshot->len; ++i)
    finish_portal_hotkey(g_ptr_array_index(snapshot, i), report ? "unavailable" : NULL);
  // The portal closes all sessions when this dedicated client disappears.
  // The GTK thread need not wait for outstanding Request.Close or Session.Close calls.
  if (bus && !g_dbus_connection_is_closed(bus)) g_dbus_connection_close(bus, NULL, NULL, NULL);
}

static void portal_connection_ready(void) {
  portal_ready = TRUE;
  g_autoptr(GPtrArray) snapshot = snapshot_portal_hotkeys();
  for (guint i = 0; i < snapshot->len; ++i) {
    PortalHotkey *hotkey = g_ptr_array_index(snapshot, i);
    if (hotkey->state == PORTAL_WAITING) create_portal_session(hotkey);
  }
}

static void portal_registry_returned(GObject *source, GAsyncResult *result, gpointer unused) {
  (void)unused;
  GDBusConnection *bus = G_DBUS_CONNECTION(source);
  g_autoptr(GError) error = NULL;
  g_autoptr(GVariant) reply = g_dbus_connection_call_finish(bus, result, &error);
  if (bus != portal_bus || quitting) return;
  if (reply || g_error_matches(error, G_DBUS_ERROR, G_DBUS_ERROR_UNKNOWN_METHOD) ||
      g_error_matches(error, G_DBUS_ERROR, G_DBUS_ERROR_UNKNOWN_INTERFACE))
    portal_connection_ready();
  else
    reset_portal_connection(TRUE);
}

static void portal_name_appeared(GDBusConnection *bus, const char *name, const char *owner, gpointer unused) {
  (void)name;
  (void)unused;
  if (bus != portal_bus || quitting) return;
  portal_owner = g_strdup(owner);
  // The portal derives the identity of sandboxed apps from their own metadata.
  if (g_file_test("/.flatpak-info", G_FILE_TEST_IS_REGULAR) || (g_getenv("SNAP") && g_getenv("SNAP_NAME"))) {
    portal_connection_ready();
    return;
  }
  GVariantBuilder options;
  g_variant_builder_init(&options, G_VARIANT_TYPE_VARDICT);
  g_dbus_connection_call(bus, portal_owner, SP_PORTAL_PATH, SP_PORTAL_REGISTRY, "Register",
      g_variant_new("(s@a{sv})", portal_app_id, g_variant_builder_end(&options)), G_VARIANT_TYPE("()"),
      G_DBUS_CALL_FLAGS_NO_AUTO_START, 10000, NULL, portal_registry_returned, NULL);
}

static void portal_name_vanished(GDBusConnection *bus, const char *name, gpointer unused) {
  (void)name;
  (void)unused;
  if (bus && bus == portal_bus) reset_portal_connection(TRUE);
}

static void portal_bus_closed(GDBusConnection *bus, gboolean remote, const GError *error, gpointer unused) {
  (void)remote;
  (void)error;
  (void)unused;
  if (bus == portal_bus) reset_portal_connection(TRUE);
}

static void portal_bus_opened(GObject *source, GAsyncResult *result, gpointer data) {
  (void)source;
  g_autoptr(GCancellable) attempt = data;
  g_autoptr(GDBusConnection) bus = g_dbus_connection_new_for_address_finish(result, NULL);
  if (attempt != portal_connecting || quitting) {
    if (bus) g_dbus_connection_close(bus, NULL, NULL, NULL);
    return;
  }
  g_clear_object(&portal_connecting);
  const char *unique = bus ? g_dbus_connection_get_unique_name(bus) : NULL;
  if (!unique || unique[0] != ':' || !unique[1]) {
    reset_portal_connection(TRUE);
    return;
  }
  portal_bus = g_steal_pointer(&bus);
  g_dbus_connection_set_exit_on_close(portal_bus, FALSE);
  portal_disconnect_signal = g_signal_connect(portal_bus, "closed", G_CALLBACK(portal_bus_closed), NULL);
  portal_watch = g_bus_watch_name_on_connection(portal_bus, SP_PORTAL_NAME, G_BUS_NAME_WATCHER_FLAGS_AUTO_START,
      portal_name_appeared, portal_name_vanished, NULL, NULL);
}

static void discover_portal_address(GTask *task, gpointer source, gpointer data, GCancellable *cancellable) {
  (void)source;
  (void)data;
  GError *error = NULL;
  char *address = g_dbus_address_get_for_bus_sync(G_BUS_TYPE_SESSION, cancellable, &error);
  if (address) g_task_return_pointer(task, address, g_free);
  else g_task_return_error(task, error);
}

static void portal_address_ready(GObject *source, GAsyncResult *result, gpointer unused) {
  (void)source;
  (void)unused;
  GTask *task = G_TASK(result);
  GCancellable *attempt = g_task_get_cancellable(task);
  g_autofree char *address = g_task_propagate_pointer(task, NULL);
  if (attempt != portal_connecting || quitting) return;
  if (!address) {
    reset_portal_connection(TRUE);
    return;
  }
  g_dbus_connection_new_for_address(address, G_DBUS_CONNECTION_FLAGS_AUTHENTICATION_CLIENT |
      G_DBUS_CONNECTION_FLAGS_MESSAGE_BUS_CONNECTION, NULL, attempt,
      portal_bus_opened, g_object_ref(attempt));
}

static void clear_portal_hotkeys(void) {
  reset_portal_connection(FALSE);
  g_clear_pointer(&portal_hotkeys, g_hash_table_unref);
  g_clear_pointer(&portal_app_id, g_free);
}

static void configure_portal_hotkeys(const char *app_id) {
  if (g_strcmp0(portal_app_id, app_id) == 0) return;
  clear_portal_hotkeys();
  portal_app_id = g_strdup(app_id);
}

static gboolean portal_valid_accelerator(int modifiers, const char *key) {
  if (!key || (modifiers & ~15)) return FALSE;
  size_t length = strlen(key);
  if (length == 1) return modifiers && (g_ascii_isupper(key[0]) || g_ascii_isdigit(key[0]));
  if ((length != 2 && length != 3) || key[0] != 'F' || key[1] < '1' || key[1] > '9') return FALSE;
  return length == 2 || (g_ascii_isdigit(key[2]) && (key[1] == '1' || (key[1] == '2' && key[2] <= '4')));
}

static int start_portal_hotkey(int index, int modifiers, const char *key) {
  if (quitting || !portal_app_id || !g_application_id_is_valid(portal_app_id) || index <= 0 || index > 0xbfff ||
      !portal_valid_accelerator(modifiers, key)) return 0;
  g_autofree char *id = g_strdup_printf("sharpite_%d_%s", modifiers, key);
  if (portal_hotkeys) {
    GHashTableIter entries;
    gpointer value;
    g_hash_table_iter_init(&entries, portal_hotkeys);
    while (g_hash_table_iter_next(&entries, NULL, &value)) {
      const PortalHotkey *existing = value;
      if (existing->index == index || g_str_equal(existing->id, id)) return 0;
    }
  }

  if (!portal_hotkeys)
    portal_hotkeys = g_hash_table_new_full(g_direct_hash, g_direct_equal, NULL, portal_hotkey_unref);
  PortalHotkey *hotkey = g_new0(PortalHotkey, 1);
  g_ref_count_init(&hotkey->references);
  hotkey->index = index;
  hotkey->id = g_steal_pointer(&id);
  char base[2] = {g_ascii_tolower(key[0]), '\0'};
  hotkey->trigger = g_strdup_printf("%s%s%s%s%s", modifiers & 2 ? "CTRL+" : "", modifiers & 1 ? "ALT+" : "",
      modifiers & 4 ? "SHIFT+" : "", modifiers & 8 ? "LOGO+" : "", key[1] ? key : base);
  hotkey->description = g_strdup_printf("Application shortcut (%s%s%s%s%s)", modifiers & 2 ? "Ctrl+" : "",
      modifiers & 1 ? "Alt+" : "", modifiers & 4 ? "Shift+" : "", modifiers & 8 ? "Super+" : "", key);
  g_hash_table_insert(portal_hotkeys, GINT_TO_POINTER(index), hotkey);
  if (portal_ready) {
    create_portal_session(hotkey);
  } else if (!portal_bus && !portal_connecting) {
    portal_connecting = g_cancellable_new();
    g_autoptr(GTask) task = g_task_new(NULL, portal_connecting, portal_address_ready, NULL);
    g_task_run_in_thread(task, discover_portal_address);
  }
  return 2;
}

static int remove_portal_hotkey(int index) {
  PortalHotkey *hotkey = portal_hotkeys ? g_hash_table_lookup(portal_hotkeys, GINT_TO_POINTER(index)) : NULL;
  if (!hotkey) return 0;
  finish_portal_hotkey(hotkey, NULL);
  return 1;
}

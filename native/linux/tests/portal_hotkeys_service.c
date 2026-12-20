#include <gio/gio.h>
#include <stdlib.h>

#define PORTAL "org.freedesktop.portal.Desktop"
#define SHORTCUTS "org.freedesktop.portal.GlobalShortcuts"
#define REQUEST "org.freedesktop.portal.Request"
#define SESSION "org.freedesktop.portal.Session"
#define REGISTRY "org.freedesktop.host.portal.Registry"
#define DESKTOP "/org/freedesktop/portal/desktop"
#define CONTROL "org.sharpite.tests.GlobalShortcuts"
#define ARG(type) "<arg type='" type "'/>"
#define IN(type) "<arg type='" type "' direction='in'/>"
#define OUT(type) "<arg type='" type "' direction='out'/>"

static const char interfaces[] =
    "<node>"
    "<interface name='" SHORTCUTS "'>"
    "<property name='version' type='u' access='read'/>"
    "<method name='CreateSession'>" IN("a{sv}") OUT("o") "</method>"
    "<method name='BindShortcuts'>" IN("o") IN("a(sa{sv})") IN("s") IN("a{sv}") OUT("o") "</method>"
    "<signal name='Activated'>" ARG("o") ARG("s") ARG("t") ARG("a{sv}") "</signal>"
    "<signal name='Deactivated'>" ARG("o") ARG("s") ARG("t") ARG("a{sv}") "</signal>"
    "<signal name='ShortcutsChanged'>" ARG("o") ARG("a(sa{sv})") "</signal>"
    "</interface>"
    "<interface name='" REQUEST "'><method name='Close'/>"
    "<signal name='Response'>" ARG("u") ARG("a{sv}") "</signal></interface>"
    "<interface name='" SESSION "'><method name='Close'/>"
    "<signal name='Closed'>" ARG("a{sv}") "</signal></interface>"
    "<interface name='" REGISTRY "'>"
    "<property name='version' type='u' access='read'/>"
    "<method name='Register'>" IN("s") IN("a{sv}") "</method></interface>"
    "<interface name='" CONTROL "'>"
    "<method name='ConfigureNext'>" IN("s") "</method>"
    "<method name='Inspect'>" OUT("u") OUT("u") OUT("u") OUT("u") OUT("u") OUT("u") OUT("s") OUT("s") "</method>"
    "<method name='Signal'>" IN("s") "</method>"
    "</interface>"
    "</node>";

typedef enum {
  GRANT, CANCEL_CREATE, CANCEL_BIND, REJECT_BIND, EMPTY_BIND, HOLD_BIND, GRANT_THEN_REJECT, GRANT_THEN_HOLD
} Mode;

typedef struct {
  char *path, *owner, *shortcut;
  guint object;
  Mode mode;
} Session;

typedef struct {
  char *path;
  guint object;
  Session *session;
} Pending;

static GDBusConnection *portal_bus, *peer_bus;
static GDBusNodeInfo *info;
static GPtrArray *sessions;
static Session *last_session;
static Pending pending;
static Mode next_mode;
static guint creates, binds, session_closes, request_closes;
static char *last_trigger, *registered_sender;
static gboolean require_registry;
static guint64 timestamp;

static void check(gboolean ok, const char *description) {
  if (ok) return;
  g_printerr("Fake shortcut portal: %s\n", description);
  exit(EXIT_FAILURE);
}

static GVariant *empty_details(void) {
  return g_variant_new_array(G_VARIANT_TYPE("{sv}"), NULL, 0);
}

static void emit_signal(GDBusConnection *bus, const char *recipient, const char *path,
                        const char *interface, const char *name, GVariant *parameters) {
  g_autoptr(GError) error = NULL;
  if (!g_dbus_connection_emit_signal(bus, recipient, path, interface, name, parameters, &error))
    check(FALSE, error->message);
}

static char *handle_path(const char *sender, const char *type, GVariant *options, const char *field) {
  const char *token = NULL;
  check(g_variant_lookup(options, field, "&s", &token) && token && *token, "missing handle token");
  g_autofree char *owner = g_strdup(sender + 1);
  g_strdelimit(owner, ".", '_');
  char *path = g_strdup_printf(DESKTOP "/%s/%s/%s", type, owner, token);
  check(g_variant_is_object_path(path), "invalid handle token");
  return path;
}

static void response(GDBusMethodInvocation *call, const char *owner, const char *path,
                     guint code, GVariant *details) {
  // Deliberately send Response before the method reply to exercise pre-subscription.
  emit_signal(portal_bus, owner, path, REQUEST, "Response", g_variant_new("(u@a{sv})", code, details));
  g_dbus_method_invocation_return_value(call, g_variant_new("(o)", path));
}

static void close_session(Session *session) {
  check(session && session->object, "close requires an active session");
  g_dbus_connection_unregister_object(portal_bus, session->object);
  session->object = 0;
}

static void close_request(void) {
  g_dbus_connection_unregister_object(portal_bus, pending.object);
  g_clear_pointer(&pending.path, g_free);
  pending.object = 0;
  pending.session = NULL;
}

static void caller_vanished(GDBusConnection *bus, const char *sender, const char *path,
                            const char *interface, const char *name, GVariant *parameters, gpointer data) {
  (void)bus; (void)sender; (void)path; (void)interface; (void)name; (void)data;
  const char *caller, *previous, *next;
  g_variant_get(parameters, "(&s&s&s)", &caller, &previous, &next);
  if (*caller != ':' || !*previous || *next) return;
  if (pending.object && g_str_equal(caller, pending.session->owner)) close_request();
  for (guint i = 0; i < sessions->len; i++) {
    Session *session = g_ptr_array_index(sessions, i);
    if (session->object && g_str_equal(caller, session->owner)) close_session(session);
  }
}

static void request_method(GDBusConnection *bus, const char *sender, const char *path,
                           const char *interface, const char *name, GVariant *parameters,
                           GDBusMethodInvocation *call, gpointer data) {
  (void)bus; (void)interface; (void)name; (void)parameters; (void)data;
  check(pending.object && g_str_equal(sender, pending.session->owner) && g_str_equal(path, pending.path),
        "request close received for a different caller or handle");
  request_closes++;
  g_dbus_method_invocation_return_value(call, NULL);
  close_request();
}

static const GDBusInterfaceVTable request_vtable = {.method_call = request_method};

static void session_method(GDBusConnection *bus, const char *sender, const char *path,
                           const char *interface, const char *name, GVariant *parameters,
                           GDBusMethodInvocation *call, gpointer data) {
  (void)bus; (void)path; (void)interface; (void)name; (void)parameters;
  Session *session = data;
  check(g_str_equal(sender, session->owner), "session close received for another caller");
  session_closes++;
  g_dbus_method_invocation_return_value(call, NULL);
  close_session(session);
}

static const GDBusInterfaceVTable session_vtable = {.method_call = session_method};

static guint register_object(const char *path, const char *interface,
                             const GDBusInterfaceVTable *vtable, gpointer data) {
  g_autoptr(GError) error = NULL;
  guint id = g_dbus_connection_register_object(portal_bus, path,
      g_dbus_node_info_lookup_interface(info, interface), vtable, data, NULL, &error);
  if (!id) check(FALSE, error->message);
  return id;
}

static void create_session(const char *sender, GVariant *parameters, GDBusMethodInvocation *call) {
  g_autoptr(GVariant) options = g_variant_get_child_value(parameters, 0);
  g_autofree char *request = handle_path(sender, "request", options, "handle_token");
  Mode mode = next_mode;
  next_mode = GRANT;
  if (mode == GRANT_THEN_REJECT || mode == GRANT_THEN_HOLD) {
    next_mode = mode == GRANT_THEN_HOLD ? HOLD_BIND : REJECT_BIND;
    mode = GRANT;
  }
  creates++;
  if (mode == CANCEL_CREATE) {
    response(call, sender, request, 1, empty_details());
    return;
  }
  Session *session = g_new0(Session, 1);
  session->path = handle_path(sender, "session", options, "session_handle_token");
  session->owner = g_strdup(sender);
  session->mode = mode;
  session->object = register_object(session->path, SESSION, &session_vtable, session);
  g_ptr_array_add(sessions, session);
  GVariantBuilder details;
  g_variant_builder_init(&details, G_VARIANT_TYPE_VARDICT);
  g_variant_builder_add(&details, "{sv}", "session_handle", g_variant_new_string(session->path));
  response(call, sender, request, 0, g_variant_builder_end(&details));
}

static Session *get_session(const char *path) {
  for (guint i = 0; i < sessions->len; i++) {
    Session *session = g_ptr_array_index(sessions, i);
    if (g_str_equal(path, session->path)) return session;
  }
  return NULL;
}

static GVariant *binding_result(Session *session, gboolean granted) {
  GVariantBuilder shortcuts, details;
  g_variant_builder_init(&shortcuts, G_VARIANT_TYPE("a(sa{sv})"));
  if (granted) {
    GVariantBuilder binding;
    g_variant_builder_init(&binding, G_VARIANT_TYPE_VARDICT);
    g_variant_builder_add(&binding, "{sv}", "trigger_description", g_variant_new_string("Fixture trigger"));
    g_variant_builder_add(&shortcuts, "(s@a{sv})", session->shortcut, g_variant_builder_end(&binding));
  }
  g_variant_builder_init(&details, G_VARIANT_TYPE_VARDICT);
  g_variant_builder_add(&details, "{sv}", "shortcuts", g_variant_builder_end(&shortcuts));
  return g_variant_builder_end(&details);
}

static void bind_shortcuts(const char *sender, GVariant *parameters, GDBusMethodInvocation *call) {
  const char *path, *parent, *trigger, *description;
  g_autoptr(GVariant) requested = NULL;
  g_autoptr(GVariant) options = NULL;
  g_variant_get(parameters, "(&o@a(sa{sv})&s@a{sv})", &path, &requested, &parent, &options);
  (void)parent;
  Session *session = get_session(path);
  check(session && session->object && g_str_equal(session->owner, sender) && !session->shortcut,
        "bind requires an active, unbound session owned by the caller");
  check(g_variant_n_children(requested) == 1, "expected exactly one shortcut in a session");
  g_autoptr(GVariant) fields = NULL;
  g_variant_get_child(requested, 0, "(s@a{sv})", &session->shortcut, &fields);
  check(*session->shortcut && g_variant_lookup(fields, "description", "&s", &description) && *description &&
        g_variant_lookup(fields, "preferred_trigger", "&s", &trigger) && *trigger, "expected shortcut metadata");
  g_free(last_trigger);
  last_trigger = g_strdup(trigger);
  last_session = session;
  binds++;
  g_autofree char *request = handle_path(sender, "request", options, "handle_token");
  if (session->mode == HOLD_BIND) {
    check(!pending.object, "fixture only holds one request at a time");
    pending.session = session;
    pending.path = g_steal_pointer(&request);
    pending.object = register_object(pending.path, REQUEST, &request_vtable, NULL);
    g_dbus_method_invocation_return_value(call, g_variant_new("(o)", pending.path));
    return;
  }
  if (session->mode == CANCEL_BIND || session->mode == REJECT_BIND) {
    response(call, sender, request, session->mode == CANCEL_BIND ? 1 : 2, empty_details());
    return;
  }
  response(call, sender, request, 0, binding_result(session, session->mode == GRANT));
}

static void portal_method(GDBusConnection *bus, const char *sender, const char *path,
                          const char *interface, const char *name, GVariant *parameters,
                          GDBusMethodInvocation *call, gpointer data) {
  (void)bus; (void)path; (void)interface; (void)data;
  check(!require_registry || g_strcmp0(sender, registered_sender) == 0,
        "portal call must use the connection registered with the Registry");
  if (g_str_equal(name, "CreateSession")) create_session(sender, parameters, call);
  else bind_shortcuts(sender, parameters, call);
}

static GVariant *get_version(GDBusConnection *bus, const char *sender, const char *path,
                             const char *interface, const char *name, GError **error, gpointer data) {
  (void)bus; (void)sender; (void)path; (void)interface; (void)name; (void)error; (void)data;
  return g_variant_new_uint32(1);
}

static void signal_shortcut(const char *action) {
  if (g_str_equal(action, "complete-pending")) {
    check(pending.object && pending.session->object, "complete an active pending fixture binding");
    emit_signal(portal_bus, pending.session->owner, pending.path, REQUEST, "Response",
                g_variant_new("(u@a{sv})", 0, binding_result(pending.session, TRUE)));
    close_request();
    return;
  }
  Session *session = last_session;
  if (g_str_has_prefix(action, "prior-")) {
    check(sessions->len >= 2, "a prior session exists for the batch");
    session = g_ptr_array_index(sessions, sessions->len - 2);
    check(session->object, "the prior session is active");
    action += sizeof("prior-") - 1;
  }
  check(session && session->shortcut, "signals require a bound test session");
  if (g_str_equal(action, "revoked")) {
    emit_signal(portal_bus, session->owner, session->path, SESSION, "Closed",
                g_variant_new("(@a{sv})", empty_details()));
    close_session(session);
    return;
  }
  if (g_str_equal(action, "removed-binding")) {
    emit_signal(portal_bus, session->owner, DESKTOP, SHORTCUTS, "ShortcutsChanged",
                g_variant_new("(o@a(sa{sv}))", session->path, g_variant_new_array(G_VARIANT_TYPE("(sa{sv})"), NULL, 0)));
    return;
  }
  gboolean foreign = g_str_equal(action, "foreign-sender");
  const char *path = g_str_equal(action, "different-session") ? DESKTOP "/session/fixture/other" : session->path;
  const char *shortcut = g_str_equal(action, "different-shortcut") ? "unknown-shortcut" : session->shortcut;
  const char *edge = g_str_equal(action, "released") ? "Deactivated" : "Activated";
  emit_signal(foreign ? peer_bus : portal_bus, session->owner, DESKTOP, SHORTCUTS, edge,
              g_variant_new("(ost@a{sv})", path, shortcut, ++timestamp, empty_details()));
}

static void control_method(GDBusConnection *bus, const char *sender, const char *path,
                           const char *interface, const char *name, GVariant *parameters,
                           GDBusMethodInvocation *call, gpointer data) {
  (void)bus; (void)sender; (void)path; (void)interface; (void)data;
  if (g_str_equal(name, "Inspect")) {
    guint active = 0;
    for (guint i = 0; i < sessions->len; i++) {
      Session *session = g_ptr_array_index(sessions, i);
      if (session->object) active++;
    }
    g_dbus_method_invocation_return_value(call, g_variant_new("(uuuuuuss)", creates, binds,
        session_closes, request_closes, active, (guint)(registered_sender != NULL),
        last_trigger ? last_trigger : "", last_session ? last_session->shortcut : ""));
    return;
  }
  const char *argument;
  g_variant_get(parameters, "(&s)", &argument);
  if (g_str_equal(name, "Signal")) signal_shortcut(argument);
  else {
    static const char *modes[] = {"grant", "cancel-create", "cancel-bind", "reject-bind", "empty-bind",
                                  "hold-bind", "grant-then-reject", "grant-then-hold"};
    guint i;
    for (i = 0; i < G_N_ELEMENTS(modes) && !g_str_equal(argument, modes[i]); i++) {}
    check(i < G_N_ELEMENTS(modes), "unknown fixture mode");
    next_mode = i;
  }
  g_dbus_method_invocation_return_value(call, NULL);
}

static void register_caller(GDBusConnection *bus, const char *sender, const char *path,
                            const char *interface, const char *name, GVariant *parameters,
                            GDBusMethodInvocation *call, gpointer data) {
  (void)bus; (void)path; (void)interface; (void)name; (void)data;
  const char *app;
  g_autoptr(GVariant) options = NULL;
  g_variant_get(parameters, "(&s@a{sv})", &app, &options);
  check(!registered_sender && !creates && g_strcmp0(app, g_getenv("SHARPITE_PORTAL_TEST_APP")) == 0,
        "register the correct fixture app ID exactly once before portal use");
  registered_sender = g_strdup(sender);
  g_dbus_method_invocation_return_value(call, NULL);
}

static const GDBusInterfaceVTable portal_vtable = {.method_call = portal_method, .get_property = get_version};
static const GDBusInterfaceVTable control_vtable = {.method_call = control_method};
static const GDBusInterfaceVTable registry_vtable = {.method_call = register_caller, .get_property = get_version};

int main(int argc, char **argv) {
  const char *bus = g_getenv("SHARPITE_PORTAL_TEST_BUS");
  check(bus && *bus && g_strcmp0(bus, g_getenv("DBUS_SESSION_BUS_ADDRESS")) == 0,
        "run the fixture on the private bus created by the test script");
  require_registry = argc > 1 && g_str_equal(argv[1], "registry");
  g_autoptr(GError) error = NULL;
  info = g_dbus_node_info_new_for_xml(interfaces, &error);
  if (!info) check(FALSE, error->message);
  portal_bus = g_bus_get_sync(G_BUS_TYPE_SESSION, NULL, &error);
  if (!portal_bus) check(FALSE, error->message);
  peer_bus = g_dbus_connection_new_for_address_sync(bus,
      G_DBUS_CONNECTION_FLAGS_AUTHENTICATION_CLIENT | G_DBUS_CONNECTION_FLAGS_MESSAGE_BUS_CONNECTION,
      NULL, NULL, &error);
  if (!peer_bus) check(FALSE, error->message);
  sessions = g_ptr_array_new();
  // The documented portal lifetime ties sessions to their D-Bus peer.
  g_dbus_connection_signal_subscribe(portal_bus, "org.freedesktop.DBus", "org.freedesktop.DBus",
      "NameOwnerChanged", "/org/freedesktop/DBus", NULL, G_DBUS_SIGNAL_FLAGS_NONE, caller_vanished, NULL, NULL);
  register_object(DESKTOP, SHORTCUTS, &portal_vtable, NULL);
  register_object(DESKTOP, CONTROL, &control_vtable, NULL);
  if (require_registry) register_object(DESKTOP, REGISTRY, &registry_vtable, NULL);
  g_autoptr(GVariant) reply = g_dbus_connection_call_sync(portal_bus, "org.freedesktop.DBus",
      "/org/freedesktop/DBus", "org.freedesktop.DBus", "RequestName", g_variant_new("(su)", PORTAL, 4),
      G_VARIANT_TYPE("(u)"), G_DBUS_CALL_FLAGS_NONE, 3000, NULL, &error);
  if (!reply) check(FALSE, error->message);
  guint acquired;
  g_variant_get(reply, "(u)", &acquired);
  check(acquired == 1, "could not own the portal name on the private bus");
  g_autoptr(GMainLoop) loop = g_main_loop_new(NULL, FALSE);
  g_main_loop_run(loop);
  return 0;
}

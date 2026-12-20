#include "../../include/sharpite.hpp"
#include <gio/gio.h>
#include <stdlib.h>

#define PORTAL "org.freedesktop.portal.Desktop"
#define DESKTOP "/org/freedesktop/portal/desktop"
#define CONTROL "org.sharpite.tests.GlobalShortcuts"

typedef struct {
  int index, kind;
  char result[32];
} ShortcutEvent;

typedef struct {
  guint creates, binds, session_closes, request_closes, active, registered;
} PortalState;

static ShortcutEvent events[32];
static guint event_count, read_event;
static GDBusConnection *bus;

static void check(gboolean ok, const char *description) {
  if (ok) return;
  g_printerr("FAIL: %s\n", description);
  exit(EXIT_FAILURE);
}

static int event(int id, int kind, const char *value, const char *source) {
  if (kind != SP_HOTKEY && kind != SP_HOTKEY_RELEASED &&
      kind != SP_HOTKEY_PORTAL_BOUND && kind != SP_HOTKEY_PORTAL_CLOSED) return 0;
  check(id == 0 && value && event_count < G_N_ELEMENTS(events), "valid shortcut event payload");
  char *end;
  gint64 index = g_ascii_strtoll(value, &end, 10);
  check(index > 0 && index <= 0xbfff && !*end, "event includes a decimal registration index");
  ShortcutEvent *record = &events[event_count++];
  record->index = (int)index;
  record->kind = kind;
  if (source) g_strlcpy(record->result, source, sizeof record->result);
  return 0;
}

static void asset(int id, const char *url, const char *method, const char *range,
                  const char *origin, void *ctx, sp_asset_reply_fn reply) {
  (void)id; (void)url; (void)method; (void)range; (void)origin; (void)ctx; (void)reply;
}

static int upload(int id, const char *url, void *ctx, sp_read_body_fn read) {
  (void)id; (void)url; (void)ctx; (void)read;
  return 0;
}

static void pump(guint milliseconds) {
  gint64 until = g_get_monotonic_time() + (gint64)milliseconds * 1000;
  do {
    while (g_main_context_iteration(NULL, FALSE)) {}
    g_usleep(2000);
  } while (g_get_monotonic_time() < until);
}

static GVariant *call_fixture(const char *method, GVariant *parameters, const GVariantType *type) {
  g_autoptr(GError) error = NULL;
  GVariant *reply = g_dbus_connection_call_sync(bus, PORTAL, DESKTOP, CONTROL, method,
      parameters, type, G_DBUS_CALL_FLAGS_NO_AUTO_START, 3000, NULL, &error);
  if (!reply) check(FALSE, error->message);
  return reply;
}

static void control(const char *method, const char *argument) {
  g_variant_unref(call_fixture(method, g_variant_new("(s)", argument), G_VARIANT_TYPE_UNIT));
}

static PortalState inspect(const char *expected_trigger, const char *expected_shortcut) {
  g_autoptr(GVariant) result = call_fixture("Inspect", NULL, G_VARIANT_TYPE("(uuuuuuss)"));
  const char *trigger, *shortcut;
  PortalState state;
  g_variant_get(result, "(uuuuuu&s&s)", &state.creates, &state.binds, &state.session_closes,
      &state.request_closes, &state.active, &state.registered, &trigger, &shortcut);
  if (expected_trigger) check(g_str_equal(trigger, expected_trigger), "portal receives the expected preferred trigger");
  if (expected_shortcut) check(g_str_equal(shortcut, expected_shortcut), "portal receives the expected stable shortcut ID");
  return state;
}

static PortalState wait_state(guint binds, guint session_closes, guint request_closes, guint active) {
  for (guint attempt = 0; attempt < 120; attempt++) {
    pump(20);
    PortalState state = inspect(NULL, NULL);
    if (state.binds == binds && state.session_closes >= session_closes &&
        state.request_closes >= request_closes && state.active == active) return state;
  }
  PortalState actual = inspect(NULL, NULL);
  g_printerr("Portal state: %u creates, %u binds, %u session closes, %u request closes, %u active\n",
             actual.creates, actual.binds, actual.session_closes, actual.request_closes, actual.active);
  check(FALSE, "the portal reaches the expected binding and cleanup state");
  return actual;
}

static void start(int index, int modifiers, const char *key, const char *mode) {
  control("ConfigureNext", mode);
  check(sp_hotkey(index, modifiers, key) == 2, "portal registration reports an asynchronous request");
}

static void expect(int kind, int index, const char *result) {
  for (guint attempt = 0; event_count <= read_event && attempt < 120; attempt++) pump(20);
  check(event_count > read_event, "the expected portal event arrived");
  ShortcutEvent *record = &events[read_event++];
  if (record->kind != kind || record->index != index || !g_str_equal(record->result, result)) {
    g_printerr("Observed event %d for slot %d, with status '%s'\n", record->kind, record->index, record->result);
    check(FALSE, "portal event ordering, registration index and status");
  }
}

static void no_event(const char *description) {
  pump(75);
  check(event_count == read_event, description);
}

int main(int argc, char **argv) {
  const char *private_bus = g_getenv("SHARPITE_PORTAL_TEST_BUS");
  const char *private_display = g_getenv("SHARPITE_PORTAL_TEST_DISPLAY");
  check(private_bus && *private_bus && g_strcmp0(private_bus, g_getenv("DBUS_SESSION_BUS_ADDRESS")) == 0,
        "use only the private D-Bus session created by the script");
  check(private_display && *private_display && g_strcmp0(private_display, g_getenv("DISPLAY")) == 0,
        "use only the private Xvfb display created by the script");
  g_autoptr(GError) error = NULL;
  bus = g_bus_get_sync(G_BUS_TYPE_SESSION, NULL, &error);
  if (!bus) check(FALSE, error->message);
  check(sp_init(event, asset, upload), "initialize native GTK");
  check(sp_use_hotkey_portal(g_getenv("SHARPITE_PORTAL_TEST_APP")), "select the portal for this Wayland session");
  check(!sp_hotkey(0, 6, "F10") && !sp_hotkey(1, 0, "J"), "invalid shortcut requests never reach the portal");

  start(1, 6, "F10", "grant");
  check(!sp_hotkey(1, 6, "F11"), "reject a duplicate pending registration index");
  expect(SP_HOTKEY_PORTAL_BOUND, 1, "bound");
  PortalState state = inspect("CTRL+SHIFT+F10", "sharpite_6_F10");
  gboolean registry = argc > 1 && g_str_equal(argv[1], "registry");
  check(state.creates == 1 && state.binds == 1 && state.active == 1 && state.registered == (guint)registry,
        "fast replies bound one session and selected the expected Registry behavior");

  control("Signal", "different-session");
  control("Signal", "different-shortcut");
  control("Signal", "foreign-sender");
  control("Signal", "released");
  no_event("ignore signal variants outside the active press/release pair");
  control("Signal", "pressed");
  control("Signal", "pressed");
  expect(SP_HOTKEY, 1, "");
  no_event("duplicate activation produces no second press");
  control("Signal", "released");
  control("Signal", "released");
  expect(SP_HOTKEY_RELEASED, 1, "");
  no_event("duplicate deactivation produces no second release");
  control("Signal", "pressed");
  expect(SP_HOTKEY, 1, "");
  control("Signal", "revoked");
  expect(SP_HOTKEY_PORTAL_CLOSED, 1, "");
  control("Signal", "released");
  no_event("session closure emits revocation and discards a pending release");

  start(2, 9, "J", "grant");
  expect(SP_HOTKEY_PORTAL_BOUND, 2, "bound");
  state = inspect("ALT+LOGO+j", "sharpite_9_J");
  control("Signal", "removed-binding");
  expect(SP_HOTKEY_PORTAL_CLOSED, 2, "");
  state = wait_state(state.binds, state.session_closes + 1, state.request_closes, 0);

  start(3, 6, "F10", "cancel-create");
  expect(SP_HOTKEY_PORTAL_BOUND, 3, "cancelled");
  check(inspect(NULL, NULL).binds == state.binds, "cancelled CreateSession never calls BindShortcuts");
  start(4, 6, "F10", "cancel-bind");
  expect(SP_HOTKEY_PORTAL_BOUND, 4, "cancelled");
  state = wait_state(state.binds + 1, state.session_closes + 1, state.request_closes, 0);
  start(5, 6, "F10", "reject-bind");
  expect(SP_HOTKEY_PORTAL_BOUND, 5, "unavailable");
  state = wait_state(state.binds + 1, state.session_closes + 1, state.request_closes, 0);
  start(6, 6, "F10", "empty-bind");
  expect(SP_HOTKEY_PORTAL_BOUND, 6, "unavailable");
  state = wait_state(state.binds + 1, state.session_closes + 1, state.request_closes, 0);

  start(7, 6, "F10", "hold-bind");
  state = wait_state(state.binds + 1, state.session_closes, state.request_closes, 1);
  check(sp_hotkey(7, 0, NULL) == 1 && !sp_hotkey(7, 0, NULL), "unregister and forget a pending request");
  state = wait_state(state.binds, state.session_closes + 1, state.request_closes + 1, 0);
  control("Signal", "pressed");
  no_event("pending removal closes both request and session without a shortcut callback");

  start(8, 6, "F10", "grant");
  expect(SP_HOTKEY_PORTAL_BOUND, 8, "bound");
  control("Signal", "pressed");
  expect(SP_HOTKEY, 8, "");
  check(sp_hotkey(8, 0, NULL) == 1, "unregister an active shortcut");
  state = wait_state(state.binds + 1, state.session_closes + 1, state.request_closes, 0);
  control("Signal", "released");
  no_event("explicit removal closes the session without a late release");

  start(9, 6, "F10", "grant");
  expect(SP_HOTKEY_PORTAL_BOUND, 9, "bound");
  sp_quit();
  sp_run();
  wait_state(state.binds + 1, state.session_closes, state.request_closes, 0);
  no_event("native quit releases the remaining session on peer disconnect without a callback");
  g_print("PASS: %s portal replies, binding scope, press/release, revocation and teardown.\n",
          registry ? "registered identity" : "legacy identity");
  return 0;
}

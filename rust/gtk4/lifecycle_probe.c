/* Qualified against the private GTK4 cdylib, never the default GTK3 adapter. */
#include <assert.h>
#include <dlfcn.h>
#include <pthread.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

enum { WAKE = 1, READY = 3, CLOSING = 5, CLOSED = 6, COMMITTED = 11 };

struct asset_stream;
typedef int32_t (*event_fn)(int32_t, int32_t, const char *, const char *);
typedef void (*asset_reply_fn)(void *, int32_t, const char *, const char *, const void *,
                               int32_t, const struct asset_stream *);
typedef void (*asset_fn)(int32_t, const char *, const char *, const char *, const char *,
                         void *, asset_reply_fn);
typedef int32_t (*body_fn)(void *, void *, int32_t);
typedef int32_t (*upload_fn)(int32_t, const char *, void *, body_fn);

static int32_t (*init)(event_fn, asset_fn, upload_fn);
static int32_t (*create_window)(int32_t, const char *, int32_t, int32_t, const char *,
                                const char *, int32_t, int32_t, const char *, int32_t);
static void (*show_window)(int32_t);
static void (*close_window)(int32_t);
static void (*wake)(void);
static void (*run)(void);
static void (*quit)(void);

static pthread_t ui_thread;
static int32_t committed, ready, wakes, requests, first_closed, second_closed;

static int32_t create_blank(int32_t id)
{
    return create_window(id, "Sharpite GTK4 ABI probe", 320, 180, "about:blank",
                         "", 0, 0, "", 0);
}

static void assets(int32_t id, const char *path, const char *method, const char *headers,
                   const char *type, void *token, asset_reply_fn reply)
{
    (void)id; (void)path; (void)method; (void)headers; (void)type; (void)token; (void)reply;
    abort();
}

static int32_t uploads(int32_t id, const char *path, void *context, body_fn read)
{
    (void)id; (void)path; (void)context; (void)read;
    abort();
}

static void *wake_from_worker(void *arg)
{
    (void)arg;
    assert(!pthread_equal(ui_thread, pthread_self()));
    assert(create_blank(3) == 0);
    run();
    wake();
    return NULL;
}

static void *quit_from_worker(void *arg)
{
    (void)arg;
    assert(!pthread_equal(ui_thread, pthread_self()));
    quit();
    wake();
    quit();
    return NULL;
}

static void worker(void *(*entry)(void *))
{
    pthread_t thread;
    assert(pthread_create(&thread, NULL, entry, NULL) == 0);
    assert(pthread_join(thread, NULL) == 0);
}

static void first_close_if_ready(void)
{
    if (ready && wakes == 1 && requests == 0) {
        close_window(1);
        assert(requests == 1 && first_closed == 0);
        wake();
    }
}

static int32_t events(int32_t id, int32_t kind, const char *value, const char *status)
{
    assert(pthread_equal(ui_thread, pthread_self()));
    assert(status == NULL);
    switch (kind) {
    case WAKE:
        assert(id == 0 && value == NULL && wakes < 2);
        if (++wakes == 1) {
            first_close_if_ready();
        } else {
            assert(ready == 1 && requests == 1 && first_closed == 0);
            close_window(1);
        }
        break;
    case COMMITTED:
        assert(id == 1 && value && strcmp(value, "about:blank") == 0 && committed == 0);
        committed++;
        break;
    case READY:
        assert(id == 1 && value && strcmp(value, "about:blank") == 0 && committed == 1 && ready == 0);
        ready++;
        first_close_if_ready();
        break;
    case CLOSING:
        assert(id == 1 && value == NULL && requests < 2);
        requests++;
        close_window(id);
        return requests == 1;
    case CLOSED:
        assert(value == NULL && requests == 2);
        if (id == 1 && ++first_closed == 1) {
            /* The registry has dropped the closed view before notifying its host. */
            assert(create_blank(1) == 1);
            worker(quit_from_worker);
        } else if (id == 2) {
            second_closed++;
        } else {
            assert(id == 1 && first_closed == 2);
        }
        break;
    default:
        abort();
    }
    return 0;
}

static void *init_from_worker(void *arg)
{
    (void)arg;
    assert(init(events, assets, uploads) == 0);
    return NULL;
}

static void *symbol(void *library, const char *name)
{
    void *address = dlsym(library, name);
    if (!address) {
        fprintf(stderr, "%s: %s\n", name, dlerror());
        exit(1);
    }
    return address;
}

int main(int argc, char **argv)
{
    assert(argc == 2);
    void *library = dlopen(argv[1], RTLD_NOW | RTLD_LOCAL);
    if (!library) {
        fprintf(stderr, "%s\n", dlerror());
        return 1;
    }
    init = symbol(library, "sp_init");
    create_window = symbol(library, "sp_create_window");
    show_window = symbol(library, "sp_show");
    close_window = symbol(library, "sp_close");
    wake = symbol(library, "sp_wake");
    run = symbol(library, "sp_run");
    quit = symbol(library, "sp_quit");
    ui_thread = pthread_self();

    assert(init(NULL, assets, uploads) == 0);
    assert(init(events, assets, uploads) == 1);
    assert(init(events, assets, uploads) == 0);
    assert(create_window(1, "Invalid", 320, 180, "https://example.invalid",
                         "", 0, 0, "", 0) == 0);
    assert(create_window(1, "Invalid", 320, 180, "about:blank",
                         "throw 1", 0, 0, "", 0) == 0);
    assert(create_blank(1) == 1);
    assert(create_blank(1) == 0);
    assert(create_blank(2) == 1);
    show_window(1);
    show_window(1);

    worker(wake_from_worker);
    assert(wakes == 0);
    run();
    assert(wakes == 2 && committed == 1 && ready == 1 && requests == 2);
    assert(first_closed == 2 && second_closed == 1);
    assert(create_blank(1) == 0);

    worker(init_from_worker);
    assert(init(events, assets, uploads) == 1);
    quit();
    run();
    assert(dlclose(library) == 0);
    puts("PASS: dynamically loaded GTK4 lifecycle ABI delivered worker wake, WebKit load, close veto, and shutdown on the UI thread");
    return 0;
}

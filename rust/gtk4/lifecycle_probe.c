/* Qualified against the private GTK4 cdylib, never the default GTK3 adapter. */
#include <assert.h>
#include <dlfcn.h>
#include <pthread.h>
#include <stdatomic.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

enum { WAKE = 1, READY = 3, MESSAGE = 4, CLOSING = 5, CLOSED = 6, COMMITTED = 11 };

struct asset_stream;
typedef int32_t (*event_fn)(int32_t, int32_t, const char *, const char *);
typedef void (*asset_reply_fn)(void *, int32_t, const char *, const char *, const void *,
                               int32_t, const struct asset_stream *);
typedef void (*asset_fn)(int32_t, const char *, const char *, const char *, const char *,
                         void *, asset_reply_fn);
typedef int32_t (*body_fn)(void *, void *, int32_t);
typedef int32_t (*upload_fn)(int32_t, const char *, void *, body_fn);

struct asset_stream {
    void *context;
    int64_t length;
    int32_t (*read)(void *, int64_t, void *, int32_t);
    void (*close)(void *);
    void (*cancel)(void *);
};

static int32_t (*init)(event_fn, asset_fn, upload_fn);
static int32_t (*create_window)(int32_t, const char *, int32_t, int32_t, const char *,
                                const char *, int32_t, int32_t, const char *, int32_t);
static void (*show_window)(int32_t);
static void (*close_window)(int32_t);
static void (*send_message)(int32_t, const char *);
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

static const char primary_uri[] = "sharpite://localhost/launch%20page.html?start=a%2Bb%26c";
static const char peer_uri[] = "sharpite://localhost/peer.html?scope=second";
static const char asset_stream_body[] = "window-bound synthetic bytes";
static atomic_int stream_reads, stream_closes;
static atomic_int duplicate_closes, rejected_closes;
static asset_reply_fn stale_reply;
static void *stale_token;
static int32_t primary_done, peer_done, local_closed, local_ready, denied_peer;

static int32_t read_local(void *context, int64_t offset, void *target, int32_t length)
{
    assert(context == &stream_reads && offset >= 0);
    int64_t remaining = (int64_t)(sizeof(asset_stream_body) - 1) - offset;
    if (remaining <= 0) return 0;
    if (length > remaining) length = (int32_t)remaining;
    if (length > 3) length = 3;
    memcpy(target, asset_stream_body + offset, (size_t)length);
    atomic_fetch_add(&stream_reads, 1);
    return length;
}

static void close_local(void *context)
{
    assert(context == &stream_reads);
    atomic_fetch_add(&stream_closes, 1);
}

static int32_t reject_read(void *context, int64_t offset, void *target, int32_t length)
{
    (void)context; (void)offset; (void)target; (void)length;
    abort();
}

static void close_rejected(void *context)
{
    assert(context == &duplicate_closes || context == &rejected_closes);
    atomic_fetch_add((atomic_int *)context, 1);
}

static void reply_text(asset_reply_fn reply, void *token, int32_t status, const char *type,
                       const char *headers, const char *text)
{
    reply(token, status, type, headers, text, (int32_t)strlen(text), NULL);
}

static void local_assets(int32_t id, const char *uri, const char *method, const char *range,
                         const char *origin, void *token, asset_reply_fn reply)
{
    static const char *html = "text/html";
    static const char *js = "text/javascript";
    static const char *text = "text/plain";
    assert(pthread_equal(ui_thread, pthread_self()));
    assert(method == NULL && range == NULL && origin == NULL && (id == 10 || id == 20));
    if (id == 10 && strcmp(uri, primary_uri) == 0) {
        reply_text(reply, token, 202, html, NULL,
                   "<!doctype html><meta charset=utf-8><title>GTK4 assets</title>"
                   "<script>window.unscopedInlineScript=true</script><script src=/primary.js></script>");
    } else if (id == 20 && strcmp(uri, peer_uri) == 0) {
        reply_text(reply, token, 200, html, NULL,
                   "<!doctype html><meta charset=utf-8><title>GTK4 peer</title><script src=/peer.js></script>");
    } else if (id == 10 && strcmp(uri, "sharpite://localhost/primary.js") == 0) {
        reply_text(reply, token, 200, js, NULL,
            "(async()=>{"
            "if(window.unscopedInlineScript) throw Error('202 HTML did not enforce CSP');"
            "const bare=await fetch('/bare-success');"
            "if(bare.status!==202||bare.headers.get('cache-control')!=='no-store'"
            "||!bare.headers.get('content-security-policy')?.includes(\"frame-ancestors 'none'\")"
            "||await bare.text()!=='<p>bare response</p>') throw Error('202 response policy');"
            "const result=await fetch('/asset%20name?key=a%2Bb%26c');"
            "if(result.status!==202||result.headers.get('x-sharpite-asset')!=='fixture'"
            "||result.headers.get('content-type')!=='text/plain'"
            "||await result.text()!=='window-bound synthetic bytes') throw Error('stream or headers');"
            "if(await fetch('/rejected-stream').then(()=>true,()=>false)) throw Error('rejected stream');"
            "const access=await fetch('/protected.txt');"
            "if(access.status!==200||await access.text()!=='owner only') throw Error('owner grant');"
            "for(const path of ['/%5Fsharpite/binary/fixture','/encoded%2F..%2Fhidden']) {"
            "if(await fetch(path).then(()=>true,()=>false)) throw Error('unsupported asset path');}"
            "setTimeout(()=>fetch('/primary-done'),50);"
            "location.href='about:blank';"
            "})().catch(error=>fetch('/failure?error='+encodeURIComponent(error.message)));");
    } else if (id == 20 && strcmp(uri, "sharpite://localhost/peer.js") == 0) {
        reply_text(reply, token, 200, js, NULL,
            "(async()=>{"
            "const access=await fetch('/protected.txt');"
            "if(access.status!==403||await access.text()!=='peer denied') throw Error('peer grant');"
            "await fetch('/peer-done');"
            "})().catch(error=>fetch('/failure?error='+encodeURIComponent(error.message)));");
    } else if (id == 10 && strcmp(uri, "sharpite://localhost/bare-success") == 0) {
        reply_text(reply, token, 202, html, NULL, "<p>bare response</p>");
    } else if (id == 10 && strcmp(uri, "sharpite://localhost/asset%20name?key=a%2Bb%26c") == 0) {
        const struct asset_stream stream = {
            &stream_reads, sizeof(asset_stream_body) - 1, read_local, close_local, NULL
        };
        const struct asset_stream duplicate = {
            &duplicate_closes, 8, reject_read, close_rejected, NULL
        };
        stale_reply = reply;
        stale_token = token;
        reply(token, 202, text, "X-Sharpite-Asset: fixture\r\n", NULL, 0, &stream);
        reply(token, 200, text, NULL, NULL, 0, &stream);
        reply(token, 200, text, NULL, NULL, 0, &duplicate);
        reply(token, 200, text, NULL, NULL, 0, &duplicate);
    } else if (id == 10 && strcmp(uri, "sharpite://localhost/rejected-stream") == 0) {
        const struct asset_stream rejected = {
            &rejected_closes, 8, reject_read, close_rejected, NULL
        };
        reply(token, 404, text, NULL, NULL, -1, &rejected);
        reply(token, 200, text, NULL, NULL, 0, &rejected);
    } else if (strcmp(uri, "sharpite://localhost/protected.txt") == 0) {
        if (id == 10) {
            assert(stale_reply != NULL && stale_token != token);
            reply_text(stale_reply, stale_token, 200, text, NULL, "stale reply");
            reply_text(reply, token, 200, text, NULL, "owner only");
        } else {
            assert(primary_done == 1 && denied_peer == 0);
            denied_peer++;
            reply_text(reply, token, 403, text, "X-Sharpite-Asset: denied\r\n", "peer denied");
        }
    } else if (id == 10 && strcmp(uri, "sharpite://localhost/primary-done") == 0) {
        assert(primary_done++ == 0);
        reply_text(reply, token, 200, text, NULL, "done");
        show_window(20);
    } else if (id == 20 && strcmp(uri, "sharpite://localhost/peer-done") == 0) {
        assert(peer_done++ == 0);
        reply_text(reply, token, 200, text, NULL, "done");
        if (local_ready == 2) quit();
    } else {
        fprintf(stderr, "Unexpected GTK4 asset for window %d: %s\n", id, uri);
        abort();
    }
}

static int32_t local_events(int32_t id, int32_t kind, const char *value, const char *status)
{
    assert(pthread_equal(ui_thread, pthread_self()) && status == NULL);
    if (kind == COMMITTED || kind == READY) {
        assert(id == 10 || id == 20);
        assert(value && strcmp(value, id == 10 ? primary_uri : peer_uri) == 0);
        if (kind == READY && ++local_ready == 2 && peer_done) quit();
    } else if (kind == CLOSED) {
        assert((id == 10 || id == 20) && value == NULL);
        local_closed++;
    } else {
        abort();
    }
    return 0;
}

static void test_local_assets(void)
{
    assert(init(local_events, local_assets, uploads) == 1);
    assert(create_window(10, "GTK4 local assets", 320, 180, "sharpite://other/path",
                         "", 0, 0, "", 0) == 0);
    assert(create_window(10, "GTK4 local assets", 320, 180, primary_uri,
                         "", 0, 0, "unsupported-profile", 0) == 0);
    assert(create_window(10, "GTK4 local assets", 320, 180, primary_uri,
                         "", 0, 0, "", 0) == 1);
    assert(create_window(20, "GTK4 local peer", 320, 180, peer_uri,
                         "", 0, 0, "", 0) == 1);
    show_window(10);
    run();
    assert(primary_done == 1 && peer_done == 1 && denied_peer == 1);
    assert(local_ready == 2 && local_closed == 2);
    assert(atomic_load(&stream_reads) > 1 && atomic_load(&stream_closes) == 1);
    assert(atomic_load(&duplicate_closes) == 1 && atomic_load(&rejected_closes) == 1);
    puts("PASS: GTK4 local assets preserved URI queries, streamed status and headers, and enforced window and navigation scope");
    puts("PASS: GTK4 applied no-store and CSP to 202 HTML without app-supplied headers");
    puts("PASS: GTK4 synchronous asset replies ignored stale tokens and closed accepted, rejected and duplicate streams once");
}

static const char ipc_first_uri[] = "sharpite://localhost/ipc/first?document=one";
static const char ipc_second_uri[] = "sharpite://localhost/ipc/second?document=two";
#define FIRST_ENVELOPE "{\"kind\":\"event\",\n\t\"data\":\"quote=\\\" slash=\\\\ café\"}"
#define SECOND_ENVELOPE "{\"kind\":\"event\",\"data\":\"next document\"}"
static int32_t ipc_first, ipc_second, ipc_reused, ipc_closed, ipc_blank_closed, ipc_closing;

static void ipc_assets(int32_t id, const char *uri, const char *method, const char *range,
                       const char *origin, void *token, asset_reply_fn reply)
{
    assert(id == 11 && method == NULL && range == NULL && origin == NULL);
    if (strcmp(uri, ipc_first_uri) == 0 || strcmp(uri, ipc_second_uri) == 0) {
        reply_text(reply, token, 200, "text/html", NULL,
                   "<!doctype html><meta charset=utf-8><title>GTK4 IPC</title><script src=/ipc.js></script>");
    } else if (strcmp(uri, "sharpite://localhost/ipc.js") == 0) {
        reply_text(reply, token, 200, "text/javascript", NULL,
            "Object.defineProperty(globalThis,'__sharpiteReceive',{value:(envelope)=>{"
            "const raw=webkit.messageHandlers.sharpite;"
            "if(location.pathname==='/ipc/first'){"
            "raw.postMessage('unscoped');raw.postMessage('wrong\\nwrong token');"
            "raw.postMessage({unexpected:true});"
            "sessionStorage.setItem('closed-document',globalThis.__sharpiteGtk4Document);"
            "__sharpitePost('first:'+envelope);"
            "location.assign('/ipc/second?document=two');"
            "}else{"
            "raw.postMessage(sessionStorage.getItem('closed-document')+'\\nstale');"
            "raw.postMessage(globalThis.__sharpiteGtk4Document+'\\ntruncated\\u0000payload');"
            "__sharpitePost('second:'+envelope);"
            "}"
            "}});");
    } else {
        fprintf(stderr, "Unexpected GTK4 IPC asset: %s\n", uri);
        abort();
    }
}

static void *send_from_worker(void *arg)
{
    (void)arg;
    assert(!pthread_equal(ui_thread, pthread_self()));
    send_message(11, "worker must not send");
    return NULL;
}

static int32_t ipc_events(int32_t id, int32_t kind, const char *value, const char *source)
{
    assert(pthread_equal(ui_thread, pthread_self()));
    if (kind == MESSAGE) {
        assert(id == 11 && source && value);
        if (strcmp(source, ipc_first_uri) == 0) {
            assert(ipc_first++ == 0 && strcmp(value, "first:" FIRST_ENVELOPE) == 0);
        } else {
            assert(strcmp(source, ipc_second_uri) == 0);
            assert(ipc_first == 1 && ipc_second++ == 0 && strcmp(value, "second:" SECOND_ENVELOPE) == 0);
            close_window(11);
            send_message(11, "closing must not send");
        }
        return 0;
    }

    assert(source == NULL);
    if (kind == COMMITTED) {
        send_message(id, "uncommitted bridge must not send");
    } else if (kind == READY) {
        assert(value);
        if (id == 22 || ipc_closed != 0) {
            assert(strcmp(value, "about:blank") == 0);
            send_message(id, "blank view must not send");
            if (id == 11) {
                ipc_reused++;
                quit();
            }
        } else {
            assert(id == 11);
            worker(send_from_worker);
            if (strcmp(value, ipc_first_uri) == 0) {
                send_message(id, FIRST_ENVELOPE);
            } else {
                assert(strcmp(value, ipc_second_uri) == 0);
                send_message(id, SECOND_ENVELOPE);
            }
        }
    } else if (kind == CLOSING) {
        assert(id == 11 && ipc_first == 1 && ipc_second == 1 && ipc_closing++ == 0);
    } else if (kind == CLOSED) {
        if (id == 11 && ipc_closed++ == 0) {
            send_message(id, "closed view must not send");
            assert(create_blank(id) == 1);
            show_window(id);
        } else if (id == 22) {
            ipc_blank_closed++;
        } else {
            assert(id == 11 && ipc_closed == 2);
        }
    } else {
        abort();
    }
    return 0;
}

static void test_local_ipc(void)
{
    assert(init(ipc_events, ipc_assets, uploads) == 1);
    send_message(11, "missing view must not send");
    assert(create_window(11, "GTK4 local IPC", 320, 180, ipc_first_uri,
                         "", 0, 0, "", 0) == 1);
    assert(create_blank(22) == 1);
    show_window(22);
    show_window(11);
    run();
    assert(ipc_first == 1 && ipc_second == 1 && ipc_reused == 1);
    assert(ipc_closed == 2 && ipc_blank_closed == 1 && ipc_closing == 1);
    puts("PASS: GTK4 sp_send and SP_MESSAGE preserved envelopes and rejected stale, unscoped, worker and closed-view messages");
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
    send_message = symbol(library, "sp_send");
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
    puts("PASS: dynamically loaded GTK4 lifecycle ABI delivered worker wake, WebKit load, close veto, and shutdown on the UI thread");
    test_local_assets();
    test_local_ipc();
    assert(dlclose(library) == 0);
    return 0;
}

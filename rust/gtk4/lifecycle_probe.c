/* Qualified against the private GTK4 cdylib, never the default GTK3 adapter. */
#define _POSIX_C_SOURCE 200809L
#include <assert.h>
#include <dlfcn.h>
#include <errno.h>
#include <pthread.h>
#include <stdatomic.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/stat.h>
#include <time.h>
#include <unistd.h>

enum { WAKE = 1, NAVIGATING = 2, READY = 3, MESSAGE = 4, CLOSING = 5, CLOSED = 6, COMMITTED = 11 };
enum { PERMISSION = 28 };
enum { DRAG = 1, MINIMIZE = 2, MAXIMIZE = 3, RESTORE = 4, TOGGLE_MAXIMIZE = 5 };
enum { TITLE = 1, SIZE = 2, POSITION = 3, RESIZABLE = 7, FULLSCREEN = 8, ZOOM = 11, BACK = 12, FORWARD = 13,
       DECORATIONS = 15, DECORATIONS_QUERY = 16, NAVIGATE = 17 };
enum { OWNER = 12 };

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

struct window_info {
    int32_t x, y, width, height, visible, focused, minimized, maximized, fullscreen,
            topmost, resizable, zoom, can_back, can_forward;
};

_Static_assert(sizeof(struct window_info) == 56, "window info ABI layout");

static int32_t (*init)(event_fn, asset_fn, upload_fn);
static int32_t (*create_window)(int32_t, const char *, int32_t, int32_t, const char *,
                                const char *, int32_t, int32_t, const char *, int32_t);
static void (*show_window)(int32_t);
static void (*hide_window)(int32_t);
static void (*window_action)(int32_t, int32_t);
static int32_t (*control)(int32_t, int32_t, int32_t, int32_t, const char *);
static int32_t (*extra)(int32_t, int32_t, int32_t, const char *);
static int32_t (*inspect)(int32_t, struct window_info *);
static void (*close_window)(int32_t);
static void (*reload_window)(int32_t);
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
    case NAVIGATING:
        assert(id == 1 && value && strcmp(value, "about:blank") == 0);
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
    if (kind == NAVIGATING || kind == COMMITTED || kind == READY) {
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
    if (kind == NAVIGATING) {
        assert(value != NULL);
    } else if (kind == COMMITTED) {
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

static const char generated_uri[] = "sharpite://localhost/generated/index.html";
static const char generated_name[] = "desktop:app.getFrameworkVersion";
static char *generated_bindings;
static char generated_document[96];
static int32_t generated_hello, generated_invoke, generated_ready, generated_closed, generated_done;

static void generated_assets(int32_t id, const char *uri, const char *method, const char *range,
                             const char *origin, void *token, asset_reply_fn reply)
{
    assert(id == 41 && method == NULL && range == NULL && origin == NULL);
    if (strcmp(uri, generated_uri) == 0) {
        reply_text(reply, token, 200, "text/html", NULL,
            "<!doctype html><meta charset=utf-8><title>Generated bridge</title>"
            "<iframe src=/generated/blocked-frame.html></iframe>"
            "<script type=module src=/generated/check.js></script>");
    } else if (strcmp(uri, "sharpite://localhost/generated/bindings.js") == 0) {
        reply_text(reply, token, 200, "text/javascript", NULL, generated_bindings);
    } else if (strcmp(uri, "sharpite://localhost/generated/check.js") == 0) {
        reply_text(reply, token, 200, "text/javascript", NULL,
            "import {desktop} from './bindings.js';"
            "try {"
            " if(document.readyState==='complete'||typeof globalThis.__sharpite?.invoke!=='function')"
            "   throw Error('initializer missed document start');"
            " if(typeof document.querySelector('iframe')?.contentWindow?.__sharpitePost!=='undefined')"
            "   throw Error('subframe got the host hook');"
            " if(await desktop.app.getFrameworkVersion()!=='native-generated-reply')"
            "   throw Error('generated reply did not decode');"
            " await fetch('/generated/done');"
            "} catch(error) {await fetch('/generated/failure?detail='+encodeURIComponent(error.message));}");
    } else if (strcmp(uri, "sharpite://localhost/generated/done") == 0) {
        assert(generated_hello == 1 && generated_invoke == 1 && generated_done++ == 0);
        reply_text(reply, token, 200, "text/plain", NULL, "ok");
        if (generated_ready) quit();
    } else {
        fprintf(stderr, "Unexpected generated bridge asset: %s\n", uri);
        abort();
    }
}

static int32_t generated_events(int32_t id, int32_t kind, const char *value, const char *source)
{
    assert(id == 41 && pthread_equal(ui_thread, pthread_self()));
    if (kind == MESSAGE) {
        assert(source && strcmp(source, generated_uri) == 0);
        assert(value && strstr(value, "\"secret\":\"gtk4-generated-fixture\""));
        char document[96];
        const char *key = strstr(value, "\"documentId\":\"");
        assert(key && sscanf(key, "\"documentId\":\"%95[0-9-]", document) == 1);
        if (strstr(value, "\"kind\":\"hello\"")) {
            assert(generated_hello++ == 0);
            int stored = snprintf(generated_document, sizeof(generated_document), "%s", document);
            assert(stored > 0 && (size_t)stored < sizeof(generated_document));
        } else {
            assert(generated_hello == 1 && generated_invoke++ == 0);
            assert(strcmp(document, generated_document) == 0);
            assert(strstr(value, "\"kind\":\"invoke\""));
            char name[96];
            key = strstr(value, "\"name\":\"");
            assert(key && sscanf(key, "\"name\":\"%95[^\"]", name) == 1);
            assert(strcmp(name, generated_name) == 0);
            int call_id = 0;
            key = strstr(value, "\"id\":");
            assert(key && sscanf(key, "\"id\":%d", &call_id) == 1 && call_id > 0);
            char envelope[360];
            int length = snprintf(envelope, sizeof(envelope),
                "{\"kind\":\"reply\",\"name\":\"%s\",\"data\":\"native-generated-reply\","
                "\"id\":%d,\"documentId\":\"%s\"}", generated_name, call_id, document);
            assert(length > 0 && (size_t)length < sizeof(envelope));
            send_message(id, envelope);
        }
    } else if (kind == NAVIGATING || kind == COMMITTED) {
        assert(source == NULL && value && strcmp(value, generated_uri) == 0);
    } else if (kind == READY) {
        assert(source == NULL && value && strcmp(value, generated_uri) == 0 && generated_ready++ == 0);
        if (generated_done) quit();
    } else if (kind == CLOSED) {
        assert(value == NULL && source == NULL && generated_closed++ == 0);
    } else {
        abort();
    }
    return 0;
}

static char *load_text(const char *path)
{
    FILE *file = fopen(path, "rb");
    assert(file && fseek(file, 0, SEEK_END) == 0);
    long length = ftell(file);
    assert(length > 0 && length < 2000000 && fseek(file, 0, SEEK_SET) == 0);
    char *text = malloc((size_t)length + 1);
    assert(text && fread(text, 1, (size_t)length, file) == (size_t)length);
    assert(fclose(file) == 0 && memchr(text, '\0', (size_t)length) == NULL);
    text[length] = '\0';
    return text;
}

static void test_generated_bridge(const char *initializer_path, const char *bindings_path)
{
    char *initializer = load_text(initializer_path);
    generated_bindings = load_text(bindings_path);
    assert(init(generated_events, generated_assets, uploads) == 1);
    assert(create_window(41, "GTK4 generated bridge", 320, 180, generated_uri,
                         initializer, 0, 0, "", 0) == 1);
    free(initializer);
    show_window(41);
    run();
    assert(generated_hello == 1 && generated_invoke == 1 && generated_done == 1);
    assert(generated_ready == 1 && generated_closed == 1);
    free(generated_bindings);
    puts("PASS: GTK4 loaded the generated bridge at document start, exchanged hello and a generated binding reply, and kept the subframe unprivileged");
}

enum control_phase {
    WAIT_STARTUP_FULLSCREEN, WAIT_STARTUP_FULLSCREEN_EXIT, WAIT_LIVE_FULLSCREEN, WAIT_LIVE_FULLSCREEN_EXIT,
    WAIT_MAXIMIZED, WAIT_UNMAXIMIZED, WAIT_TOGGLED, WAIT_RESTORED, WAIT_MINIMIZED,
    WAIT_UNMINIMIZED, WAIT_WAYLAND_NO_MINIMIZE, CONTROLS_DONE
};
static enum control_phase controls_phase;
static int32_t control_requests, control_closes, control_polls, skip_minimize_polls;
static int controls_x11, controls_with_wm;

static void wait_for_control_change(void)
{
    const struct timespec delay = { 0, 10000000 };
    if (++control_polls == 600) {
        fprintf(stderr, "Window manager did not acknowledge GTK4 control phase %d\n", controls_phase);
        abort();
    }
    nanosleep(&delay, NULL);
    wake();
}

static void finish_controls(void)
{
    struct window_info state;
    hide_window(51);
    assert(inspect(51, &state) == 1 && state.visible == 0);
    assert(control(51, TITLE, 0, 0, NULL) == 1);
    assert(control(51, TITLE, 0, 0, "GTK4 restored title") == 1);
    show_window(51);
    assert(inspect(51, &state) == 1 && state.visible == 1 && !state.minimized);
    controls_phase = CONTROLS_DONE;
    close_window(51);
    assert(control_requests == 1 && inspect(51, &state) == 1 && state.visible == 0);
    show_window(51);
    assert(inspect(51, &state) == 1 && state.visible == 1);
    close_window(51);
}

static void probe_window_manager(void)
{
    struct window_info state;
    assert(inspect(51, &state) == 1 && state.visible == 1);
    enum control_phase previous_phase = controls_phase;
    // GTK sees the compositor state before the view receives its new layout.
    // Wait for both before submitting another size-changing request.
    int expanded_layout = state.width > 320 && state.height > 180;
    switch (controls_phase) {
    case WAIT_STARTUP_FULLSCREEN:
        if (state.fullscreen && expanded_layout) {
            assert(control(51, FULLSCREEN, 0, 0, NULL) == 1);
            controls_phase = WAIT_STARTUP_FULLSCREEN_EXIT;
        }
        break;
    case WAIT_STARTUP_FULLSCREEN_EXIT:
        if (!state.fullscreen && !expanded_layout) {
            assert(control(51, FULLSCREEN, 1, 0, NULL) == 1);
            controls_phase = WAIT_LIVE_FULLSCREEN;
        }
        break;
    case WAIT_LIVE_FULLSCREEN:
        if (state.fullscreen && expanded_layout) {
            assert(control(51, FULLSCREEN, 0, 0, NULL) == 1);
            controls_phase = WAIT_LIVE_FULLSCREEN_EXIT;
        }
        break;
    case WAIT_LIVE_FULLSCREEN_EXIT:
        if (!state.fullscreen && !expanded_layout) {
            puts("PASS: GTK4 window manager acknowledged startup and live fullscreen entry and exit");
            window_action(51, MAXIMIZE);
            controls_phase = WAIT_MAXIMIZED;
        }
        break;
    case WAIT_MAXIMIZED:
        if (state.maximized && expanded_layout) {
            window_action(51, TOGGLE_MAXIMIZE);
            controls_phase = WAIT_UNMAXIMIZED;
        }
        break;
    case WAIT_UNMAXIMIZED:
        if (!state.maximized && !expanded_layout) {
            window_action(51, TOGGLE_MAXIMIZE);
            controls_phase = WAIT_TOGGLED;
        }
        break;
    case WAIT_TOGGLED:
        if (state.maximized && expanded_layout) {
            window_action(51, RESTORE);
            controls_phase = WAIT_RESTORED;
        }
        break;
    case WAIT_RESTORED:
        if (!state.maximized && !expanded_layout) {
            window_action(51, MINIMIZE);
            controls_phase = controls_x11 ? WAIT_MINIMIZED : WAIT_WAYLAND_NO_MINIMIZE;
        }
        break;
    case WAIT_MINIMIZED:
        if (state.minimized) {
            window_action(51, RESTORE);
            controls_phase = WAIT_UNMINIMIZED;
        }
        break;
    case WAIT_UNMINIMIZED:
        if (!state.minimized) finish_controls();
        break;
    case WAIT_WAYLAND_NO_MINIMIZE:
        assert(!state.minimized);
        if (++skip_minimize_polls == 10) finish_controls();
        break;
    case CONTROLS_DONE:
        abort();
    }
    if (controls_phase != previous_phase) control_polls = 0;
    if (controls_phase != CONTROLS_DONE) wait_for_control_change();
}

static int32_t controls_events(int32_t id, int32_t kind, const char *value, const char *source)
{
    assert(pthread_equal(ui_thread, pthread_self()) && source == NULL);
    if (kind == READY) {
        assert(id == 51 && value && strcmp(value, "about:blank") == 0);
        struct window_info state;
        assert(inspect(id, &state) == 1 && state.visible == 1 && state.zoom == 100);
        assert(state.width > 0 && state.height > 0 && state.resizable == 1);
        assert(control(id, TITLE, 0, 0, "GTK4 updated title") == 1);
        assert(control(id, POSITION, 1, 2, "") == 0);
        window_action(id, DRAG);
        window_action(id, 999);
        if (controls_with_wm) wait_for_control_change();
        else finish_controls();
    } else if (kind == WAKE) {
        assert(id == 0 && controls_with_wm);
        probe_window_manager();
    } else if (kind == CLOSING) {
        assert(id == 51 && controls_phase == CONTROLS_DONE);
        struct window_info state;
        assert(inspect(id, &state) == 1 && state.visible == 1);
        if (++control_requests == 1) {
            hide_window(id);
            assert(inspect(id, &state) == 1 && state.visible == 0);
            return 1;
        }
    } else if (kind == CLOSED) {
        struct window_info state;
        assert(id == 51 && inspect(id, &state) == 0 && control_closes++ == 0);
        assert(control(id, FULLSCREEN, 1, 0, NULL) == 0);
        quit();
    } else {
        assert((kind == NAVIGATING || kind == COMMITTED) && id == 51);
    }
    return 0;
}

static void test_window_controls(void)
{
    const char *backend = getenv("GDK_BACKEND");
    const char *has_wm = getenv("SHARPITE_GTK4_TEST_WINDOW_CONTROLS");
    controls_with_wm = has_wm && strcmp(has_wm, "1") == 0;
    controls_x11 = backend && strcmp(backend, "x11") == 0;
    assert(init(controls_events, assets, uploads) == 1);
    assert(create_blank(51) == 1);
    struct window_info state;
    assert(inspect(51, NULL) == 0 && inspect(99, &state) == 0);
    assert(inspect(51, &state) == 1 && state.visible == 0);
    assert(control(51, FULLSCREEN, 2, 0, NULL) == 0);
    if (controls_with_wm) {
        assert(control(51, FULLSCREEN, 1, 0, NULL) == 1);
        assert(inspect(51, &state) == 1 && state.visible == 0 && state.fullscreen == 0);
    }
    show_window(51);
    run();
    assert(control_requests == 2 && control_closes == 1 && controls_phase == CONTROLS_DONE);
    puts("PASS: GTK4 title round-tripped, and hide/show preserved the document even during a vetoed close");
    if (controls_with_wm) {
        puts(controls_x11
            ? "PASS: GTK4 X11 acknowledged maximize, toggle, minimize and restore"
            : "PASS: GTK4 Wayland acknowledged maximize, toggle and restore and declined minimize");
    }
}

static const char history_first[] = "sharpite://localhost/history/first";
static const char history_second[] = "sharpite://localhost/history/second?name=a%2Bb";
static const char history_vetoed[] = "sharpite://localhost/history/vetoed";
static int32_t history_ready, history_commits, history_closed, history_veto, resize_polls;
static int32_t original_content_width, original_content_height;

static void history_assets(int32_t id, const char *uri, const char *method, const char *range,
                           const char *origin, void *token, asset_reply_fn reply)
{
    assert(id == 61 && method == NULL && range == NULL && origin == NULL);
    if (strcmp(uri, history_first) == 0 || strcmp(uri, history_second) == 0) {
        reply_text(reply, token, 200, "text/html", NULL,
            "<!doctype html><meta charset=utf-8><title>GTK4 history</title><script src=/history.js></script>");
    } else if (strcmp(uri, "sharpite://localhost/history.js") == 0) {
        reply_text(reply, token, 200, "text/javascript", NULL,
            "Object.defineProperty(globalThis,'__sharpiteReceive',{value:(message)=>__sharpitePost(message)});");
    } else {
        fprintf(stderr, "Unexpected GTK4 history asset: %s\n", uri);
        abort();
    }
}

static void verify_resize_and_request_navigation(void)
{
    struct window_info state;
    assert(inspect(61, &state) == 1 && state.visible == 1 && state.resizable == 1);
    if (state.width - original_content_width != 60 || state.height - original_content_height != 40) {
        const struct timespec delay = { 0, 10000000 };
        if (++resize_polls == 600) {
            fprintf(stderr, "GTK4 content did not grow by 60x40: %dx%d -> %dx%d\n",
                    original_content_width, original_content_height, state.width, state.height);
            abort();
        }
        nanosleep(&delay, NULL);
        wake();
        return;
    }
    assert(state.zoom == 147 && !state.can_back && !state.can_forward);
    printf("GTK4 allocated content grew from %dx%d to %dx%d\n",
           original_content_width, original_content_height, state.width, state.height);
    assert(control(61, NAVIGATE, 0, 0, history_vetoed) == 1);
}

static void history_loaded(const char *uri)
{
    struct window_info state;
    assert(inspect(61, &state) == 1 && state.visible == 1);
    assert(++history_ready == history_commits);
    switch (history_ready) {
    case 1:
        assert(strcmp(uri, history_first) == 0);
        /* GTK client chrome can reduce the available content after mapping. */
        assert(state.width > 0 && state.width <= 400 && state.height > 0 && state.height <= 270);
        assert(state.zoom == 125 && state.resizable == 0);
        original_content_width = state.width;
        original_content_height = state.height;
        assert(!state.can_back && !state.can_forward);
        assert(control(61, BACK, 0, 0, "") == 0 && control(61, FORWARD, 0, 0, "") == 0);
        assert(control(61, RESIZABLE, 1, 0, "") == 1);
        assert(control(61, SIZE, 460, 310, "") == 1);
        assert(control(61, ZOOM, 147, 0, "") == 1);
        wake();
        break;
    case 2:
        assert(strcmp(uri, history_second) == 0 && state.can_back && !state.can_forward);
        assert(control(61, BACK, 0, 0, "") == 1);
        break;
    case 3:
        assert(strcmp(uri, history_first) == 0 && !state.can_back && state.can_forward);
        assert(control(61, FORWARD, 0, 0, "") == 1);
        break;
    case 4:
        assert(strcmp(uri, history_second) == 0 && state.can_back && !state.can_forward);
        reload_window(61);
        break;
    case 5:
        assert(strcmp(uri, history_second) == 0 && state.can_back && !state.can_forward);
        assert(control(61, BACK, 0, 0, "") == 1);
        break;
    case 6:
        /* Reload did not append an extra history entry. */
        assert(strcmp(uri, history_first) == 0 && !state.can_back && state.can_forward);
        close_window(61);
        break;
    default:
        abort();
    }
}

static int32_t history_events(int32_t id, int32_t kind, const char *value, const char *source)
{
    assert(pthread_equal(ui_thread, pthread_self()));
    switch (kind) {
    case NAVIGATING:
        assert(id == 61 && value && !source);
        if (strcmp(value, history_vetoed) == 0) {
            assert(history_veto++ == 0);
            wake();
            return 1;
        }
        assert(strcmp(value, history_first) == 0 || strcmp(value, history_second) == 0);
        break;
    case COMMITTED:
        assert(id == 61 && value && !source);
        assert(strcmp(value, history_first) == 0 || strcmp(value, history_second) == 0);
        history_commits++;
        break;
    case READY:
        assert(id == 61 && value && !source);
        history_loaded(value);
        break;
    case WAKE:
        assert(id == 0 && value == NULL && source == NULL && history_ready == 1);
        if (history_veto) send_message(61, "document survived veto");
        else verify_resize_and_request_navigation();
        break;
    case MESSAGE:
        assert(id == 61 && history_ready == 1 && history_commits == 1 && history_veto == 1);
        assert(value && strcmp(value, "document survived veto") == 0);
        assert(source && strcmp(source, history_first) == 0);
        assert(control(61, NAVIGATE, 0, 0, history_second) == 1);
        break;
    case CLOSING:
        assert(id == 61 && history_ready == 6);
        break;
    case CLOSED:
        assert(id == 61 && history_closed++ == 0);
        quit();
        break;
    default:
        abort();
    }
    return 0;
}

static void test_size_zoom_and_history(void)
{
    assert(init(history_events, history_assets, uploads) == 1);
    assert(create_window(61, "GTK4 local history", 320, 180, history_first,
                         "", 0, 0, "", 0) == 1);
    assert(control(61, SIZE, 400, 270, "") == 1);
    assert(control(61, SIZE, 0, 270, "") == 0 && control(61, SIZE, 400, -1, "") == 0);
    assert(control(61, RESIZABLE, 0, 0, "") == 1 && control(61, RESIZABLE, 2, 0, "") == 0);
    assert(control(61, ZOOM, 125, 0, "") == 1);
    assert(control(61, ZOOM, 24, 0, "") == 0 && control(61, ZOOM, 501, 0, "") == 0);
    struct window_info state;
    assert(inspect(61, &state) == 1 && !state.visible && !state.resizable);
    assert(state.width == 400 && state.height == 270 && state.zoom == 125);
    assert(control(61, NAVIGATE, 0, 0, history_second) == 0);
    show_window(61);
    assert(control(61, NAVIGATE, 0, 0, "about:blank") == 0);
    assert(control(61, NAVIGATE, 0, 0, "sharpite://other/history") == 0);
    assert(control(61, NAVIGATE, 0, 0, "sharpite://localhost/%5Fsharpite/binary/ticket") == 0);
    run();
    assert(history_ready == 6 && history_commits == 6 && history_veto == 1 && history_closed == 1);
    puts("PASS: GTK4 applied pre-show size and resizability, settled a live resize, and round-tripped WebKit zoom");
    puts("PASS: GTK4 scoped navigate, back, forward and reload used native history and preserved the document after a navigation veto");
}

static void *(*gtk_toplevels)(void);
static uint32_t (*gtk_list_count)(void *);
static void *(*gtk_list_item)(void *, uint32_t);
static const char *(*gtk_title)(void *);
static void *(*gtk_transient_for)(void *);
static int32_t (*gtk_window_modal)(void *);
static int32_t (*gtk_window_destroy_with_parent)(void *);
static void (*gtk_unref)(void *);

static const char *owner_titles[] = { "GTK4 ownership root", "GTK4 ownership child", "GTK4 ownership leaf" };
static int32_t owner_ready, owner_closed;

static void *owner_window(const char *title)
{
    void *list = gtk_toplevels();
    for (uint32_t i = 0; i < gtk_list_count(list); i++) {
        void *window = gtk_list_item(list, i);
        const char *native_title = gtk_title(window);
        if (native_title && strcmp(native_title, title) == 0) return window;
        gtk_unref(window);
    }
    return NULL;
}

static void expect_native_owner(int32_t id, int32_t parent_id)
{
    void *window = owner_window(owner_titles[id - 71]);
    void *parent = parent_id ? owner_window(owner_titles[parent_id - 71]) : NULL;
    assert(window && (!parent_id || parent));
    assert(gtk_transient_for(window) == parent);
    assert(!gtk_window_modal(window) && !gtk_window_destroy_with_parent(window));
    if (parent) gtk_unref(parent);
    gtk_unref(window);
}

static int32_t owner_events(int32_t id, int32_t kind, const char *value, const char *source)
{
    assert(pthread_equal(ui_thread, pthread_self()));
    assert(id >= 71 && id <= 73 && !source);
    if (kind == NAVIGATING || kind == COMMITTED || kind == READY) {
        assert(value && strcmp(value, "about:blank") == 0);
    } else {
        assert(!value);
    }
    switch (kind) {
    case NAVIGATING:
    case COMMITTED:
        break;
    case READY:
        if (++owner_ready != 3) break;
        expect_native_owner(72, 71);
        expect_native_owner(73, 72);
        assert(extra(73, OWNER, 0, "") == 1);
        expect_native_owner(73, 0);
        assert(extra(73, OWNER, 71, "") == 1);
        assert(extra(72, OWNER, 73, "") == 1);
        expect_native_owner(73, 71);
        expect_native_owner(72, 73);
        assert(extra(71, OWNER, 72, "") == 0);
        expect_native_owner(71, 0);
        close_window(71);
        break;
    case CLOSING:
        if (id == 71) {
            assert(extra(72, OWNER, 71, "") == 0);
            expect_native_owner(72, 73);
        }
        break;
    case CLOSED:
        if (id == 71) {
            assert(owner_closed++ == 0);
            assert(!owner_window(owner_titles[0]));
            assert(extra(72, OWNER, 71, "") == 0);
            expect_native_owner(73, 0);
            expect_native_owner(72, 73);
            close_window(73);
        } else if (id == 73) {
            assert(owner_closed++ == 1);
            expect_native_owner(72, 0);
            struct window_info state;
            assert(inspect(72, &state) == 1 && state.visible);
            close_window(72);
        } else {
            assert(owner_closed++ == 2);
            quit();
        }
        break;
    default:
        abort();
    }
    return 0;
}

static void test_owned_windows(void *library)
{
    gtk_toplevels = symbol(library, "gtk_window_get_toplevels");
    gtk_list_count = symbol(library, "g_list_model_get_n_items");
    gtk_list_item = symbol(library, "g_list_model_get_item");
    gtk_title = symbol(library, "gtk_window_get_title");
    gtk_transient_for = symbol(library, "gtk_window_get_transient_for");
    gtk_window_modal = symbol(library, "gtk_window_get_modal");
    gtk_window_destroy_with_parent = symbol(library, "gtk_window_get_destroy_with_parent");
    gtk_unref = symbol(library, "g_object_unref");
    assert(init(owner_events, assets, uploads) == 1);
    for (int32_t id = 71; id <= 73; id++) {
        assert(create_window(id, owner_titles[id - 71], 320, 180, "about:blank", "", 0, 0, "", 0) == 1);
    }
    assert(extra(71, OWNER, 71, "") == 0);
    assert(extra(71, OWNER, 99, "") == 0 && extra(99, OWNER, 71, "") == 0);
    assert(extra(71, OWNER, -1, "") == 0 && extra(71, 999, 72, "") == 0);
    assert(extra(72, OWNER, 71, "") == 1 && extra(72, OWNER, 71, "") == 1);
    assert(extra(73, OWNER, 72, "") == 1 && extra(71, OWNER, 73, "") == 0);
    expect_native_owner(71, 0);
    expect_native_owner(72, 71);
    expect_native_owner(73, 72);
    for (int32_t id = 71; id <= 73; id++) show_window(id);
    run();
    assert(owner_ready == 3 && owner_closed == 3);
    puts("PASS: GTK4 read back nonmodal transient parenting, rejected invalid owners and cycles, and detached surviving windows on owner close");
}

enum { FRAME_PRIMARY = 74, FRAME_PEER = 75 };
static const char frame_primary_title[] = "GTK4 borderless primary";
static const char frame_peer_title[] = "GTK4 decorated peer";
static int32_t (*gtk_window_decorated)(void *);
static int32_t (*gtk_widget_mapped)(void *);
static int32_t frame_ready, frame_closed;

static void expect_frame(int32_t id, int32_t decorated, int32_t mapped)
{
    void *window = owner_window(id == FRAME_PRIMARY ? frame_primary_title : frame_peer_title);
    assert(window);
    assert(gtk_window_decorated(window) == decorated && gtk_widget_mapped(window) == mapped);
    assert(control(id, DECORATIONS_QUERY, 0, 0, NULL) == (decorated ? 1 : 2));
    gtk_unref(window);
}

static int32_t frame_events(int32_t id, int32_t kind, const char *value, const char *source)
{
    assert(pthread_equal(ui_thread, pthread_self()) && (id == FRAME_PRIMARY || id == FRAME_PEER) && !source);
    if (kind == READY) {
        assert(value && strcmp(value, "about:blank") == 0);
        if (++frame_ready == 2) {
            expect_frame(FRAME_PRIMARY, 0, 1);
            expect_frame(FRAME_PEER, 1, 1);
            assert(control(FRAME_PRIMARY, DECORATIONS, 1, 0, NULL) == 1);
            expect_frame(FRAME_PRIMARY, 1, 1);
            assert(control(FRAME_PRIMARY, DECORATIONS, 0, 0, NULL) == 1);
            expect_frame(FRAME_PRIMARY, 0, 1);
            hide_window(FRAME_PRIMARY);
            expect_frame(FRAME_PRIMARY, 0, 0);
            show_window(FRAME_PRIMARY);
            expect_frame(FRAME_PRIMARY, 0, 1);
            expect_frame(FRAME_PEER, 1, 1);
            close_window(FRAME_PRIMARY);
        }
    } else if (kind == CLOSED) {
        assert(control(id, DECORATIONS_QUERY, 0, 0, NULL) == 0);
        assert(control(id, DECORATIONS, 1, 0, NULL) == 0);
        frame_closed++;
        if (id == FRAME_PRIMARY) close_window(FRAME_PEER);
        else quit();
    } else {
        assert(kind == NAVIGATING || kind == COMMITTED || kind == CLOSING);
    }
    return 0;
}

static void test_decorations(void *library)
{
    gtk_window_decorated = symbol(library, "gtk_window_get_decorated");
    gtk_widget_mapped = symbol(library, "gtk_widget_get_mapped");
    assert(init(frame_events, assets, uploads) == 1);
    assert(create_window(FRAME_PRIMARY, frame_primary_title, 320, 180, "about:blank", "", 0, 2, "", 0) == 0);
    assert(create_window(FRAME_PRIMARY, frame_primary_title, 320, 180, "about:blank", "", 0, 1, "", 0) == 1);
    assert(create_window(FRAME_PEER, frame_peer_title, 320, 180, "about:blank", "", 0, 0, "", 0) == 1);
    assert(control(FRAME_PRIMARY, DECORATIONS, 2, 0, NULL) == 0);
    expect_frame(FRAME_PRIMARY, 0, 0);
    expect_frame(FRAME_PEER, 1, 0);
    show_window(FRAME_PRIMARY);
    show_window(FRAME_PEER);
    run();
    assert(frame_ready == 2 && frame_closed == 2);
    puts("PASS: GTK4 startup borderless, reversible decorations, hide/show persistence and peer isolation");
}

static int32_t (*cursor_icon)(int32_t, const char *);
static int32_t (*cursor_visible)(int32_t, int32_t);
static void *(*gtk_child)(void *);
static void *(*gtk_get_cursor)(void *);
static void (*gtk_set_cursor)(void *, void *);
static void *(*gdk_new_cursor)(const char *, void *);
static void *(*gdk_cursor_fallback)(void *);
static const char *(*gdk_cursor_name)(void *);
static int32_t cursor_ready, cursor_closed;
static const char cursor_title[] = "GTK4 cursor primary";
static const char cursor_peer[] = "GTK4 cursor peer";

static void expect_cursor(void *widget, const char *name)
{
    void *effective = gtk_get_cursor(widget);
    assert(effective && strcmp(gdk_cursor_name(effective), "sharpite-content-override") == 0);
    void *fallback = gdk_cursor_fallback(effective);
    assert(fallback && strcmp(gdk_cursor_name(fallback), name) == 0);
}

static void exercise_cursor(void)
{
    void *primary = owner_window(cursor_title);
    void *peer = owner_window(cursor_peer);
    assert(primary && peer);
    void *view = gtk_child(primary);
    void *other = gtk_child(peer);
    assert(view && other);
    void *base = gdk_new_cursor("wait", NULL);
    void *changed = gdk_new_cursor("text", NULL);
    assert(base && changed);
    gtk_set_cursor(view, base);
    gtk_set_cursor(other, base);

    assert(cursor_icon(81, "text") == 1);
    expect_cursor(view, "text");
    /* A native WebKit cursor may have the same shape as the enabled override. */
    gtk_set_cursor(view, changed);
    expect_cursor(view, "text");
    assert(cursor_icon(81, NULL) == 1 && gtk_get_cursor(view) == changed);

    assert(cursor_icon(81, "crosshair") == 1);
    assert(cursor_visible(81, 0) == 1 && cursor_visible(81, 0) == 1);
    expect_cursor(view, "none");
    assert(cursor_icon(81, "pointer") == 1);
    gtk_set_cursor(view, base);
    expect_cursor(view, "none");
    assert(cursor_icon(81, "none") == 0 && cursor_icon(81, "sharpite-content-override") == 0);
    assert(cursor_visible(81, -1) == 0 && cursor_visible(81, 2) == 0);
    expect_cursor(view, "none");
    assert(cursor_visible(81, 1) == 1);
    expect_cursor(view, "pointer");

    assert(cursor_visible(81, 0) == 1 && cursor_icon(81, NULL) == 1);
    gtk_set_cursor(view, NULL);
    expect_cursor(view, "none");
    assert(cursor_visible(81, 1) == 1 && gtk_get_cursor(view) == NULL);
    assert(gtk_get_cursor(other) == base);

    assert(cursor_icon(99, "text") == 0 && cursor_visible(99, 0) == 0);
    assert(cursor_icon(81, "move") == 1 && cursor_visible(81, 0) == 1);
    expect_cursor(view, "none");
    gtk_unref(changed);
    gtk_unref(base);
    gtk_unref(peer);
    gtk_unref(primary);
    close_window(81);
}

static int32_t cursor_events(int32_t id, int32_t kind, const char *value, const char *source)
{
    assert(pthread_equal(ui_thread, pthread_self()) && (id == 81 || id == 82) && !source);
    switch (kind) {
    case NAVIGATING:
    case COMMITTED:
        assert(value && strcmp(value, "about:blank") == 0);
        break;
    case READY:
        assert(value && strcmp(value, "about:blank") == 0);
        if (++cursor_ready == 2) exercise_cursor();
        break;
    case CLOSING:
        assert(!value);
        break;
    case CLOSED:
        assert(!value);
        if (id == 81) {
            assert(cursor_closed++ == 0);
            assert(cursor_icon(81, NULL) == 0 && cursor_visible(81, 1) == 0);
            void *peer = owner_window(cursor_peer);
            assert(peer && strcmp(gdk_cursor_name(gtk_get_cursor(gtk_child(peer))), "wait") == 0);
            gtk_unref(peer);
            close_window(82);
        } else {
            assert(cursor_closed++ == 1);
            quit();
        }
        break;
    default:
        abort();
    }
    return 0;
}

static void test_cursor(void *library)
{
    cursor_icon = symbol(library, "sp_window_set_cursor_icon");
    cursor_visible = symbol(library, "sp_window_set_cursor_visible");
    gtk_child = symbol(library, "gtk_window_get_child");
    gtk_get_cursor = symbol(library, "gtk_widget_get_cursor");
    gtk_set_cursor = symbol(library, "gtk_widget_set_cursor");
    gdk_new_cursor = symbol(library, "gdk_cursor_new_from_name");
    gdk_cursor_fallback = symbol(library, "gdk_cursor_get_fallback");
    gdk_cursor_name = symbol(library, "gdk_cursor_get_name");
    assert(init(cursor_events, assets, uploads) == 1);
    assert(create_window(81, cursor_title, 320, 180, "about:blank", "", 0, 0, "", 0) == 1);
    assert(create_window(82, cursor_peer, 320, 180, "about:blank", "", 0, 0, "", 0) == 1);
    show_window(81);
    show_window(82);
    run();
    assert(cursor_ready == 2 && cursor_closed == 2);
    puts("PASS: GTK4 native WebKit cursor properties reflected icon, hidden precedence, current base reset, and isolated peer and closed windows");
}

enum { DIALOG_OK = -5, DIALOG_CANCEL = -6, DIALOG_YES = -8, DIALOG_NO = -9 };
enum dialog_action { CLICK_OK, CLICK_CANCEL, CLICK_YES, CLICK_NO, CLOSE_DIALOG, VETO_OWNER, CLOSE_OWNER, QUIT_HOST };

struct dialog_probe {
    const char *parent_title;
    int32_t owner, severity, confirm;
    enum dialog_action action;
    int attempts;
    int observed;
    int32_t named;
    const char *const *captions;
};

static int32_t (*show_message)(int32_t, const char *, const char *, int32_t, int32_t);
static int32_t (*show_named_message)(int32_t, const char *, const char *, int32_t, int32_t,
                                     const char *, const char *, const char *);
static void (*show_alert)(int32_t, const char *, const char *);
static unsigned (*gtk_timeout)(unsigned, int32_t (*)(void *), void *);
static void (*gtk_get_property)(void *, const char *, ...);
static void (*gtk_signal)(void *, const char *, ...);
static void (*gtk_free)(void *);
static int32_t (*gtk_visible)(void *);
static void (*gtk_close)(void *);
static void *(*gtk_button)(void *, int32_t);
static const char *(*gtk_button_label)(void *);
static int32_t (*gtk_button_mnemonic)(void *);
static const char message_title[] = "GTK4 native message fixture";
static const char message_body[] = "Literal 100% <b>body</b> Δ";
static const char message_owner[] = "GTK4 message owner";
static const char message_peer[] = "GTK4 message peer";
static const char message_quit_owner[] = "GTK4 message quit owner";
static int32_t message_ready, message_closing, message_closed, message_returned;
static int32_t quit_ready, quit_returned, quit_closed;

static int32_t interact_with_message(void *context)
{
    struct dialog_probe *probe = context;
    void *dialog = owner_window(message_title);
    if (!dialog) {
        assert(++probe->attempts < 75);
        return 1;
    }

    void *parent = owner_window(probe->parent_title);
    assert(parent && gtk_visible(dialog));
    assert(gtk_transient_for(dialog) == parent && gtk_window_modal(dialog));
    assert(gtk_window_destroy_with_parent(dialog));
    int32_t severity = -1;
    int32_t markup = 1;
    char *text = NULL;
    gtk_get_property(dialog, "message-type", &severity, "use-markup", &markup, "text", &text, NULL);
    int32_t native_severity = probe->severity == 2 ? 3 : probe->severity;
    assert(severity == native_severity && !markup && text && strcmp(text, message_body) == 0);
    gtk_free(text);
    void *ok = gtk_button(dialog, DIALOG_OK);
    void *cancel = gtk_button(dialog, DIALOG_CANCEL);
    void *yes = gtk_button(dialog, DIALOG_YES);
    void *no = gtk_button(dialog, DIALOG_NO);
    assert((ok != NULL) == (!probe->named || probe->confirm < 2));
    assert((cancel != NULL) == (probe->confirm == 1 || probe->confirm == 3));
    assert((yes != NULL) == (probe->named && probe->confirm >= 2));
    assert((no != NULL) == (yes != NULL));
    if (probe->captions) {
        void *buttons[] = { ok ? ok : yes, ok ? cancel : no, ok ? NULL : cancel };
        for (size_t i = 0; i < 3 && buttons[i]; i++) {
            assert(strcmp(gtk_button_label(buttons[i]), probe->captions[i]) == 0);
            assert(!gtk_button_mnemonic(buttons[i]));
        }
    }
    probe->observed++;
    // Let accepted closure destroy the owner even before this modal call returns.
    gtk_unref(parent);

    switch (probe->action) {
    case VETO_OWNER:
        close_window(probe->owner);
        assert(message_closing == 1 && message_closed == 0 && gtk_visible(dialog));
        /* fall through */
    case CLICK_OK:
        gtk_signal(ok, "clicked");
        break;
    case CLICK_CANCEL:
        gtk_signal(cancel, "clicked");
        break;
    case CLICK_YES:
        gtk_signal(yes, "clicked");
        break;
    case CLICK_NO:
        gtk_signal(no, "clicked");
        break;
    case CLOSE_DIALOG:
        gtk_close(dialog);
        break;
    case CLOSE_OWNER:
        close_window(probe->owner);
        assert(message_closing == 2);
        break;
    case QUIT_HOST:
        quit();
        break;
    }
    gtk_unref(dialog);
    return 0;
}

static int32_t probe_message(int32_t owner, const char *parent, int32_t severity, int32_t confirm,
                             enum dialog_action action, int32_t legacy)
{
    struct dialog_probe probe = {
        .parent_title = parent, .owner = owner, .severity = severity, .confirm = confirm, .action = action
    };
    assert(gtk_timeout(20, interact_with_message, &probe));
    int32_t result = 1;
    if (legacy)
        show_alert(owner, message_title, message_body);
    else
        result = show_message(owner, message_title, message_body, confirm, severity);
    assert(probe.observed == 1 && !owner_window(message_title));
    return result;
}

static int32_t probe_named_message(int32_t set, enum dialog_action action, const char *const *captions)
{
    struct dialog_probe probe = {
        .parent_title = message_owner, .owner = 91, .severity = 1, .confirm = set, .action = action,
        .named = 1, .captions = captions
    };
    assert(gtk_timeout(20, interact_with_message, &probe));
    int32_t result = show_named_message(91, message_title, message_body, 1, set,
        captions ? captions[0] : NULL, captions ? captions[1] : NULL, captions ? captions[2] : NULL);
    assert(probe.observed == 1 && !owner_window(message_title));
    return result;
}

static void *message_from_worker(void *arg)
{
    (void)arg;
    assert(show_message(91, message_title, message_body, 0, 0) == -1);
    assert(show_named_message(91, message_title, message_body, 0, 0, NULL, NULL, NULL) == -1);
    show_alert(91, message_title, message_body);
    return NULL;
}

static int32_t message_events(int32_t id, int32_t kind, const char *value, const char *source)
{
    assert(pthread_equal(ui_thread, pthread_self()) && !source);
    switch (kind) {
    case NAVIGATING:
    case COMMITTED:
        assert((id == 91 || id == 92) && value && strcmp(value, "about:blank") == 0);
        break;
    case READY:
        assert((id == 91 || id == 92) && value && strcmp(value, "about:blank") == 0);
        if (++message_ready == 2) wake();
        break;
    case WAKE:
        assert(id == 0 && !value);
        assert(show_message(99, message_title, message_body, 0, 0) == -1);
        assert(show_message(91, message_title, message_body, 2, 0) == -1);
        assert(show_message(91, message_title, message_body, 0, 3) == -1);
        worker(message_from_worker);
        const char *const captions[] = { "Keep_this", "Start over Δ", "Come back later" };
        assert(show_named_message(91, message_title, message_body, 1, 3, captions[0], captions[1], NULL) == -1);
        assert(show_named_message(91, message_title, message_body, 1, 0, captions[0], captions[1], NULL) == -1);
        assert(show_named_message(91, message_title, message_body, 1, 4, NULL, NULL, NULL) == -1);
        assert(probe_named_message(0, CLICK_OK, NULL) == 1);
        assert(probe_named_message(1, CLICK_CANCEL, NULL) == 0);
        assert(probe_named_message(2, CLICK_NO, NULL) == 3);
        assert(probe_named_message(3, CLICK_YES, NULL) == 2);
        assert(probe_named_message(3, CLICK_NO, captions) == 3);
        assert(probe_named_message(3, CLICK_YES, captions) == 2);
        assert(probe_named_message(3, CLICK_CANCEL, captions) == 0);
        assert(probe_named_message(3, CLOSE_DIALOG, captions) == 0);
        assert(probe_message(91, message_owner, 0, 0, CLICK_OK, 1) == 1);
        assert(probe_message(91, message_owner, 0, 0, CLICK_OK, 0) == 1);
        assert(probe_message(91, message_owner, 1, 1, CLICK_CANCEL, 0) == 0);
        assert(probe_message(91, message_owner, 2, 1, CLOSE_DIALOG, 0) == 0);
        assert(probe_message(91, message_owner, 1, 1, VETO_OWNER, 0) == 1);
        assert(probe_message(91, message_owner, 2, 1, CLOSE_OWNER, 0) == 0);
        assert(message_closed == 0);
        assert(show_message(91, message_title, message_body, 0, 0) == -1);
        message_returned++;
        break;
    case CLOSING:
        assert(!value);
        if (id == 91) return ++message_closing == 1;
        assert(id == 92 && message_returned == 1);
        break;
    case CLOSED:
        assert(!value && message_returned == 1);
        if (id == 91) {
            assert(message_closed++ == 0);
            assert(show_message(91, message_title, message_body, 0, 0) == -1);
            struct window_info peer;
            assert(inspect(92, &peer) == 1 && peer.visible);
            close_window(92);
        } else {
            assert(id == 92 && message_closed++ == 1);
            quit();
        }
        break;
    default:
        abort();
    }
    return 0;
}

static int32_t message_quit_events(int32_t id, int32_t kind, const char *value, const char *source)
{
    assert(pthread_equal(ui_thread, pthread_self()) && !source);
    switch (kind) {
    case NAVIGATING:
    case COMMITTED:
        assert(id == 93 && value && strcmp(value, "about:blank") == 0);
        break;
    case READY:
        assert(id == 93 && value && strcmp(value, "about:blank") == 0);
        assert(++quit_ready == 1);
        wake();
        break;
    case WAKE:
        assert(id == 0 && !value);
        assert(probe_message(93, message_quit_owner, 1, 1, QUIT_HOST, 0) == 0);
        assert(quit_closed == 0);
        assert(show_message(93, message_title, message_body, 0, 0) == -1);
        quit_returned++;
        break;
    case CLOSED:
        assert(id == 93 && !value && quit_returned == 1);
        quit_closed++;
        break;
    default:
        abort();
    }
    return 0;
}

static void test_message_dialogs(void *library)
{
    show_message = symbol(library, "sp_message_with_severity");
    show_named_message = symbol(library, "sp_linux_message_buttons");
    show_alert = symbol(library, "sp_alert");
    gtk_timeout = symbol(library, "g_timeout_add");
    gtk_get_property = symbol(library, "g_object_get");
    gtk_signal = symbol(library, "g_signal_emit_by_name");
    gtk_free = symbol(library, "g_free");
    gtk_visible = symbol(library, "gtk_widget_get_visible");
    gtk_close = symbol(library, "gtk_window_close");
    gtk_button = symbol(library, "gtk_dialog_get_widget_for_response");
    gtk_button_label = symbol(library, "gtk_button_get_label");
    gtk_button_mnemonic = symbol(library, "gtk_button_get_use_underline");
    assert(init(message_events, assets, uploads) == 1);
    assert(create_window(91, message_owner, 320, 180, "about:blank", "", 0, 0, "", 0) == 1);
    assert(create_window(92, message_peer, 320, 180, "about:blank", "", 0, 0, "", 0) == 1);
    show_window(91);
    show_window(92);
    run();
    assert(message_ready == 2 && message_closing == 2 && message_closed == 2 && message_returned == 1);
    puts("PASS: GTK4 modal message severity and literal body, legacy alert, OK/Cancel/close, isolated peer and owner close veto/acceptance");
    puts("PASS: GTK4 owned message buttons returned stable roles with stock and exact custom captions");

    assert(init(message_quit_events, assets, uploads) == 1);
    assert(create_window(93, message_quit_owner, 320, 180, "about:blank", "", 0, 0, "", 0) == 1);
    show_window(93);
    run();
    assert(quit_returned == 1 && quit_closed == 1);
    puts("PASS: GTK4 pending owned dialog unwound on app quit from inside a host-dispatched operation");
}

enum { PICK_FILES = 1, PICK_FOLDER = 2, PICK_SAVE = 3, PICK_FILE = 5, PICK_FOLDERS = 6, PICK_ACCEPT = -3 };
enum picker_action { SELECT_PATH, KEEP_EXISTING, REPLACE_EXISTING, PICK_CANCEL, PICK_CLOSE, PICK_CLOSE_OWNER, PICK_QUIT };

typedef void (*picker_reply)(void *, int32_t, const char *, const void *, int32_t);
static void (*pick_legacy)(int32_t, void *, picker_reply);
static void (*pick_simple)(int32_t, int32_t, const char *, const char *, void *, picker_reply);
static void (*pick_options)(int32_t, int32_t, const char *, const char *, const char *,
                            const char *, void *, picker_reply);
static void (*pick_named)(int32_t, int32_t, const char *, const char *, const char *,
                          const char *, void *, picker_reply);
static int32_t (*chooser_action)(void *);
static int32_t (*chooser_multiple)(void *);
static void *(*chooser_get_folder)(void *);
static void *(*chooser_get_filters)(void *);
static void *(*chooser_get_filter)(void *);
static void (*chooser_set_filter)(void *, void *);
static void *(*chooser_get_file)(void *);
static void *(*chooser_get_files)(void *);
static int32_t (*chooser_set_file)(void *, void *, void **);
static char *(*chooser_current_name)(void *);
static const char *(*filter_name)(void *);
static int32_t (*filter_match)(void *, void *);
static void *(*file_info_new)(void);
static void (*file_info_name)(void *, const char *);
static const char *(*file_info_basename)(void *);
static void *(*new_file)(const char *);
static char *(*file_path)(void *);
static int32_t (*gtk_sensitive)(void *);
static void *(*gtk_first_child)(void *);
static void *(*gtk_next_sibling)(void *);
static size_t (*gtk_column_type)(void);
static size_t (*gtk_dialog_type)(void);
static size_t (*g_file_info_type)(void);
static int32_t (*instance_is_a)(void *, size_t);
static void *(*gtk_column_model)(void *);
static int32_t (*select_model_item)(void *, uint32_t, int32_t);

static char picker_dir[] = "/tmp/sharpite-gtk4-picker.XXXXXX";
static char picker_txt[256], picker_zip[256], picker_zip2[256], picker_folder[256], picker_folder2[256];
static char picker_missing[256], picker_save[256];
static const char picker_title[] = "GTK4 single chooser";
static const char picker_owner[] = "GTK4 single chooser owner";
static const char picker_quit_owner[] = "GTK4 chooser quit owner";
static int32_t picker_returned, picker_closed, picker_quit_returned, picker_quit_closed;

struct picked {
    int32_t active, replies, status;
    char paths[2][256];
};

struct picker_probe {
    const char *title, *owner, *directory, *first_filter, *second_filter, *target, *target2, *suggestion;
    int32_t id, kind, attempts, selected, sent;
    enum picker_action action;
    struct timespec interrupted;
    char ordered[2][256];
};

static void receive_picker(void *context, int32_t status, const char *mime, const void *bytes, int32_t length)
{
    struct picked *reply = context;
    assert(pthread_equal(ui_thread, pthread_self()) && reply->active && reply->replies < 2);
    if (reply->replies != 0) assert(reply->status == 200 && status == 200);
    reply->status = status;
    if (status == 200) {
        assert(mime && strcmp(mime, "text/plain") == 0 && bytes && length > 0);
        assert((size_t)length < sizeof(reply->paths[0]));
        memcpy(reply->paths[reply->replies], bytes, (size_t)length);
        reply->paths[reply->replies][length] = '\0';
    } else {
        assert((status == 204 || status == 500) && !mime && !bytes && length == 0);
    }
    reply->replies++;
}

static int file_has_path(void *file, const char *expected)
{
    if (!file) return 0;
    char *path = file_path(file);
    int match = path && strcmp(path, expected) == 0;
    gtk_free(path);
    gtk_unref(file);
    return match;
}

static int match_filename(void *filter, const char *name)
{
    void *info = file_info_new();
    assert(info);
    file_info_name(info, name);
    int match = filter_match(filter, info);
    gtk_unref(info);
    return match;
}

static void choose_picker_filter(void *chooser, const struct picker_probe *probe)
{
    void *filters = chooser_get_filters(chooser);
    assert(filters && gtk_list_count(filters) == (probe->second_filter != NULL ? 2u : 1u));
    void *first = gtk_list_item(filters, 0);
    assert(first && strcmp(filter_name(first), probe->first_filter) == 0);
    assert(chooser_get_filter(chooser) == first);
    assert(match_filename(first, "source.TXT"));
    assert(!match_filename(first, "source.txt.zip"));
    if (probe->second_filter) {
        void *second = gtk_list_item(filters, 1);
        assert(second && strcmp(filter_name(second), probe->second_filter) == 0);
        assert(match_filename(second, "résumé.ZIP") && !match_filename(second, "example.zip.txt"));
        chooser_set_filter(chooser, second);
        assert(chooser_get_filter(chooser) == second);
        gtk_unref(second);
    }
    gtk_unref(first);
    gtk_unref(filters);
}

static int select_picker_rows(void *widget, const char *first, const char *second)
{
    if (instance_is_a(widget, gtk_column_type()) && gtk_visible(widget)) {
        void *model = gtk_column_model(widget);
        uint32_t indexes[2] = {UINT32_MAX, UINT32_MAX};
        for (uint32_t index = 0; model && index < gtk_list_count(model); index++) {
            void *info = gtk_list_item(model, index);
            assert(info);
            const char *name = instance_is_a(info, g_file_info_type()) ? file_info_basename(info) : NULL;
            if (name && strcmp(name, first) == 0) indexes[0] = index;
            if (name && strcmp(name, second) == 0) indexes[1] = index;
            gtk_unref(info);
        }
        if (indexes[0] != UINT32_MAX && indexes[1] != UINT32_MAX) {
            assert(select_model_item(model, indexes[1], 1));
            assert(select_model_item(model, indexes[0], 0));
            return 1;
        }
    }
    for (void *child = gtk_first_child(widget); child; child = gtk_next_sibling(child)) {
        if (select_picker_rows(child, first, second)) return 1;
    }
    return 0;
}

static int capture_picker_order(void *chooser, struct picker_probe *probe)
{
    void *files = chooser_get_files(chooser);
    assert(files);
    int ready = gtk_list_count(files) == 2;
    if (ready) {
        for (uint32_t index = 0; index < 2; index++) {
            void *file = gtk_list_item(files, index);
            assert(file);
            char *path = file_path(file);
            assert(path && (strcmp(path, probe->target) == 0 || strcmp(path, probe->target2) == 0));
            int length = snprintf(probe->ordered[index], sizeof(probe->ordered[index]), "%s", path);
            assert(length > 0 && (size_t)length < sizeof(probe->ordered[index]));
            gtk_free(path);
            gtk_unref(file);
        }
        assert(strcmp(probe->ordered[0], probe->ordered[1]) != 0);
    }
    gtk_unref(files);
    return ready;
}

static void *picker_replace_prompt(void *chooser)
{
    void *list = gtk_toplevels();
    for (uint32_t index = 0; index < gtk_list_count(list); index++) {
        void *window = gtk_list_item(list, index);
        if (gtk_visible(window) && gtk_transient_for(window) == chooser && instance_is_a(window, gtk_dialog_type()))
            return window;
        gtk_unref(window);
    }
    return NULL;
}

static int prepare_picker_save(void *dialog, struct picker_probe *probe, void *accept, void *cancel)
{
    if (probe->selected == 0) {
        if (!file_has_path(chooser_get_folder(dialog), probe->directory)) return 0;
        char *name = chooser_current_name(dialog);
        assert(name && strcmp(name, probe->suggestion) == 0);
        gtk_free(name);
        if (probe->first_filter) choose_picker_filter(dialog, probe);
        probe->selected++;
    }
    if (probe->action == KEEP_EXISTING && probe->selected == 3) {
        void *prompt = picker_replace_prompt(dialog);
        if (prompt) {
            gtk_unref(prompt);
            return 0;
        }
        gtk_signal(cancel, "clicked");
        return 1;
    }
    if (probe->selected == 2) {
        void *prompt = picker_replace_prompt(dialog);
        if (!prompt) return 0;
        assert(gtk_window_modal(prompt));
        int32_t response = probe->action == REPLACE_EXISTING ? 1 : 0;
        void *button = gtk_button(prompt, response);
        assert(button);
        gtk_signal(button, "clicked");
        gtk_unref(prompt);
        probe->selected++;
        return probe->action == REPLACE_EXISTING;
    }
    if (!gtk_sensitive(accept) || !file_has_path(chooser_get_file(dialog), probe->target)) return 0;
    gtk_signal(accept, "clicked");
    probe->selected++;
    return probe->action == SELECT_PATH;
}

static int32_t interact_with_picker(void *context)
{
    struct picker_probe *probe = context;
    assert(++probe->attempts < 120);
    void *dialog = owner_window(probe->title);
    if (!dialog) return 1;
    void *parent = owner_window(probe->owner);
    assert(parent && gtk_visible(dialog));
    assert(gtk_transient_for(dialog) == parent && gtk_window_modal(dialog));
    gtk_unref(parent);
    int folder = probe->kind == PICK_FOLDER || probe->kind == PICK_FOLDERS;
    int multiple = probe->kind == PICK_FILES || probe->kind == PICK_FOLDERS;
    assert(chooser_action(dialog) == (folder ? 2 : probe->kind == PICK_SAVE ? 1 : 0));
    assert(chooser_multiple(dialog) == multiple);
    void *accept = gtk_button(dialog, PICK_ACCEPT);
    void *cancel = gtk_button(dialog, DIALOG_CANCEL);
    assert(accept && cancel);

    if (probe->kind == PICK_SAVE && probe->suggestion) {
        if (!prepare_picker_save(dialog, probe, accept, cancel)) {
            gtk_unref(dialog);
            return 1;
        }
    } else if (multiple && probe->action == SELECT_PATH) {
        if (!probe->selected) {
            if (!file_has_path(chooser_get_folder(dialog), probe->directory)) {
                gtk_unref(dialog);
                return 1;
            }
            if (probe->first_filter) choose_picker_filter(dialog, probe);
            probe->selected++;
        }
        if (probe->selected == 1) {
            if (!select_picker_rows(dialog, strrchr(probe->target, '/') + 1, strrchr(probe->target2, '/') + 1)) {
                gtk_unref(dialog);
                return 1;
            }
            probe->selected++;
        }
        if (!gtk_sensitive(accept) || !capture_picker_order(dialog, probe)) {
            gtk_unref(dialog);
            return 1;
        }
        gtk_signal(accept, "clicked");
    } else if (probe->action == SELECT_PATH) {
        if (!probe->selected) {
            if (!file_has_path(chooser_get_folder(dialog), probe->directory)) {
                gtk_unref(dialog);
                return 1;
            }
            if (probe->first_filter) choose_picker_filter(dialog, probe);
            void *file = new_file(probe->target);
            assert(file && chooser_set_file(dialog, file, NULL));
            gtk_unref(file);
            probe->selected = 1;
        }
        if (!gtk_sensitive(accept) || !file_has_path(chooser_get_file(dialog), probe->target)) {
            gtk_unref(dialog);
            return 1;
        }
        gtk_signal(accept, "clicked");
    } else if (probe->action == PICK_CANCEL) {
        gtk_signal(cancel, "clicked");
    } else if (probe->action == PICK_CLOSE) {
        gtk_close(dialog);
    } else if (probe->action == PICK_CLOSE_OWNER) {
        assert(clock_gettime(CLOCK_MONOTONIC, &probe->interrupted) == 0);
        close_window(probe->id);
    } else {
        assert(clock_gettime(CLOCK_MONOTONIC, &probe->interrupted) == 0);
        quit();
    }
    probe->sent++;
    gtk_unref(dialog);
    return 0;
}

static void probe_picker(struct picker_probe probe, int expected)
{
    struct picked result = {.active = 1};
    assert(gtk_timeout(25, interact_with_picker, &probe));
    if (probe.second_filter) {
        pick_named(probe.id, probe.kind, probe.title, probe.suggestion, probe.directory,
                   "Documents Δ\ttxt\nArchives é\tzip", &result, receive_picker);
    } else if (strcmp(probe.title, "Open") == 0) {
        pick_legacy(probe.id, &result, receive_picker);
    } else if (probe.action == PICK_CLOSE) {
        pick_simple(probe.id, probe.kind, probe.title, "", &result, receive_picker);
    } else {
        pick_options(probe.id, probe.kind, probe.title, probe.suggestion, probe.directory,
                     probe.first_filter, &result, receive_picker);
    }
    result.active = 0;
    int count = expected == 200 && probe.target2 ? 2 : 1;
    assert(probe.sent == 1 && result.replies == count && result.status == expected);
    if (expected == 200 && count == 2) {
        assert(strcmp(result.paths[0], probe.ordered[0]) == 0);
        assert(strcmp(result.paths[1], probe.ordered[1]) == 0);
    } else if (expected == 200) {
        assert(strcmp(result.paths[0], probe.target) == 0);
    }
    assert(!owner_window(probe.title));
    if (probe.action == PICK_CLOSE_OWNER || probe.action == PICK_QUIT) {
        struct timespec returned;
        assert(clock_gettime(CLOCK_MONOTONIC, &returned) == 0);
        double elapsed = (returned.tv_sec - probe.interrupted.tv_sec) +
            (returned.tv_nsec - probe.interrupted.tv_nsec) / 1000000000.0;
        assert(elapsed >= 0.0 && elapsed < 1.0);
        printf("GTK4 chooser cancellation after %s returned in %.3f seconds\n",
               probe.action == PICK_CLOSE_OWNER ? "owner close" : "app quit", elapsed);
    }
}

static void expect_bad_picker(int32_t id, int32_t kind, const char *flat, const char *named)
{
    struct picked result = {.active = 1};
    if (named)
        pick_named(id, kind, picker_title, "", picker_dir, named, &result, receive_picker);
    else
        pick_options(id, kind, picker_title, "", picker_dir, flat, &result, receive_picker);
    result.active = 0;
    assert(result.replies == 1 && result.status == 500 && !owner_window(picker_title));
}

static void receive_worker_rejection(void *context, int32_t status, const char *mime,
                                     const void *bytes, int32_t length)
{
    int *replies = context;
    assert(!pthread_equal(ui_thread, pthread_self()) && ++*replies == 1);
    assert(status == 500 && !mime && !bytes && length == 0);
}

static void *picker_from_worker(void *arg)
{
    (void)arg;
    int replies = 0;
    pick_options(101, PICK_FILE, picker_title, "", picker_dir, NULL, &replies, receive_worker_rejection);
    assert(replies == 1);
    return NULL;
}

static int32_t chooser_events(int32_t id, int32_t kind, const char *value, const char *source)
{
    assert(pthread_equal(ui_thread, pthread_self()) && !source);
    switch (kind) {
    case NAVIGATING:
    case COMMITTED:
        assert(id == 101 && value && strcmp(value, "about:blank") == 0);
        break;
    case READY:
        assert(id == 101 && value && strcmp(value, "about:blank") == 0);
        wake();
        break;
    case WAKE:
        assert(id == 0 && !value);
        worker(picker_from_worker);
        expect_bad_picker(99, PICK_FILE, NULL, NULL);
        expect_bad_picker(101, 4, NULL, NULL);
        expect_bad_picker(101, PICK_FILE, "*.txt", NULL);
        expect_bad_picker(101, PICK_FILE, NULL, "Bad\t.zip");
        expect_bad_picker(101, PICK_FOLDER, NULL, "Documents\ttxt");
        probe_picker((struct picker_probe){.title = picker_title, .owner = picker_owner, .id = 101,
            .kind = PICK_FILE, .directory = picker_dir, .first_filter = "txt", .target = picker_txt,
            .action = SELECT_PATH}, 200);
        probe_picker((struct picker_probe){.title = picker_title, .owner = picker_owner, .id = 101,
            .kind = PICK_FILE, .directory = picker_dir, .first_filter = "Documents Δ",
            .second_filter = "Archives é", .target = picker_zip, .action = SELECT_PATH}, 200);
        probe_picker((struct picker_probe){.title = picker_title, .owner = picker_owner, .id = 101,
            .kind = PICK_FOLDER, .directory = picker_dir, .target = picker_folder, .action = SELECT_PATH}, 200);
        probe_picker((struct picker_probe){.title = picker_title, .owner = picker_owner, .id = 101,
            .kind = PICK_FILES, .directory = picker_dir, .first_filter = "Documents Δ",
            .second_filter = "Archives é", .target = picker_zip, .target2 = picker_zip2, .action = SELECT_PATH}, 200);
        probe_picker((struct picker_probe){.title = picker_title, .owner = picker_owner, .id = 101,
            .kind = PICK_FOLDERS, .directory = picker_dir, .target = picker_folder,
            .target2 = picker_folder2, .action = SELECT_PATH}, 200);
        probe_picker((struct picker_probe){.title = picker_title, .owner = picker_owner, .id = 101,
            .kind = PICK_FILES, .directory = picker_dir, .action = PICK_CANCEL}, 204);
        probe_picker((struct picker_probe){.title = picker_title, .owner = picker_owner, .id = 101,
            .kind = PICK_FOLDERS, .directory = picker_dir, .action = PICK_CANCEL}, 204);
        {
            struct picked result = {.active = 1};
            pick_options(101, PICK_SAVE, picker_title, "../bad", picker_dir, NULL, &result, receive_picker);
            result.active = 0;
            assert(result.replies == 1 && result.status == 500 && !owner_window(picker_title));
        }
        probe_picker((struct picker_probe){.title = picker_title, .owner = picker_owner, .id = 101,
            .kind = PICK_SAVE, .directory = picker_dir, .first_filter = "Documents Δ",
            .second_filter = "Archives é", .suggestion = "résultat", .target = picker_save, .action = SELECT_PATH}, 200);
        assert(access(picker_save, F_OK) == -1 && errno == ENOENT);
        probe_picker((struct picker_probe){.title = picker_title, .owner = picker_owner, .id = 101,
            .kind = PICK_SAVE, .directory = picker_dir, .first_filter = "txt", .suggestion = "source.TXT",
            .target = picker_txt, .action = KEEP_EXISTING}, 204);
        probe_picker((struct picker_probe){.title = picker_title, .owner = picker_owner, .id = 101,
            .kind = PICK_SAVE, .directory = picker_dir, .first_filter = "txt", .suggestion = "source.TXT",
            .target = picker_txt, .action = REPLACE_EXISTING}, 200);
        {
            FILE *file = fopen(picker_txt, "r");
            char contents[64];
            assert(file && fgets(contents, sizeof(contents), file));
            assert(strcmp(contents, "Private GTK4 picker fixture\n") == 0 && fgetc(file) == EOF && fclose(file) == 0);
        }
        probe_picker((struct picker_probe){.title = picker_title, .owner = picker_owner, .id = 101,
            .kind = PICK_FILE, .directory = picker_missing, .action = PICK_CANCEL}, 204);
        probe_picker((struct picker_probe){.title = picker_title, .owner = picker_owner, .id = 101,
            .kind = PICK_FOLDER, .action = PICK_CLOSE}, 204);
        probe_picker((struct picker_probe){.title = "Open", .owner = picker_owner, .id = 101,
            .kind = PICK_FILE, .action = PICK_CANCEL}, 204);
        probe_picker((struct picker_probe){.title = picker_title, .owner = picker_owner, .id = 101,
            .kind = PICK_FILE, .directory = picker_dir, .action = PICK_CLOSE_OWNER}, 204);
        assert(picker_closed == 0);
        expect_bad_picker(101, PICK_FILE, NULL, NULL);
        picker_returned++;
        break;
    case CLOSING:
        assert(id == 101 && !value);
        break;
    case CLOSED:
        assert(id == 101 && !value && picker_returned == 1);
        picker_closed++;
        quit();
        break;
    default:
        abort();
    }
    return 0;
}

static int32_t chooser_quit_events(int32_t id, int32_t kind, const char *value, const char *source)
{
    assert(pthread_equal(ui_thread, pthread_self()) && !source);
    switch (kind) {
    case NAVIGATING:
    case COMMITTED:
        assert(id == 102 && value && strcmp(value, "about:blank") == 0);
        break;
    case READY:
        assert(id == 102 && value && strcmp(value, "about:blank") == 0);
        wake();
        break;
    case WAKE:
        assert(id == 0 && !value);
        probe_picker((struct picker_probe){.title = picker_title, .owner = picker_quit_owner, .id = 102,
            .kind = PICK_FOLDER, .directory = picker_dir, .action = PICK_QUIT}, 204);
        assert(picker_quit_closed == 0);
        picker_quit_returned++;
        break;
    case CLOSED:
        assert(id == 102 && !value && picker_quit_returned == 1);
        picker_quit_closed++;
        break;
    default:
        abort();
    }
    return 0;
}

static void picker_path(char *target, size_t capacity, const char *name)
{
    int length = snprintf(target, capacity, "%s/%s", picker_dir, name);
    assert(length > 0 && (size_t)length < capacity);
}

static void create_picker_file(const char *path)
{
    FILE *file = fopen(path, "wx");
    assert(file && fputs("Private GTK4 picker fixture\n", file) > 0 && fclose(file) == 0);
}

static void test_file_choosers(void *library)
{
    pick_legacy = symbol(library, "sp_pick_file");
    pick_simple = symbol(library, "sp_dialog");
    pick_options = symbol(library, "sp_dialog_ex");
    pick_named = symbol(library, "sp_dialog_named_filters");
    chooser_action = symbol(library, "gtk_file_chooser_get_action");
    chooser_multiple = symbol(library, "gtk_file_chooser_get_select_multiple");
    chooser_get_folder = symbol(library, "gtk_file_chooser_get_current_folder");
    chooser_get_filters = symbol(library, "gtk_file_chooser_get_filters");
    chooser_get_filter = symbol(library, "gtk_file_chooser_get_filter");
    chooser_set_filter = symbol(library, "gtk_file_chooser_set_filter");
    chooser_get_file = symbol(library, "gtk_file_chooser_get_file");
    chooser_get_files = symbol(library, "gtk_file_chooser_get_files");
    chooser_set_file = symbol(library, "gtk_file_chooser_set_file");
    chooser_current_name = symbol(library, "gtk_file_chooser_get_current_name");
    filter_name = symbol(library, "gtk_file_filter_get_name");
    filter_match = symbol(library, "gtk_filter_match");
    file_info_new = symbol(library, "g_file_info_new");
    file_info_name = symbol(library, "g_file_info_set_display_name");
    file_info_basename = symbol(library, "g_file_info_get_name");
    new_file = symbol(library, "g_file_new_for_path");
    file_path = symbol(library, "g_file_get_path");
    gtk_sensitive = symbol(library, "gtk_widget_get_sensitive");
    gtk_first_child = symbol(library, "gtk_widget_get_first_child");
    gtk_next_sibling = symbol(library, "gtk_widget_get_next_sibling");
    gtk_column_type = symbol(library, "gtk_column_view_get_type");
    gtk_dialog_type = symbol(library, "gtk_dialog_get_type");
    g_file_info_type = symbol(library, "g_file_info_get_type");
    instance_is_a = symbol(library, "g_type_check_instance_is_a");
    gtk_column_model = symbol(library, "gtk_column_view_get_model");
    select_model_item = symbol(library, "gtk_selection_model_select_item");

    assert(mkdtemp(picker_dir));
    picker_path(picker_txt, sizeof(picker_txt), "source.TXT");
    picker_path(picker_zip, sizeof(picker_zip), "résumé.ZIP");
    picker_path(picker_zip2, sizeof(picker_zip2), "archive supplémentaire.ZiP");
    picker_path(picker_folder, sizeof(picker_folder), "Sous-dossier é");
    picker_path(picker_folder2, sizeof(picker_folder2), "Autre dossier");
    picker_path(picker_missing, sizeof(picker_missing), "nonexistent");
    picker_path(picker_save, sizeof(picker_save), "résultat");
    create_picker_file(picker_txt);
    create_picker_file(picker_zip);
    create_picker_file(picker_zip2);
    assert(mkdir(picker_folder, 0700) == 0 && mkdir(picker_folder2, 0700) == 0);
    assert(init(chooser_events, assets, uploads) == 1);
    assert(create_window(101, picker_owner, 320, 180, "about:blank", "", 0, 0, "", 0) == 1);
    show_window(101);
    run();
    assert(picker_closed == 1 && picker_returned == 1);
    puts("PASS: GTK4 single file and folder choosers verified owner, initial directory, filters, exact paths, cancellation and accepted owner close");
    puts("PASS: GTK4 multiple file and folder choosers returned native selection order and cancelled once");
    puts("PASS: GTK4 save retained the exact extensionless basename and verified overwrite decline and approval without writing a file");

    assert(init(chooser_quit_events, assets, uploads) == 1);
    assert(create_window(102, picker_quit_owner, 320, 180, "about:blank", "", 0, 0, "", 0) == 1);
    show_window(102);
    run();
    assert(picker_quit_returned == 1 && picker_quit_closed == 1);
    puts("PASS: GTK4 pending native chooser cancelled exactly once before host-dispatched quit teardown");
    assert(unlink(picker_zip) == 0 && unlink(picker_zip2) == 0 && unlink(picker_txt) == 0);
    assert(rmdir(picker_folder) == 0 && rmdir(picker_folder2) == 0 && rmdir(picker_dir) == 0);
}

struct cookie_list {
    void *cookie;
    struct cookie_list *next, *previous;
};

struct cookie_result {
    int done, add;
    const char *expected;
};

static void *(*view_session)(void *);
static void *(*data_manager)(void *);
static const char *(*data_path)(void *);
static const char *(*cache_path)(void *);
static int32_t (*session_ephemeral)(void *);
static void *(*cookie_manager)(void *);
static void *(*cookie_new)(const char *, const char *, const char *, const char *, int32_t);
static void (*cookie_free)(void *);
static const char *(*cookie_name)(void *);
static const char *(*cookie_value)(void *);
static void (*cookies_add)(void *, void *, void *, void (*)(void *, void *, void *), void *);
static int32_t (*cookies_add_finish)(void *, void *, void **);
static void (*cookies_get)(void *, const char *, void *, void (*)(void *, void *, void *), void *);
static struct cookie_list *(*cookies_get_finish)(void *, void *, void **);
static void (*free_cookies)(struct cookie_list *, void (*)(void *));
static int32_t (*iterate_context)(void *, int32_t);

static const char profile_titles[][32] = { "GTK4 profile A", "GTK4 profile A peer", "GTK4 profile B", "GTK4 default profile" };
static const char cookie_uri[] = "https://profile-fixture.invalid/";
static const char profile_cookie[] = "sharpite_profile_fixture";
static int32_t profile_ready, profile_closed, profile_write;

static void make_profile_path(char *path, size_t capacity, const char *base, const char *suffix)
{
    int length = snprintf(path, capacity, "%s/%s", base, suffix);
    assert(length > 0 && (size_t)length < capacity);
}

static void check_private_profile_directory(const char *path)
{
    struct stat info;
    assert(path && path[0] == '/' && lstat(path, &info) == 0);
    assert(S_ISDIR(info.st_mode) && info.st_uid == getuid() && (info.st_mode & 0777) == 0700);
}

static void check_profile_fixture_root(void)
{
    const char *root = getenv("SHARPITE_GTK4_TEST_PROFILE_ROOT");
    check_private_profile_directory(root);
    const char *variables[] = { "XDG_DATA_HOME", "XDG_CACHE_HOME" };
    const char *children[] = { "data", "cache" };
    for (size_t index = 0; index < 2; index++) {
        char expected[1024];
        make_profile_path(expected, sizeof(expected), root, children[index]);
        const char *actual = getenv(variables[index]);
        assert(actual && strcmp(actual, expected) == 0);
        check_private_profile_directory(expected);
    }
}

static void profile_cookie_done(void *manager, void *operation, void *context)
{
    struct cookie_result *result = context;
    assert(pthread_equal(ui_thread, pthread_self()) && !result->done);
    void *error = NULL;
    if (result->add) {
        assert(cookies_add_finish(manager, operation, &error) && !error);
    } else {
        struct cookie_list *cookies = cookies_get_finish(manager, operation, &error);
        assert(!error);
        if (result->expected) {
            assert(cookies && !cookies->next);
            assert(strcmp(cookie_name(cookies->cookie), profile_cookie) == 0);
            assert(strcmp(cookie_value(cookies->cookie), result->expected) == 0);
        } else {
            assert(!cookies);
        }
        free_cookies(cookies, cookie_free);
    }
    result->done = 1;
}

static void read_profile_cookie(void *session, const char *expected)
{
    struct cookie_result result = { .expected = expected };
    void *manager = cookie_manager(session);
    assert(manager);
    cookies_get(manager, cookie_uri, NULL, profile_cookie_done, &result);
    while (!result.done) iterate_context(NULL, 1);
}

static void write_profile_cookie(void *session, const char *value)
{
    struct cookie_result result = { .add = 1 };
    void *manager = cookie_manager(session);
    void *cookie = cookie_new(profile_cookie, value, "profile-fixture.invalid", "/", 3600);
    assert(manager && cookie);
    cookies_add(manager, cookie, NULL, profile_cookie_done, &result);
    while (!result.done) iterate_context(NULL, 1);
    cookie_free(cookie);
}

static void *window_profile(const char *title)
{
    void *window = owner_window(title);
    assert(window);
    void *view = gtk_child(window);
    assert(view);
    void *session = view_session(view);
    assert(session && !session_ephemeral(session));
    gtk_unref(window);
    return session;
}

static void expect_profile_paths(void *session, const char *suffix)
{
    void *manager = data_manager(session);
    assert(manager);
    char expected[1024];
    make_profile_path(expected, sizeof(expected), getenv("XDG_DATA_HOME"), suffix);
    assert(strcmp(data_path(manager), expected) == 0);
    make_profile_path(expected, sizeof(expected), getenv("XDG_CACHE_HOME"), suffix);
    assert(strcmp(cache_path(manager), expected) == 0);
}

static void probe_named_profile_storage(void)
{
    void *first = window_profile(profile_titles[0]);
    void *peer = window_profile(profile_titles[1]);
    void *second = window_profile(profile_titles[2]);
    void *default_profile = window_profile(profile_titles[3]);
    assert(first == peer && first != second && first != default_profile && second != default_profile);
    expect_profile_paths(first, "sharpite/profiles/PolicyAlpha");
    expect_profile_paths(second, "sharpite/profiles/PolicyBeta");
    read_profile_cookie(default_profile, NULL);
    if (profile_write) {
        read_profile_cookie(first, NULL);
        read_profile_cookie(second, NULL);
        write_profile_cookie(first, "alpha-only");
        read_profile_cookie(second, NULL);
        write_profile_cookie(second, "beta-only");
    }
    read_profile_cookie(first, "alpha-only");
    read_profile_cookie(peer, "alpha-only");
    read_profile_cookie(second, "beta-only");
    read_profile_cookie(default_profile, NULL);
    quit();
}

static int32_t profile_events(int32_t id, int32_t kind, const char *value, const char *source)
{
    assert(pthread_equal(ui_thread, pthread_self()) && !source);
    switch (kind) {
    case NAVIGATING:
    case COMMITTED:
        assert(id >= 111 && id <= 114 && value && strcmp(value, "about:blank") == 0);
        break;
    case READY:
        assert(id >= 111 && id <= 114 && value && strcmp(value, "about:blank") == 0);
        if (++profile_ready == 4) wake();
        break;
    case WAKE:
        assert(id == 0 && !value);
        probe_named_profile_storage();
        break;
    case CLOSED:
        assert(id >= 111 && id <= 114 && !value);
        profile_closed++;
        break;
    default:
        abort();
    }
    return 0;
}

static int32_t create_profile_window(int id, const char *title, const char *key)
{
    return create_window(id, title, 320, 180, "about:blank", "", 0, 0, key, 0);
}

static void check_cookie_database(const char *suffix)
{
    char path[1024];
    make_profile_path(path, sizeof(path), getenv("XDG_DATA_HOME"), suffix);
    struct stat info;
    assert(lstat(path, &info) == 0 && S_ISREG(info.st_mode) && info.st_size > 0);
}

static void test_named_profiles(void *library, const char *mode)
{
    check_profile_fixture_root();
    profile_write = strcmp(mode, "--profile-write") == 0;
    gtk_toplevels = symbol(library, "gtk_window_get_toplevels");
    gtk_list_count = symbol(library, "g_list_model_get_n_items");
    gtk_list_item = symbol(library, "g_list_model_get_item");
    gtk_title = symbol(library, "gtk_window_get_title");
    gtk_unref = symbol(library, "g_object_unref");
    gtk_child = symbol(library, "gtk_window_get_child");
    view_session = symbol(library, "webkit_web_view_get_network_session");
    data_manager = symbol(library, "webkit_network_session_get_website_data_manager");
    data_path = symbol(library, "webkit_website_data_manager_get_base_data_directory");
    cache_path = symbol(library, "webkit_website_data_manager_get_base_cache_directory");
    session_ephemeral = symbol(library, "webkit_network_session_is_ephemeral");
    cookie_manager = symbol(library, "webkit_network_session_get_cookie_manager");
    cookie_new = symbol(library, "soup_cookie_new");
    cookie_free = symbol(library, "soup_cookie_free");
    cookie_name = symbol(library, "soup_cookie_get_name");
    cookie_value = symbol(library, "soup_cookie_get_value");
    cookies_add = symbol(library, "webkit_cookie_manager_add_cookie");
    cookies_add_finish = symbol(library, "webkit_cookie_manager_add_cookie_finish");
    cookies_get = symbol(library, "webkit_cookie_manager_get_cookies");
    cookies_get_finish = symbol(library, "webkit_cookie_manager_get_cookies_finish");
    free_cookies = symbol(library, "g_list_free_full");
    iterate_context = symbol(library, "g_main_context_iteration");

    if (!profile_write) {
        check_cookie_database("sharpite/profiles/PolicyAlpha/cookies.sqlite");
        check_cookie_database("sharpite/profiles/PolicyBeta/cookies.sqlite");
    }
    assert(init(profile_events, assets, uploads) == 1);
    assert(create_profile_window(119, "Invalid profile", "../Outside") == 0);
    assert(create_profile_window(119, "Invalid profile", "Policy-Alpha") == 0);
    assert(create_profile_window(119, "Invalid profile", "Profilé") == 0);
    assert(create_profile_window(111, profile_titles[0], "PolicyAlpha") == 1);
    assert(create_profile_window(112, profile_titles[1], "PolicyAlpha") == 1);
    assert(create_profile_window(113, profile_titles[2], "PolicyBeta") == 1);
    assert(create_profile_window(114, profile_titles[3], NULL) == 1);

    if (profile_write) {
        char alias[1024];
        make_profile_path(alias, sizeof(alias), getenv("XDG_DATA_HOME"), "sharpite/profiles/PolicyAlias");
        assert(symlink("PolicyAlpha", alias) == 0);
        assert(create_profile_window(119, "Invalid profile alias", "PolicyAlias") == 0);
        assert(unlink(alias) == 0);
    }

    for (int id = 111; id <= 114; id++) show_window(id);
    run();
    assert(profile_ready == 4 && profile_closed == 4);
    puts(profile_write
        ? "PASS: GTK4 named sessions reused their own native storage, shared only same-key cookies, rejected a redirected profile, and isolated the default profile"
        : "PASS: GTK4 fresh process reopened the two exact SQLite cookie stores independently and preserved same-key sharing");
}

enum mock_case { CAPTURE, DEFAULT_DECISION, COMBINED_DENY, NO_OVERRIDE, REENTER_FRAGMENT, REENTER_RELOAD, REENTER_CLOSE, MOCK_CASES };
static const char mock_title[] = "GTK4 mock media permission";
static const char mock_frame_uri[] = "sharpite://localhost/media/child.html";
static const char remote_media_uri[] = "https://profile-fixture.invalid/frame";
static const char mock_script_uri[] = "sharpite://localhost/media/probe.js";
static const char mock_script[] =
    "Object.defineProperty(globalThis,'__sharpiteReceive',{value:(command)=>{"
    "const expectDenied=async(options)=>{"
    "try{const stream=await navigator.mediaDevices.getUserMedia(options);"
    "stream.getTracks().forEach(t=>t.stop());throw Error('capture unexpectedly allowed');}"
    "catch(e){if(e.name!=='NotAllowedError')throw e;}};"
    "const blockedFrame=async()=>{"
    "let settled=false;const blocked=new Promise((resolve,reject)=>{"
    "const alarm=setTimeout(()=>reject(Error('missing frame CSP violation')),2000);"
    "addEventListener('securitypolicyviolation',e=>{"
    "if(e.effectiveDirective==='frame-src'&&!settled){settled=true;clearTimeout(alarm);resolve();}});});"
    "const frame=document.createElement('iframe');frame.allow='camera; microphone';"
    "frame.src='/media/child.html';document.body.append(frame);await blocked;frame.remove();};"
    "(async()=>{"
    "if(!navigator.mediaDevices)throw Error('WebKit media devices unavailable');"
    "if(command==='capture'){await blockedFrame();"
    "const stream=await navigator.mediaDevices.getUserMedia({video:true});"
    "const video=stream.getVideoTracks().some(t=>t.readyState==='live');"
    "stream.getTracks().forEach(t=>t.stop());if(!video)throw Error('no live mock video');"
    "await expectDenied({audio:true});__sharpitePost('camera+deny+frame');"
    "}else if(command==='combined'){await expectDenied({audio:true,video:true});__sharpitePost('combined-deny');"
    "}else if(command==='deny'||command==='fragment'||command==='reloaded'){"
    "await expectDenied({video:true});"
    "if(command==='fragment')webkit.messageHandlers.mockPermissionProof.postMessage(command);else __sharpitePost(command);"
    "}else if(command==='interrupt'){"
    "await expectDenied({video:true});__sharpitePost('interrupted-denied');"
    "}else throw Error('unexpected command');"
    "})().catch(error=>__sharpitePost('failure:'+error));}});";

static void *(*mock_settings)(void *);
static void (*set_mock_devices)(void *, int32_t);
static int32_t (*get_mock_devices)(void *);
static int32_t (*camera_capture_state)(void *);
static unsigned long (*mock_connect)(void *, const char *, void (*)(void *, void *, void *),
                                     void *, void (*)(void *, void *), int32_t);
static void *(*mock_content_manager)(void *);
static int32_t (*mock_handler_register)(void *, const char *, const char *);
static char *(*mock_value_string)(void *);
static char const *(*mock_view_uri)(void *);
static void (*mock_free)(void *);
static int32_t mock_current, mock_events, mock_commits, mock_requests, mock_enabled, mock_finished;
static int32_t mock_closed, mock_interrupted, unauthorized_capture, child_assets;
static char mock_uri[128], mock_fragment[150];

static void mock_capture_changed(void *view, void *property, void *context)
{
    (void)property;
    (void)context;
    if (mock_current >= REENTER_FRAGMENT && camera_capture_state(view) != 0) unauthorized_capture++;
}

static void *mock_view(void)
{
    void *window = owner_window(mock_title);
    assert(window);
    void *view = gtk_child(window);
    assert(view);
    gtk_unref(window);
    return view;
}

static void mock_fragment_proof(void *manager, void *result, void *unused)
{
    (void)manager;
    (void)unused;
    assert(pthread_equal(ui_thread, pthread_self()) && mock_current == REENTER_FRAGMENT);
    char *value = mock_value_string(result);
    assert(value && strcmp(value, "fragment") == 0);
    mock_free(value);
    assert(strcmp(mock_view_uri(mock_view()), mock_fragment) == 0);
    mock_finished++;
    close_window(120 + mock_current);
}

static void mock_assets(int32_t id, const char *uri, const char *method, const char *range,
                        const char *origin, void *token, asset_reply_fn reply)
{
    assert(id == 120 + mock_current && !method && !range && !origin);
    // Refuse to deliver any page or script unless this WebKit view uses mock devices.
    assert(get_mock_devices(mock_settings(mock_view())));
    if (strcmp(uri, mock_uri) == 0 || (mock_current == REENTER_FRAGMENT && strcmp(uri, mock_fragment) == 0)) {
        reply_text(reply, token, 200, "text/html", NULL,
            "<!doctype html><meta charset=utf-8><title>GTK4 mock media permission</title><script src=/media/probe.js></script>");
    } else if (strcmp(uri, mock_script_uri) == 0) {
        reply_text(reply, token, 200, "text/javascript", NULL, mock_script);
    } else {
        if (strcmp(uri, mock_frame_uri) == 0) child_assets++;
        fprintf(stderr, "Unexpected mock permission asset %s\n", uri);
        abort();
    }
}

static void start_mock_case(void)
{
    char profile[48];
    int32_t id = 120 + mock_current;
    int length = snprintf(profile, sizeof(profile), "MockPolicy%d", id);
    assert(length > 0 && (size_t)length < sizeof(profile));
    length = snprintf(mock_uri, sizeof(mock_uri), "sharpite://localhost/media/index.html?case=%d", id);
    assert(length > 0 && (size_t)length < sizeof(mock_uri));
    length = snprintf(mock_fragment, sizeof(mock_fragment), "%s#reentered", mock_uri);
    assert(length > 0 && (size_t)length < sizeof(mock_fragment));
    mock_events = mock_commits = mock_requests = mock_enabled = mock_finished = 0;
    assert(create_window(id, mock_title, 360, 240, mock_uri, "", 0, 0, profile, 0) == 1);
    assert(mock_enabled == 1);
    void *view = mock_view();
    void *settings = mock_settings(view);
    assert(settings && !get_mock_devices(settings));
    set_mock_devices(settings, 1);
    assert(get_mock_devices(settings));
    assert(mock_connect(view, "notify::camera-capture-state", mock_capture_changed, NULL, NULL, 0));
    if (mock_current == REENTER_FRAGMENT) {
        void *manager = mock_content_manager(view);
        assert(manager && mock_handler_register(manager, "mockPermissionProof", NULL));
        assert(mock_connect(manager, "script-message-received::mockPermissionProof", mock_fragment_proof, NULL, NULL, 0));
    }
    show_window(id);
}

static int32_t mock_permission(int32_t id, const char *value, const char *source)
{
    assert(id == 120 + mock_current && value && source);
    if (strcmp(value, "enabled") == 0) {
        assert(!*source && ++mock_enabled == 1);
        return mock_current != NO_OVERRIDE;
    }
    assert(strcmp(source, mock_uri) == 0 && mock_commits > 0);
    mock_requests++;
    switch (mock_current) {
    case CAPTURE:
        if (mock_requests == 1) {
            assert(strcmp(value, "camera") == 0);
            return 1;
        }
        assert(mock_requests == 2 && strcmp(value, "microphone") == 0);
        return 2;
    case DEFAULT_DECISION:
        assert(mock_requests == 1 && strcmp(value, "camera") == 0);
        return 0;
    case COMBINED_DENY:
        assert(mock_requests == 1 && strcmp(value, "camera+microphone") == 0);
        return 2;
    case REENTER_FRAGMENT:
        assert(mock_requests == 1 && strcmp(value, "camera") == 0);
        assert(control(id, NAVIGATE, 0, 0, mock_fragment) == 1);
        return 1;
    case REENTER_RELOAD:
        assert(strcmp(value, "camera") == 0 && mock_requests <= 2);
        if (mock_requests == 1) {
            reload_window(id);
            return 1;
        }
        return 2;
    case REENTER_CLOSE:
        assert(mock_requests == 1 && strcmp(value, "camera") == 0);
        close_window(id);
        return 1;
    default:
        abort();
    }
}

static int32_t mock_media_events(int32_t id, int32_t kind, const char *value, const char *source)
{
    assert(pthread_equal(ui_thread, pthread_self()));
    if (kind == PERMISSION) return mock_permission(id, value, source);
    if (kind == MESSAGE) {
        assert(id == 120 + mock_current && source && value);
        if (mock_current == REENTER_RELOAD && strcmp(value, "interrupted-denied") == 0) {
            assert(mock_events == 1 && mock_requests == 1 && strcmp(source, mock_uri) == 0);
            assert(++mock_interrupted == 1);
            return 0;
        }
        if (strncmp(value, "failure:", 8) == 0) fprintf(stderr, "Mock media failure in case %d: %s\n", mock_current, value);
        static const char *expected[] = { "camera+deny+frame", "deny", "combined-deny", "deny", "fragment", "reloaded" };
        assert(mock_current < REENTER_CLOSE && strcmp(value, expected[mock_current]) == 0);
        assert(strcmp(source, mock_current == REENTER_FRAGMENT ? mock_fragment : mock_uri) == 0);
        mock_finished++;
        close_window(id);
        return 0;
    }
    assert(!source);
    switch (kind) {
    case WAKE:
        assert(id == 0 && mock_current < MOCK_CASES);
        start_mock_case();
        break;
    case NAVIGATING:
        assert(id == 120 + mock_current && value);
        assert(strcmp(value, mock_uri) == 0 || (mock_current == REENTER_FRAGMENT && strcmp(value, mock_fragment) == 0));
        break;
    case COMMITTED:
        assert(id == 120 + mock_current && value);
        mock_commits++;
        break;
    case READY:
        assert(id == 120 + mock_current && value);
        assert(control(id, NAVIGATE, 0, 0, remote_media_uri) == 0);
        mock_events++;
        if (mock_current == CAPTURE) send_message(id, "capture");
        else if (mock_current == COMBINED_DENY) send_message(id, "combined");
        else if (mock_current == REENTER_FRAGMENT) {
            if (mock_events == 1) send_message(id, "fragment");
        } else if (mock_current == REENTER_RELOAD) send_message(id, mock_events == 1 ? "interrupt" : "reloaded");
        else if (mock_current == REENTER_CLOSE) send_message(id, "interrupt");
        else send_message(id, "deny");
        break;
    case CLOSING:
        assert(id == 120 + mock_current && !value);
        break;
    case CLOSED: {
        static const int requests[] = {2, 1, 1, 0, 1, 2, 1};
        assert(id == 120 + mock_current && !value && mock_requests == requests[mock_current]);
        assert(mock_finished == (mock_current == REENTER_CLOSE ? 0 : 1));
        if (mock_current == REENTER_RELOAD) assert(mock_commits == 2 && mock_events == 2);
        assert(!unauthorized_capture);
        mock_closed++;
        if (++mock_current == MOCK_CASES) quit();
        else wake();
        break;
    }
    default:
        abort();
    }
    return 0;
}

static void test_mock_media_permissions(void *library)
{
    check_profile_fixture_root();
    const char *mock = getenv("SHARPITE_GTK4_TEST_MOCK_MEDIA");
    assert(mock && strcmp(mock, "1") == 0);
    int32_t (*permission_version)(void) = symbol(library, "sp_webview_permission_version");
    assert(permission_version() == 1);
    gtk_toplevels = symbol(library, "gtk_window_get_toplevels");
    gtk_list_count = symbol(library, "g_list_model_get_n_items");
    gtk_list_item = symbol(library, "g_list_model_get_item");
    gtk_title = symbol(library, "gtk_window_get_title");
    gtk_unref = symbol(library, "g_object_unref");
    gtk_child = symbol(library, "gtk_window_get_child");
    mock_settings = symbol(library, "webkit_web_view_get_settings");
    set_mock_devices = symbol(library, "webkit_settings_set_enable_mock_capture_devices");
    get_mock_devices = symbol(library, "webkit_settings_get_enable_mock_capture_devices");
    camera_capture_state = symbol(library, "webkit_web_view_get_camera_capture_state");
    mock_connect = symbol(library, "g_signal_connect_data");
    mock_content_manager = symbol(library, "webkit_web_view_get_user_content_manager");
    mock_handler_register = symbol(library, "webkit_user_content_manager_register_script_message_handler");
    mock_value_string = symbol(library, "jsc_value_to_string");
    mock_view_uri = symbol(library, "webkit_web_view_get_uri");
    mock_free = symbol(library, "g_free");
    assert(init(mock_media_events, mock_assets, uploads) == 1);
    assert(create_window(999, mock_title, 360, 240, remote_media_uri, "", 0, 0, "MockRemote", 0) == 0);
    wake();
    run();
    assert(mock_closed == MOCK_CASES && !child_assets && !unauthorized_capture);
    puts("PASS: GTK4 mock camera allow, microphone deny, combined deny and WebKit default denial used scoped profile and document callbacks");
    puts("PASS: GTK4 trusted local media policy rejected remote windows/navigation and blocked the child page from loading");
    puts("PASS: GTK4 reentrant fragment navigation, same-URI reload and accepted close did not authorize stale mock capture");
}

int main(int argc, char **argv)
{
    assert(argc == 2 || argc == 3 || argc == 4);
    void *library = dlopen(argv[1], RTLD_NOW | RTLD_LOCAL);
    if (!library) {
        fprintf(stderr, "%s\n", dlerror());
        return 1;
    }
    init = symbol(library, "sp_init");
    create_window = symbol(library, "sp_create_window");
    show_window = symbol(library, "sp_show");
    hide_window = symbol(library, "sp_hide");
    window_action = symbol(library, "sp_window_action");
    control = symbol(library, "sp_control");
    extra = symbol(library, "sp_extra");
    inspect = symbol(library, "sp_inspect");
    close_window = symbol(library, "sp_close");
    reload_window = symbol(library, "sp_reload");
    send_message = symbol(library, "sp_send");
    wake = symbol(library, "sp_wake");
    run = symbol(library, "sp_run");
    quit = symbol(library, "sp_quit");
    ui_thread = pthread_self();

    if (argc == 3) {
        if (strcmp(argv[2], "--mock-media") == 0) {
            test_mock_media_permissions(library);
        } else {
            assert(strcmp(argv[2], "--profile-write") == 0 || strcmp(argv[2], "--profile-read") == 0);
            test_named_profiles(library, argv[2]);
        }
        assert(dlclose(library) == 0);
        return 0;
    }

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
    test_window_controls();
    test_size_zoom_and_history();
    test_owned_windows(library);
    test_decorations(library);
    test_cursor(library);
    test_message_dialogs(library);
    const char *file_choosers = getenv("SHARPITE_GTK4_TEST_FILE_CHOOSERS");
    if (file_choosers && strcmp(file_choosers, "1") == 0) test_file_choosers(library);
    if (argc == 4) test_generated_bridge(argv[2], argv[3]);
    assert(dlclose(library) == 0);
    return 0;
}

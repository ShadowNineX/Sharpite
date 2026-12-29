#!/usr/bin/env python3
"""Verify the private GTK4 clipboard against another process in an isolated display.

Run with SHARPITE_GTK4_PRIVATE_CLIPBOARD=1 and the absolute path to the
private GTK4 lifecycle library. Use --seatless for a Wayland display without
a seat. For Weston nested in a private Xvfb, the launcher must supply its local
display, child process ID, and newly created private Xauthority via
SHARPITE_GTK4_CLIPBOARD_XVFB_DISPLAY, SHARPITE_GTK4_CLIPBOARD_XVFB_PID, and
SHARPITE_GTK4_CLIPBOARD_XVFB_AUTHORITY. Start Xvfb with that auth file, with
access control enabled, and with TCP disabled. Set
SHARPITE_GTK4_CLIPBOARD_XVFB_SEAT=1 to enable fixture keyboard serials.
"""
import ctypes
import os
from pathlib import Path
import selectors
import signal
import socket
import stat
import struct
import subprocess
import sys
import time
import zlib

POINTER = ctypes.c_void_p
INT = ctypes.c_int
STRING = ctypes.c_char_p
IDLE = ctypes.CFUNCTYPE(INT, POINTER)
EVENT = ctypes.CFUNCTYPE(INT, INT, INT, STRING, STRING)
ASSET = ctypes.CFUNCTYPE(None, INT, STRING, STRING, STRING, STRING, POINTER, POINTER)
UPLOAD = ctypes.CFUNCTYPE(INT, INT, STRING, POINTER, POINTER)
REPLY = ctypes.CFUNCTYPE(None, POINTER, INT, STRING, POINTER, INT)
IMAGE_REPLY = ctypes.CFUNCTYPE(None, POINTER, INT, INT, INT, POINTER, INT)
SELECTION_GET = ctypes.CFUNCTYPE(None, POINTER, POINTER, ctypes.c_uint, POINTER)
SELECTION_CLEAR = ctypes.CFUNCTYPE(None, POINTER, POINTER)
TEXT = "Private clipboard Δ🌱".encode()
HTML = "<strong>Δ🌱</strong>".encode()
SECRET_FORMAT = b"x-kde-passwordManagerHint"
PRIVATE_TEST_SECRET = b"Fixture-only value that must not be copied"
PIXELS = bytes((255, 0, 3, 255, 15, 97, 233, 129, 1, 200, 80, 0, 227, 9, 119, 17))
PNG = b"image/png"
TEST_SEAT = os.environ.get("SHARPITE_GTK4_CLIPBOARD_XVFB_SEAT") == "1"


def png_fixture(width=2, height=2):
    def chunk(kind, data):
        return struct.pack(">I", len(data)) + kind + data + struct.pack(">I", zlib.crc32(kind + data))

    return (b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", width, height, 8, 6, 0, 0, 0))
            + chunk(b"IDAT", zlib.compress(b"\0" + PIXELS[:8] + b"\0" + PIXELS[8:])) + chunk(b"IEND", b""))


class TargetEntry(ctypes.Structure):
    _fields_ = (("target", STRING), ("flags", ctypes.c_uint), ("info", ctypes.c_uint))


def bind(library, name, result, *arguments):
    func = getattr(library, name)
    func.argtypes = arguments
    func.restype = result
    return func


def parent_pid(pid):
    status = Path(f"/proc/{pid}/status").read_text()
    return int(next(line.split()[1] for line in status.splitlines() if line.startswith("PPid:")))


def private_authority(path, display_number):
    if not path.is_absolute():
        raise RuntimeError("The fixture Xauthority path must be absolute")
    directory = path.parent.stat()
    if directory.st_uid != os.getuid() or stat.S_IMODE(directory.st_mode) & 0o077:
        raise RuntimeError("The fixture Xauthority directory must be private")
    with os.fdopen(os.open(path, os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK), "rb") as stream:
        info = os.fstat(stream.fileno())
        if not stat.S_ISREG(info.st_mode) or info.st_uid != os.getuid() or stat.S_IMODE(info.st_mode) & 0o077:
            raise RuntimeError("The fixture Xauthority must be a private regular file")
        data = stream.read(4097)
    if len(data) > 4096:
        raise RuntimeError("Expected a single fixture Xauthority record")
    fields = []
    offset = 2  # Xauthority records encode family, then four length-prefixed fields.
    for _ in range(4):
        size = int.from_bytes(data[offset:offset + 2], "big")
        offset += 2
        fields.append(data[offset:offset + size])
        offset += size
    _, number, protocol, cookie = fields
    if offset != len(data) or number != display_number or protocol != b"MIT-MAGIC-COOKIE-1" or len(cookie) != 16:
        raise RuntimeError("The fixture Xauthority must contain the selected display's MIT cookie")
    return protocol, cookie


def fixture_keypress():
    display_name = os.environ.get("SHARPITE_GTK4_CLIPBOARD_XVFB_DISPLAY", "")
    number = display_name[1:]
    if not display_name.startswith(":") or not number.isascii() or not number.isdecimal():
        raise RuntimeError("Supply the fixture's local Xvfb display")
    server_pid = int(os.environ.get("SHARPITE_GTK4_CLIPBOARD_XVFB_PID", "0"))
    if server_pid <= 1:
        raise RuntimeError("Supply the fixture launcher's Xvfb child PID")
    server = Path(f"/proc/{server_pid}")
    launcher = parent_pid(server_pid)
    ancestor = os.getppid()
    while ancestor > 1 and ancestor != launcher:
        ancestor = parent_pid(ancestor)
    if launcher <= 1 or ancestor != launcher or (server / "exe").resolve(strict=True).name != "Xvfb":
        raise RuntimeError("The selected X server must be an Xvfb child of the fixture launcher")
    authority = Path(os.environ.get("SHARPITE_GTK4_CLIPBOARD_XVFB_AUTHORITY", ""))
    options = (server / "cmdline").read_bytes().split(b"\0")
    if (display_name.encode() not in options or b"-ac" in options or b"-auth" not in options
            or options[options.index(b"-auth") + 1] != os.fsencode(authority)
            or b"-nolisten" not in options or options[options.index(b"-nolisten") + 1] != b"tcp"):
        raise RuntimeError("Xvfb must use the selected display and private Xauthority, with TCP disabled")
    protocol, cookie = private_authority(authority, number.encode())

    x11 = ctypes.CDLL("libX11.so.6")
    xtest = ctypes.CDLL("libXtst.so.6")
    authorize = bind(x11, "XSetAuthorization", None, STRING, INT, STRING, INT)
    authorize(protocol, len(protocol), cookie, len(cookie))
    try:
        display = bind(x11, "XOpenDisplay", POINTER, STRING)(display_name.encode())
    finally:
        authorize(None, 0, None, 0)
    if not display:
        raise RuntimeError("Could not authenticate to the fixture Xvfb display")
    try:
        # Verify the established connection before sending any input.
        fd = bind(x11, "XConnectionNumber", INT, POINTER)(display)
        with socket.socket(fileno=os.dup(fd)) as connection:
            if connection.family != socket.AF_UNIX:
                raise RuntimeError("The fixture Xvfb connection must use a local Unix socket")
            credentials = connection.getsockopt(socket.SOL_SOCKET, socket.SO_PEERCRED, struct.calcsize("3i"))
        peer_pid, peer_uid, _ = struct.unpack("3i", credentials)
        if peer_pid != server_pid or peer_uid != os.getuid():
            raise RuntimeError("The authenticated connection does not belong to the fixture Xvfb")
        keycode = bind(x11, "XKeysymToKeycode", ctypes.c_ubyte, POINTER, ctypes.c_ulong)(display, 0xFFC9)
        fake_key = bind(xtest, "XTestFakeKeyEvent", INT, POINTER, ctypes.c_uint, INT, ctypes.c_ulong)
        assert keycode and fake_key(display, keycode, 1, 0) and fake_key(display, keycode, 0, 0)
        bind(x11, "XSync", INT, POINTER, INT)(display, 0)
    finally:
        bind(x11, "XCloseDisplay", INT, POINTER)(display)


def after_focus(schedule, ready, role):
    if TEST_SEAT and role == "produce":
        print("WINDOW READY", flush=True)
        schedule(250, ready, None)
    else:
        ready(None)
    return 0


def gtk4(path, role, case):
    library = ctypes.CDLL(path)
    glib = ctypes.CDLL("libglib-2.0.so.0")
    schedule = bind(glib, "g_timeout_add", INT, INT, IDLE, POINTER)
    init = bind(library, "sp_init", INT, EVENT, ASSET, UPLOAD)
    create = bind(library, "sp_create_window", INT, INT, STRING, INT, INT, STRING, STRING, INT, INT, STRING, INT)
    show = bind(library, "sp_show", None, INT)
    run = bind(library, "sp_run", None)
    quit_ = bind(library, "sp_quit", None)
    read = bind(library, "sp_clipboard_read", None, POINTER, REPLY)
    write = bind(library, "sp_clipboard_write", INT, STRING)
    formats = bind(library, "sp_clipboard_write_formats", INT, STRING, STRING, INT)
    read_image = bind(library, "sp_clipboard_read_image", None, POINTER, IMAGE_REPLY)
    write_image = bind(library, "sp_clipboard_write_image", INT, INT, INT, POINTER, INT)
    replies = []
    passed = False
    clear_staged = False

    @REPLY
    def reply(context, status, mime, data, length):
        replies.append((context, status, mime, ctypes.string_at(data, length) if data else None))

    def read_once():
        replies.clear()
        read(123, reply)
        assert len(replies) == 1 and replies[0][0] == 123, replies
        return replies[0][1:]

    @IMAGE_REPLY
    def image_reply(context, status, width, height, data, length):
        replies.append((context, status, width, height, ctypes.string_at(data, length) if data else None, length))

    def read_image_once():
        replies.clear()
        read_image(123, image_reply)
        assert len(replies) == 1 and replies[0][0] == 123, replies
        return replies[0][1:]

    @IDLE
    def finish(_):
        quit_()
        return 0

    @IDLE
    def ready(_):
        nonlocal passed, clear_staged
        try:
            if case == "seatless":
                assert write(TEXT) == write(None) == formats(TEXT, HTML, 0) == 0
                assert read_once() == (204, None, None)
                assert write_image(2, 2, PIXELS, len(PIXELS)) == 0
                assert read_image_once() == (-1, 0, 0, None, 0)
            elif role == "produce":
                if case == "image":
                    assert write_image(2, 2, PIXELS, len(PIXELS)) == 1
                    assert write_image(2, 2, PIXELS, len(PIXELS) - 1) == 0
                    assert write_image(4096, 4096, PIXELS, len(PIXELS)) == 0
                    assert write_image(2, 2, None, len(PIXELS)) == 0
                elif case == "html":
                    assert formats(TEXT, HTML, 0) == 1
                elif case == "sensitive":
                    assert write(TEXT) == 1
                    assert formats(PRIVATE_TEST_SECRET, None, 1) == 0
                    assert read_once() == (200, b"text/plain", TEXT)
                elif case == "empty-string":
                    assert write(b"") == 1 and read_once() == (200, b"text/plain", b"")
                elif case == "clear":
                    if not clear_staged:
                        assert write(TEXT) == 1 and read_once() == (200, b"text/plain", TEXT)
                        clear_staged = True
                        if TEST_SEAT:
                            print("NEXT INPUT", flush=True)
                            schedule(250, ready, None)
                            return 0
                    assert write(None) == 1 and read_once() == (204, None, None)
                    assert formats(TEXT, b"\xff", 0) == 0 and read_once() == (204, None, None)
                else:
                    assert write(TEXT) == 1
                print("READY", flush=True)
            elif case == "timeout":
                started = time.monotonic()
                assert read_once() == (204, None, None)
                assert 1.5 <= time.monotonic() - started < 4, "Expected bounded remote read timeout"
            elif case == "image-timeout":
                started = time.monotonic()
                actual = read_image_once()
                elapsed = time.monotonic() - started
                assert actual == (-1, 0, 0, None, 0), actual
                assert 1.5 <= elapsed < 4, f"Expected bounded remote image timeout, got {elapsed:.3f}s"
            elif case in ("image-none", "image-oversized", "image-malformed"):
                status = 0 if case == "image-none" else -1
                assert read_image_once() == (status, 0, 0, None, 0)
            elif case == "image":
                assert read_image_once() == (1, 2, 2, PIXELS, len(PIXELS))
            else:
                assert read_once() == (200, b"text/plain", TEXT)
            passed = True
        except Exception as error:
            print(f"GTK4 clipboard probe failed: {error!r}", file=sys.stderr, flush=True)
        if role != "produce" or not passed:
            schedule(100, finish, None)
        return 0

    @EVENT
    def event(_, kind, _value, _source):
        if kind == 3:
            schedule(350, focused, None)
        return 0

    @IDLE
    def focused(_):
        return after_focus(schedule, ready, role)

    @ASSET
    def asset(*_):
        pass

    @UPLOAD
    def upload(*_):
        return 0

    assert init(event, asset, upload) == 1
    assert create(1, b"Private GTK4 clipboard", 320, 180, b"about:blank", b"", 0, 0, b"", 0) == 1
    show(1)
    run()
    return passed and (case not in ("timeout", "image-timeout") or len(replies) == 1)


def verify_png(data, length):
    pixbuf = ctypes.CDLL("libgdk_pixbuf-2.0.so.0")
    gobject = ctypes.CDLL("libgobject-2.0.so.0")
    unref = bind(gobject, "g_object_unref", None, POINTER)
    loader = bind(pixbuf, "gdk_pixbuf_loader_new_with_type", POINTER, STRING, POINTER)(b"png", None)
    assert loader
    try:
        assert bind(pixbuf, "gdk_pixbuf_loader_write", INT, POINTER, POINTER, ctypes.c_size_t, POINTER)(
            loader, data, length, None)
        assert bind(pixbuf, "gdk_pixbuf_loader_close", INT, POINTER, POINTER)(loader, None)
        image = bind(pixbuf, "gdk_pixbuf_loader_get_pixbuf", POINTER, POINTER)(loader)
        assert image
        for field, expected in (("width", 2), ("height", 2), ("n_channels", 4), ("bits_per_sample", 8)):
            assert bind(pixbuf, f"gdk_pixbuf_get_{field}", INT, POINTER)(image) == expected
        stride = bind(pixbuf, "gdk_pixbuf_get_rowstride", INT, POINTER)(image)
        rgba = bind(pixbuf, "gdk_pixbuf_read_pixels", POINTER, POINTER)(image)
        assert ctypes.string_at(rgba, 8) + ctypes.string_at(rgba + stride, 8) == PIXELS
    finally:
        unref(loader)


def gtk3(role, case):
    gtk = ctypes.CDLL("libgtk-3.so.0")
    gdk = ctypes.CDLL("libgdk-3.so.0")
    glib = ctypes.CDLL("libglib-2.0.so.0")
    bind(gtk, "gtk_init", None, POINTER, POINTER)(None, None)
    window = bind(gtk, "gtk_window_new", POINTER, INT)(0)
    bind(gtk, "gtk_window_set_title", None, POINTER, STRING)(window, b"Independent GTK3 clipboard")
    bind(gtk, "gtk_widget_show_all", None, POINTER)(window)
    atom = bind(gdk, "gdk_atom_intern_static_string", POINTER, STRING)
    clipboard = bind(gtk, "gtk_clipboard_get", POINTER, POINTER)(atom(b"CLIPBOARD"))
    set_text = bind(gtk, "gtk_clipboard_set_text", None, POINTER, STRING, INT)
    set_with_data = bind(gtk, "gtk_clipboard_set_with_data", INT, POINTER, ctypes.POINTER(TargetEntry),
                         ctypes.c_uint, SELECTION_GET, SELECTION_CLEAR, POINTER)
    set_data = bind(gtk, "gtk_selection_data_set", None, POINTER, POINTER, INT, POINTER, INT)
    wait_text = bind(gtk, "gtk_clipboard_wait_for_text", STRING, POINTER)
    wait_data = bind(gtk, "gtk_clipboard_wait_for_contents", POINTER, POINTER, POINTER)
    get_data = bind(gtk, "gtk_selection_data_get_data", POINTER, POINTER)
    get_length = bind(gtk, "gtk_selection_data_get_length", INT, POINTER)
    free = bind(gtk, "gtk_selection_data_free", None, POINTER)
    quit_ = bind(gtk, "gtk_main_quit", None)
    schedule = bind(glib, "g_timeout_add", INT, INT, IDLE, POINTER)
    passed = False

    @SELECTION_GET
    def image_data(_clipboard, selection, _info, _data):
        if case == "image-timeout" and not TEST_SEAT:
            # X11 clients must negotiate targets with the owner before requesting PNG.
            os.kill(os.getpid(), signal.SIGSTOP)
        if case == "image-oversized":
            data = png_fixture(4096, 4096)
        elif case == "image-malformed":
            data = png_fixture()[:24]
        else:
            data = png_fixture()
        set_data(selection, atom(PNG), 8, data, len(data))

    @SELECTION_CLEAR
    def image_clear(_clipboard, _data):
        pass

    @IDLE
    def published(_):
        print("READY", flush=True)
        return 0

    @IDLE
    def ready(_):
        nonlocal passed
        if role == "produce":
            if case in ("image", "image-timeout", "image-oversized", "image-malformed"):
                target = TargetEntry(PNG, 0, 0)
                if not set_with_data(clipboard, ctypes.byref(target), 1, image_data, image_clear, None):
                    quit_()
                    return 0
            else:
                set_text(clipboard, TEXT, -1)
            passed = True
            schedule(100, published, None)
            return 0
        try:
            if case == "image":
                selection = wait_data(clipboard, atom(PNG))
                assert selection, "Missing image/png"
                try:
                    verify_png(get_data(selection), get_length(selection))
                finally:
                    free(selection)
                passed = True
                return 0
            actual = wait_text(clipboard)
            expected = {"clear": None, "empty-string": b""}.get(case, TEXT)
            assert actual == expected, actual
            if case in ("html", "sensitive"):
                mime = b"text/html" if case == "html" else SECRET_FORMAT
                selection = wait_data(clipboard, atom(mime))
                if case == "sensitive":
                    assert not selection
                else:
                    assert selection, "Missing text/html"
                    try:
                        length = get_length(selection)
                        assert length > 0
                        assert ctypes.string_at(get_data(selection), length) == HTML
                    finally:
                        free(selection)
            passed = True
        except Exception as error:
            print(f"GTK3 clipboard peer failed: {error!r}", file=sys.stderr, flush=True)
        finally:
            quit_()
        return 0

    @IDLE
    def focused(_):
        return after_focus(schedule, ready, role)

    schedule(350, focused, None)
    bind(gtk, "gtk_main", None)()
    return passed


def exchange(path, source, target, case):
    script = str(Path(__file__).resolve())
    interpreter = [sys.executable, "-I", "-S", "-B", script, path]
    producer = subprocess.Popen(
        [*interpreter, source, "produce", case],
        stdout=subprocess.PIPE,
        bufsize=0,
    )
    try:
        with selectors.DefaultSelector() as selector:
            selector.register(producer.stdout, selectors.EVENT_READ)
            if TEST_SEAT:
                assert selector.select(8) and producer.stdout.readline() == b"WINDOW READY\n"
                fixture_keypress()
                if case == "clear":
                    assert selector.select(8) and producer.stdout.readline() == b"NEXT INPUT\n"
                    fixture_keypress()
            assert selector.select(8) and producer.stdout.readline() == b"READY\n", f"{source} did not publish {case}"
        if case == "timeout" or (case == "image-timeout" and TEST_SEAT):
            # Wayland delivers the published MIME offer independently of the owner.
            producer.send_signal(signal.SIGSTOP)
        subprocess.run(
            [*interpreter, target, "consume", case],
            timeout=8,
            check=True,
        )
    finally:
        if case in ("timeout", "image-timeout"):
            producer.send_signal(signal.SIGCONT)
        producer.terminate()
        try:
            producer.wait(timeout=3)
        except subprocess.TimeoutExpired:
            producer.kill()
            producer.wait()
        producer.stdout.close()
    result = "sensitive write rejected, previous value preserved" if case == "sensitive" else case
    print(f"PASS: private {os.environ.get('GDK_BACKEND')} clipboard {source} to {target}, {result}", flush=True)


def main(path, *args):
    if os.environ.get("SHARPITE_GTK4_PRIVATE_CLIPBOARD") != "1":
        raise SystemExit("Run only inside a disposable graphical session with an independent clipboard.")
    library = Path(path)
    if not library.is_absolute() or library.name != "libsharpite_gtk4_lifecycle.so" or not library.is_file():
        raise SystemExit("Supply the absolute path to the private GTK4 lifecycle library.")
    if args == ("--seatless",):
        subprocess.run(
            [sys.executable, str(Path(__file__).resolve()), path, "gtk4", "consume", "seatless"],
            timeout=8,
            check=True,
        )
        print("PASS: private seatless Wayland clipboard returned unavailable safely.", flush=True)
    elif args:
        backend, role, case = args
        passed = gtk4(path, role, case) if backend == "gtk4" else gtk3(role, case)
        if not passed:
            raise SystemExit(1)
    else:
        for case in ("text", "html", "sensitive", "empty-string", "clear"):
            exchange(path, "gtk4", "gtk3", case)
        exchange(path, "gtk3", "gtk4", "text")
        exchange(path, "gtk3", "gtk4", "timeout")
        exchange(path, "gtk4", "gtk3", "image")
        for case in ("image", "image-none", "image-oversized", "image-malformed", "image-timeout"):
            exchange(path, "gtk3", "gtk4", case)


if __name__ == "__main__":
    main(*sys.argv[1:])

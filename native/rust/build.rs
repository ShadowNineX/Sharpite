#[cfg(target_os = "linux")]
fn main() {
    println!("cargo:rerun-if-changed=build.rs");
    let mut bindings = bindgen::Builder::default()
        .header_contents("gtk.h", r#"
            #include <gtk/gtk.h>
            #ifdef GDK_WINDOWING_WAYLAND
            #include <gdk/gdkwayland.h>
            #endif
            #ifdef GDK_WINDOWING_X11
            #include <gdk/gdkx.h>
            #include <X11/XKBlib.h>
            #include <X11/keysym.h>
            #endif
            #include <webkit2/webkit2.h>
        "#)
        .allowlist_function("(gtk|g|gdk|cairo|webkit|jsc|soup|pango|atk)_.*|X[A-Z].*|Xkb(GetDetectableAutoRepeat|KeysymToModifiers)")
        .allowlist_type("(Gtk|G[A-Z]|Gdk|WebKit|JSC|Soup|cairo_|X[A-Z]).*")
        .allowlist_var("(G_|GTK_|GDK_|WEBKIT_|SOUP_|CAIRO_|XK_).*|KeyPress|KeyRelease|QueuedAfterReading|GrabModeAsync|BadAccess|AnyModifier|Mod[1-5]Mask|ControlMask|ShiftMask|LockMask")
        .prepend_enum_name(false)
        .derive_default(true)
        .generate_comments(false)
        .formatter(bindgen::Formatter::Prettyplease)
        .layout_tests(false);
    for name in ["gtk+-3.0", "webkit2gtk-4.1", "gdk-x11-3.0", "x11"] {
        let pkg = pkg_config::probe_library(name)
            .unwrap_or_else(|e| panic!("Expected development files for {name}: {e}"));
        for include in pkg.include_paths {
            bindings = bindings.clang_arg(format!("-I{}", include.display()));
        }
    }
    let out = std::path::PathBuf::from(std::env::var_os("OUT_DIR").unwrap());
    bindings
        .generate()
        .expect("Generate GTK bindings")
        .write_to_file(out.join("gtk.rs"))
        .expect("Write GTK bindings");
}

#[cfg(not(target_os = "linux"))]
fn main() {}

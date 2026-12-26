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
            #ifdef SHARPITE_LINUX_FIXTURES
            #include <X11/extensions/XTest.h>
            #endif
            #endif
            #include <webkit2/webkit2.h>
        "#)
        .allowlist_function("(gtk|g|gdk|cairo|webkit|jsc|soup|pango|atk)_.*|X[A-Z].*|Xkb(GetDetectableAutoRepeat|KeysymToModifiers|SetDetectableAutoRepeat|LockModifiers|GetState|GetAutoRepeatRate)")
        .allowlist_type("(Gtk|G[A-Z]|Gdk|WebKit|JSC|Soup|cairo_|X[A-Z]).*")
        .allowlist_var("(G_|GTK_|GDK_|WEBKIT_|SOUP_|CAIRO_|XK_).*|KeyPress|KeyRelease|QueuedAfterReading|GrabModeAsync|BadAccess|AnyModifier|Mod[1-5]Mask|ControlMask|ShiftMask|LockMask")
        .prepend_enum_name(false)
        .derive_default(true)
        .generate_comments(false)
        .formatter(bindgen::Formatter::Prettyplease)
        .layout_tests(false);
    if std::env::var_os("CARGO_FEATURE_LINUX_FIXTURES").is_some() {
        pkg_config::probe_library("xtst").expect("X11 fixtures require libXtst development files");
        bindings = bindings
            .clang_arg("-DSHARPITE_LINUX_FIXTURES")
            .allowlist_var(
                "KeyPressMask|KeyReleaseMask|RevertToParent|CurrentTime|Success|XkbUseCoreKbd",
            );
    }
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

#[cfg(windows)]
fn main() {
    // Use only COM interfaces present in Sharpite's SDK. The Rust bindings
    // also package a loader for a different SDK. Force the NuGet loader into
    // the link so none of those archive members are selected.
    println!("cargo:rerun-if-env-changed=NUGET_PACKAGES");
    let cache = std::env::var_os("NUGET_PACKAGES")
        .map(std::path::PathBuf::from)
        .unwrap_or_else(|| {
            std::path::PathBuf::from(std::env::var_os("USERPROFILE").unwrap())
                .join(".nuget/packages")
        });
    let arch = match std::env::var("CARGO_CFG_TARGET_ARCH").unwrap().as_str() {
        "x86" => "x86",
        "x86_64" => "x64",
        "aarch64" => "arm64",
        _ => panic!("Unsupported Windows architecture"),
    };
    let sdk = cache.join("microsoft.web.webview2/1.0.3719.77/build/native");
    let loader = sdk.join(arch).join("WebView2LoaderStatic.lib");
    let options = sdk.join("include/WebView2EnvironmentOptions.h");
    let header =
        std::fs::read_to_string(&options).expect("Restore the pinned WebView2 NuGet package first");
    let version = header
        .lines()
        .find_map(|line| line.strip_prefix("#define CORE_WEBVIEW_TARGET_PRODUCT_VERSION L\""))
        .and_then(|v| v.split('"').next())
        .expect("WebView2 target version");
    assert!(
        loader.is_file(),
        "Missing static WebView2 loader for {arch}"
    );
    println!("cargo:rerun-if-changed={}", options.display());
    println!("cargo:rerun-if-changed={}", loader.display());
    println!("cargo:rustc-env=WEBVIEW2_TARGET_VERSION={version}");
    println!("cargo:rustc-link-arg=/WHOLEARCHIVE:{}", loader.display());
}

#[cfg(not(any(target_os = "linux", windows)))]
fn main() {}

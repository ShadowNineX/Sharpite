#[cfg(target_os = "linux")]
fn main() {
    if std::env::var("CARGO_CFG_TARGET_OS").as_deref() != Ok("linux") {
        return;
    }

    let mut bindings = bindgen::Builder::default()
        .header_contents(
            "sharpite_gtk4.h",
            "#include <gtk/gtk.h>\n#include <webkit/webkit.h>\n#include <jsc/jsc.h>",
        )
        .parse_callbacks(Box::new(bindgen::CargoCallbacks::new()))
        .allowlist_function("gtk_(init_check|window_(new|set_title|set_default_size|set_child|present|destroy))")
        .allowlist_function("gdk_display_get_default")
        .allowlist_function("webkit_(network_session_new_ephemeral|web_context_(get_default|get_security_manager|register_uri_scheme)|security_manager_register_uri_scheme_as_secure)")
        .allowlist_function("webkit_(uri_scheme_request_(get_uri|get_web_view|finish|finish_error)|web_view_(get_type|get_uri|get_user_content_manager|load_uri)|user_content_manager_register_script_message_handler)")
        .allowlist_function("jsc_value_(is_string|to_string)")
        .allowlist_function("g_(object_(new|ref|ref_sink|unref)|type_(name_from_instance|class_peek_parent|register_static_simple)|signal_(connect_data|handler_disconnect))")
        .allowlist_function("g_(error_(new_literal|free)|quark_from_static_string|free|strcmp0|main_loop_(new|run|quit|unref)|source_remove|timeout_add(_seconds)?)")
        .allowlist_function("g_(input_stream_get_type|cancellable_(set_error_if_cancelled|connect|disconnect)|io_error_quark|set_error_literal)")
        .allowlist_type("G(InputStreamClass|IOErrorEnum)")
        .allowlist_var("G_IO_ERROR_FAILED")
        .prepend_enum_name(false)
        .generate_comments(false)
        .layout_tests(false);
    for package in [
        "gtk4",
        "webkitgtk-6.0",
        "javascriptcoregtk-6.0",
        "gio-2.0",
        "gobject-2.0",
        "glib-2.0",
    ] {
        let library = pkg_config::probe_library(package)
            .unwrap_or_else(|error| panic!("Expected development files for {package}: {error}"));
        for path in library.include_paths {
            bindings = bindings.clang_arg(format!("-I{}", path.display()));
        }
    }
    let out = std::path::PathBuf::from(std::env::var_os("OUT_DIR").unwrap());
    bindings
        .generate()
        .expect("Generate GTK 4 and WebKitGTK 6 probe bindings")
        .write_to_file(out.join("gtk4.rs"))
        .expect("Write GTK 4 probe bindings");
}

#[cfg(not(target_os = "linux"))]
fn main() {}

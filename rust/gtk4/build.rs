#[cfg(target_os = "linux")]
fn main() {
    if std::env::var("CARGO_CFG_TARGET_OS").as_deref() != Ok("linux") {
        return;
    }

    let mut bindings = bindgen::Builder::default()
        .header_contents(
            "sharpite_gtk4.h",
            "#include <gtk/gtk.h>\n#include <gdk-pixbuf/gdk-pixbuf.h>\n#include <webkit/webkit.h>\n#include <jsc/jsc.h>\n#include <libsoup/soup.h>",
        )
        .parse_callbacks(Box::new(bindgen::CargoCallbacks::new()))
        .allowlist_function("gtk_(init_check|widget_get_(parent|visible)|window_(new|set_title|set_default_size|set_child|present|close|destroy))")
        .allowlist_function("gtk_(widget_(set_visible|get_(width|height|display))|native_get_surface|window_(get_(title|resizable|default_size)|set_resizable|is_active|minimize|unminimize|maximize|unmaximize))")
        .allowlist_function("gtk_window_(get|set)_transient_for")
        .allowlist_function("gtk_window_(get|set)_decorated")
        .allowlist_function("gtk_window_(un)?fullscreen")
        .allowlist_function("gtk_message_dialog_new")
        .allowlist_function("gtk_(dialog_(add_button|get_widget_for_response)|button_set_(label|use_underline))")
        .allowlist_function("g_dgettext")
        .allowlist_function("gtk_(dialog_error_quark|file_dialog_(new|set_(title|modal|initial_folder|initial_name|filters|default_filter)|(open|open_multiple|save|select_folder|select_multiple_folders)(_finish)?)|file_filter_(new|get_type|set_name|add_suffix))")
        .allowlist_function("gtk_widget_(get|set)_cursor|gdk_cursor_new_from_name")
        .allowlist_function("gdk_(display_get_default|toplevel_get_state)")
        .allowlist_function("gdk_(display_get_(clipboard|default_seat)|clipboard_(read_text_(async|finish)|set_content|store_(async|finish))|content_provider_new_(typed|for_bytes|union))")
        .allowlist_function("gdk_(clipboard_(get_formats|read_(async|finish))|content_formats_get_mime_types)")
        .allowlist_function("gdk_pixbuf_(new_from_bytes|save_to_bufferv|read_pixels|get_(width|height|n_channels|rowstride|byte_length)|loader_(new_with_type|write|close|get_pixbuf))")
        .allowlist_function("g_type_from_name")
        .allowlist_function("gtk_check_version")
        .allowlist_function("gdk_(texture_(new_from_bytes|get_(width|height)|download)|memory_texture_new|toplevel_set_icon_list)")
        .allowlist_function("g_bytes_new(_take)?")
        .allowlist_function("cairo_(image_surface_(create(_for_data)?|get_(data|stride))|create|scale|set_source_surface|get_source|pattern_set_filter|paint|destroy|surface_(flush|status|destroy))")
        .allowlist_function("webkit_(network_session_(get_default|get_website_data_manager|is_ephemeral|new|new_ephemeral)|web_context_(new|get_security_manager|register_uri_scheme)|security_manager_register_uri_scheme_as_(secure|cors_enabled))")
        .allowlist_function("webkit_(network_session_get_cookie_manager|cookie_manager_set_persistent_storage)")
        .allowlist_function("webkit_(permission_request_(allow|deny)|user_media_permission_request_get_type|user_media_permission_is_for_(audio|video|display)_device)")
        .allowlist_function("webkit_(navigation_policy_decision_get_navigation_action|navigation_action_get_request|uri_request_get_uri|policy_decision_ignore|uri_scheme_request_get_http_method)")
        .allowlist_function("webkit_(uri_scheme_request_(get_uri|get_web_view|finish_with_response|finish_error)|uri_scheme_response_(new|set_(content_type|http_headers|status))|web_view_(get_type|get_context|get_network_session|get_uri|get_user_content_manager|load_uri)|user_content_manager_register_script_message_handler|website_data_manager_get_base_(data|cache)_directory)")
        .allowlist_function("webkit_(web_view_evaluate_javascript(_finish)?|user_content_manager_unregister_script_message_handler)")
        .allowlist_function("webkit_(web_view_(get_zoom_level|set_zoom_level|get_back_forward_list|go_back|go_forward|reload)|back_forward_list_get_(back|forward)_item|back_forward_list_item_get_uri)")
        .allowlist_function("webkit_(user_script_(new|unref)|user_content_manager_add_script)")
        .allowlist_function("jsc_value_(is_string|to_string(_as_bytes)?)")
        .allowlist_function("g_(object_(new|ref|ref_sink|unref)|type_(name_from_instance|class_peek_parent|register_static_simple)|signal_(connect_data|handler_disconnect))")
        .allowlist_function("g_object_(get|class_find_property)")
        .allowlist_function("g_type_check_instance_is_a")
        .allowlist_function("g_(error_(new_literal|free)|quark_from_static_string|free|strcmp0|main_loop_(new|run|quit|unref)|source_remove|timeout_add(_seconds)?)")
        .allowlist_function("g_idle_add_full")
        .allowlist_function("g_get_user_(cache|data)_dir")
        .allowlist_function("g_(input_stream_get_type|cancellable_(set_error_if_cancelled|connect|disconnect)|io_error_quark|set_error_literal)")
        .allowlist_function("g_input_stream_read_bytes_(async|finish)")
        .allowlist_function("g_(file_(new_for_(path|uri)|get_path|get_type|is_native)|filename_(from|to)_utf8|list_store_(new|append)|list_model_get_(n_items|item)|error_matches)")
        .allowlist_function("g_(memdup2|memory_input_stream_new_from_data|str_has_prefix|strchug|strchomp|strsplit|strfreev)")
        .allowlist_function("g_uri_unescape_segment")
        .allowlist_function("g_(uuid_string_random|cancellable_(new|cancel)|bytes_(get_data|unref))")
        .allowlist_function("soup_(message_headers_(new|append)|status_get_phrase)")
        .allowlist_type("G(InputStreamClass|IOErrorEnum)|WebKit(LoadEvent|PolicyDecisionType)")
        .allowlist_var("G_IO_ERROR_FAILED|G_PRIORITY_DEFAULT_IDLE|SOUP_MESSAGE_HEADERS_RESPONSE|WEBKIT_LOAD_(STARTED|COMMITTED|FINISHED)")
        .allowlist_var("WEBKIT_USER_CONTENT_INJECT_TOP_FRAME|WEBKIT_USER_SCRIPT_INJECT_AT_DOCUMENT_START")
        .allowlist_var("GDK_COLORSPACE_RGB")
        .allowlist_type("Gtk(Dialog|ResponseType)")
        .allowlist_type("GtkDialogError")
        .allowlist_var("G_IO_ERROR_CANCELLED")
        .prepend_enum_name(false)
        .generate_comments(false)
        .layout_tests(false);
    let mut probe_libraries = std::collections::HashSet::new();
    for package in [
        "gtk4",
        "gdk-pixbuf-2.0",
        "webkitgtk-6.0",
        "javascriptcoregtk-6.0",
        "gio-2.0",
        "gobject-2.0",
        "glib-2.0",
        "libsoup-3.0",
    ] {
        let mut config = pkg_config::Config::new();
        if package == "gtk4" {
            config.atleast_version("4.10");
        }
        let library = config
            .probe(package)
            .unwrap_or_else(|error| panic!("Expected development files for {package}: {error}"));
        // Cargo attaches pkg-config's rustc-link-lib directives to the library
        // target. The independent probe binary also compiles the GTK bindings.
        for name in library.libs {
            if probe_libraries.insert(name.clone()) {
                println!("cargo:rustc-link-arg-bin=sharpite-gtk4-probe=-l{name}");
            }
        }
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

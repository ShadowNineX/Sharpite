use super::super::window::{sp_chromium_mode, sp_create_window, sp_init, sp_quit};
use super::*;
use std::time::{Duration, Instant};

unsafe extern "C" fn event(_: i32, _: i32, _: *const c_char, _: *const c_char) -> i32 {
    0
}

unsafe extern "C" fn asset(
    _: i32,
    _: *const c_char,
    _: *const c_char,
    _: *const c_char,
    _: *const c_char,
    _: *mut c_void,
    _: sp_asset_reply_fn,
) {
}

unsafe extern "C" fn upload(_: i32, _: *const c_char, _: *mut c_void, _: sp_read_body_fn) -> i32 {
    0
}

struct DialogProbe {
    response: GtkResponseType,
    observed: Option<Observation>,
}

struct Observation {
    style: GtkMessageType,
    owner: *mut GtkWindow,
    modal: bool,
    has_ok: bool,
    has_cancel: bool,
    title_matches: bool,
    text_matches: bool,
    captions: [Option<Vec<u8>>; 4],
}

const TITLE: &std::ffi::CStr = c"Sharpite severity probe";
const BODY: &std::ffi::CStr = c"Message with a literal %s";

unsafe extern "C" fn inspect_and_click(data: gpointer) -> gboolean {
    let probe = &mut *data.cast::<DialogProbe>();
    let list = gtk_window_list_toplevels();
    let mut entry = list;
    let mut dialog = null_mut::<GtkWidget>();
    while !entry.is_null() {
        let candidate = (*entry).data.cast::<GtkWidget>();
        if g_type_check_instance_is_a(candidate.cast(), gtk_message_dialog_get_type()) != 0
            && gtk_widget_get_visible(candidate) != 0
        {
            dialog = candidate;
            break;
        }
        entry = (*entry).next;
    }
    g_list_free(list);
    if dialog.is_null() {
        return 1;
    }

    let mut style = GTK_MESSAGE_OTHER;
    let mut text = null_mut::<c_char>();
    g_object_get(
        dialog.cast(),
        c"message-type".as_ptr(),
        &mut style,
        c"text".as_ptr(),
        &mut text,
        null::<c_char>(),
    );
    let gtk_dialog = dialog.cast::<GtkDialog>();
    let window = dialog.cast::<GtkWindow>();
    let ok = gtk_dialog_get_widget_for_response(gtk_dialog, GTK_RESPONSE_OK);
    let cancel = gtk_dialog_get_widget_for_response(gtk_dialog, GTK_RESPONSE_CANCEL);
    probe.observed = Some(Observation {
        style,
        owner: gtk_window_get_transient_for(window),
        modal: gtk_window_get_modal(window) != 0,
        has_ok: !ok.is_null(),
        has_cancel: !cancel.is_null(),
        title_matches: g_strcmp0(gtk_window_get_title(window), TITLE.as_ptr()) == 0,
        text_matches: g_strcmp0(text, BODY.as_ptr()) == 0,
        captions: [
            GTK_RESPONSE_OK,
            GTK_RESPONSE_CANCEL,
            GTK_RESPONSE_YES,
            GTK_RESPONSE_NO,
        ]
        .map(|response| {
            let button = gtk_dialog_get_widget_for_response(gtk_dialog, response);
            if button.is_null() {
                return None;
            }
            let label = gtk_button_get_label(button.cast());
            (!label.is_null()).then(|| CStr::from_ptr(label).to_bytes().to_vec())
        }),
    });
    g_free(text.cast());
    let button = gtk_dialog_get_widget_for_response(gtk_dialog, probe.response);
    if probe.response == GTK_RESPONSE_DELETE_EVENT {
        gtk_window_close(window);
    } else if button.is_null() {
        // Unblock the nested GTK loop so the missing button can fail the test.
        gtk_dialog_response(gtk_dialog, GTK_RESPONSE_CANCEL);
    } else {
        gtk_button_clicked(button.cast());
    }
    0
}

#[test]
#[ignore = "requires an isolated X11 or Wayland desktop"]
fn message_dialog_severity_uses_native_style_owner_and_buttons() {
    assert_eq!(
        std::env::var("SHARPITE_TEST_PRIVATE_DISPLAY").as_deref(),
        Ok("1")
    );
    unsafe {
        assert_eq!(sp_chromium_mode(), 1);
        assert_eq!(sp_init(Some(event), Some(asset), Some(upload)), 1);
        assert_eq!(
            sp_create_window(
                1,
                TITLE.as_ptr(),
                260,
                180,
                c"about:blank".as_ptr(),
                null(),
                0,
                0,
                c"".as_ptr(),
                0,
            ),
            1
        );
        let owner = (*lookup(1)).window.cast::<GtkWindow>();
        assert_eq!(
            sp_message_with_severity(2, TITLE.as_ptr(), BODY.as_ptr(), 0, 0),
            -1
        );
        assert_eq!(
            sp_message_with_severity(1, TITLE.as_ptr(), BODY.as_ptr(), 2, 0),
            -1
        );
        assert_eq!(
            sp_message_with_severity(1, TITLE.as_ptr(), BODY.as_ptr(), 0, 3),
            -1
        );
        for (severity, expected_style) in [
            (0, GTK_MESSAGE_INFO),
            (1, GTK_MESSAGE_WARNING),
            (2, GTK_MESSAGE_ERROR),
        ] {
            for (confirm, response, expected_result) in [
                (0, GTK_RESPONSE_OK, 1),
                (1, GTK_RESPONSE_OK, 1),
                (1, GTK_RESPONSE_CANCEL, 0),
            ] {
                let mut probe = DialogProbe {
                    response,
                    observed: None,
                };
                let idle = g_idle_add(
                    Some(inspect_and_click),
                    (&mut probe as *mut DialogProbe).cast(),
                );
                let result =
                    sp_message_with_severity(1, TITLE.as_ptr(), BODY.as_ptr(), confirm, severity);
                let Some(observed) = probe.observed else {
                    g_source_remove(idle);
                    panic!("GTK dialog was never shown for severity {severity}");
                };
                assert_eq!(observed.style, expected_style);
                assert_eq!(observed.owner, owner);
                assert!(observed.modal && observed.title_matches && observed.text_matches);
                assert!(observed.has_ok);
                assert_eq!(observed.has_cancel, confirm == 1);
                assert_eq!(result, expected_result);
            }
        }
        check_named_buttons(owner);
        let close = g_idle_add(Some(close_owner), null_mut());
        let response = message_buttons::sp_linux_message_buttons(
            1,
            TITLE.as_ptr(),
            BODY.as_ptr(),
            0,
            0,
            null(),
            null(),
            null(),
        );
        if response == -1 {
            g_source_remove(close);
        }
        assert_eq!(response, 0, "destroying the owner must cancel the GTK dialog");
        assert!(lookup(1).is_null());
        sp_quit();
        let deadline = Instant::now() + Duration::from_secs(5);
        while !lookup(1).is_null() {
            g_main_context_iteration(null_mut(), 0);
            assert!(Instant::now() < deadline, "GTK test owner did not close");
        }
        println!(
            "PASS: GTK message styles, transient ownership, legacy responses and named buttons"
        );
    }
}

unsafe extern "C" fn close_owner(_: gpointer) -> gboolean {
    gtk_widget_destroy((*lookup(1)).window);
    0
}

unsafe fn check_named_buttons(owner: *mut GtkWindow) {
    let yes = c"Keep_this";
    let no = c"Start over";
    let cancel = c"Come back later";
    let named = [yes.as_ptr(), no.as_ptr(), cancel.as_ptr()];
    assert_eq!(
        message_buttons::sp_linux_message_buttons(
            1,
            TITLE.as_ptr(),
            BODY.as_ptr(),
            0,
            3,
            named[0],
            named[1],
            null(),
        ),
        -1
    );
    for (set, response, expected, custom, visible) in [
        (0, GTK_RESPONSE_OK, 1, false, [true, false, false, false]),
        (1, GTK_RESPONSE_CANCEL, 0, false, [true, true, false, false]),
        (2, GTK_RESPONSE_NO, 3, false, [false, false, true, true]),
        (3, GTK_RESPONSE_YES, 2, true, [false, true, true, true]),
        (3, GTK_RESPONSE_NO, 3, true, [false, true, true, true]),
        (3, GTK_RESPONSE_CANCEL, 0, true, [false, true, true, true]),
        (
            3,
            GTK_RESPONSE_DELETE_EVENT,
            0,
            true,
            [false, true, true, true],
        ),
    ] {
        let mut probe = DialogProbe {
            response,
            observed: None,
        };
        let idle = g_idle_add(
            Some(inspect_and_click),
            (&mut probe as *mut DialogProbe).cast(),
        );
        let [first, second, third] = if custom { named } else { [null(); 3] };
        let actual = message_buttons::sp_linux_message_buttons(
            1,
            TITLE.as_ptr(),
            BODY.as_ptr(),
            1,
            set,
            first,
            second,
            third,
        );
        let Some(observed) = probe.observed else {
            g_source_remove(idle);
            panic!("GTK named dialog was never shown for button set {set}");
        };
        assert_eq!(actual, expected);
        assert_eq!(observed.style, GTK_MESSAGE_WARNING);
        assert_eq!(observed.owner, owner);
        assert!(observed.modal && observed.title_matches && observed.text_matches);
        assert_eq!(observed.captions.each_ref().map(Option::is_some), visible);
        if custom {
            assert_eq!(observed.captions[1].as_deref(), Some(cancel.to_bytes()));
            assert_eq!(observed.captions[2].as_deref(), Some(yes.to_bytes()));
            assert_eq!(observed.captions[3].as_deref(), Some(no.to_bytes()));
        }
    }
}

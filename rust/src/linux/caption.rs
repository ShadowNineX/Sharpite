use super::*;

// GTK3 exposes the closability hint independently of window resizability.
#[no_mangle]
pub unsafe extern "C" fn sp_caption_button(id: i32, button: i32, value: i32) -> i32 {
    if button != 2 || !matches!(value, -1..=1) || QUITTING != 0 {
        return 0;
    }
    let window = lookup(id);
    if window.is_null() {
        return 0;
    }
    let gtk_window = (*window).window.cast::<GtkWindow>();
    if value != -1 {
        gtk_window_set_deletable(gtk_window, value);
    }
    1 + (gtk_window_get_deletable(gtk_window) != 0) as i32
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::{
        sync::atomic::{AtomicUsize, Ordering},
        time::{Duration, Instant},
    };

    static CLOSING: AtomicUsize = AtomicUsize::new(0);
    static CLOSED: AtomicUsize = AtomicUsize::new(0);

    unsafe extern "C" fn event(id: i32, kind: i32, _: *const c_char, _: *const c_char) -> i32 {
        if id == 1 {
            match kind {
                SP_CLOSING => return (CLOSING.fetch_add(1, Ordering::Relaxed) == 0) as i32,
                SP_CLOSED => {
                    CLOSED.fetch_add(1, Ordering::Relaxed);
                }
                _ => {}
            }
        }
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

    unsafe extern "C" fn upload(
        _: i32,
        _: *const c_char,
        _: *mut c_void,
        _: sp_read_body_fn,
    ) -> i32 {
        0
    }

    unsafe fn wait_until(done: impl Fn() -> bool) {
        let deadline = Instant::now() + Duration::from_secs(5);
        while !done() {
            g_main_context_iteration(null_mut(), 0);
            assert!(Instant::now() < deadline, "GTK caption fixture timed out");
            std::thread::sleep(Duration::from_millis(5));
        }
    }

    #[test]
    #[ignore = "requires an isolated X11 or Wayland desktop"]
    fn caption_close_hint_preserves_programmatic_close() {
        assert_eq!(
            std::env::var("SHARPITE_TEST_PRIVATE_DISPLAY").as_deref(),
            Ok("1")
        );
        unsafe {
            // Exercise the real GTK windows without launching a browser engine.
            assert_eq!(sp_chromium_mode(), 1);
            assert_eq!(sp_init(Some(event), Some(asset), Some(upload)), 1);
            for id in [1, 2] {
                assert_eq!(
                    sp_create_window(
                        id,
                        c"Sharpite caption probe".as_ptr(),
                        240,
                        160,
                        c"about:blank".as_ptr(),
                        null(),
                        0,
                        0,
                        c"".as_ptr(),
                        0,
                    ),
                    1
                );
                assert_eq!(sp_caption_button(id, 2, -1), 2);
            }
            let window = (*lookup(1)).window.cast::<GtkWindow>();
            for button in [0, 1, 3] {
                assert_eq!(sp_caption_button(1, button, -1), 0);
                assert_eq!(sp_caption_button(1, button, 0), 0);
            }
            assert_eq!(sp_caption_button(1, 2, -2), 0);
            assert_eq!(sp_caption_button(1, 2, 2), 0);
            assert_eq!(sp_caption_button(0, 2, -1), 0);

            assert_eq!(sp_caption_button(1, 2, 0), 1);
            assert_eq!(gtk_window_get_deletable(window), 0);
            assert_eq!(sp_caption_button(1, 2, -1), 1);
            assert_eq!(sp_caption_button(2, 2, -1), 2);
            assert_eq!(sp_caption_button(1, 2, 1), 2);
            assert_ne!(gtk_window_get_deletable(window), 0);
            assert_eq!(sp_caption_button(1, 2, 0), 1);

            sp_close(1);
            wait_until(|| CLOSING.load(Ordering::Relaxed) == 1);
            assert!(!lookup(1).is_null());
            assert_eq!(sp_caption_button(1, 2, -1), 1);
            sp_close(1);
            wait_until(|| CLOSED.load(Ordering::Relaxed) == 1);
            assert_eq!(CLOSING.load(Ordering::Relaxed), 2);
            assert!(lookup(1).is_null());
            assert_eq!(sp_caption_button(1, 2, -1), 0);

            sp_quit();
            wait_until(|| lookup(2).is_null());
            println!("PASS: GTK caption Close hint, independent windows, and cancellable programmatic close");
        }
    }
}

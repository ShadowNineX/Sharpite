//! Exercises the ABI and registered WKWebView state without moving the pointer.
use super::*;
use crate::macos::webview;
use objc2_app_kit::NSBitmapImageRep;
use std::ptr;

fn assert_same_cursor(actual: &NSCursor, expected: &NSCursor) {
    if ptr::eq(actual, expected) {
        return;
    }
    assert_eq!(actual.hotSpot(), expected.hotSpot());
    let actual = actual
        .image()
        .TIFFRepresentation()
        .expect("actual cursor bitmap");
    let expected = expected
        .image()
        .TIFFRepresentation()
        .expect("expected cursor bitmap");
    assert!(actual.isEqualToData(&expected));
}

pub(super) unsafe fn run() {
    const ID: i32 = 740;
    const PEER: i32 = 741;
    assert_eq!(sp_window_set_cursor_icon(ID, c"text".as_ptr()), 0);
    assert_eq!(sp_window_set_cursor_visible(ID, 0), 0);
    for id in [ID, PEER] {
        assert_eq!(
            webview::sp_create_window(
                id,
                c"Sharpite cursor appearance fixture".as_ptr(),
                300,
                180,
                c"about:blank".as_ptr(),
                ptr::null(),
                0,
                0,
                c"".as_ptr(),
                0,
            ),
            1
        );
        webview::sp_hide(id);
    }
    let target = entry(ID).expect("cursor appearance fixture window");
    let peer = entry(PEER).expect("cursor appearance fixture peer");
    assert!(target.cursor_appearance.preferred().is_none());
    assert!(peer.cursor_appearance.preferred().is_none());
    assert_eq!(sp_window_set_cursor_icon(ID, c"crosshair".as_ptr()), 1);
    let shape = target.cursor_appearance.preferred().expect("crosshair");
    assert_same_cursor(&shape, &NSCursor::crosshairCursor());
    assert_eq!(sp_window_set_cursor_icon(ID, c"Crosshair".as_ptr()), 0);
    assert_eq!(sp_window_set_cursor_icon(ID, c"help".as_ptr()), 0);
    assert_eq!(sp_window_set_cursor_visible(ID, 2), 0);
    assert_eq!(
        Retained::as_ptr(&target.cursor_appearance.preferred().unwrap()),
        Retained::as_ptr(&shape)
    );
    assert_eq!(sp_window_set_cursor_visible(ID, 0), 1);
    let transparent = target
        .cursor_appearance
        .preferred()
        .expect("transparent cursor");
    assert_ne!(Retained::as_ptr(&transparent), Retained::as_ptr(&shape));
    let image = transparent.image();
    assert_eq!(image.size(), NSSize::new(16., 16.));
    let data = image
        .TIFFRepresentation()
        .expect("transparent cursor bitmap");
    let pixels = NSBitmapImageRep::imageRepWithData(&data).expect("decoded cursor bitmap");
    assert!(pixels.pixelsWide() > 0 && pixels.pixelsHigh() > 0);
    for y in 0..pixels.pixelsHigh() {
        for x in 0..pixels.pixelsWide() {
            let color = pixels.colorAtX_y(x, y).expect("cursor pixel");
            assert_eq!(color.alphaComponent(), 0.);
        }
    }
    assert_eq!(sp_window_set_cursor_icon(ID, c"text".as_ptr()), 1);
    assert_eq!(
        Retained::as_ptr(&target.cursor_appearance.preferred().unwrap()),
        Retained::as_ptr(&transparent)
    );
    assert!(peer.cursor_appearance.preferred().is_none());
    assert_eq!(sp_window_set_cursor_visible(ID, 1), 1);
    assert_same_cursor(
        &target.cursor_appearance.preferred().unwrap(),
        &NSCursor::IBeamCursor(),
    );
    assert_eq!(sp_window_set_cursor_icon(ID, ptr::null()), 1);
    assert!(target.cursor_appearance.preferred().is_none());
    assert!(peer.cursor_appearance.preferred().is_none());
    webview::sp_close(ID);
    webview::sp_close(PEER);
    assert_eq!(sp_window_set_cursor_icon(ID, ptr::null()), 0);
    assert_eq!(sp_window_set_cursor_visible(ID, 1), 0);
    println!(
        "PASS: macOS cursor shape and transparent view override state, clear and peer isolation"
    );
}

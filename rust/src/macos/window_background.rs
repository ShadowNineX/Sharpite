use super::entry;
use objc2::{class, msg_send, runtime::{AnyObject, Bool}};

#[no_mangle]
pub unsafe extern "C" fn sp_window_set_background_color(id: i32, red: u8, green: u8, blue: u8, alpha: u8) -> i32 {
    let Some(window) = entry(id) else { return 0 };
    if window.window.is_null() {
        return 0;
    }
    let opaque: Bool = msg_send![window.window, isOpaque];
    if alpha != 255 && opaque.as_bool() {
        return 0;
    }
    let component = |value: u8| f64::from(value) / 255.0;
    let color: *mut AnyObject = msg_send![class!(NSColor), colorWithSRGBRed: component(red), green: component(green), blue: component(blue), alpha: component(alpha)];
    if color.is_null() {
        return 0;
    }
    let _: () = msg_send![window.window, setBackgroundColor: color];
    let actual: *mut AnyObject = msg_send![window.window, backgroundColor];
    let matches: Bool = msg_send![actual, isEqual: color];
    matches.as_bool() as i32
}

//! Per-window opt-in staged before WKWebView construction.
use super::entry;
use std::{cell::RefCell, collections::HashSet};

thread_local! {
    static ENABLED: RefCell<HashSet<i32>> = RefCell::new(HashSet::new());
}

#[no_mangle]
pub unsafe extern "C" fn sp_mac_first_mouse_prepare(id: i32) -> i32 {
    if id <= 0 || entry(id).is_some() {
        return 0;
    }
    ENABLED.with_borrow_mut(|ids| ids.insert(id) as i32)
}

#[no_mangle]
pub extern "C" fn sp_mac_first_mouse_cancel(id: i32) {
    ENABLED.with_borrow_mut(|ids| {
        ids.remove(&id);
    });
}

pub(super) fn enabled(id: i32) -> bool {
    ENABLED.with_borrow(|ids| ids.contains(&id))
}

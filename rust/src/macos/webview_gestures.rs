//! Independent, opt-in WKWebView gesture preferences applied before navigation.
use super::{entry, is_initialized, is_quitting};
use objc2::{
    class, msg_send,
    runtime::{AnyObject, Bool, Sel},
    sel, MainThreadMarker,
};
use std::{
    cell::RefCell,
    collections::{hash_map::Entry, HashMap},
};

#[derive(Clone, Copy, Eq, Hash, PartialEq)]
pub(super) enum Gesture {
    Magnification,
    SwipeNavigation,
}

impl Gesture {
    fn selectors(self) -> (Sel, Sel) {
        match self {
            Self::Magnification => (sel!(allowsMagnification), sel!(setAllowsMagnification:)),
            Self::SwipeNavigation => (
                sel!(allowsBackForwardNavigationGestures),
                sel!(setAllowsBackForwardNavigationGestures:),
            ),
        }
    }

    unsafe fn apply(self, view: *mut AnyObject, allowed: Bool) -> bool {
        let actual: Bool = match self {
            Self::Magnification => {
                let _: () = msg_send![view, setAllowsMagnification: allowed];
                msg_send![view, allowsMagnification]
            }
            Self::SwipeNavigation => {
                let _: () = msg_send![view, setAllowsBackForwardNavigationGestures: allowed];
                msg_send![view, allowsBackForwardNavigationGestures]
            }
        };
        actual.as_bool() == allowed.as_bool()
    }
}

thread_local! {
    static PREPARED: RefCell<HashMap<(i32, Gesture), bool>> = RefCell::new(HashMap::new());
}

pub(super) unsafe fn prepare(id: i32, gesture: Gesture, allowed: i32) -> i32 {
    if MainThreadMarker::new().is_none()
        || !is_initialized()
        || is_quitting()
        || id <= 0
        || !matches!(allowed, 0 | 1)
        || entry(id).is_some()
    {
        return 0;
    }
    let (getter, setter) = gesture.selectors();
    let has_getter: Bool = msg_send![class!(WKWebView), instancesRespondToSelector: getter];
    let has_setter: Bool = msg_send![class!(WKWebView), instancesRespondToSelector: setter];
    if !has_getter.as_bool() || !has_setter.as_bool() {
        return -1;
    }
    PREPARED.with_borrow_mut(|policies| match policies.entry((id, gesture)) {
        Entry::Vacant(slot) => {
            slot.insert(allowed != 0);
            1
        }
        Entry::Occupied(_) => 0,
    })
}

pub(super) fn cancel(id: i32, gesture: Gesture) {
    PREPARED.with_borrow_mut(|policies| policies.remove(&(id, gesture)));
}

pub(super) unsafe fn apply_prepared(id: i32, view: *mut AnyObject) -> bool {
    for gesture in [Gesture::Magnification, Gesture::SwipeNavigation] {
        let pending = PREPARED.with_borrow_mut(|policies| policies.remove(&(id, gesture)));
        if let Some(allowed) = pending {
            if !gesture.apply(view, Bool::new(allowed)) {
                return false;
            }
        }
    }
    true
}

#[cfg(feature = "native-probes")]
pub(super) fn is_prepared(id: i32, gesture: Gesture) -> bool {
    PREPARED.with_borrow(|policies| policies.contains_key(&(id, gesture)))
}

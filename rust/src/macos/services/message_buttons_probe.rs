use super::*;
use crate::macos::webview::{sp_close, sp_create_window, sp_show};
use std::{
    cell::RefCell,
    ptr::null_mut,
    time::{Duration, Instant},
};

unsafe extern "C" fn record(context: *mut c_void, result: i32) {
    (*context.cast::<RefCell<Vec<i32>>>())
        .borrow_mut()
        .push(result);
}

pub(in crate::macos) unsafe fn run() {
    const ID: i32 = 735;
    let title = c"Sharpite named message fixture";
    let body = c"AppKit sheet and button roles";
    let results = RefCell::new(Vec::<i32>::new());
    let context = (&results as *const RefCell<Vec<i32>>).cast_mut().cast();
    let open = |labels: *const c_char| {
        sp_mac_message_buttons(
            ID,
            title.as_ptr(),
            body.as_ptr(),
            1,
            3,
            labels,
            context,
            Some(record),
        )
    };
    let run_loop: *mut AnyObject = msg_send![class!(NSRunLoop), currentRunLoop];
    let wait = |ready: &dyn Fn() -> bool| {
        let deadline = Instant::now() + Duration::from_secs(5);
        while !ready() {
            assert!(
                Instant::now() < deadline,
                "AppKit sheet operation timed out"
            );
            let until: *mut AnyObject =
                msg_send![class!(NSDate), dateWithTimeIntervalSinceNow: 0.01f64];
            let _: () = msg_send![run_loop, runUntilDate: until];
        }
    };
    let labels = c"Keep_this\nStart over\nCome back later";
    assert_eq!(open(labels.as_ptr()), 0, "missing owner");
    assert_eq!(
        sp_create_window(
            ID,
            title.as_ptr(),
            360,
            240,
            c"about:blank".as_ptr(),
            null_mut(),
            0,
            0,
            c"".as_ptr(),
            0
        ),
        1
    );
    sp_show(ID);
    assert_eq!(open(c"Too few\nCaptions".as_ptr()), 0);

    for (chosen, role) in [(0usize, Role::Yes), (1, Role::No), (2, Role::Cancel)] {
        assert_eq!(open(labels.as_ptr()), 1);
        assert_eq!(open(labels.as_ptr()), 0, "second dialog for the same owner");
        let (owner, window, alert) = SHEETS.with_borrow(|sheets| {
            let sheet = &sheets[&ID];
            (sheet.owner.window, sheet.window, sheet._alert.clone())
        });
        wait(&|| {
            let attached: *mut AnyObject = msg_send![owner, attachedSheet];
            attached == window
        });
        assert_eq!(alert.alertStyle(), NSAlertStyle::Warning);
        let buttons: *mut AnyObject = msg_send![&*alert, buttons];
        let count: usize = msg_send![buttons, count];
        assert_eq!(count, 3);
        for (index, expected) in [
            (0usize, c"Keep_this"),
            (1, c"Start over"),
            (2, c"Come back later"),
        ] {
            let button: *mut AnyObject = msg_send![buttons, objectAtIndex: index];
            let label: *mut AnyObject = msg_send![button, title];
            let label: *const c_char = msg_send![label, UTF8String];
            assert_eq!(CStr::from_ptr(label), expected);
        }
        let button: *mut AnyObject = msg_send![buttons, objectAtIndex: chosen];
        let _: () = msg_send![button, performClick: null_mut::<AnyObject>()];
        wait(&|| !results.borrow().is_empty());
        assert_eq!(&*results.borrow(), &[role as i32]);
        results.borrow_mut().clear();
        wait(&|| {
            let attached: *mut AnyObject = msg_send![owner, attachedSheet];
            attached.is_null()
        });
        assert!(!is_open(ID));
    }

    assert_eq!(open(labels.as_ptr()), 1);
    sp_close(ID);
    wait(&|| !results.borrow().is_empty());
    assert_eq!(&*results.borrow(), &[Role::Cancel as i32]);
    assert!(!is_open(ID));
    assert_eq!(open(labels.as_ptr()), 0);
    println!("PASS: AppKit named sheets preserve roles, reject overlap and cancel with the owner");
}

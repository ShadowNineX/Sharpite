use super::*;

type EscapeCallback = unsafe extern "C" fn(i32) -> i32;
pub(super) type Callback = Option<EscapeCallback>;
const VK_ESCAPE: u32 = 0x1b;

thread_local! {
    static PENDING: RefCell<BTreeMap<i32, EscapeCallback>> = const { RefCell::new(BTreeMap::new()) };
}

#[no_mangle]
pub extern "C" fn sp_webview_escape_prepare(id: i32, callback: Callback) -> i32 {
    let Some(callback) = callback else { return 0 };
    if id <= 0 || window(id).is_some() {
        return 0;
    }
    PENDING.with_borrow_mut(|pending| {
        let std::collections::btree_map::Entry::Vacant(slot) = pending.entry(id) else {
            return 0;
        };
        slot.insert(callback);
        1
    })
}

#[no_mangle]
pub extern "C" fn sp_webview_escape_cancel(id: i32) {
    take(id);
}

pub(super) fn take(id: i32) -> Callback {
    PENDING.with_borrow_mut(|pending| pending.remove(&id))
}

fn is_dismiss_key(event: COREWEBVIEW2_KEY_EVENT_KIND, key: u32, was_down: bool, alt: bool) -> bool {
    event == COREWEBVIEW2_KEY_EVENT_KIND_KEY_DOWN && key == VK_ESCAPE && !was_down && !alt
}

pub(super) unsafe fn register(
    w: &Rc<Window>,
    controller: &ICoreWebView2Controller,
) -> Result<Option<i64>> {
    let Some(request) = w.escape else {
        return Ok(None);
    };
    let target = Rc::downgrade(w);
    let handler = wv::AcceleratorKeyPressedEventHandler::create(Box::new(move |_sender, args| {
        let (Some(w), Some(args)) = (target.upgrade().filter(|w| w.active()), args) else {
            return Ok(());
        };
        let mut event = COREWEBVIEW2_KEY_EVENT_KIND::default();
        let mut key = 0;
        let mut status = COREWEBVIEW2_PHYSICAL_KEY_STATUS::default();
        args.KeyEventKind(&mut event)?;
        args.VirtualKey(&mut key)?;
        if event != COREWEBVIEW2_KEY_EVENT_KIND_KEY_DOWN || key != VK_ESCAPE {
            return Ok(());
        }
        args.PhysicalKeyStatus(&mut status)?;
        if is_dismiss_key(
            event,
            key,
            status.WasKeyDown.as_bool(),
            status.IsMenuKeyDown.as_bool(),
        ) && request(w.id) != 0
        {
            args.SetHandled(true)?;
        }
        Ok(())
    }));
    let mut token = 0;
    controller.add_AcceleratorKeyPressed(&handler, &mut token)?;
    Ok(Some(token))
}

#[cfg(test)]
mod tests {
    use super::*;

    unsafe extern "C" fn fixture_callback(_id: i32) -> i32 {
        1
    }

    #[test]
    fn consumes_or_cancels_staged_callbacks_once() {
        assert_eq!(sp_webview_escape_prepare(0, Some(fixture_callback)), 0);
        assert_eq!(sp_webview_escape_prepare(1, None), 0);
        assert_eq!(sp_webview_escape_prepare(1, Some(fixture_callback)), 1);
        assert_eq!(sp_webview_escape_prepare(1, Some(fixture_callback)), 0);
        assert!(take(1).is_some());
        assert!(take(1).is_none());
        assert_eq!(sp_webview_escape_prepare(1, Some(fixture_callback)), 1);
        sp_webview_escape_cancel(1);
        sp_webview_escape_cancel(1);
        assert!(take(1).is_none());
    }

    #[test]
    fn dismisses_only_an_initial_unmodified_escape_keydown() {
        let down = COREWEBVIEW2_KEY_EVENT_KIND_KEY_DOWN;
        assert!(is_dismiss_key(down, VK_ESCAPE, false, false));
        assert!(!is_dismiss_key(down, VK_ESCAPE, true, false));
        assert!(!is_dismiss_key(down, VK_ESCAPE, false, true));
        assert!(!is_dismiss_key(down, 0x0d, false, false));
        assert!(!is_dismiss_key(
            COREWEBVIEW2_KEY_EVENT_KIND_KEY_UP,
            VK_ESCAPE,
            false,
            false
        ));
        assert!(!is_dismiss_key(
            COREWEBVIEW2_KEY_EVENT_KIND_SYSTEM_KEY_DOWN,
            VK_ESCAPE,
            false,
            false
        ));
    }
}

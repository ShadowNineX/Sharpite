//! STA-only DevTools transport for the isolated file-drop fixture.
use super::*;

type Reply = extern "C" fn(i32, i32, *const c_char);

thread_local! {
    static DRAG_LISTENER: RefCell<Option<(ICoreWebView2DevToolsProtocolEventReceiver, i64)>> = const { RefCell::new(None) };
}

fn fixture_web(hwnd: isize) -> Option<ICoreWebView2> {
    WINDOWS.with_borrow(|windows| {
        windows
            .values()
            .find(|window| window.hwnd.0 as isize == hwnd)
            .and_then(|window| window.web())
    })
}

fn send(reply: Reply, id: i32, result: Result<String>) {
    let response = result.and_then(|json| CString::new(json).map_err(|_| E_INVALIDARG.into()));
    match response {
        Ok(json) => reply(id, 0, json.as_ptr()),
        Err(error) => reply(id, error.code().0, std::ptr::null()),
    }
}

#[no_mangle]
pub unsafe extern "C" fn sp_fixture_devtools_call(
    hwnd: isize,
    id: i32,
    method: PCWSTR,
    params: PCWSTR,
    reply: Reply,
) -> i32 {
    let Some(web) = fixture_web(hwnd) else {
        return E_INVALIDARG.0;
    };
    let completed =
        wv::CallDevToolsProtocolMethodCompletedHandler::create(Box::new(move |status, json| {
            send(reply, id, status.map(|()| json));
            Ok(())
        }));
    web.CallDevToolsProtocolMethod(method, params, &completed)
        .err()
        .map_or(0, |error| error.code().0)
}

#[no_mangle]
pub unsafe extern "C" fn sp_fixture_devtools_listen(hwnd: isize, reply: Reply) -> i32 {
    let Some(web) = fixture_web(hwnd) else {
        return E_INVALIDARG.0;
    };
    if DRAG_LISTENER.with_borrow(Option::is_some) {
        return E_UNEXPECTED.0;
    }
    let result = web
        .GetDevToolsProtocolEventReceiver(windows::core::w!("Input.dragIntercepted"))
        .and_then(|receiver| {
            let handler =
                wv::DevToolsProtocolEventReceivedEventHandler::create(Box::new(move |_, args| {
                    let result = args
                        .ok_or_else(|| E_POINTER.into())
                        .and_then(|args| string(|value| args.ParameterObjectAsJson(value)));
                    send(reply, 0, result);
                    Ok(())
                }));
            let mut token = 0;
            receiver.add_DevToolsProtocolEventReceived(&handler, &mut token)?;
            DRAG_LISTENER.with_borrow_mut(|listener| *listener = Some((receiver, token)));
            Ok(())
        });
    result.err().map_or(0, |error| error.code().0)
}

#[no_mangle]
pub unsafe extern "C" fn sp_fixture_devtools_stop() {
    if let Some((receiver, token)) = DRAG_LISTENER.with_borrow_mut(Option::take) {
        let _ = receiver.remove_DevToolsProtocolEventReceived(token);
    }
}

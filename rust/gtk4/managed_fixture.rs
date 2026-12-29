//! Imports needed to run a restricted managed startup fixture.
use crate::abi::{sp_asset_cancel_fn, sp_asset_request_fn, SP_ABI_VERSION};
use std::ffi::c_char;

#[no_mangle]
pub extern "C" fn sp_abi_version() -> i32 {
    SP_ABI_VERSION
}

#[no_mangle]
pub unsafe extern "C" fn sp_asset_middleware(
    request: sp_asset_request_fn,
    cancel: sp_asset_cancel_fn,
    enabled: i32,
    names: *const c_char,
) {
    // Managed startup calls this import even with asset interception disabled.
    // This fixture must abort if it ever requests options the host cannot serve.
    assert!(
        request.is_none() && cancel.is_none() && enabled == 0 && !names.is_null() && *names == 0,
        "The GTK4 managed fixture requires default asset handling."
    );
}

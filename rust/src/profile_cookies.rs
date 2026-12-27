use std::ffi::c_char;

pub(crate) const E_FAIL: i32 = 0x80004005u32 as i32;

// Strings are borrowed for a call or an individual reply. A null record ends a reply.
pub(crate) type Reply = unsafe extern "C" fn(i64, *const Cookie, i32) -> i32;

#[repr(C)]
pub(crate) struct Cookie {
    pub(crate) name: *const c_char,
    pub(crate) value: *const c_char,
    pub(crate) domain: *const c_char,
    pub(crate) path: *const c_char,
    pub(crate) expires: i64,
    pub(crate) secure: i32,
    pub(crate) http_only: i32,
    pub(crate) same_site: i32,
}

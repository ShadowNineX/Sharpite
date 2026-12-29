use std::ptr;
use windows_sys::{
    w,
    Win32::{
        Foundation::ERROR_SUCCESS,
        System::Registry::{RegGetValueW, HKEY, RRF_NOEXPAND, RRF_RT_REG_SZ, RRF_ZEROONFAILURE},
    },
};

pub(crate) type Version = [u16; 4];

pub(crate) fn parse_version(text: &[u16]) -> Option<Version> {
    let mut result = [0; 4];
    let mut next = 0;
    let mut positive = false;
    for (index, component) in result.iter_mut().enumerate() {
        let start = next;
        let mut number = 0u32;
        while let Some(&digit) = text.get(next) {
            if !(b'0' as u16..=b'9' as u16).contains(&digit) {
                break;
            }
            number = number * 10 + u32::from(digit - b'0' as u16);
            if number > u16::MAX as u32 {
                return None;
            }
            next += 1;
        }
        if next == start {
            return None;
        }
        *component = number as u16;
        positive |= number != 0;
        if index == 3 {
            return (positive && next == text.len()).then_some(result);
        }
        if text.get(next) != Some(&(b'.' as u16)) {
            return None;
        }
        next += 1;
    }
    None
}

pub(crate) fn at_least(text: &[u16], minimum: &Version) -> bool {
    parse_version(text).is_some_and(|installed| installed >= *minimum)
}
pub(crate) unsafe fn meets_registration(root: HKEY, view: u32, minimum: &Version) -> bool {
    let mut value = [0u16; 64];
    let mut size = std::mem::size_of_val(&value) as u32;
    let status = RegGetValueW(
        root,
        w!("Software\\Microsoft\\EdgeUpdate\\Clients\\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}"),
        w!("pv"),
        RRF_RT_REG_SZ | RRF_NOEXPAND | RRF_ZEROONFAILURE | view,
        ptr::null_mut(),
        value.as_mut_ptr().cast(),
        &mut size,
    );
    if status != ERROR_SUCCESS {
        return false;
    }
    let end = value.iter().position(|&ch| ch == 0).unwrap_or(value.len());
    at_least(&value[..end], minimum)
}

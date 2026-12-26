//! Integration with the actual GDK display. The compositor owns all Wayland
//! input, while X11 uses passive grabs only on a native X server.
use super::*;
use std::ffi::{CStr, CString};
use std::ptr::null;
mod portal;
mod wayland;
mod x11;
pub(super) use portal::*;
pub(super) use wayland::*;
pub(super) use x11::*;

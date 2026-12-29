//! PNG icons for native toplevel windows.
use crate::gtk::*;
use std::{
    ffi::{c_char, c_void, CStr, OsStr},
    fs::File,
    io::Read,
    os::unix::ffi::OsStrExt,
    path::Path,
    ptr::{null_mut, NonNull},
};

const MAX_FILE_BYTES: usize = 16 * 1024 * 1024;
const MAX_EDGE: u32 = 4096;
const X11_FALLBACK_EDGE: usize = 240;

// gdk_texture_download uses Cairo ARGB32, in native byte order.
const NATIVE_ARGB32: GdkMemoryFormat = if cfg!(target_endian = "little") {
    GDK_MEMORY_B8G8R8A8_PREMULTIPLIED
} else {
    GDK_MEMORY_A8R8G8B8_PREMULTIPLIED
};

pub(super) struct Texture(NonNull<GdkTexture>);

#[derive(Clone, Copy)]
pub(super) enum Backend {
    X11,
    Wayland,
}

impl Texture {
    pub(super) fn from_png(bytes: &[u8]) -> Option<Self> {
        if bytes.len() > MAX_FILE_BYTES || !bytes.starts_with(b"\x89PNG\r\n\x1a\n\0\0\0\x0dIHDR") {
            return None;
        }
        let dimensions = bytes.get(16..24)?;
        let width = u32::from_be_bytes(dimensions[..4].try_into().ok()?);
        let height = u32::from_be_bytes(dimensions[4..].try_into().ok()?);
        if !(1..=MAX_EDGE).contains(&width) || !(1..=MAX_EDGE).contains(&height) {
            return None;
        }
        unsafe {
            let input = g_bytes_new(bytes.as_ptr().cast(), bytes.len() as gsize);
            let texture = NonNull::new(gdk_texture_new_from_bytes(input, null_mut()));
            g_bytes_unref(input);
            texture.map(Self)
        }
    }

    pub(super) fn from_file(path: &CStr) -> Option<Self> {
        let path = Path::new(OsStr::from_bytes(path.to_bytes()));
        if !path.is_absolute() || !path.extension()?.as_bytes().eq_ignore_ascii_case(b"png") {
            return None;
        }
        let file = File::open(path).ok()?;
        if !file.metadata().ok()?.is_file() {
            return None;
        }
        let mut bytes = Vec::new();
        file.take(MAX_FILE_BYTES as u64 + 1)
            .read_to_end(&mut bytes)
            .ok()?;
        Self::from_png(&bytes)
    }

    fn for_wayland(&self) -> Option<Self> {
        unsafe {
            let texture = self.0.as_ptr();
            let width = gdk_texture_get_width(texture) as usize;
            let height = gdk_texture_get_height(texture) as usize;
            if width == height {
                g_object_ref(texture.cast());
                return Some(Self(self.0));
            }

            // xdg-toplevel-icon-v1 requires a square shared-memory buffer.
            // Center the original pixels and leave transparent space around them.
            let edge = width.max(height);
            let stride = edge * 4;
            let mut pixels = vec![0; width * height * 4];
            gdk_texture_download(texture, pixels.as_mut_ptr(), (width * 4) as gsize);
            let mut square = vec![0; edge * stride];
            let left = (edge - width) / 2 * 4;
            let top = (edge - height) / 2;
            for (row, pixels) in pixels.chunks_exact(width * 4).enumerate() {
                let offset = (row + top) * stride + left;
                square[offset..offset + pixels.len()].copy_from_slice(pixels);
            }
            let bytes = g_bytes_new(square.as_ptr().cast(), square.len() as gsize);
            let result = NonNull::new(gdk_memory_texture_new(
                edge as i32,
                edge as i32,
                NATIVE_ARGB32,
                bytes,
                stride as gsize,
            ));
            g_bytes_unref(bytes);
            result.map(Self)
        }
    }

    fn x11_fallback(&self) -> Option<Self> {
        unsafe {
            let texture = self.0.as_ptr();
            let width = gdk_texture_get_width(texture) as usize;
            let height = gdk_texture_get_height(texture) as usize;
            if width * height <= X11_FALLBACK_EDGE * X11_FALLBACK_EDGE {
                return None;
            }

            // GTK stops writing _NET_WM_ICON when an image exceeds the X
            // request budget. Include a smaller first candidate for the WM.
            let edge = width.max(height);
            let scaled_width = (width * X11_FALLBACK_EDGE / edge).max(1) as i32;
            let scaled_height = (height * X11_FALLBACK_EDGE / edge).max(1) as i32;
            let mut pixels = vec![0; width * height * 4];
            gdk_texture_download(texture, pixels.as_mut_ptr(), (width * 4) as gsize);
            let source = cairo_image_surface_create_for_data(
                pixels.as_mut_ptr(),
                CAIRO_FORMAT_ARGB32,
                width as i32,
                height as i32,
                (width * 4) as i32,
            );
            let scaled =
                cairo_image_surface_create(CAIRO_FORMAT_ARGB32, scaled_width, scaled_height);
            let result = if cairo_surface_status(source) == CAIRO_STATUS_SUCCESS
                && cairo_surface_status(scaled) == CAIRO_STATUS_SUCCESS
            {
                let context = cairo_create(scaled);
                cairo_scale(
                    context,
                    f64::from(scaled_width) / width as f64,
                    f64::from(scaled_height) / height as f64,
                );
                cairo_set_source_surface(context, source, 0.0, 0.0);
                cairo_pattern_set_filter(cairo_get_source(context), CAIRO_FILTER_BEST);
                cairo_paint(context);
                cairo_destroy(context);
                cairo_surface_flush(scaled);
                let stride = cairo_image_surface_get_stride(scaled) as gsize;
                let bytes = g_bytes_new(
                    cairo_image_surface_get_data(scaled).cast(),
                    stride * scaled_height as gsize,
                );
                let resized = NonNull::new(gdk_memory_texture_new(
                    scaled_width,
                    scaled_height,
                    NATIVE_ARGB32,
                    bytes,
                    stride,
                ));
                g_bytes_unref(bytes);
                resized.map(Self)
            } else {
                None
            };
            cairo_surface_destroy(source);
            cairo_surface_destroy(scaled);
            result
        }
    }
}

impl Drop for Texture {
    fn drop(&mut self) {
        unsafe { g_object_unref(self.0.as_ptr().cast()) };
    }
}

pub(super) unsafe fn backend(display: *mut GdkDisplay) -> Option<Backend> {
    if display.is_null() {
        return None;
    }
    match CStr::from_ptr(g_type_name_from_instance(display.cast())).to_bytes() {
        b"GdkX11Display" => Some(Backend::X11),
        b"GdkWaylandDisplay" if gtk_check_version(4, 20, 0).is_null() => {
            // The generic GTK4 build can also run with a GDK built without
            // Wayland. Resolve the backend-specific symbol only on Wayland.
            let query = dlsym(null_mut(), c"gdk_wayland_display_query_registry".as_ptr());
            if query.is_null() {
                return None;
            }
            let query: unsafe extern "C" fn(*mut GdkDisplay, *const c_char) -> gboolean =
                std::mem::transmute(query);
            (query(display, c"xdg_toplevel_icon_manager_v1".as_ptr()) != 0)
                .then_some(Backend::Wayland)
        }
        _ => None,
    }
}

unsafe extern "C" {
    fn dlsym(handle: *mut c_void, symbol: *const c_char) -> *mut c_void;
}

pub(super) unsafe fn apply(toplevel: *mut GdkToplevel, backend: Backend, icon: Option<&Texture>) {
    if toplevel.is_null() {
        return;
    }
    let mut original = icon.map(|icon| GList {
        data: icon.0.as_ptr().cast(),
        next: null_mut(),
        prev: null_mut(),
    });
    let adjusted = match (backend, icon) {
        (Backend::Wayland, Some(icon)) => icon.for_wayland(),
        (Backend::X11, Some(icon)) => icon.x11_fallback(),
        (_, None) => None,
    };
    let next = match backend {
        Backend::X11 => original.as_mut().map_or(null_mut(), std::ptr::from_mut),
        Backend::Wayland => null_mut(),
    };
    let mut first = adjusted.as_ref().map(|icon| GList {
        data: icon.0.as_ptr().cast(),
        next,
        prev: null_mut(),
    });
    let list = first.as_mut().map_or(next, std::ptr::from_mut);
    if !next.is_null() && first.is_some() {
        (*next).prev = list;
    }
    gdk_toplevel_set_icon_list(toplevel, list);
}

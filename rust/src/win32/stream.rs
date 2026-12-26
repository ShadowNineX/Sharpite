//! WebView2 reads response bodies on background threads. Each COM stream has
//! a private cursor. Clones share the host context and close it exactly once.
use super::*;
use std::ptr::NonNull;
use std::sync::{Arc, Mutex};
use windows::Win32::System::Com::*;

pub(super) struct Body(pub sp_asset_stream);

// The managed stream ABI permits simultaneous reads at explicit offsets;
// its last reference may be released by a WebView2 background thread.
unsafe impl Send for Body {}
unsafe impl Sync for Body {}

impl Drop for Body {
    fn drop(&mut self) {
        if let Some(close) = self.0.close {
            unsafe { close(self.0.ctx) }
        }
    }
}

#[windows_core::implement(IStream)]
struct Stream {
    body: Arc<Body>,
    position: Mutex<i64>,
}

pub(super) fn open(body: Body) -> IStream {
    Stream {
        body: Arc::new(body),
        position: Mutex::new(0),
    }
    .into()
}

// The generated COM traits require safe method signatures. Keep raw access
// inside private unsafe functions with the caller's IStream contract.
//
// SAFETY: A non-null output slot must point to writable storage for one T.
unsafe fn write_optional<T>(slot: *mut T, value: T) {
    if !slot.is_null() {
        slot.write(value);
    }
}

impl Stream {
    // SAFETY: COM supplies a buffer for length bytes and an optional count slot.
    unsafe fn read_body(&self, bytes: *mut c_void, length: u32, count: *mut u32) -> HRESULT {
        write_optional(count, 0);
        if bytes.is_null() && length != 0 {
            return STG_E_INVALIDPOINTER;
        }
        let mut cursor = self.position.lock().unwrap_or_else(|e| e.into_inner());
        let mut total = 0;
        let body = &self.body.0;
        while total < length && *cursor < body.length {
            let remaining = body.length - *cursor;
            let request = i64::from(length - total).min(65536).min(remaining) as i32;
            let Some(read) = body.read else {
                return STG_E_READFAULT;
            };
            let n = read(body.ctx, *cursor, bytes.byte_add(total as usize), request);
            if n <= 0 || n > request {
                return STG_E_READFAULT;
            }
            total += n as u32;
            *cursor += i64::from(n);
            write_optional(count, total);
        }
        if total == length {
            S_OK
        } else {
            S_FALSE
        }
    }
}

#[allow(non_snake_case)]
impl ISequentialStream_Impl for Stream_Impl {
    fn Read(&self, bytes: *mut c_void, length: u32, count: *mut u32) -> HRESULT {
        // SAFETY: Only the generated ISequentialStream vtable exposes this private type.
        unsafe { self.read_body(bytes, length, count) }
    }

    fn Write(&self, _: *const c_void, _: u32, _: *mut u32) -> HRESULT {
        STG_E_ACCESSDENIED
    }
}

#[allow(non_snake_case)]
impl IStream_Impl for Stream_Impl {
    fn Seek(&self, delta: i64, origin: STREAM_SEEK, position: *mut u64) -> Result<()> {
        let mut cursor = self.position.lock().unwrap_or_else(|e| e.into_inner());
        let base = match origin {
            STREAM_SEEK_SET => 0,
            STREAM_SEEK_CUR => *cursor,
            STREAM_SEEK_END => self.body.0.length,
            _ => return Err(STG_E_INVALIDFUNCTION.into()),
        };
        *cursor = base
            .checked_add(delta)
            .filter(|x| *x >= 0)
            .ok_or(STG_E_INVALIDFUNCTION)?;
        if let Some(output) = NonNull::new(position) {
            // SAFETY: IStream::Seek requires a writable slot when provided.
            unsafe { output.write(*cursor as u64) };
        }
        Ok(())
    }

    fn Stat(&self, info: *mut STATSTG, _: &STATFLAG) -> Result<()> {
        let output = NonNull::new(info).ok_or(STG_E_INVALIDPOINTER)?;
        // SAFETY: IStream::Stat requires a writable STATSTG output slot.
        unsafe {
            output.write(STATSTG {
                r#type: STGTY_STREAM.0 as u32,
                cbSize: self.body.0.length as u64,
                grfMode: STGM_READ,
                ..Default::default()
            });
        }
        Ok(())
    }

    fn Clone(&self) -> Result<IStream> {
        Ok(Stream {
            body: self.body.clone(),
            position: Mutex::new(*self.position.lock().unwrap_or_else(|e| e.into_inner())),
        }
        .into())
    }

    fn SetSize(&self, _: u64) -> Result<()> {
        Err(STG_E_ACCESSDENIED.into())
    }
    fn CopyTo(
        &self,
        _: windows_core::Ref<IStream>,
        _: u64,
        _: *mut u64,
        _: *mut u64,
    ) -> Result<()> {
        Err(E_NOTIMPL.into())
    }
    fn Commit(&self, _: &STGC) -> Result<()> {
        Err(E_NOTIMPL.into())
    }
    fn Revert(&self) -> Result<()> {
        Err(E_NOTIMPL.into())
    }
    fn LockRegion(&self, _: u64, _: u64, _: &LOCKTYPE) -> Result<()> {
        Err(STG_E_INVALIDFUNCTION.into())
    }
    fn UnlockRegion(&self, _: u64, _: u64, _: u32) -> Result<()> {
        Err(STG_E_INVALIDFUNCTION.into())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::ptr::null_mut;
    unsafe extern "C" fn read(_: *mut c_void, offset: i64, p: *mut c_void, n: i32) -> i32 {
        assert!(n > 0);
        *p.cast::<u8>() = offset as u8;
        1
    }
    unsafe extern "C" fn close(ctx: *mut c_void) {
        *ctx.cast::<i32>() += 1;
    }

    #[test]
    fn short_response_never_requests_past_the_end_and_reports_partial_failure() {
        unsafe extern "C" fn read_once(_: *mut c_void, offset: i64, p: *mut c_void, n: i32) -> i32 {
            if offset != 0 || n != 2 {
                return -1;
            }
            *p.cast::<u8>() = 42;
            1
        }
        let s = open(Body(sp_asset_stream {
            ctx: null_mut(),
            length: 2,
            read: Some(read_once),
            close: None,
            cancel: None,
        }));
        let mut bytes = [0u8; 8];
        let mut count = 99;
        unsafe {
            assert_eq!(
                s.Read(bytes.as_mut_ptr().cast(), 8, Some(&mut count)),
                STG_E_READFAULT
            );
            assert_eq!(count, 1);
            assert_eq!(bytes[0], 42);
            let mut cursor = 0;
            s.Seek(0, STREAM_SEEK_CUR, Some(&mut cursor)).unwrap();
            assert_eq!(cursor, 1);
            let mut info = STATSTG::default();
            s.Stat(&mut info, STATFLAG_NONAME).unwrap();
            assert_eq!(info.cbSize, 2);
        }
    }

    #[test]
    fn clone_has_its_own_cursor_and_retains_body_until_final_release() {
        let mut releases = 0i32;
        let s = open(Body(sp_asset_stream {
            ctx: (&mut releases as *mut i32).cast(),
            length: 4,
            read: Some(read),
            close: Some(close),
            cancel: None,
        }));
        unsafe {
            s.Seek(2, STREAM_SEEK_SET, None).unwrap();
            let other = s.Clone().unwrap();
            s.Seek(2, STREAM_SEEK_CUR, None).unwrap();
            assert!(s.Seek(i64::MAX, STREAM_SEEK_CUR, None).is_err());
            assert!(s.Seek(-5, STREAM_SEEK_END, None).is_err());
            drop(s);
            assert_eq!(releases, 0);
            let mut bytes = [0u8; 4];
            let mut count = 0;
            assert_eq!(
                other.Read(bytes.as_mut_ptr().cast(), 4, Some(&mut count)),
                S_FALSE
            );
            assert_eq!(count, 2);
            assert_eq!(bytes, [2, 3, 0, 0]);
            assert_eq!(other.Read(null_mut(), 1, None), STG_E_INVALIDPOINTER);
            drop(other);
            assert_eq!(releases, 1);
        }
    }
}

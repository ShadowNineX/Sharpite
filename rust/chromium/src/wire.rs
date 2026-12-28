//! Little-endian BrowserPacket framing. Only the browser process owns the
//! host pipes. Renderer messages are delivered through CEF.
use std::collections::VecDeque;
use std::io::{self, Read, Write};
use std::sync::{Condvar, Mutex};
use std::thread::{self, JoinHandle};

pub const READY: i32 = 3;
pub const MESSAGE: i32 = 4;
pub const COMMITTED: i32 = 11;
pub const FAILED: i32 = 12;
pub const PROVISIONAL: i32 = 13;
pub const LOST: i32 = 19;
pub const DOCUMENT_TITLE_CHANGED: i32 = 30;
pub const OPEN: i32 = 100;
pub const ASSET: i32 = 101;
pub const RESIZE: i32 = 102;
pub const CLOSE: i32 = 103;
pub const SEND: i32 = 104;
pub const RELOAD: i32 = 105;
pub const ZOOM: i32 = 106;
pub const BACK: i32 = 107;
pub const FORWARD: i32 = 108;
pub const PRINT: i32 = 109;
pub const INSPECT: i32 = 110;
pub const CLEAR: i32 = 111;
pub const HISTORY: i32 = 112;
pub const FATAL: i32 = 113;
pub const FINALIZING: i32 = 114;
pub const PAINT: i32 = 115;
pub const INPUT: i32 = 116;
pub const CURSOR: i32 = 117;
pub const UPLOAD: i32 = 118;
pub const FILE_ASSET: i32 = 119;
pub const ASSET_BODY_READ: i32 = 120;
pub const ASSET_BODY_RELEASE: i32 = 121;
pub const ASSET_MIDDLEWARE: i32 = 122;
pub const ASSET_MIDDLEWARE_CANCEL: i32 = 123;
pub const NAVIGATE: i32 = 124;
pub const OPEN_WITHOUT_JAVASCRIPT: i32 = 125;

// Optional events are enabled per browser by the Open packet's number field.
pub const OPEN_REPORT_DOCUMENT_TITLES: i32 = 1;

const MAX_TEXT: usize = 4 * 1024 * 1024;
const MAX_DATA: usize = 64 * 1024 * 1024;

#[derive(Default, Debug, PartialEq)]
pub struct Frame {
    pub kind: i32,
    pub window: i32,
    pub number: i32,
    pub text: String,
    pub data: Vec<u8>,
}

impl Frame {
    pub fn read(reader: &mut impl Read) -> io::Result<Self> {
        let mut header = [0; 20];
        reader.read_exact(&mut header)?;
        let mut fields = header
            .chunks_exact(4)
            .map(|p| i32::from_le_bytes(p.try_into().unwrap()));
        let mut next = || fields.next().unwrap();
        let (kind, window, number) = (next(), next(), next());
        let (a, b) = (next() as usize, next() as usize);
        if a > MAX_TEXT || b > MAX_DATA {
            return Err(io::ErrorKind::InvalidData.into());
        }
        let mut text = vec![0; a];
        let mut data = vec![0; b];
        reader.read_exact(&mut text)?;
        reader.read_exact(&mut data)?;
        let text = String::from_utf8(text).map_err(|_| io::ErrorKind::InvalidData)?;
        Ok(Self {
            kind,
            window,
            number,
            text,
            data,
        })
    }

    fn write(&self, out: &mut impl Write) -> io::Result<()> {
        for field in [
            self.kind,
            self.window,
            self.number,
            self.text.len() as i32,
            self.data.len() as i32,
        ] {
            out.write_all(&field.to_le_bytes())?;
        }
        out.write_all(self.text.as_bytes())?;
        out.write_all(&self.data)?;
        out.flush()
    }

    fn size(&self) -> usize {
        self.text.len() + self.data.len()
    }
}

struct Queue {
    frames: VecDeque<Frame>,
    size: usize,
    threaded: bool,
    done: bool,
}
static QUEUE: Mutex<Queue> = Mutex::new(Queue {
    frames: VecDeque::new(),
    size: 0,
    threaded: false,
    done: false,
});
static CHANGED: Condvar = Condvar::new();

#[cfg(test)]
thread_local! {
    pub static SENT: std::cell::RefCell<Vec<Frame>> = const { std::cell::RefCell::new(Vec::new()) };
}

pub fn emit(kind: i32, window: i32, text: &str, data: Vec<u8>, number: i32) -> bool {
    if text.len() > MAX_TEXT || data.len() > MAX_DATA {
        return false;
    }
    let frame = Frame {
        kind,
        window,
        number,
        text: text.into(),
        data,
    };
    #[cfg(test)]
    {
        SENT.with_borrow_mut(|out| out.push(frame));
        true
    }
    #[cfg(not(test))]
    send(frame)
}

#[cfg_attr(test, allow(dead_code))]
fn send(frame: Frame) -> bool {
    let mut q = QUEUE.lock().unwrap();
    if !q.threaded {
        return frame.write(&mut io::stdout().lock()).is_ok();
    }
    // Never block a paint callback. Non-droppable control messages have a
    // separate high-water mark to ensure room for shutdown and asset traffic.
    if frame.kind == PAINT {
        if q.frames.len() >= 32 || q.size + frame.size() > MAX_DATA {
            return false;
        }
    } else {
        q = CHANGED
            .wait_while(q, |q| {
                !q.done && (q.frames.len() >= 256 || q.size >= 96 * 1024 * 1024)
            })
            .unwrap();
    }
    if q.done {
        return false;
    }
    q.size += frame.size();
    q.frames.push_back(frame);
    CHANGED.notify_all();
    true
}

pub fn signal(kind: i32, id: i32, text: &str) {
    emit(kind, id, text, Vec::new(), 0);
}

pub struct Output(Option<JoinHandle<()>>);
impl Output {
    pub fn start(threaded: bool) -> Self {
        QUEUE.lock().unwrap().threaded = threaded;
        Self(threaded.then(|| {
            thread::spawn(|| loop {
                let q = QUEUE.lock().unwrap();
                let mut q = CHANGED
                    .wait_while(q, |q| !q.done && q.frames.is_empty())
                    .unwrap();
                let Some(frame) = q.frames.pop_front() else {
                    break;
                };
                q.size -= frame.size();
                CHANGED.notify_all();
                drop(q);
                if frame.write(&mut io::stdout().lock()).is_err() {
                    QUEUE.lock().unwrap().done = true;
                    CHANGED.notify_all();
                    break;
                }
            })
        }))
    }
}
impl Drop for Output {
    fn drop(&mut self) {
        if let Some(thread) = self.0.take() {
            QUEUE.lock().unwrap().done = true;
            CHANGED.notify_all();
            let _ = thread.join();
        }
    }
}

#[test]
fn rejects_invalid_lengths_and_preserves_binary_data() {
    let frame = Frame {
        kind: ASSET,
        window: 37,
        number: -1,
        text: "Grüße".into(),
        data: vec![0, 10, 13, 255],
    };
    let mut encoded = Vec::new();
    frame.write(&mut encoded).unwrap();
    assert_eq!(frame, Frame::read(&mut &encoded[..]).unwrap());
    assert!(Frame::read(&mut &encoded[..encoded.len() - 1]).is_err());
    for bad in [-1, MAX_TEXT as i32 + 1] {
        encoded[12..16].copy_from_slice(&bad.to_le_bytes());
        assert_eq!(
            Frame::read(&mut &encoded[..]).unwrap_err().kind(),
            io::ErrorKind::InvalidData
        );
    }
}

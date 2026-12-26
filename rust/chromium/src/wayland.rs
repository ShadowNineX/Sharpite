//! CEF windowless drawing and input for the GTK Wayland surface.
use cef::{self, *};
use std::sync::{Arc, Mutex, MutexGuard};

pub fn enabled() -> bool {
    cfg!(target_os = "linux") && std::env::var_os("SHARPITE_CEF_WAYLAND").is_some_and(|v| v == "1")
}

pub fn valid_size(width: i32, height: i32, scale: i32) -> bool {
    width > 0
        && height > 0
        && scale > 0
        && width <= 32767 / scale
        && height <= 32767 / scale
        && i64::from(width) * i64::from(height) * i64::from(scale) * i64::from(scale)
            <= 64 * 1024 * 1024
}

#[derive(Clone, Copy, Default)]
struct Damage {
    x: i32,
    y: i32,
    width: i32,
    height: i32,
}
impl Damage {
    fn empty(self) -> bool {
        self.width <= 0 || self.height <= 0
    }
}
struct State {
    id: i32,
    width: i32,
    height: i32,
    scale: i32,
    view_width: i32,
    view_height: i32,
    popup_width: i32,
    popup_height: i32,
    popup_visible: bool,
    popup_rect: Damage,
    pending: Damage,
    active: Damage,
    scheduled: bool,
    view: Vec<u8>,
    popup: Vec<u8>,
}
#[derive(Clone)]
pub struct Surface {
    state: Arc<Mutex<State>>,
}
impl Surface {
    fn lock(&self) -> MutexGuard<'_, State> {
        self.state.lock().unwrap_or_else(|error| error.into_inner())
    }
    pub fn new(id: i32, width: i32, height: i32, scale: i32) -> Self {
        Self {
            state: Arc::new(Mutex::new(State {
                id,
                width: width.max(1),
                height: height.max(1),
                scale: scale.max(1),
                view_width: 0,
                view_height: 0,
                popup_width: 0,
                popup_height: 0,
                popup_visible: false,
                popup_rect: Damage::default(),
                pending: Damage::default(),
                active: Damage::default(),
                scheduled: false,
                view: Vec::new(),
                popup: Vec::new(),
            })),
        }
    }
    pub fn stop(&self) {
        let mut s = self.lock();
        s.view.clear();
        s.popup.clear();
        s.pending = Damage::default();
        s.active = Damage::default();
    }
    #[cfg(target_os = "linux")]
    pub fn resize(&self, width: i32, height: i32, scale: i32) {
        self.stop();
        let mut s = self.lock();
        s.width = width;
        s.height = height;
        s.scale = scale.max(1);
        s.popup_visible = false;
    }
    pub fn render_handler(&self) -> cef::RenderHandler {
        Render::new(self.clone())
    }
    pub fn display_handler(&self) -> cef::DisplayHandler {
        Display::new(self.clone())
    }

    fn damage(&self, x: i64, y: i64, width: i64, height: i64) {
        let start = {
            let mut s = self.lock();
            if s.view.is_empty() || width <= 0 || height <= 0 {
                return;
            }
            let left = x.max(0);
            let top = y.max(0);
            let right = i64::from(s.view_width).min(x + width);
            let bottom = i64::from(s.view_height).min(y + height);
            if right <= left || bottom <= top {
                return;
            }
            let rect = Damage {
                x: left as i32,
                y: top as i32,
                width: (right - left) as i32,
                height: (bottom - top) as i32,
            };
            if s.pending.empty() {
                s.pending = rect;
            } else {
                let left = s.pending.x.min(rect.x);
                let top = s.pending.y.min(rect.y);
                let right = (s.pending.x + s.pending.width).max(rect.x + rect.width);
                let bottom = (s.pending.y + s.pending.height).max(rect.y + rect.height);
                s.pending = Damage {
                    x: left,
                    y: top,
                    width: right - left,
                    height: bottom - top,
                };
            }
            !s.scheduled
        };
        if start {
            self.flush();
        }
    }
    fn flush(&self) {
        let (more, sent) = {
            let mut s = self.lock();
            s.scheduled = false;
            if s.active.empty() {
                s.active = s.pending;
                s.pending = Damage::default();
            }
            if s.active.empty() || s.view.is_empty() {
                return;
            }
            let tx = s.active.x;
            let ty = s.active.y;
            let width = s.active.width;
            let height = s.active.height.min((4 * 1024 * 1024) / width);
            let mut data = vec![0u8; width as usize * height as usize * 4];
            let px = i64::from(s.popup_rect.x) * i64::from(s.scale);
            let py = i64::from(s.popup_rect.y) * i64::from(s.scale);
            for row in 0..height {
                let target = row as usize * width as usize * 4;
                let source = ((ty + row) as usize * s.view_width as usize + tx as usize) * 4;
                data[target..target + width as usize * 4]
                    .copy_from_slice(&s.view[source..source + width as usize * 4]);
                let y = i64::from(ty + row);
                if !s.popup_visible
                    || s.popup.is_empty()
                    || y < py
                    || y >= py + i64::from(s.popup_height)
                {
                    continue;
                }
                let left = i64::from(tx).max(px);
                let right = i64::from(tx + width).min(px + i64::from(s.popup_width));
                if right > left {
                    let dest = target + (left - i64::from(tx)) as usize * 4;
                    let src =
                        ((y - py) as usize * s.popup_width as usize + (left - px) as usize) * 4;
                    let len = (right - left) as usize * 4;
                    data[dest..dest + len].copy_from_slice(&s.popup[src..src + len]);
                }
            }
            let text = format!("{} {} {} {} {}", s.view_height, tx, ty, width, height);
            let sent = crate::wire::emit(crate::wire::PAINT, s.id, &text, data, s.view_width);
            if sent {
                s.active.y += height;
                s.active.height -= height;
            }
            (!s.active.empty() || !s.pending.empty(), sent)
        };
        if more {
            let mut task = Retry::new(self.clone());
            let queued = cef::post_delayed_task(
                cef::ThreadId::UI,
                Some(&mut task),
                if sent { 1 } else { 16 },
            ) != 0;
            self.lock().scheduled = queued;
        }
    }

    pub fn input(&self, host: &cef::BrowserHost, text: &str) {
        if let Some(text) = text.strip_prefix("10 ") {
            for unit in text.encode_utf16() {
                send_char(host, 0, unit);
            }
            return;
        }
        let mut rest = text;
        let Some(kind) = integer(&mut rest) else {
            return;
        };
        let Some(x) = integer(&mut rest) else { return };
        let Some(y) = integer(&mut rest) else { return };
        let Some(modifiers) = integer(&mut rest) else {
            return;
        };
        let Some(a) = integer(&mut rest) else { return };
        let Some(b) = integer(&mut rest) else { return };
        let mouse = cef::MouseEvent {
            x,
            y,
            modifiers: modifiers as u32,
        };
        match kind {
            1 => host.send_mouse_move_event(Some(&mouse), (a != 0) as i32),
            2 | 3 if (0..=2).contains(&a) => {
                let button = match a {
                    0 => cef::MouseButtonType::LEFT,
                    1 => cef::MouseButtonType::MIDDLE,
                    _ => cef::MouseButtonType::RIGHT,
                };
                host.send_mouse_click_event(Some(&mouse), button, (kind == 3) as i32, b.max(1));
            }
            4 => host.send_mouse_wheel_event(Some(&mouse), a, b),
            5 | 6 => {
                let key = cef::KeyEvent {
                    type_: if kind == 5 {
                        cef::KeyEventType::RAWKEYDOWN
                    } else {
                        cef::KeyEventType::KEYUP
                    },
                    modifiers: modifiers as u32,
                    windows_key_code: a,
                    native_key_code: b,
                    ..Default::default()
                };
                host.send_key_event(Some(&key));
            }
            7 => {
                if let Some(ch) = u32::try_from(a)
                    .ok()
                    .and_then(char::from_u32)
                    .filter(|_| a > 0)
                {
                    let mut units = [0u16; 2];
                    for &unit in ch.encode_utf16(&mut units).iter() {
                        send_char(host, modifiers as u32, unit);
                    }
                }
            }
            8 => host.set_focus((a != 0) as i32),
            9 => host.was_hidden((a == 0) as i32),
            _ => {}
        }
    }
}
fn send_char(host: &cef::BrowserHost, modifiers: u32, unit: u16) {
    let key = cef::KeyEvent {
        type_: cef::KeyEventType::CHAR,
        modifiers,
        windows_key_code: i32::from(unit),
        character: unit,
        unmodified_character: unit,
        ..Default::default()
    };
    host.send_key_event(Some(&key));
}
fn integer(input: &mut &str) -> Option<i32> {
    let s = input.trim_start_matches(|c: char| c.is_ascii_whitespace());
    let bytes = s.as_bytes();
    let mut i = usize::from(matches!(bytes.first(), Some(b'+' | b'-')));
    let start = i;
    while i < bytes.len() && bytes[i].is_ascii_digit() {
        i += 1;
    }
    if i == start {
        return None;
    }
    let result = s[..i].parse().ok()?;
    *input = &s[i..];
    Some(result)
}

cef::wrap_render_handler! {
    struct Render {
        surface: Surface,
    }
    impl RenderHandler {
        fn view_rect(&self, _browser: Option<&mut Browser>, rect: Option<&mut Rect>) {
            if let Some(rect) = rect {
                let s = self.surface.lock();
                *rect = Rect {
                    x: 0,
                    y: 0,
                    width: s.width,
                    height: s.height,
                };
            }
        }
        fn screen_info(&self, _browser: Option<&mut Browser>, info: Option<&mut ScreenInfo>) -> i32 {
            if let Some(info) = info {
                let s = self.surface.lock();
                info.device_scale_factor = s.scale as f32;
                info.rect = Rect {
                    x: 0,
                    y: 0,
                    width: s.width,
                    height: s.height,
                };
                info.available_rect = info.rect.clone();
            }
            1
        }
        fn on_popup_show(&self, _browser: Option<&mut Browser>, show: i32) {
            let damage = {
                let mut s = self.surface.lock();
                if show == 0 && s.popup_visible {
                    s.popup_visible = false;
                    Some((
                        i64::from(s.popup_rect.x) * i64::from(s.scale),
                        i64::from(s.popup_rect.y) * i64::from(s.scale),
                        s.popup_width,
                        s.popup_height,
                    ))
                } else {
                    s.popup_visible = show != 0;
                    None
                }
            };
            if let Some((x, y, w, h)) = damage {
                self.surface.damage(x, y, i64::from(w), i64::from(h));
                self.surface.lock().popup.clear();
            }
        }
        fn on_popup_size(&self, _browser: Option<&mut Browser>, rect: Option<&Rect>) {
            let Some(rect) = rect else { return };
            let damage = {
                let mut s = self.surface.lock();
                if s.popup_visible && !s.popup.is_empty() {
                    s.popup_visible = false;
                    Some((
                        i64::from(s.popup_rect.x) * i64::from(s.scale),
                        i64::from(s.popup_rect.y) * i64::from(s.scale),
                        s.popup_width,
                        s.popup_height,
                    ))
                } else {
                    None
                }
            };
            if let Some((x, y, w, h)) = damage {
                self.surface.damage(x, y, i64::from(w), i64::from(h));
                let mut s = self.surface.lock();
                s.popup_visible = true;
                s.popup.clear();
            }
            self.surface.lock().popup_rect = Damage {
                x: rect.x,
                y: rect.y,
                width: rect.width,
                height: rect.height,
            };
        }
        fn on_paint(
            &self,
            _browser: Option<&mut Browser>,
            kind: PaintElementType,
            dirty: Option<&[Rect]>,
            buffer: *const u8,
            width: i32,
            height: i32,
        ) {
            if buffer.is_null() || !valid_size(width, height, 1) {
                let id = self.surface.lock().id;
                crate::wire::emit(
                    crate::wire::FATAL,
                    id,
                    "Chromium returned an unsupported Wayland surface size.",
                    Vec::new(),
                    0,
                );
                return;
            }
            let size = width as usize * height as usize * 4;
            let source = unsafe { std::slice::from_raw_parts(buffer, size) };
            let damages = {
                let mut s = self.surface.lock();
                let view = kind == PaintElementType::VIEW;
                let full = if view {
                    s.view.is_empty() || s.view_width != width || s.view_height != height
                } else {
                    s.popup.is_empty() || s.popup_width != width || s.popup_height != height
                };
                if view {
                    s.view_width = width;
                    s.view_height = height;
                } else {
                    s.popup_width = width;
                    s.popup_height = height;
                }
                let px = if view {
                    0
                } else {
                    i64::from(s.popup_rect.x) * i64::from(s.scale)
                };
                let py = if view {
                    0
                } else {
                    i64::from(s.popup_rect.y) * i64::from(s.scale)
                };
                if full {
                    if view {
                        s.view.clear();
                        s.view.extend_from_slice(source);
                        s.active = Damage::default();
                        s.pending = Damage::default();
                    } else {
                        s.popup.clear();
                        s.popup.extend_from_slice(source);
                    }
                    vec![(px, py, i64::from(width), i64::from(height))]
                } else {
                    let mut updates = Vec::new();
                    for rect in dirty.unwrap_or(&[]) {
                        if rect.width <= 0 || rect.height <= 0 {
                            continue;
                        }
                        let left = i64::from(rect.x).max(0);
                        let top = i64::from(rect.y).max(0);
                        let right = i64::from(width).min(i64::from(rect.x) + i64::from(rect.width));
                        let bottom = i64::from(height).min(i64::from(rect.y) + i64::from(rect.height));
                        if right <= left || bottom <= top {
                            continue;
                        }
                        let target = if view { &mut s.view } else { &mut s.popup };
                        let count = (right - left) as usize * 4;
                        for y in top..bottom {
                            let offset = (y as usize * width as usize + left as usize) * 4;
                            target[offset..offset + count]
                                .copy_from_slice(&source[offset..offset + count]);
                        }
                        updates.push((left + px, top + py, right - left, bottom - top));
                    }
                    updates
                }
            };
            for (x, y, w, h) in damages {
                self.surface.damage(x, y, w, h);
            }
        }
    }
}

cef::wrap_display_handler! {
    struct Display {
        surface: Surface,
    }
    impl DisplayHandler {
        fn on_cursor_change(
            &self,
            _browser: Option<&mut Browser>,
            _cursor: CursorHandle,
            kind: CursorType,
            _info: Option<&CursorInfo>,
        ) -> i32 {
            let name = match kind {
                CursorType::CROSS => "crosshair",
                CursorType::HAND => "pointer",
                CursorType::IBEAM => "text",
                CursorType::WAIT => "wait",
                CursorType::HELP => "help",
                CursorType::MOVE => "move",
                CursorType::EASTRESIZE => "e-resize",
                CursorType::WESTRESIZE => "w-resize",
                CursorType::NORTHRESIZE => "n-resize",
                CursorType::SOUTHRESIZE => "s-resize",
                CursorType::NORTHEASTRESIZE => "ne-resize",
                CursorType::NORTHWESTRESIZE => "nw-resize",
                CursorType::SOUTHEASTRESIZE => "se-resize",
                CursorType::SOUTHWESTRESIZE => "sw-resize",
                CursorType::NORTHSOUTHRESIZE => "ns-resize",
                CursorType::EASTWESTRESIZE => "ew-resize",
                _ => "default",
            };
            let id = self.surface.lock().id;
            crate::wire::emit(crate::wire::CURSOR, id, name, Vec::new(), 0);
            1
        }
    }
}
cef::wrap_task! {
    struct Retry {
        surface: Surface,
    }
    impl Task {
        fn execute(&self) {
            self.surface.flush();
        }
    }
}

//! AppKit title-bar presentation for explicitly configured windows.
use super::{emit, entry, is_initialized, is_quitting, window, WindowEntry};
use crate::abi::SP_WINDOW_CHANGED;
use objc2::{rc::Retained, MainThreadMarker};
use objc2_app_kit::{
    NSTitlebarSeparatorStyle as Separator, NSToolbar, NSWindow, NSWindowStyleMask as Style,
    NSWindowTitleVisibility as Visibility, NSWindowToolbarStyle as ToolbarStyle,
};
use objc2_foundation::NSString;
use std::{
    cell::{Cell, RefCell},
    collections::{hash_map::Entry, HashMap},
    ptr::{self, null},
};

#[path = "traffic_lights.rs"]
mod traffic_lights;

pub(super) use traffic_lights::apply_prepared_traffic_lights;
#[cfg(feature = "native-probes")]
pub(in crate::macos) use traffic_lights::traffic_lights_probe;

#[derive(Clone, Copy)]
pub(super) struct Policy {
    full_size: bool,
    transparent: bool,
    visibility: Visibility,
    toolbar: Option<ToolbarStyle>,
}

impl Policy {
    const VISIBLE: Self = Self {
        full_size: false,
        transparent: false,
        visibility: Visibility::Visible,
        toolbar: None,
    };

    fn new(style: i32, hide_title: i32, extend_content: i32) -> Option<Self> {
        if !(0..=5).contains(&style)
            || !(-1..=1).contains(&hide_title)
            || !(-1..=1).contains(&extend_content)
        {
            return None;
        }
        let toolbar = match style {
            4 => Some(ToolbarStyle::Automatic),
            5 => Some(ToolbarStyle::Unified),
            _ => None,
        };
        if toolbar.is_some() && !objc2::available!(macos = 11.0) {
            return None;
        }
        Some(Self {
            full_size: extend_content == 1 || (extend_content == -1 && style >= 2),
            transparent: style != 0,
            visibility: if hide_title == 1 || (hide_title == -1 && style >= 3) {
                Visibility::Hidden
            } else {
                Visibility::Visible
            },
            toolbar,
        })
    }
}

pub(super) struct State {
    policy: Cell<Option<Policy>>,
    toolbar: RefCell<Option<OwnedToolbar>>,
    traffic_lights: RefCell<traffic_lights::State>,
}

impl State {
    pub(super) fn new(policy: Option<Policy>) -> Self {
        Self {
            policy: Cell::new(policy),
            toolbar: RefCell::new(None),
            traffic_lights: RefCell::default(),
        }
    }

    pub(super) fn policy(&self) -> Option<Policy> {
        self.policy.get()
    }

    fn owns_toolbar(&self, toolbar: &NSToolbar) -> bool {
        self.toolbar
            .borrow()
            .as_ref()
            .is_some_and(|owned| ptr::eq(&*owned.toolbar, toolbar))
    }
}

#[derive(Clone, Copy)]
pub(super) struct ToolbarChrome {
    style: ToolbarStyle,
    separator: Separator,
}

impl ToolbarChrome {
    fn read(window: &NSWindow) -> Self {
        Self {
            style: window.toolbarStyle(),
            separator: window.titlebarSeparatorStyle(),
        }
    }

    fn apply(self, window: &NSWindow) {
        if window.toolbarStyle() != self.style {
            window.setToolbarStyle(self.style);
        }
        if window.titlebarSeparatorStyle() != self.separator {
            window.setTitlebarSeparatorStyle(self.separator);
        }
    }
}

struct OwnedToolbar {
    toolbar: Retained<NSToolbar>,
    previous: ToolbarChrome,
    applied: ToolbarChrome,
}

thread_local! {
    static PREPARED: RefCell<HashMap<i32, Policy>> = RefCell::new(HashMap::new());
}

#[no_mangle]
pub unsafe extern "C" fn sp_mac_title_bar_prepare(
    id: i32,
    style: i32,
    hide_title: i32,
    extend_content: i32,
) -> i32 {
    if MainThreadMarker::new().is_none()
        || !is_initialized()
        || is_quitting()
        || id <= 0
        || entry(id).is_some()
    {
        return 0;
    }
    let Some(policy) = Policy::new(style, hide_title, extend_content) else {
        return 0;
    };
    PREPARED.with_borrow_mut(|policies| match policies.entry(id) {
        Entry::Vacant(slot) => {
            slot.insert(policy);
            1
        }
        Entry::Occupied(_) => 0,
    })
}

#[no_mangle]
pub extern "C" fn sp_mac_title_bar_cancel(id: i32) {
    take(id);
}

pub(super) fn take(id: i32) -> Option<Policy> {
    PREPARED.with_borrow_mut(|policies| policies.remove(&id))
}

pub(super) fn style_mask(style: usize, policy: Option<Policy>, decorated: bool) -> usize {
    let Some(policy) = policy else { return style };
    let mut style = Style::from_bits_retain(style);
    style.set(Style::FullSizeContentView, decorated && policy.full_size);
    style.bits()
}

unsafe fn native(w: &WindowEntry) -> &NSWindow {
    &*w.window.cast::<NSWindow>()
}

fn toolbar_id(w: &WindowEntry) -> Retained<NSString> {
    NSString::from_str(&format!("org.sharpite.title-bar.{}", w.id))
}

pub(super) unsafe fn detach_unused_toolbar(w: &WindowEntry) -> Option<ToolbarChrome> {
    if w.decorated.get()
        && w.title_bar
            .policy()
            .is_some_and(|policy| policy.toolbar.is_some())
    {
        return None;
    }
    let owned = w.title_bar.toolbar.borrow_mut().take()?;
    let window = native(w);
    let current = window.toolbar();
    if current
        .as_ref()
        .is_some_and(|toolbar| !ptr::eq(&**toolbar, &*owned.toolbar))
    {
        return None;
    }
    // Restore only the settings our toolbar still owns. A host may have edited
    // either property while the Sharpite toolbar was attached.
    let observed = ToolbarChrome::read(window);
    let restore = ToolbarChrome {
        style: if observed.style == owned.applied.style {
            owned.previous.style
        } else {
            observed.style
        },
        separator: if observed.separator == owned.applied.separator {
            owned.previous.separator
        } else {
            observed.separator
        },
    };
    if current.is_some() {
        window.setToolbar(None);
    }
    Some(restore)
}

pub(super) unsafe fn restore_toolbar_chrome(w: &WindowEntry, chrome: Option<ToolbarChrome>) {
    if let Some(chrome) = chrome {
        let window = native(w);
        if window.toolbar().is_none() {
            chrome.apply(window);
        }
    }
}

pub(super) unsafe fn apply_properties(w: &WindowEntry) {
    apply_style_properties(w);
    traffic_lights::reconcile(w);
}

unsafe fn apply_style_properties(w: &WindowEntry) {
    let Some(policy) = w.title_bar.policy() else {
        return;
    };
    let window = native(w);
    let decorated = w.decorated.get();
    let transparent = decorated && policy.transparent;
    let visibility = if decorated {
        policy.visibility
    } else {
        Visibility::Visible
    };
    if window.titlebarAppearsTransparent() != transparent {
        window.setTitlebarAppearsTransparent(transparent);
    }
    if window.titleVisibility() != visibility {
        window.setTitleVisibility(visibility);
    }
    let Some(style) = policy.toolbar.filter(|_| decorated) else {
        return;
    };
    let current = window.toolbar();
    if current
        .as_ref()
        .is_some_and(|toolbar| !w.title_bar.owns_toolbar(toolbar))
    {
        return;
    }
    let applied = ToolbarChrome {
        style,
        separator: Separator::None,
    };
    let existing = w.title_bar.toolbar.borrow_mut().take();
    let owned = if let Some(mut owned) = existing {
        owned.applied = applied;
        owned
    } else {
        let Some(mtm) = MainThreadMarker::new() else {
            return;
        };
        let previous = ToolbarChrome::read(window);
        let toolbar = NSToolbar::initWithIdentifier(mtm.alloc(), &toolbar_id(w));
        toolbar.setAllowsUserCustomization(false);
        toolbar.setAutosavesConfiguration(false);
        OwnedToolbar {
            toolbar,
            previous,
            applied,
        }
    };
    if current.is_none() {
        window.setToolbar(Some(&owned.toolbar));
    }
    applied.apply(window);
    w.title_bar.toolbar.replace(Some(owned));
}

fn matches(window: &NSWindow, state: &State, policy: Policy) -> bool {
    if window.styleMask().contains(Style::FullSizeContentView) != policy.full_size
        || window.titlebarAppearsTransparent() != policy.transparent
        || window.titleVisibility() != policy.visibility
    {
        return false;
    }
    policy.toolbar.is_none_or(|style| {
        window
            .toolbar()
            .is_some_and(|toolbar| state.owns_toolbar(&toolbar))
            && window.toolbarStyle() == style
            && window.titlebarSeparatorStyle() == Separator::None
    })
}

#[no_mangle]
pub unsafe extern "C" fn sp_mac_title_bar_apply(
    id: i32,
    style: i32,
    hide_title: i32,
    extend_content: i32,
) -> i32 {
    if MainThreadMarker::new().is_none() || is_quitting() {
        return 0;
    }
    let Some(policy) = Policy::new(style, hide_title, extend_content) else {
        return 0;
    };
    let Some(w) = entry(id).filter(|w| !w.notch) else {
        return 0;
    };
    let native = native(&w);
    if w.fullscreen_transition.get()
        || w.simple_fullscreen.active()
        || w.simple_fullscreen.changing()
        || native.styleMask().contains(Style::FullScreen)
        || policy.toolbar.is_some()
            && native
                .toolbar()
                .is_some_and(|toolbar| !w.title_bar.owns_toolbar(&toolbar))
    {
        return 0;
    }
    let previous = w.title_bar.policy.replace(Some(policy));
    window::apply_decorations(id);
    if is_quitting() || !entry(id).is_some_and(|current| ptr::eq(&*current, &*w)) {
        return 0;
    }
    if w.decorated.get() && !matches(native, &w.title_bar, policy) {
        w.title_bar
            .policy
            .set(Some(previous.unwrap_or(Policy::VISIBLE)));
        window::apply_decorations(id);
        w.title_bar.policy.set(previous);
        return 0;
    }
    emit(id, SP_WINDOW_CHANGED, null(), null());
    1
}

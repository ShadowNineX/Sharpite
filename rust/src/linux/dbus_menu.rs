//! Host-rendered com.canonical.dbusmenu for the Wayland tray.
use super::*;
use std::ffi::{CStr, CString};

pub(super) const INTERFACE: &CStr = c"com.canonical.dbusmenu";
pub(super) const PATH: &CStr = c"/StatusNotifierItem/menu";
pub(super) const XML: &CStr = c"<node><interface name='com.canonical.dbusmenu'>
    <property name='Version' type='u' access='read'/>
    <property name='TextDirection' type='s' access='read'/>
    <property name='Status' type='s' access='read'/>
    <property name='IconThemePath' type='as' access='read'/>
    <method name='GetLayout'><arg type='i'/><arg type='i'/><arg type='as'/>
       <arg type='u' direction='out'/><arg type='(ia{sv}av)' direction='out'/></method>
    <method name='GetGroupProperties'><arg type='ai'/><arg type='as'/>
       <arg type='a(ia{sv})' direction='out'/></method>
    <method name='GetProperty'><arg type='i'/><arg type='s'/><arg type='v' direction='out'/></method>
    <method name='Event'><arg type='i'/><arg type='s'/><arg type='v'/><arg type='u'/></method>
    <method name='EventGroup'><arg type='a(isvu)'/><arg type='ai' direction='out'/></method>
    <method name='AboutToShow'><arg type='i'/><arg type='b' direction='out'/></method>
    <method name='AboutToShowGroup'><arg type='ai'/><arg type='ai' direction='out'/>
       <arg type='ai' direction='out'/></method>
    <signal name='LayoutUpdated'><arg type='u'/><arg type='i'/></signal>
</interface></node>";

const MAX_ITEMS: usize = 512;

pub(super) struct Variant(pub(super) *mut GVariant);

impl Variant {
    pub(super) unsafe fn child(value: *mut GVariant, index: usize) -> Self {
        Self(g_variant_get_child_value(value, index as gsize))
    }

    pub(super) unsafe fn integer(&self) -> i32 {
        g_variant_get_int32(self.0)
    }

    unsafe fn text(&self) -> &CStr {
        CStr::from_ptr(g_variant_get_string(self.0, null_mut()))
    }
}

impl Drop for Variant {
    fn drop(&mut self) {
        if !self.0.is_null() {
            unsafe { g_variant_unref(self.0) }
        }
    }
}

pub(super) unsafe fn array(ty: &CStr, children: &[*mut GVariant]) -> *mut GVariant {
    g_variant_new_array(
        g_variant_type_checked_(ty.as_ptr()),
        children.as_ptr(),
        children.len() as gsize,
    )
}

pub(super) unsafe fn tuple(children: &[*mut GVariant]) -> *mut GVariant {
    g_variant_new_tuple(children.as_ptr(), children.len() as gsize)
}

unsafe fn ints(values: impl IntoIterator<Item = i32>) -> *mut GVariant {
    let items = values
        .into_iter()
        .map(|value| g_variant_new_int32(value))
        .collect::<Vec<_>>();
    array(c"i", &items)
}

struct Item {
    label: CString,
    flags: u8,
    children: Vec<i32>,
}

impl Item {
    fn submenu(&self) -> bool {
        self.flags & 2 != 0
    }

    unsafe fn property(&self, name: &CStr) -> Option<*mut GVariant> {
        Some(match name.to_bytes() {
            b"label" => g_variant_new_string(self.label.as_ptr()),
            b"enabled" => g_variant_new_boolean((self.flags & 16 == 0) as i32),
            b"visible" => g_variant_new_boolean(1),
            b"type" => g_variant_new_string(
                if self.flags & 1 != 0 {
                    c"separator"
                } else {
                    c"standard"
                }
                .as_ptr(),
            ),
            b"children-display" if self.submenu() => g_variant_new_string(c"submenu".as_ptr()),
            b"toggle-type" if self.flags & 4 != 0 => g_variant_new_string(c"checkmark".as_ptr()),
            b"toggle-state" if self.flags & 4 != 0 => {
                g_variant_new_int32((self.flags & 8 != 0) as i32)
            }
            _ => return None,
        })
    }

    unsafe fn properties(&self, filter: *mut GVariant) -> *mut GVariant {
        let all = g_variant_n_children(filter) == 0;
        let mut entries = Vec::new();
        for name in [
            c"label",
            c"enabled",
            c"visible",
            c"type",
            c"children-display",
            c"toggle-type",
            c"toggle-state",
        ] {
            if !all
                && !(0..g_variant_n_children(filter).min(MAX_ITEMS as gsize))
                    .any(|index| Variant::child(filter, index as usize).text() == name)
            {
                continue;
            }
            if let Some(value) = self.property(name) {
                entries.push(g_variant_new_dict_entry(
                    g_variant_new_string(name.as_ptr()),
                    g_variant_new_variant(value),
                ));
            }
        }
        array(c"{sv}", &entries)
    }
}

pub(super) struct Menu {
    root: Item,
    items: Vec<Item>,
    first: i32,
    pub(super) revision: u32,
}

impl Menu {
    pub(super) fn parse(text: &CStr, old: Option<&Self>) -> Option<Self> {
        let first = old.map_or(Some(1), |menu| {
            menu.first.checked_add(menu.items.len().max(1) as i32)
        })?;
        let revision = old.map_or(1, |menu| menu.revision.wrapping_add(1));
        let mut menu = Self {
            root: Item {
                label: CString::default(),
                flags: 2,
                children: Vec::new(),
            },
            items: Vec::new(),
            first,
            revision,
        };
        let mut parents = vec![0];
        for line in text.to_str().ok()?.split_terminator('\n') {
            if menu.items.len() == MAX_ITEMS {
                return None;
            }
            let mut columns = line.splitn(5, '\t');
            let head = columns.next()?;
            let (depth, flags, label) = if let Some(flags) = columns.next() {
                columns.next()?; // Window-menu modifiers are not applied by the tray host.
                columns.next()?;
                (
                    head.parse::<usize>().ok()?,
                    flags.parse::<u8>().ok()?,
                    columns.next()?,
                )
            } else {
                (0, (head == "-") as u8, head)
            };
            if depth > 12
                || label.is_empty()
                || label.chars().any(char::is_control)
                || flags & !31 != 0
            {
                return None;
            }
            let parent = *parents.get(depth)?;
            parents.truncate(depth + 1);
            let id = first.checked_add(menu.items.len() as i32)?;
            if parent == 0 {
                menu.root.children.push(id);
            } else {
                menu.items[(parent - first) as usize].children.push(id);
            }
            menu.items.push(Item {
                // The wire format uses an underscore for mnemonics. Match the literal GTK tray labels.
                label: CString::new(label.replace('_', "__")).ok()?,
                flags,
                children: Vec::new(),
            });
            if flags & 2 != 0 {
                parents.push(id);
            }
        }
        Some(menu)
    }

    fn item(&self, id: i32) -> Option<&Item> {
        match id {
            0 => Some(&self.root),
            id if id >= self.first => self.items.get((id - self.first) as usize),
            _ => None,
        }
    }

    fn clicked(&self, id: i32) -> Option<usize> {
        let item = self.item(id)?;
        (id != 0 && item.flags & (1 | 2 | 16) == 0).then(|| (id - self.first) as usize)
    }

    unsafe fn layout(&self, id: i32, depth: i32, filter: *mut GVariant) -> Option<*mut GVariant> {
        let item = self.item(id)?;
        let children = if depth == 0 {
            Vec::new()
        } else {
            let next_depth = if depth < 0 { -1 } else { depth - 1 };
            item.children
                .iter()
                .filter_map(|&child| self.layout(child, next_depth, filter))
                .map(|child| g_variant_new_variant(child))
                .collect()
        };
        Some(tuple(&[
            g_variant_new_int32(id),
            item.properties(filter),
            array(c"v", &children),
        ]))
    }

    pub(super) unsafe fn property(name: &CStr) -> *mut GVariant {
        match name.to_bytes() {
            b"Version" => g_variant_new_uint32(4),
            b"TextDirection" => g_variant_new_string(
                match gtk_widget_get_default_direction() {
                    GTK_TEXT_DIR_RTL => c"rtl",
                    _ => c"ltr",
                }
                .as_ptr(),
            ),
            b"Status" => g_variant_new_string(c"normal".as_ptr()),
            b"IconThemePath" => array(c"s", &[]),
            _ => null_mut(),
        }
    }

    /// Returns the wire response and the selected indices, before invoking application code.
    pub(super) unsafe fn call(
        &self,
        method: &CStr,
        args: *mut GVariant,
    ) -> Option<(*mut GVariant, Vec<usize>)> {
        let mut selected = Vec::new();
        let result = match method.to_bytes() {
            b"GetLayout" => {
                let id = Variant::child(args, 0).integer();
                let depth = Variant::child(args, 1).integer();
                let filter = Variant::child(args, 2);
                let layout = self.layout(id, depth, filter.0)?;
                tuple(&[g_variant_new_uint32(self.revision), layout])
            }
            b"GetGroupProperties" => {
                let ids = Variant::child(args, 0);
                let filter = Variant::child(args, 1);
                let ids = if g_variant_n_children(ids.0) == 0 {
                    std::iter::once(0)
                        .chain((0..self.items.len()).map(|index| self.first + index as i32))
                        .collect::<Vec<_>>()
                } else {
                    (0..g_variant_n_children(ids.0).min(MAX_ITEMS as gsize))
                        .map(|index| Variant::child(ids.0, index as usize).integer())
                        .collect()
                };
                let entries = ids
                    .into_iter()
                    .filter_map(|id| {
                        self.item(id).map(|item| {
                            tuple(&[g_variant_new_int32(id), item.properties(filter.0)])
                        })
                    })
                    .collect::<Vec<_>>();
                tuple(&[array(c"(ia{sv})", &entries)])
            }
            b"GetProperty" => {
                let id = Variant::child(args, 0).integer();
                let name = Variant::child(args, 1);
                tuple(&[g_variant_new_variant(self.item(id)?.property(name.text())?)])
            }
            b"Event" => {
                let id = Variant::child(args, 0).integer();
                if Variant::child(args, 1).text() == c"clicked" {
                    selected.extend(self.clicked(id));
                }
                null_mut()
            }
            b"EventGroup" => {
                let events = Variant::child(args, 0);
                let mut missing = Vec::new();
                for index in 0..g_variant_n_children(events.0).min(MAX_ITEMS as gsize) {
                    let event = Variant::child(events.0, index as usize);
                    let id = Variant::child(event.0, 0).integer();
                    if self.item(id).is_none() {
                        missing.push(id);
                    } else if Variant::child(event.0, 1).text() == c"clicked" {
                        selected.extend(self.clicked(id));
                    }
                }
                tuple(&[ints(missing)])
            }
            b"AboutToShow" => {
                self.item(Variant::child(args, 0).integer())?;
                tuple(&[g_variant_new_boolean(0)])
            }
            b"AboutToShowGroup" => {
                let ids = Variant::child(args, 0);
                let missing = (0..g_variant_n_children(ids.0).min(MAX_ITEMS as gsize))
                    .map(|index| Variant::child(ids.0, index as usize).integer())
                    .filter(|&id| self.item(id).is_none());
                tuple(&[array(c"i", &[]), ints(missing)])
            }
            _ => return None,
        };
        Some((result, selected))
    }
}

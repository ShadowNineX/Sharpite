//! Native file type selection for the Open and Save panels.
use crate::file_dialog_filters::NamedFilter;
use objc2::{
    class, define_class, msg_send,
    rc::Retained,
    runtime::{AnyObject, Bool},
    sel, DefinedClass, MainThreadMarker, MainThreadOnly,
};
use objc2_app_kit::{NSAutoresizingMaskOptions, NSPopUpButton, NSTextField, NSView};
use objc2_foundation::{NSObject, NSObjectProtocol, NSPoint, NSRect, NSSize, NSString};

type Obj = *mut AnyObject;

struct Options {
    panel: Retained<AnyObject>,
    types: Vec<Retained<AnyObject>>,
    modern: bool,
}

impl Options {
    unsafe fn select(&self, index: usize) {
        let Some(types) = self.types.get(index) else {
            return;
        };
        if self.modern {
            let _: () = msg_send![&*self.panel, setAllowedContentTypes: &**types];
        } else {
            let _: () = msg_send![&*self.panel, setAllowedFileTypes: &**types];
        }
    }
}

define_class!(
    #[unsafe(super = NSObject)]
    #[thread_kind = MainThreadOnly]
    #[ivars = Options]
    struct SelectionTarget;

    unsafe impl NSObjectProtocol for SelectionTarget {}

    impl SelectionTarget {
        #[unsafe(method(fileTypeChanged:))]
        fn file_type_changed(&self, popup: &NSPopUpButton) {
            if let Ok(index) = usize::try_from(popup.indexOfSelectedItem()) {
                unsafe { self.ivars().select(index) };
            }
        }
    }
);

pub(super) struct Accessory {
    target: Retained<SelectionTarget>,
    popup: Option<Retained<NSPopUpButton>>,
    previous_view: Option<Retained<AnyObject>>,
    previous_types: Option<Retained<AnyObject>>,
    previous_allows_other: Bool,
    previous_disclosed: Option<Bool>,
}

impl Accessory {
    pub(super) unsafe fn install(
        panel: Obj,
        groups: &[NamedFilter<'_>],
        open: bool,
    ) -> Option<Self> {
        let mtm = MainThreadMarker::new()?;
        let modern: Bool = msg_send![panel, respondsToSelector: sel!(setAllowedContentTypes:)];
        let modern = modern.as_bool();
        let types = groups
            .iter()
            .map(|group| file_types(group.extensions, modern))
            .collect::<Option<Vec<_>>>()?;
        let previous_types: Option<Retained<AnyObject>> = if modern {
            msg_send![panel, allowedContentTypes]
        } else {
            msg_send![panel, allowedFileTypes]
        };
        let previous_view: Option<Retained<AnyObject>> = msg_send![panel, accessoryView];
        let previous_allows_other: Bool = msg_send![panel, allowsOtherFileTypes];
        let previous_disclosed = if open && groups.len() > 1 {
            Some(msg_send![panel, isAccessoryViewDisclosed])
        } else {
            None
        };
        let options = Options {
            panel: Retained::retain(panel)?,
            types,
            modern,
        };
        let target: Retained<SelectionTarget> =
            msg_send![super(SelectionTarget::alloc(mtm).set_ivars(options)), init];
        let _: () = msg_send![panel, setAllowsOtherFileTypes: Bool::NO];
        target.ivars().select(0);
        let popup = (groups.len() > 1).then(|| {
            let title = NSString::from_str("File type");
            let label = NSTextField::labelWithString(&title, mtm);
            let popup = NSPopUpButton::new(mtm);
            // AppKit replaces a same-titled item when adding a popup item.
            // Create the native items with unique positions first. Assign the
            // actual labels afterward so equal names keep distinct filters.
            popup.removeAllItems();
            for index in 0..groups.len() {
                popup.addItemWithTitle(&NSString::from_str(&index.to_string()));
            }
            for (index, group) in groups.iter().enumerate() {
                if let Some(item) = popup.itemAtIndex(index as isize) {
                    item.setTitle(&NSString::from_str(group.name));
                }
            }
            popup.selectItemAtIndex(0);
            let _: () = msg_send![&*popup, setAccessibilityLabel: &*title];
            // Use the system control sizes and allow long labels in the menu
            // without forcing the dialog to widen to the longest one.
            let label_size = label.fittingSize();
            let menu_size = popup.fittingSize();
            let width = menu_size.width.clamp(160., 280.);
            let height = label_size.height.max(menu_size.height) + 16.;
            let view = NSView::initWithFrame(
                NSView::alloc(mtm),
                NSRect::new(
                    NSPoint::new(0., 0.),
                    NSSize::new(label_size.width + width + 8., height),
                ),
            );
            view.setAutoresizingMask(
                NSAutoresizingMaskOptions::ViewMinXMargin
                    | NSAutoresizingMaskOptions::ViewMaxXMargin,
            );
            label.setFrameOrigin(NSPoint::new(0., (height - label_size.height) / 2.));
            popup.setFrame(NSRect::new(
                NSPoint::new(label_size.width + 8., (height - menu_size.height) / 2.),
                NSSize::new(width, menu_size.height),
            ));
            popup.setTarget(Some(&target));
            popup.setAction(Some(sel!(fileTypeChanged:)));
            view.addSubview(&label);
            view.addSubview(&popup);
            let _: () = msg_send![panel, setAccessoryView: &*view];
            if open {
                let _: () = msg_send![panel, setAccessoryViewDisclosed: Bool::YES];
            }
            popup
        });
        Some(Self {
            target,
            popup,
            previous_view,
            previous_types,
            previous_allows_other,
            previous_disclosed,
        })
    }
}

impl Drop for Accessory {
    fn drop(&mut self) {
        let options = self.target.ivars();
        let panel = &*options.panel;
        unsafe {
            if let Some(popup) = &self.popup {
                popup.setTarget(None);
                popup.setAction(None);
            }
            if self.popup.is_some() {
                let _: () = msg_send![panel, setAccessoryView: self.previous_view.as_deref()];
            }
            if let Some(disclosed) = self.previous_disclosed {
                let _: () = msg_send![panel, setAccessoryViewDisclosed: disclosed];
            }
            if options.modern {
                let _: () =
                    msg_send![panel, setAllowedContentTypes: self.previous_types.as_deref()];
            } else {
                let _: () = msg_send![panel, setAllowedFileTypes: self.previous_types.as_deref()];
            }
            let _: () = msg_send![panel, setAllowsOtherFileTypes: self.previous_allows_other];
        }
    }
}

#[cfg(feature = "native-probes")]
pub(super) unsafe fn probe() {
    use crate::file_dialog_filters::parse_named_filters;

    unsafe fn extensions(panel: Obj, modern: bool) -> Vec<String> {
        let array: Obj = if modern {
            msg_send![panel, allowedContentTypes]
        } else {
            msg_send![panel, allowedFileTypes]
        };
        let count: usize = msg_send![array, count];
        (0..count)
            .map(|index| {
                let item: Obj = msg_send![array, objectAtIndex: index];
                let ext: Obj = if modern {
                    msg_send![item, preferredFilenameExtension]
                } else {
                    item
                };
                assert!(!ext.is_null());
                (&*ext.cast::<NSString>()).to_string()
            })
            .collect()
    }

    let groups = parse_named_filters(c"Images\tpng,gif\nDocuments\ttxt\nImages\ttiff")
        .expect("named filter wire");
    let mtm = MainThreadMarker::new().expect("main AppKit thread");
    for (open, panel) in [
        (true, msg_send![class!(NSOpenPanel), openPanel]),
        (false, msg_send![class!(NSSavePanel), savePanel]),
    ] {
        let allows_other: Bool = msg_send![panel, allowsOtherFileTypes];
        let original_view: Option<Retained<AnyObject>> = msg_send![panel, accessoryView];
        let original_disclosed: Option<Bool> =
            open.then(|| msg_send![panel, isAccessoryViewDisclosed]);
        let original_accessory = NSView::initWithFrame(
            NSView::alloc(mtm),
            NSRect::new(NSPoint::new(0., 0.), NSSize::new(170., 32.)),
        );
        let _: () = msg_send![panel, setAccessoryView: &*original_accessory];
        let disclosed: Option<Bool> = open.then(|| {
            let _: () = msg_send![panel, setAccessoryViewDisclosed: Bool::YES];
            let actual: Bool = msg_send![panel, isAccessoryViewDisclosed];
            assert!(actual.as_bool());
            actual
        });
        let modern: Bool = msg_send![panel, respondsToSelector: sel!(setAllowedContentTypes:)];
        let modern = modern.as_bool();
        let original_types = extensions(panel, modern);
        let single = Accessory::install(panel, &groups[..1], open).expect("single group");
        assert!(single.popup.is_none());
        assert_eq!(extensions(panel, modern), ["png", "gif"]);
        drop(single);
        assert_eq!(extensions(panel, modern), original_types);
        let accessory = Accessory::install(panel, &groups, open).expect("group selector");
        let popup = accessory.popup.as_ref().expect("native popup");
        let count: isize = msg_send![&**popup, numberOfItems];
        assert_eq!(count, 3);
        for (index, group) in groups.iter().enumerate() {
            let label: Retained<NSString> = msg_send![&**popup, itemTitleAtIndex: index as isize];
            assert_eq!(label.to_string(), group.name);
        }
        assert_eq!(popup.indexOfSelectedItem(), 0);
        if open {
            let visible: Bool = msg_send![panel, isAccessoryViewDisclosed];
            assert!(visible.as_bool());
        }
        assert_eq!(extensions(panel, modern), ["png", "gif"]);
        popup.selectItemAtIndex(1);
        let _: () = msg_send![&*accessory.target, fileTypeChanged: &**popup];
        assert_eq!(extensions(panel, modern), ["txt"]);
        popup.selectItemAtIndex(2);
        let _: () = msg_send![&*accessory.target, fileTypeChanged: &**popup];
        assert_eq!(extensions(panel, modern), ["tiff"]);
        drop(accessory);
        let after: Obj = msg_send![panel, accessoryView];
        let restored_allows: Bool = msg_send![panel, allowsOtherFileTypes];
        assert_eq!(
            after,
            Retained::as_ptr(&original_accessory).cast_mut().cast()
        );
        assert_eq!(restored_allows, allows_other);
        assert_eq!(extensions(panel, modern), original_types);
        if let Some(disclosed) = disclosed {
            let visible: Bool = msg_send![panel, isAccessoryViewDisclosed];
            assert_eq!(visible, disclosed);
        }
        let _: () = msg_send![panel, setAccessoryView: original_view.as_deref()];
        if let Some(disclosed) = original_disclosed {
            let _: () = msg_send![panel, setAccessoryViewDisclosed: disclosed];
        }
    }
    println!(
        "PASS: AppKit Open and Save filter names, group order, selection and panel restoration"
    );
}

unsafe fn file_types(extensions: &str, modern: bool) -> Option<Retained<AnyObject>> {
    let array: Retained<AnyObject> = msg_send![class!(NSMutableArray), new];
    for extension in extensions.split(',') {
        let extension = NSString::from_str(extension);
        let item: Obj = if modern {
            msg_send![class!(UTType), typeWithFilenameExtension: &*extension]
        } else {
            Retained::as_ptr(&extension).cast_mut().cast()
        };
        if item.is_null() {
            return None;
        }
        let _: () = msg_send![&*array, addObject: item];
    }
    Some(array)
}

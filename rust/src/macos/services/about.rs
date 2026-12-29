use crate::macos::{is_initialized, is_quitting};
use objc2::{rc::Retained, runtime::AnyObject, AllocAnyThread, MainThreadMarker};
use objc2_app_kit::{
    NSAboutPanelOptionApplicationIcon, NSAboutPanelOptionApplicationName,
    NSAboutPanelOptionApplicationVersion, NSAboutPanelOptionCredits, NSAboutPanelOptionVersion,
    NSApplication, NSBitmapFormat, NSBitmapImageRep, NSDeviceRGBColorSpace, NSImage,
};
use objc2_foundation::{NSAttributedString, NSDictionary, NSSize, NSString};
use std::{
    ffi::{c_char, CStr},
    ptr,
};

struct Icon {
    width: i32,
    height: i32,
    pixels: *const u8,
    length: i32,
}

unsafe fn image(icon: Icon) -> Option<Retained<NSImage>> {
    let Icon {
        width,
        height,
        pixels,
        length,
    } = icon;
    if !(1..=1024).contains(&width)
        || !(1..=1024).contains(&height)
        || length != width * height * 4
        || pixels.is_null()
    {
        return None;
    }
    let bitmap = NSBitmapImageRep::initWithBitmapDataPlanes_pixelsWide_pixelsHigh_bitsPerSample_samplesPerPixel_hasAlpha_isPlanar_colorSpaceName_bitmapFormat_bytesPerRow_bitsPerPixel(
        NSBitmapImageRep::alloc(), ptr::null_mut(), width as isize, height as isize, 8, 4,
        true, false, NSDeviceRGBColorSpace, NSBitmapFormat::AlphaNonpremultiplied, width as isize * 4, 32,
    )?;
    let destination = bitmap.bitmapData();
    if destination.is_null() || bitmap.bytesPerRow() != width as isize * 4 {
        return None;
    }
    ptr::copy_nonoverlapping(pixels, destination, length as usize);
    let image = NSImage::initWithSize(NSImage::alloc(), NSSize::new(width.into(), height.into()));
    image.addRepresentation(&bitmap);
    Some(image)
}

fn object<T>(value: Retained<T>) -> Retained<AnyObject>
where
    T: objc2::ClassType<Super = objc2_foundation::NSObject> + 'static,
{
    Retained::into_super(Retained::into_super(value))
}

unsafe fn options(
    name: *const c_char,
    version: *const c_char,
    short_version: *const c_char,
    copyright: *const c_char,
    credits: *const c_char,
    icon: Icon,
) -> Option<Retained<NSDictionary<NSString, AnyObject>>> {
    let copyright_key = NSString::from_str("Copyright");
    let mut keys = Vec::new();
    let mut values = Vec::new();
    for (field, key) in [
        (name, NSAboutPanelOptionApplicationName),
        (version, NSAboutPanelOptionApplicationVersion),
        (short_version, NSAboutPanelOptionVersion),
        (copyright, &*copyright_key),
    ] {
        if !field.is_null() {
            keys.push(key);
            values.push(object(NSString::from_str(
                CStr::from_ptr(field).to_str().ok()?,
            )));
        }
    }
    if !credits.is_null() {
        let text = NSString::from_str(CStr::from_ptr(credits).to_str().ok()?);
        keys.push(NSAboutPanelOptionCredits);
        values.push(object(NSAttributedString::initWithString(
            NSAttributedString::alloc(),
            &text,
        )));
    }
    if icon.width != 0 || icon.height != 0 || !icon.pixels.is_null() || icon.length != 0 {
        keys.push(NSAboutPanelOptionApplicationIcon);
        values.push(object(image(icon)?));
    }
    Some(NSDictionary::from_retained_objects(&keys, &values))
}

#[no_mangle]
pub unsafe extern "C" fn sp_mac_show_about(
    name: *const c_char,
    version: *const c_char,
    short_version: *const c_char,
    copyright: *const c_char,
    credits: *const c_char,
    width: i32,
    height: i32,
    pixels: *const u8,
    length: i32,
) -> i32 {
    let Some(mtm) = MainThreadMarker::new() else {
        return 0;
    };
    if !is_initialized() || is_quitting() {
        return 0;
    }
    let Some(options) = options(
        name,
        version,
        short_version,
        copyright,
        credits,
        Icon {
            width,
            height,
            pixels,
            length,
        },
    ) else {
        return 0;
    };
    NSApplication::sharedApplication(mtm).orderFrontStandardAboutPanelWithOptions(&options);
    1
}

#[cfg(feature = "native-probes")]
pub(super) unsafe fn probe() {
    use objc2::msg_send;

    let build = |data: &[u8]| {
        options(
            c"Example".as_ptr(),
            c"2.3.4".as_ptr(),
            c"2.3".as_ptr(),
            c"Copyright Example".as_ptr(),
            c"Plain <credits>".as_ptr(),
            Icon {
                width: 1,
                height: 1,
                pixels: data.as_ptr(),
                length: data.len() as i32,
            },
        )
    };
    assert!(build(&[1, 2, 3]).is_none());
    let options = build(&[255, 0, 0, 128]).expect("AppKit About presentation options");
    assert_eq!(options.count(), 6);
    for (key, expected) in [
        (NSAboutPanelOptionApplicationName, "Example"),
        (NSAboutPanelOptionApplicationVersion, "2.3.4"),
        (NSAboutPanelOptionVersion, "2.3"),
        (&*NSString::from_str("Copyright"), "Copyright Example"),
    ] {
        let value = options
            .objectForKey(key)
            .unwrap()
            .downcast::<NSString>()
            .unwrap();
        assert_eq!(value.to_string(), expected);
    }
    let credits = options
        .objectForKey(NSAboutPanelOptionCredits)
        .unwrap()
        .downcast::<NSAttributedString>()
        .unwrap();
    let text: Retained<NSString> = msg_send![&*credits, string];
    assert_eq!(text.to_string(), "Plain <credits>");
    let icon = options
        .objectForKey(NSAboutPanelOptionApplicationIcon)
        .unwrap()
        .downcast::<NSImage>()
        .unwrap();
    let reps = icon.representations();
    let bitmap = reps
        .objectAtIndex(0)
        .into_super()
        .downcast::<NSBitmapImageRep>()
        .unwrap();
    assert_eq!(
        std::slice::from_raw_parts(bitmap.bitmapData(), 4),
        [255, 0, 0, 128]
    );
    println!(
        "PASS: macOS About options preserve plain credits, version fields and owned RGBA icon"
    );
}

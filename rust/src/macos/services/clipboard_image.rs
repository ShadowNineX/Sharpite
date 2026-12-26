//! Bounded ImageIO clipboard conversion. All Core Foundation objects are released locally.
use crate::abi::{sp_clipboard_image_reply_fn, sp_clipboard_image_size, SP_CLIPBOARD_IMAGE_LIMIT};
use objc2::{
    class, msg_send,
    runtime::{AnyObject, Bool},
};
use objc2_foundation::{NSPoint, NSRect, NSSize, NSString};
use std::{ffi::c_void, ptr};
type Obj = *mut c_void;
#[link(name = "AppKit", kind = "framework")]
extern "C" {
    static NSPasteboardTypePNG: *mut AnyObject;
    static NSPasteboardTypeTIFF: *mut AnyObject;
}
#[link(name = "CoreFoundation", kind = "framework")]
extern "C" {
    fn CFRelease(v: Obj);
    fn CFEqual(a: Obj, b: Obj) -> bool;
    fn CFDataGetLength(data: Obj) -> isize;
    fn CFDataGetBytePtr(data: Obj) -> *const u8;
    fn CFDataCreateWithBytesNoCopy(
        allocator: Obj,
        bytes: *const u8,
        len: isize,
        deallocator: Obj,
    ) -> Obj;
    static kCFAllocatorDefault: Obj;
    static kCFAllocatorNull: Obj;
}
#[link(name = "ImageIO", kind = "framework")]
extern "C" {
    static kCGImageSourceShouldCache: Obj;
    static kCGImagePropertyPixelWidth: Obj;
    static kCGImagePropertyPixelHeight: Obj;
    fn CGImageSourceCreateWithData(data: Obj, options: Obj) -> Obj;
    fn CGImageSourceCopyPropertiesAtIndex(source: Obj, index: usize, options: Obj) -> Obj;
    fn CGImageSourceCreateImageAtIndex(source: Obj, index: usize, options: Obj) -> Obj;
    fn CGImageDestinationCreateWithData(data: Obj, kind: Obj, count: usize, options: Obj) -> Obj;
    fn CGImageDestinationAddImage(destination: Obj, image: Obj, options: Obj);
    fn CGImageDestinationFinalize(destination: Obj) -> bool;
}
#[link(name = "CoreGraphics", kind = "framework")]
extern "C" {
    static kCGColorSpaceSRGB: Obj;
    fn CGColorSpaceCreateWithName(name: Obj) -> Obj;
    fn CGColorSpaceRelease(space: Obj);
    fn CGImageGetWidth(image: Obj) -> usize;
    fn CGImageGetHeight(image: Obj) -> usize;
    fn CGImageGetColorSpace(image: Obj) -> Obj;
    fn CGImageGetBitmapInfo(image: Obj) -> u32;
    fn CGImageGetBytesPerRow(image: Obj) -> usize;
    fn CGImageGetBitsPerComponent(image: Obj) -> usize;
    fn CGImageGetBitsPerPixel(image: Obj) -> usize;
    fn CGImageGetAlphaInfo(image: Obj) -> u32;
    fn CGImageGetDataProvider(image: Obj) -> Obj;
    fn CGDataProviderCopyData(provider: Obj) -> Obj;
    fn CGDataProviderCreateWithCFData(data: Obj) -> Obj;
    fn CGDataProviderRelease(provider: Obj);
    fn CGImageCreate(
        width: usize,
        height: usize,
        bpc: usize,
        bpp: usize,
        row: usize,
        space: Obj,
        info: u32,
        provider: Obj,
        decode: *const f64,
        interpolate: bool,
        intent: i32,
    ) -> Obj;
    fn CGImageRelease(image: Obj);
    fn CGBitmapContextCreate(
        data: Obj,
        width: usize,
        height: usize,
        bpc: usize,
        row: usize,
        space: Obj,
        info: u32,
    ) -> Obj;
    fn CGBitmapContextGetData(context: Obj) -> Obj;
    fn CGContextSetBlendMode(context: Obj, mode: i32);
    fn CGContextDrawImage(context: Obj, rect: NSRect, image: Obj);
    fn CGContextFlush(context: Obj);
    fn CGContextRelease(context: Obj);
}
unsafe fn decode(data: *mut AnyObject) -> Obj {
    if data.is_null() {
        return ptr::null_mut();
    }
    let length: usize = msg_send![data, length];
    if length == 0 || length > 2 * SP_CLIPBOARD_IMAGE_LIMIT as usize {
        return ptr::null_mut();
    }
    let no: *mut AnyObject = msg_send![class!(NSNumber), numberWithBool: Bool::NO];
    let options: *mut AnyObject = msg_send![class!(NSDictionary), dictionaryWithObject: no, forKey: kCGImageSourceShouldCache];
    let source = CGImageSourceCreateWithData(data.cast(), options.cast());
    if source.is_null() {
        return source;
    }
    let properties = CGImageSourceCopyPropertiesAtIndex(source, 0, ptr::null_mut());
    if properties.is_null() {
        CFRelease(source);
        return ptr::null_mut();
    }
    let width: *mut AnyObject =
        msg_send![properties.cast::<AnyObject>(), objectForKey: kCGImagePropertyPixelWidth];
    let height: *mut AnyObject =
        msg_send![properties.cast::<AnyObject>(), objectForKey: kCGImagePropertyPixelHeight];
    if width.is_null() || height.is_null() {
        CFRelease(properties);
        CFRelease(source);
        return ptr::null_mut();
    }
    let width: u64 = msg_send![width, unsignedLongLongValue];
    let height: u64 = msg_send![height, unsignedLongLongValue];
    let image = if width <= i32::MAX as u64
        && height <= i32::MAX as u64
        && sp_clipboard_image_size(width as i32, height as i32) != 0
    {
        CGImageSourceCreateImageAtIndex(source, 0, options.cast())
    } else {
        ptr::null_mut()
    };
    if !properties.is_null() {
        CFRelease(properties);
    }
    CFRelease(source);
    image
}
unsafe fn direct(
    image: Obj,
    srgb: Obj,
    width: i32,
    height: i32,
    length: i32,
    ctx: Obj,
    reply: unsafe extern "C" fn(Obj, i32, i32, i32, *const u8, i32),
) -> bool {
    let space = CGImageGetColorSpace(image);
    let info = CGImageGetBitmapInfo(image);
    let order = info & 0x7000;
    let stride = CGImageGetBytesPerRow(image);
    let row = width as usize * 4;
    let provider = CGImageGetDataProvider(image);
    if space.is_null()
        || !CFEqual(srgb, space)
        || CGImageGetBitsPerComponent(image) != 8
        || CGImageGetBitsPerPixel(image) != 32
        || CGImageGetAlphaInfo(image) != 3
        || (order != 0 && order != 0x4000)
        || provider.is_null()
        || stride < row
        || stride > SP_CLIPBOARD_IMAGE_LIMIT as usize / height as usize
    {
        return false;
    }
    let bytes = CGDataProviderCopyData(provider);
    if bytes.is_null() {
        return false;
    }
    let mut delivered = false;
    if CFDataGetLength(bytes) >= 0
        && CFDataGetLength(bytes) as usize >= stride * (height as usize - 1) + row
    {
        let pixels = CFDataGetBytePtr(bytes);
        if !pixels.is_null() {
            if stride == row {
                reply(ctx, 1, width, height, pixels, length);
            } else {
                let mut out = vec![0u8; length as usize];
                for y in 0..height as usize {
                    ptr::copy_nonoverlapping(
                        pixels.add(y * stride),
                        out.as_mut_ptr().add(y * row),
                        row,
                    );
                }
                reply(ctx, 1, width, height, out.as_ptr(), length);
            }
            delivered = true;
        }
    }
    CFRelease(bytes);
    delivered
}
unsafe fn draw(
    image: Obj,
    srgb: Obj,
    width: i32,
    height: i32,
    length: i32,
    ctx: Obj,
    reply: unsafe extern "C" fn(Obj, i32, i32, i32, *const u8, i32),
) -> bool {
    let bitmap = CGBitmapContextCreate(
        ptr::null_mut(),
        width as usize,
        height as usize,
        8,
        width as usize * 4,
        srgb,
        1 | 0x4000,
    );
    if bitmap.is_null() {
        return false;
    }
    let pixels = CGBitmapContextGetData(bitmap).cast::<u8>();
    if !pixels.is_null() {
        CGContextSetBlendMode(bitmap, 17); // kCGBlendModeCopy
        CGContextDrawImage(
            bitmap,
            NSRect::new(
                NSPoint::new(0.0, 0.0),
                NSSize::new(width as f64, height as f64),
            ),
            image,
        );
        CGContextFlush(bitmap);
        for i in (0..length as usize).step_by(4) {
            let alpha = *pixels.add(i + 3) as u32;
            if alpha > 0 && alpha < 255 {
                for c in 0..3 {
                    let p = pixels.add(i + c);
                    *p = (((*p as u32) * 255 + alpha / 2) / alpha).min(255) as u8;
                }
            }
        }
        reply(ctx, 1, width, height, pixels, length);
    }
    CGContextRelease(bitmap);
    !pixels.is_null()
}
#[no_mangle]
pub unsafe extern "C" fn sp_clipboard_read_image(ctx: Obj, reply: sp_clipboard_image_reply_fn) {
    let Some(reply) = reply else {
        return;
    };
    objc2::rc::autoreleasepool(|_| {
        let pasteboard: *mut AnyObject = msg_send![class!(NSPasteboard), generalPasteboard];
        if pasteboard.is_null() {
            reply(ctx, -1, 0, 0, ptr::null(), 0);
            return;
        }
        let jpeg = NSString::from_str("public.jpeg");
        let bmp = NSString::from_str("com.microsoft.bmp");
        let gif = NSString::from_str("com.compuserve.gif");
        let webp = NSString::from_str("org.webmproject.webp");
        let types = [
            NSPasteboardTypePNG,
            NSPasteboardTypeTIFF,
            (&*jpeg as *const NSString).cast_mut().cast(),
            (&*bmp as *const NSString).cast_mut().cast(),
            (&*gif as *const NSString).cast_mut().cast(),
            (&*webp as *const NSString).cast_mut().cast(),
        ];
        let types: *mut AnyObject =
            msg_send![class!(NSArray), arrayWithObjects: types.as_ptr(), count: types.len()];
        let kind: *mut AnyObject = msg_send![pasteboard, availableTypeFromArray: types];
        if kind.is_null() {
            reply(
                ctx,
                if pasteboard.is_null() { -1 } else { 0 },
                0,
                0,
                ptr::null(),
                0,
            );
            return;
        }
        let data: *mut AnyObject = msg_send![pasteboard, dataForType: kind];
        let image = decode(data);
        if image.is_null() {
            reply(ctx, -1, 0, 0, ptr::null(), 0);
            return;
        }
        let w = CGImageGetWidth(image);
        let h = CGImageGetHeight(image);
        let length = if w <= i32::MAX as usize && h <= i32::MAX as usize {
            sp_clipboard_image_size(w as i32, h as i32)
        } else {
            0
        };
        let mut delivered = false;
        if length > 0 {
            let srgb = CGColorSpaceCreateWithName(kCGColorSpaceSRGB);
            if !srgb.is_null() {
                delivered = direct(image, srgb, w as i32, h as i32, length, ctx, reply)
                    || draw(image, srgb, w as i32, h as i32, length, ctx, reply);
                CGColorSpaceRelease(srgb);
            }
        }
        CGImageRelease(image);
        if !delivered {
            reply(ctx, -1, 0, 0, ptr::null(), 0);
        }
    });
}
unsafe fn encode(image: Obj, kind: *mut AnyObject) -> *mut AnyObject {
    let data: *mut AnyObject = msg_send![class!(NSMutableData), data];
    let dest = CGImageDestinationCreateWithData(data.cast(), kind.cast(), 1, ptr::null_mut());
    if dest.is_null() {
        return ptr::null_mut();
    }
    CGImageDestinationAddImage(dest, image, ptr::null_mut());
    let ok = CGImageDestinationFinalize(dest);
    CFRelease(dest);
    if ok {
        data
    } else {
        ptr::null_mut()
    }
}
#[no_mangle]
pub unsafe extern "C" fn sp_clipboard_write_image(
    width: i32,
    height: i32,
    data: *const u8,
    length: i32,
) -> i32 {
    if data.is_null() || length <= 0 || sp_clipboard_image_size(width, height) != length {
        return 0;
    }
    objc2::rc::autoreleasepool(|_| {
        let bytes = CFDataCreateWithBytesNoCopy(
            kCFAllocatorDefault,
            data,
            length as isize,
            kCFAllocatorNull,
        );
        if bytes.is_null() {
            return 0;
        }
        let provider = CGDataProviderCreateWithCFData(bytes);
        CFRelease(bytes);
        if provider.is_null() {
            return 0;
        }
        let srgb = CGColorSpaceCreateWithName(kCGColorSpaceSRGB);
        let image = if srgb.is_null() {
            ptr::null_mut()
        } else {
            CGImageCreate(
                width as usize,
                height as usize,
                8,
                32,
                width as usize * 4,
                srgb,
                3 | 0x4000,
                provider,
                ptr::null(),
                false,
                0,
            )
        };
        if !srgb.is_null() {
            CGColorSpaceRelease(srgb);
        }
        CGDataProviderRelease(provider);
        if image.is_null() {
            return 0;
        }
        let png = encode(image, NSPasteboardTypePNG);
        let tiff = if png.is_null() {
            ptr::null_mut()
        } else {
            encode(image, NSPasteboardTypeTIFF)
        };
        CGImageRelease(image);
        if png.is_null() {
            return 0;
        }
        let item: *mut AnyObject = msg_send![class!(NSPasteboardItem), new];
        let ok: Bool = msg_send![item, setData: png, forType: NSPasteboardTypePNG];
        if !ok.as_bool() {
            let _: () = msg_send![item, release];
            return 0;
        }
        if !tiff.is_null() {
            let _: Bool = msg_send![item, setData: tiff, forType: NSPasteboardTypeTIFF];
        }
        let list: *mut AnyObject = msg_send![class!(NSArray), arrayWithObject: item];
        let pasteboard: *mut AnyObject = msg_send![class!(NSPasteboard), generalPasteboard];
        let _: isize = msg_send![pasteboard, clearContents];
        let result: Bool = msg_send![pasteboard, writeObjects: list];
        let _: () = msg_send![item, release];
        i32::from(result.as_bool())
    })
}

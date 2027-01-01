//! AppKit print operations for WKWebView content.
use objc2::{msg_send, rc::Retained, runtime::AnyObject};
use objc2_app_kit::{NSPrintInfo, NSPrintOperation};
use objc2_foundation::{NSPoint, NSRect};

pub(super) unsafe fn operation(
    view: *mut AnyObject,
    info: &NSPrintInfo,
) -> Option<Retained<NSPrintOperation>> {
    let operation: Option<Retained<NSPrintOperation>> =
        msg_send![view, printOperationWithPrintInfo: info];
    let operation = operation?;
    let print_view = operation.view()?;
    let frame = print_view.frame();
    if frame.size.width <= 0.0 || frame.size.height <= 0.0 {
        // WebKit can leave the printing view empty until AppKit asks to paginate.
        let bounds: NSRect = msg_send![view, bounds];
        if bounds.size.width <= 0.0 || bounds.size.height <= 0.0 {
            return None;
        }
        print_view.setFrame(NSRect::new(NSPoint::new(0.0, 0.0), bounds.size));
    }
    Some(operation)
}

#[cfg(feature = "native-probes")]
#[link(name = "PDFKit", kind = "framework")]
extern "C" {}

#[cfg(feature = "native-probes")]
pub(super) unsafe fn probe() {
    use super::{entry, probe::pump, webview};
    use objc2::{
        class,
        rc::Allocated,
        runtime::{Bool, ClassBuilder, Sel},
        sel,
    };
    use objc2_app_kit::{NSPrintJobSavingURL, NSPrintSaveJob, NSWindow};
    use objc2_foundation::{NSSize, NSString, NSURL};
    use std::{
        env,
        ffi::c_void,
        fs,
        path::PathBuf,
        process,
        ptr::{null, null_mut},
        sync::atomic::{AtomicU8, Ordering},
        time::{Duration, Instant},
    };

    const ID: i32 = 776;
    const TITLE: &str = "Sharpite print fixture";
    const MARKER: &str = "SHARPITEWKPRINT58";
    static RESULT: AtomicU8 = AtomicU8::new(0);

    unsafe extern "C-unwind" fn finished(
        _: *mut AnyObject,
        _: Sel,
        _: *mut NSPrintOperation,
        success: Bool,
        _: *mut c_void,
    ) {
        RESULT.store(1 + u8::from(success.as_bool()), Ordering::Release);
    }

    let target = PathBuf::from(env::var_os("CARGO_TARGET_DIR").expect("native probe output path"));
    let work = target.join(format!("macos-print-{}", process::id()));
    fs::create_dir(&work).expect("create private print directory");
    let path = work
        .canonicalize()
        .expect("absolute print directory")
        .join("page.pdf");
    let url = NSURL::fileURLWithPath(&NSString::from_str(
        path.to_str().expect("UTF-8 print path"),
    ));

    assert_eq!(
        webview::sp_create_window(
            ID,
            c"Sharpite print fixture".as_ptr(),
            420,
            300,
            c"about:blank".as_ptr(),
            null(),
            0,
            0,
            c"".as_ptr(),
            0,
        ),
        1
    );
    webview::sp_show(ID);
    let window = entry(ID).expect("print fixture window");
    let html = NSString::from_str(&format!(
        "<!doctype html><title>{TITLE}</title><p>{MARKER}</p>"
    ));
    let navigation: *mut AnyObject =
        msg_send![window.view, loadHTMLString: &*html, baseURL: null::<NSURL>()];
    assert!(!navigation.is_null(), "WebKit refused fixture HTML");
    let deadline = Instant::now() + Duration::from_secs(10);
    loop {
        let loading: Bool = msg_send![window.view, isLoading];
        let title: Option<Retained<NSString>> = msg_send![window.view, title];
        if !loading.as_bool() && title.is_some_and(|title| title.to_string() == TITLE) {
            break;
        }
        assert!(
            Instant::now() < deadline,
            "timed out loading printable HTML"
        );
        pump(0.05);
    }

    let info = NSPrintInfo::new();
    info.setPaperSize(NSSize::new(612.0, 792.0));
    info.setJobDisposition(NSPrintSaveJob);
    let attributes = info.dictionary();
    let _: () = msg_send![&*attributes, setObject: &*url, forKey: NSPrintJobSavingURL];
    let operation = operation(window.view, &info).expect("WebKit print operation");
    operation.setShowsPrintPanel(false);
    operation.setShowsProgressPanel(false);
    let active_info = operation.printInfo();
    assert_eq!(
        active_info.jobDisposition().to_string(),
        NSPrintSaveJob.to_string()
    );
    let output: Option<Retained<NSURL>> =
        msg_send![&*active_info.dictionary(), objectForKey: NSPrintJobSavingURL];
    let output = output.expect("private PDF destination");
    let same_url: Bool = msg_send![&*output, isEqual: &*url];
    assert!(
        same_url.as_bool(),
        "print operation changed the PDF destination"
    );
    let selector = sel!(sharpitePrintDidRun:success:contextInfo:);
    let mut delegate = ClassBuilder::new(c"SharpitePrintProbeDelegate", class!(NSObject))
        .expect("private print completion delegate class");
    delegate.add_method(
        selector,
        finished
            as unsafe extern "C-unwind" fn(
                *mut AnyObject,
                Sel,
                *mut NSPrintOperation,
                Bool,
                *mut c_void,
            ),
    );
    let delegate: Retained<AnyObject> = msg_send![delegate.register(), new];
    let owner = window
        .window
        .cast::<NSWindow>()
        .as_ref()
        .expect("print owner window");
    operation.runOperationModalForWindow_delegate_didRunSelector_contextInfo(
        owner,
        Some(&delegate),
        Some(selector),
        null_mut(),
    );
    let deadline = Instant::now() + Duration::from_secs(20);
    while RESULT.load(Ordering::Acquire) == 0 {
        assert!(
            Instant::now() < deadline,
            "timed out waiting for PDF printing"
        );
        pump(0.05);
    }
    assert!(
        RESULT.load(Ordering::Acquire) == 2,
        "WebKit failed to print the fixture to PDF"
    );

    let pdf: Allocated<AnyObject> = msg_send![class!(PDFDocument), alloc];
    let pdf: Option<Retained<AnyObject>> = msg_send![pdf, initWithURL: &*url];
    let pdf = pdf.expect("read printed PDF");
    let pages: usize = msg_send![&*pdf, pageCount];
    let text: Option<Retained<NSString>> = msg_send![&*pdf, string];
    assert_eq!(pages, 1, "unexpected printed page count");
    assert!(
        text.is_some_and(|text| text.to_string().contains(MARKER)),
        "printed PDF missed the fixture text"
    );
    drop(pdf);
    drop(operation);
    webview::sp_close(ID);
    fs::remove_file(path).expect("remove printed fixture");
    fs::remove_dir(work).expect("remove private print directory");
    println!("PASS: WKWebView printed one page with the expected HTML text to a private PDF");
}

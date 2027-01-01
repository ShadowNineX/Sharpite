//! Windows Composition owns the WebView2 visual and the corresponding HWND input region.
use super::{window, ICoreWebView2CompositionController, Window};
use std::cell::{Cell, RefCell};
use std::mem::{size_of, size_of_val};
use std::ptr::null;
use std::time::{Duration, Instant};
use windows::core::{Error, IUnknown, Interface, Result};
use windows::Foundation::Size;
use windows::Graphics::DirectX::{DirectXAlphaMode, DirectXPixelFormat};
use windows::System::{DispatcherQueue, DispatcherQueueController};
use windows::Win32::Foundation::{E_FAIL, E_INVALIDARG, HWND, POINT, RECT};
use windows::Win32::Graphics::Direct2D::Common::{
    D2D1_ALPHA_MODE_PREMULTIPLIED, D2D1_PIXEL_FORMAT, D2D_RECT_F, D2D_SIZE_U,
};
use windows::Win32::Graphics::Direct2D::{
    D2D1CreateDevice, ID2D1DeviceContext, D2D1_BITMAP_PROPERTIES1,
    D2D1_INTERPOLATION_MODE_NEAREST_NEIGHBOR, D2D1_PRIMITIVE_BLEND_COPY, D2D1_UNIT_MODE_PIXELS,
};
use windows::Win32::Graphics::Direct3D::{
    D3D_DRIVER_TYPE, D3D_DRIVER_TYPE_HARDWARE, D3D_DRIVER_TYPE_WARP,
};
use windows::Win32::Graphics::Direct3D11::{
    D3D11CreateDevice, ID3D11Device, D3D11_CREATE_DEVICE_BGRA_SUPPORT, D3D11_SDK_VERSION,
};
use windows::Win32::Graphics::Dxgi::{Common::DXGI_FORMAT_B8G8R8A8_UNORM, IDXGIDevice};
use windows::Win32::Graphics::Gdi::{
    ClientToScreen, CreateRectRgn, DeleteObject, ExtCreateRegion, OffsetRgn, SetWindowRgn, HGDIOBJ,
    HRGN, RDH_RECTANGLES, RGNDATAHEADER,
};
use windows::Win32::Graphics::Imaging::{
    CLSID_WICImagingFactory, GUID_ContainerFormatPng, GUID_WICPixelFormat32bppPBGRA,
    IWICImagingFactory, WICBitmapDitherTypeNone, WICBitmapPaletteTypeCustom,
    WICDecodeMetadataCacheOnDemand,
};
use windows::Win32::System::Com::{CoCreateInstance, CLSCTX_INPROC_SERVER};
use windows::Win32::System::WinRT::Composition::{
    ICompositionDrawingSurfaceInterop, ICompositorDesktopInterop, ICompositorInterop,
};
use windows::Win32::System::WinRT::{
    CreateDispatcherQueueController, DispatcherQueueOptions, RoInitialize, RoUninitialize,
    DQTAT_COM_NONE, DQTYPE_THREAD_CURRENT, RO_INIT_SINGLETHREADED,
};
use windows::Win32::UI::WindowsAndMessaging::{
    DispatchMessageW, GetWindowRect, MsgWaitForMultipleObjectsEx, PeekMessageW, PostQuitMessage,
    TranslateMessage, MSG, MWMO_INPUTAVAILABLE, PM_REMOVE, QS_ALLINPUT, WM_QUIT,
};
use windows::UI::Composition::Desktop::DesktopWindowTarget;
use windows::UI::Composition::{
    CompositionBitmapInterpolationMode, CompositionDrawingSurface, CompositionGraphicsDevice,
    CompositionStretch, CompositionVisualSurface, Compositor, ContainerVisual, SpriteVisual,
    Visual,
};

pub(super) const MAX_PNG_BYTES: usize = 8 * 1024 * 1024;
const MAX_DIMENSION: u32 = 4096;
const MAX_REGION_RECTANGLES: usize = 8192;

thread_local! {
    static DISPATCHER: RefCell<Option<DispatcherQueueController>> = const { RefCell::new(None) };
    static ACTIVE_OPERATIONS: Cell<usize> = const { Cell::new(0) };
    static SHUTDOWN_REQUESTED: Cell<bool> = const { Cell::new(false) };
}

struct Apartment;

impl Apartment {
    fn new() -> Result<Self> {
        // Successful initialization, including S_FALSE, requires one matching uninitialize.
        unsafe { RoInitialize(RO_INIT_SINGLETHREADED)? };
        Ok(Self)
    }
}

impl Drop for Apartment {
    fn drop(&mut self) {
        unsafe { RoUninitialize() };
    }
}

fn ensure_dispatcher() -> Result<()> {
    if DispatcherQueue::GetForCurrentThread().is_err() {
        let queue = unsafe {
            CreateDispatcherQueueController(DispatcherQueueOptions {
                dwSize: size_of::<DispatcherQueueOptions>() as u32,
                threadType: DQTYPE_THREAD_CURRENT,
                apartmentType: DQTAT_COM_NONE,
            })?
        };
        DISPATCHER.replace(Some(queue));
    }
    Ok(())
}

pub(super) struct Operation;

impl Operation {
    pub(super) fn begin() -> Self {
        ACTIVE_OPERATIONS.set(ACTIVE_OPERATIONS.get() + 1);
        Self
    }
}

impl Drop for Operation {
    fn drop(&mut self) {
        let remaining = ACTIVE_OPERATIONS.get() - 1;
        ACTIVE_OPERATIONS.set(remaining);
        if remaining == 0 && SHUTDOWN_REQUESTED.replace(false) {
            shutdown();
        }
    }
}

pub(super) fn shutdown() {
    if ACTIVE_OPERATIONS.get() != 0 {
        SHUTDOWN_REQUESTED.set(true);
        return;
    }
    let Some(queue) = DISPATCHER.take() else {
        return;
    };
    let Ok(_apartment) = Apartment::new() else {
        return;
    };
    let Ok(action) = queue.ShutdownQueueAsync() else {
        return;
    };
    let deadline = Instant::now() + Duration::from_secs(2);
    let mut quit = None;
    // Called after the last webview detaches. The queue drains on this same STA.
    const ASYNC_STARTED: i32 = 0;
    while action
        .Status()
        .is_ok_and(|status| status.0 == ASYNC_STARTED)
        && Instant::now() < deadline
    {
        unsafe {
            let mut message = MSG::default();
            if PeekMessageW(&mut message, None, 0, 0, PM_REMOVE).as_bool() {
                if message.message == WM_QUIT {
                    quit = Some(message.wParam.0 as i32);
                } else {
                    let _ = TranslateMessage(&message);
                    DispatchMessageW(&message);
                }
            } else {
                MsgWaitForMultipleObjectsEx(None, 15, QS_ALLINPUT, MWMO_INPUTAVAILABLE);
            }
        }
    }
    if let Some(exit_code) = quit {
        unsafe { PostQuitMessage(exit_code) };
    }
}

struct MaskImage {
    width: u32,
    height: u32,
    pixels: Vec<u8>,
}

impl MaskImage {
    fn decode(png: &[u8]) -> Result<Self> {
        if png.len() < 33
            || png.len() > MAX_PNG_BYTES
            || &png[..16] != b"\x89PNG\r\n\x1a\n\0\0\0\x0dIHDR"
        {
            return Err(Error::new(E_INVALIDARG, "Expected a bounded PNG image"));
        }
        let width = u32::from_be_bytes([png[16], png[17], png[18], png[19]]);
        let height = u32::from_be_bytes([png[20], png[21], png[22], png[23]]);
        if width == 0 || height == 0 || width > MAX_DIMENSION || height > MAX_DIMENSION {
            return Err(Error::new(
                E_INVALIDARG,
                "PNG mask dimensions exceed the limit",
            ));
        }

        // The WIC memory stream borrows png only while its decoder and converter are in scope.
        unsafe {
            let factory: IWICImagingFactory = CoCreateInstance(
                &CLSID_WICImagingFactory,
                None::<&IUnknown>,
                CLSCTX_INPROC_SERVER,
            )?;
            let stream = factory.CreateStream()?;
            stream.InitializeFromMemory(png)?;
            let decoder = factory.CreateDecoder(&GUID_ContainerFormatPng, null())?;
            decoder.Initialize(&stream, WICDecodeMetadataCacheOnDemand)?;
            let frame = decoder.GetFrame(0)?;
            let (mut decoded_width, mut decoded_height) = (0, 0);
            frame.GetSize(&mut decoded_width, &mut decoded_height)?;
            if (width, height) != (decoded_width, decoded_height) {
                return Err(Error::new(
                    E_INVALIDARG,
                    "PNG mask dimensions changed during decoding",
                ));
            }
            let converter = factory.CreateFormatConverter()?;
            converter.Initialize(
                &frame,
                &GUID_WICPixelFormat32bppPBGRA,
                WICBitmapDitherTypeNone,
                None,
                0.0,
                WICBitmapPaletteTypeCustom,
            )?;
            let stride = width * 4;
            let mut pixels = vec![0; (stride * height) as usize];
            converter.CopyPixels(null(), stride, &mut pixels)?;
            Ok(Self {
                width,
                height,
                pixels,
            })
        }
    }
}

struct HitShape {
    width: u32,
    height: u32,
    rectangles: Vec<RECT>,
}

impl HitShape {
    fn new(width: u32, height: u32, opaque: impl Fn(usize) -> bool) -> Result<Self> {
        let mut rectangles: Vec<RECT> = Vec::new();
        let mut runs = Vec::new();
        let mut previous_band = 0;
        for y in 0..height {
            let top = y as i32;
            let bottom = top + 1;
            let row = y * width;
            runs.clear();
            let mut x = 0;
            while x < width {
                if !opaque((row + x) as usize) {
                    x += 1;
                    continue;
                }
                let start = x;
                while x < width && opaque((row + x) as usize) {
                    x += 1;
                }
                runs.push(RECT {
                    left: start as i32,
                    top,
                    right: x as i32,
                    bottom,
                });
            }
            let previous = &mut rectangles[previous_band..];
            if previous.len() == runs.len()
                && previous.iter().zip(&runs).all(|(old, new)| {
                    old.left == new.left && old.right == new.right && old.bottom == new.top
                })
            {
                for rectangle in previous {
                    rectangle.bottom = bottom;
                }
                continue;
            }
            if rectangles.len() + runs.len() > MAX_REGION_RECTANGLES {
                return Err(Error::new(
                    E_INVALIDARG,
                    "PNG mask exceeds the native hit region limit",
                ));
            }
            previous_band = rectangles.len();
            rectangles.extend_from_slice(&runs);
        }
        Ok(Self {
            width,
            height,
            rectangles,
        })
    }

    fn region(&self, bounds: RECT) -> Result<Region> {
        let (width, height) = dimensions(bounds);
        let mut rectangles: Vec<RECT> = Vec::with_capacity(self.rectangles.len());
        for rectangle in &self.rectangles {
            let left = scaled_boundary(rectangle.left as u32, width, self.width);
            let right = scaled_boundary(rectangle.right as u32, width, self.width);
            let top = scaled_boundary(rectangle.top as u32, height, self.height);
            let bottom = scaled_boundary(rectangle.bottom as u32, height, self.height);
            if left == right || top == bottom {
                continue;
            }
            if let Some(last) = rectangles
                .last_mut()
                .filter(|last| last.top == top && last.bottom == bottom && last.right == left)
            {
                last.right = right;
            } else {
                rectangles.push(RECT {
                    left,
                    top,
                    right,
                    bottom,
                });
            }
        }
        Region::from_rectangles(&rectangles)
    }
}

struct Region(HRGN);

impl Region {
    fn from_rectangles(rectangles: &[RECT]) -> Result<Self> {
        if rectangles.is_empty() {
            return Self::from_handle(unsafe { CreateRectRgn(0, 0, 0, 0) });
        }
        let rectangle_bytes = size_of_val(rectangles);
        let bytes = size_of::<RGNDATAHEADER>() + rectangle_bytes;
        let mut buffer = vec![0u32; bytes / size_of::<u32>()];
        let header = RGNDATAHEADER {
            dwSize: size_of::<RGNDATAHEADER>() as u32,
            iType: RDH_RECTANGLES,
            nCount: rectangles.len() as u32,
            nRgnSize: rectangle_bytes as u32,
            rcBound: RECT {
                left: rectangles
                    .iter()
                    .map(|rectangle| rectangle.left)
                    .min()
                    .unwrap_or(0),
                top: rectangles[0].top,
                right: rectangles
                    .iter()
                    .map(|rectangle| rectangle.right)
                    .max()
                    .unwrap_or(0),
                bottom: rectangles[rectangles.len() - 1].bottom,
            },
        };
        // RGNDATA is a DWORD-aligned header followed by its sorted RECT array.
        unsafe {
            let raw = buffer.as_mut_ptr().cast::<RGNDATAHEADER>();
            raw.write(header);
            raw.add(1)
                .cast::<RECT>()
                .copy_from_nonoverlapping(rectangles.as_ptr(), rectangles.len());
            Self::from_handle(ExtCreateRegion(None, bytes as u32, raw.cast()))
        }
    }

    fn from_handle(handle: HRGN) -> Result<Self> {
        if handle.is_invalid() {
            return Err(Error::new(
                E_FAIL,
                "Could not create the PNG mask hit region",
            ));
        }
        Ok(Self(handle))
    }

    fn apply(mut self, hwnd: HWND) -> Result<()> {
        apply_region(hwnd, Some(self.0))?;
        self.0 = HRGN::default(); // The HWND owns the region after a successful call.
        Ok(())
    }

    fn offset(&self, x: i32, y: i32) -> Result<()> {
        if (x != 0 || y != 0) && unsafe { OffsetRgn(self.0, x, y) }.0 == 0 {
            return Err(Error::new(
                E_FAIL,
                "Could not align the PNG hit region to the client area",
            ));
        }
        Ok(())
    }
}

impl Drop for Region {
    fn drop(&mut self) {
        if !self.0.is_invalid() {
            let _ = unsafe { DeleteObject(HGDIOBJ(self.0 .0)) };
        }
    }
}

fn apply_region(hwnd: HWND, handle: Option<HRGN>) -> Result<()> {
    if unsafe { SetWindowRgn(hwnd, handle, true) } == 0 {
        return Err(Error::new(
            E_FAIL,
            "Could not change the PNG mask hit region",
        ));
    }
    Ok(())
}

fn client_offset(hwnd: HWND) -> Result<(i32, i32)> {
    let mut outer = RECT::default();
    let mut client = POINT::default();
    unsafe {
        GetWindowRect(hwnd, &mut outer)?;
        ClientToScreen(hwnd, &mut client).ok()?;
    }
    // SetWindowRgn uses the outer HWND origin. The visual uses the client origin.
    Ok((client.x - outer.left, client.y - outer.top))
}

fn scaled_boundary(position: u32, extent: i32, source_size: u32) -> i32 {
    // Match nearest-neighbor sampling at destination pixel centers.
    let source = i64::from(source_size);
    ((2 * i64::from(position) * i64::from(extent) + source - 1) / (2 * source)) as i32
}

fn dimensions(bounds: RECT) -> (i32, i32) {
    (
        bounds.right.saturating_sub(bounds.left).max(0),
        bounds.bottom.saturating_sub(bounds.top).max(0),
    )
}

fn graphics_device(compositor: &Compositor) -> Result<CompositionGraphicsDevice> {
    fn create_device(driver: D3D_DRIVER_TYPE) -> Result<ID3D11Device> {
        let mut device = None;
        unsafe {
            D3D11CreateDevice(
                None,
                driver,
                Default::default(),
                D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                None,
                D3D11_SDK_VERSION,
                Some(&mut device),
                None,
                None,
            )?;
        }
        device.ok_or_else(|| Error::new(E_FAIL, "Direct3D returned no device"))
    }

    let d3d =
        create_device(D3D_DRIVER_TYPE_HARDWARE).or_else(|_| create_device(D3D_DRIVER_TYPE_WARP))?;
    let dxgi = d3d.cast::<IDXGIDevice>()?;
    unsafe {
        let d2d = D2D1CreateDevice(&dxgi, None)?;
        compositor
            .cast::<ICompositorInterop>()?
            .CreateGraphicsDevice(&d2d)
    }
}

fn upload_mask(
    graphics: &CompositionGraphicsDevice,
    image: &MaskImage,
) -> Result<CompositionDrawingSurface> {
    let surface = graphics.CreateDrawingSurface(
        Size {
            Width: image.width as f32,
            Height: image.height as f32,
        },
        DirectXPixelFormat::B8G8R8A8UIntNormalized,
        DirectXAlphaMode::Premultiplied,
    )?;
    let interop = surface.cast::<ICompositionDrawingSurfaceInterop>()?;
    let mut offset = POINT::default();
    // A successful BeginDraw must be paired with EndDraw even when the bitmap upload fails.
    unsafe {
        let context: ID2D1DeviceContext = interop.BeginDraw(None, &mut offset)?;
        let result = (|| {
            let properties = D2D1_BITMAP_PROPERTIES1 {
                pixelFormat: D2D1_PIXEL_FORMAT {
                    format: DXGI_FORMAT_B8G8R8A8_UNORM,
                    alphaMode: D2D1_ALPHA_MODE_PREMULTIPLIED,
                },
                dpiX: 96.0,
                dpiY: 96.0,
                ..Default::default()
            };
            let bitmap = context.CreateBitmap(
                D2D_SIZE_U {
                    width: image.width,
                    height: image.height,
                },
                Some(image.pixels.as_ptr().cast()),
                image.width * 4,
                &properties,
            )?;
            let bounds = D2D_RECT_F {
                left: offset.x as f32,
                top: offset.y as f32,
                right: offset.x as f32 + image.width as f32,
                bottom: offset.y as f32 + image.height as f32,
            };
            context.SetUnitMode(D2D1_UNIT_MODE_PIXELS);
            context.SetPrimitiveBlend(D2D1_PRIMITIVE_BLEND_COPY);
            context.DrawBitmap(
                &bitmap,
                Some(&bounds),
                1.0,
                D2D1_INTERPOLATION_MODE_NEAREST_NEIGHBOR,
                None,
                None,
            );
            context.Flush(None, None)
        })();
        let end = interop.EndDraw();
        result?;
        end?;
    }
    Ok(surface)
}

struct Mask {
    source: CompositionVisualSurface,
    visual: SpriteVisual,
    shape: HitShape,
}

impl Mask {
    fn size(&self, bounds: RECT) -> Result<()> {
        let (width, height) = dimensions(bounds);
        let mut size = self.visual.Size()?;
        size.X = width.max(1) as f32;
        size.Y = height.max(1) as f32;
        self.source.SetSourceSize(size)?;
        self.visual.SetSize(size)
    }
}

pub(super) struct Surface {
    hwnd: HWND,
    controller: ICoreWebView2CompositionController,
    target: DesktopWindowTarget,
    content: ContainerVisual,
    compositor: Compositor,
    graphics: Option<CompositionGraphicsDevice>,
    mask: Option<Mask>,
    bounds: Cell<RECT>,
    hit_offset: Cell<(i32, i32)>,
    _apartment: Apartment,
}

impl Surface {
    pub(super) fn new(
        hwnd: HWND,
        controller: &ICoreWebView2CompositionController,
        bounds: RECT,
    ) -> Result<Self> {
        let apartment = Apartment::new()?;
        ensure_dispatcher()?;
        let compositor = Compositor::new()?;
        let target = unsafe {
            compositor
                .cast::<ICompositorDesktopInterop>()?
                .CreateDesktopWindowTarget(hwnd, true)?
        };
        let content = compositor.CreateContainerVisual()?;
        target.SetRoot(&content)?;
        let visual = content.cast::<IUnknown>()?;
        unsafe { controller.SetRootVisualTarget(&visual)? };
        Ok(Self {
            hwnd,
            controller: controller.clone(),
            target,
            content,
            compositor,
            graphics: None,
            mask: None,
            bounds: Cell::new(bounds),
            hit_offset: Cell::new((0, 0)),
            _apartment: apartment,
        })
    }

    fn restore_root(&self) {
        if let Some(mask) = &self.mask {
            let _ = self.target.SetRoot(&mask.visual);
        } else {
            let _ = self.target.SetRoot(&self.content);
        }
    }

    pub(super) fn set_mask(&mut self, png: &[u8]) -> Result<()> {
        let image = MaskImage::decode(png)?;
        // Bound complexity in source pixels once. Zooming an accepted mask never adds runs.
        let shape = HitShape::new(image.width, image.height, |index| {
            image.pixels[index * 4 + 3] != 0
        })?;
        let bounds = self.bounds.get();
        let offset = client_offset(self.hwnd)?;
        let region = shape.region(bounds)?;
        region.offset(offset.0, offset.1)?;
        if self.graphics.is_none() {
            self.graphics = Some(graphics_device(&self.compositor)?);
        }
        let graphics = self
            .graphics
            .as_ref()
            .ok_or_else(|| Error::new(E_FAIL, "No composition graphics device"))?;
        let drawing = upload_mask(graphics, &image)?;
        let alpha_brush = self.compositor.CreateSurfaceBrushWithSurface(&drawing)?;
        alpha_brush.SetStretch(CompositionStretch::Fill)?;
        alpha_brush
            .SetBitmapInterpolationMode(CompositionBitmapInterpolationMode::NearestNeighbor)?;
        let source = self.compositor.CreateVisualSurface()?;
        source.SetSourceVisual(&self.content)?;
        let brush = self.compositor.CreateMaskBrush()?;
        brush.SetSource(&self.compositor.CreateSurfaceBrushWithSurface(&source)?)?;
        brush.SetMask(&alpha_brush)?;
        let visual = self.compositor.CreateSpriteVisual()?;
        visual.SetBrush(&brush)?;
        let mask = Mask {
            source,
            visual,
            shape,
        };
        mask.size(bounds)?;
        self.target.SetRoot(&mask.visual)?;
        if let Err(error) = region.apply(self.hwnd) {
            self.restore_root();
            return Err(error);
        }
        self.mask = Some(mask);
        self.hit_offset.set(offset);
        Ok(())
    }

    pub(super) fn clear(&mut self) -> Result<()> {
        if self.mask.is_none() {
            return Ok(());
        }
        self.target.SetRoot(&self.content)?;
        if let Err(error) = apply_region(self.hwnd, None) {
            self.restore_root();
            return Err(error);
        }
        self.mask = None;
        Ok(())
    }

    pub(super) fn resize(&self, bounds: RECT) -> Result<()> {
        let old = self.bounds.get();
        if let Some(mask) = &self.mask {
            let offset = client_offset(self.hwnd)?;
            if dimensions(old) == dimensions(bounds) && self.hit_offset.get() == offset {
                return Ok(());
            }
            let region = mask.shape.region(bounds)?;
            region.offset(offset.0, offset.1)?;
            if let Err(error) = mask.size(bounds).and_then(|_| region.apply(self.hwnd)) {
                let _ = mask.size(old);
                return Err(error);
            }
            self.hit_offset.set(offset);
        }
        self.bounds.set(bounds);
        Ok(())
    }
}

impl Drop for Surface {
    fn drop(&mut self) {
        let _ = unsafe { self.controller.SetRootVisualTarget(None::<&IUnknown>) };
        let _ = self.target.SetRoot(None::<&Visual>);
        if self.mask.is_some() {
            let _ = apply_region(self.hwnd, None);
        }
    }
}

pub(super) fn with_surface<T>(w: &Window, update: impl FnOnce(&mut Surface) -> T) -> Option<T> {
    // SetWindowRgn can call the HWND procedure synchronously. A reentrant close must be able
    // to retire the window, and a nested bounds callback must not re-enter this surface.
    let _operation = Operation::begin();
    let mut surface = w.composition.take()?;
    w.composition_busy.set(true);
    let result = update(&mut surface);
    w.composition_busy.set(false);
    if !w.active() {
        drop(surface);
        if let Some(controller) = w.composition_deferred_close.take() {
            let _ = unsafe { controller.Close() };
        }
        return None;
    }
    w.composition.replace(Some(surface));
    Some(result)
}

#[no_mangle]
pub unsafe extern "C" fn sp_webview_set_alpha_mask(id: i32, png: *const u8, len: usize) -> i32 {
    if len > MAX_PNG_BYTES || (png.is_null() && len != 0) {
        return 0;
    }
    let Some(w) = window(id) else { return 0 };
    with_surface(&w, |surface| {
        if len == 0 {
            surface.clear()
        } else {
            // The ABI caller retains the immutable PNG buffer for the duration of this call.
            surface.resize(w.bounds.get())?;
            surface.set_mask(std::slice::from_raw_parts(png, len))
        }
    })
    .is_some_and(|result| result.is_ok()) as i32
}

#[cfg(test)]
mod tests {
    use super::*;
    use windows::Win32::Graphics::Gdi::PtInRegion;

    #[test]
    fn alpha_region_matches_nearest_neighbor_with_fractional_scaling() {
        let alpha = [0, 128, 255, 255, 0, 128];
        let bounds = RECT {
            right: 5,
            bottom: 3,
            ..Default::default()
        };
        let shape = HitShape::new(3, 2, |index| alpha[index] != 0).unwrap();
        let region = shape.region(bounds).unwrap();
        let expected = [
            [false, false, true, true, true],
            [true, true, false, true, true],
            [true, true, false, true, true],
        ];
        for (y, row) in expected.iter().enumerate() {
            for (x, expected) in row.iter().enumerate() {
                assert_eq!(
                    unsafe { PtInRegion(region.0, x as i32, y as i32) }.as_bool(),
                    *expected
                );
            }
        }
    }

    #[test]
    fn alpha_region_coalesces_flat_rows_and_bounds_checkerboards() {
        let stripes = HitShape::new(32, 1024, |index| index % 2 != 0).unwrap();
        assert_eq!(stripes.rectangles.len(), 16);
        let bounds = RECT {
            right: 32,
            bottom: 1024,
            ..Default::default()
        };
        let region = stripes.region(bounds).unwrap();
        assert!(unsafe { PtInRegion(region.0, 31, 1023) }.as_bool());

        // Source complexity is checked before a small HWND can collapse the checkerboard.
        assert!(HitShape::new(256, 256, |index| (index % 256 + index / 256) % 2 != 0).is_err());
    }

    #[test]
    fn wic_decodes_png_alpha_and_rejects_an_oversized_header() {
        let _apartment = Apartment::new().unwrap();
        let mut png = [
            0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, 0x00, 0x00, 0x00, 0x0d, 0x49, 0x48,
            0x44, 0x52, 0x00, 0x00, 0x00, 0x03, 0x00, 0x00, 0x00, 0x02, 0x08, 0x06, 0x00, 0x00,
            0x00, 0x9d, 0x74, 0x66, 0x1a, 0x00, 0x00, 0x00, 0x20, 0x49, 0x44, 0x41, 0x54, 0x78,
            0xda, 0x63, 0xf8, 0xcf, 0xf0, 0x9f, 0x81, 0xa1, 0xe1, 0x7f, 0xc3, 0xff, 0x55, 0x0c,
            0x60, 0xe6, 0x7f, 0xe3, 0xf2, 0x99, 0x0c, 0xab, 0x76, 0x9f, 0x69, 0x00, 0x00, 0xa3,
            0xa3, 0x0c, 0x98, 0xd2, 0xd2, 0x7b, 0xa0, 0x00, 0x00, 0x00, 0x00, 0x49, 0x45, 0x4e,
            0x44, 0xae, 0x42, 0x60, 0x82,
        ];
        let image = MaskImage::decode(&png).unwrap();
        assert_eq!((image.width, image.height), (3, 2));
        assert_eq!(
            image
                .pixels
                .chunks_exact(4)
                .map(|pixel| pixel[3])
                .collect::<Vec<_>>(),
            [0, 128, 255, 255, 0, 128]
        );
        png[16..20].copy_from_slice(&(MAX_DIMENSION + 1).to_be_bytes());
        assert!(MaskImage::decode(&png).is_err());
    }
}
